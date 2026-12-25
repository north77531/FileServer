using System.Collections.Concurrent;
using System.Globalization;
using System.Text;
using System.Text.Json;
using System.Text.RegularExpressions;

// 金融股預估：公開資訊觀測站每月自結累計 EPS → 預估全年 EPS → 依歷年配發率推估配息配股與殖利率
public static class FinancialEpsModule
{
    static readonly (string Code, string Name)[] Stocks =
    [
        ("2880", "華南金"), ("2881", "富邦金"), ("2882", "國泰金"), ("2883", "凱基金"), ("2884", "玉山金"),
        ("2885", "元大金"), ("2886", "兆豐金"), ("2887", "台新新光金"), ("2889", "國票金"), ("2890", "永豐金"),
        ("2891", "中信金"), ("2892", "第一金"), ("5880", "合庫金"),
        ("2801", "彰銀"), ("2834", "臺企銀"), ("2838", "聯邦銀"), ("2845", "遠東銀"), ("2897", "王道銀行"), ("5876", "上海商銀"),
    ];

    // 已公告的月份不會再變，存進 DATA_DIR；格式 { 代號: { "2026-11": 累計EPS } }
    static readonly string EpsFile = Path.Combine(Environment.GetEnvironmentVariable("DATA_DIR") ?? Path.Combine(AppContext.BaseDirectory, "data"), "financial_eps.json");
    static readonly SemaphoreSlim RefreshLock = new(1, 1);
    static readonly SemaphoreSlim MopsGate = new(4, 4); // 對公開資訊觀測站的同時連線數
    static readonly ConcurrentDictionary<string, DateTime> LastCheck = new();
    static readonly ConcurrentDictionary<string, (DateTime At, List<PayoutYear> Data)> PayoutCache = new();

    record PayoutYear(int Year, decimal? Eps, decimal Cash, decimal Stock);

    public static void MapRoutes(WebApplication app)
    {
        app.MapGet("/stocks/financials", Page);
        app.MapGet("/api/stocks/financials", GetData);
    }

    static async Task Page(HttpContext ctx)
    {
        ctx.Response.ContentType = "text/html; charset=utf-8";
        await ctx.Response.WriteAsync(SharedLayout.Page("金融股預估", "stocks", "financials", Body));
    }

    static async Task<IResult> GetData(IHttpClientFactory f)
    {
        // 1 月自結約在 2/15 前公告完畢，在那之前仍以前一年度為主
        var today = DateTime.UtcNow.AddHours(8).Date;
        var year = today.AddDays(-45).Year;
        // 每月自結在次月公告，所以最新可能有的是上個月（但不超過該年 12 月）
        var latest = today.Year > year ? 12 : today.Month - 1;

        var payoutTasks = Stocks.Select(s => FetchPayouts(s.Code, year, f)).ToList();
        var eps = await RefreshEps(year, latest, today, f);
        await Task.WhenAll(payoutTasks);
        var held = StocksModule.CurrentHoldings().Where(h => h.Shares > 0).Select(h => h.Code).ToHashSet();

        var rows = Stocks.Select((s, i) =>
        {
            var cum = new decimal?[12];
            if (eps.TryGetValue(s.Code, out var m))
                for (int k = 1; k <= 12; k++)
                    if (m.TryGetValue(Key(year, k), out var v)) cum[k - 1] = v;
            return new { code = s.Code, name = s.Name, held = held.Contains(s.Code), cum, payouts = payoutTasks[i].Result };
        });
        return Results.Json(new { year, latest, rows });
    }

    static string Key(int y, int m) => $"{y}-{m:00}";

    // ── 每月自結 EPS（公開資訊觀測站重大訊息）─────────────────────────────

    static async Task<Dictionary<string, Dictionary<string, decimal>>> RefreshEps(int year, int latest, DateTime today, IHttpClientFactory f)
    {
        await RefreshLock.WaitAsync();
        try
        {
            var all = Load();
            var due = Stocks.Where(s =>
            {
                all.TryGetValue(s.Code, out var m);
                var missing = Enumerable.Range(1, latest).Any(k => m == null || !m.ContainsKey(Key(year, k)));
                return missing && (!LastCheck.TryGetValue(s.Code, out var at) || DateTime.UtcNow - at > TimeSpan.FromHours(1));
            }).ToList();
            if (due.Count == 0) return all;

            var results = await Task.WhenAll(due.Select(async s =>
                (s.Code, Found: await FetchEps(s.Code, year, today.Year, all.GetValueOrDefault(s.Code) ?? [], f))));
            var changed = false;
            foreach (var (code, found) in results)
            {
                if (found == null) continue; // 連線失敗：下次開頁再試
                LastCheck[code] = DateTime.UtcNow;
                if (found.Count == 0) continue;
                if (!all.TryGetValue(code, out var m)) all[code] = m = [];
                foreach (var kv in found) m[kv.Key] = kv.Value;
                changed = true;
            }
            if (changed)
            {
                Directory.CreateDirectory(Path.GetDirectoryName(EpsFile)!);
                await File.WriteAllTextAsync(EpsFile, JsonSerializer.Serialize(all));
            }
            return all;
        }
        finally { RefreshLock.Release(); }
    }

    static Dictionary<string, Dictionary<string, decimal>> Load()
    {
        try { return File.Exists(EpsFile) ? JsonSerializer.Deserialize<Dictionary<string, Dictionary<string, decimal>>>(File.ReadAllText(EpsFile)) ?? [] : []; }
        catch { return []; }
    }

    static async Task<Dictionary<string, decimal>?> FetchEps(string code, int year, int thisYear, Dictionary<string, decimal> known, IHttpClientFactory f)
    {
        var found = new Dictionary<string, decimal>();
        try
        {
            // 12 月自結在隔年 1 月公告，跨年後要連隔年的公告一起查
            for (int y = year; y <= thisYear; y++)
            {
                using var list = await Mops(f, "t05st01", JsonSerializer.Serialize(new { companyId = code, year = (y - 1911).ToString(), month = "all", firstDay = "", lastDay = "" }));
                if (!TryData(list, out var items)) continue;
                foreach (var it in items.EnumerateArray())
                {
                    var title = Regex.Replace(it[4].GetString() ?? "", @"\s", "");
                    if (!Regex.IsMatch(title, "自結|月.{0,8}(損益|盈餘|獲利)")) continue;
                    // 主旨的月份偶有誤植，改以「公告日的上個月」為準
                    var d = (it[2].GetString() ?? "").Split('/');
                    if (d.Length != 3) continue;
                    var month = new DateTime(int.Parse(d[0]) + 1911, int.Parse(d[1]), 1).AddMonths(-1);
                    var key = Key(month.Year, month.Month);
                    if (month.Year != year || known.ContainsKey(key)) continue;

                    using var detail = await Mops(f, it[5].GetProperty("apiName").GetString()!, it[5].GetProperty("parameters").GetRawText());
                    if (!TryData(detail, out var dd) || dd.GetArrayLength() == 0) continue;
                    var row = dd[0];
                    if (ParseCumulativeEps(row[row.GetArrayLength() - 1].GetString() ?? "") is decimal v) found[key] = v;
                }
            }
            return found;
        }
        catch { return found.Count > 0 ? found : null; }
    }

    static bool TryData(JsonDocument doc, out JsonElement data)
    {
        data = default;
        return doc.RootElement.TryGetProperty("result", out var r) && r.ValueKind == JsonValueKind.Object
            && r.TryGetProperty("data", out data) && data.ValueKind == JsonValueKind.Array;
    }

    static async Task<JsonDocument> Mops(IHttpClientFactory f, string api, string json)
    {
        await MopsGate.WaitAsync();
        try
        {
            var client = f.CreateClient("mops");
            for (int attempt = 1; ; attempt++)
            {
                try
                {
                    using var resp = await client.PostAsync("/mops/api/" + api, new StringContent(json, Encoding.UTF8, "application/json"));
                    resp.EnsureSuccessStatusCode();
                    return JsonDocument.Parse(await resp.Content.ReadAsStringAsync());
                }
                catch when (attempt < 2) { await Task.Delay(1000); } // 偶發連線失敗，重試一次
            }
        }
        finally { MopsGate.Release(); }
    }

    const string Num = @"\(?-?[\d,]*\.?\d+\)?";
    static readonly Regex HoldingRow = new($@"^\s*\S{{2,6}}(?:金控|金融控股)(?:\(合併\))?\s*:?((?:\s+{Num}){{3,}})");
    static readonly Regex EpsRow = new($@"^\s*(?:每股盈餘|每股稅後盈餘|稅後每股盈餘|稅後基本EPS)\S*?\s*:?((?:\s+{Num})+)\s*$");
    static readonly Regex Prose = new($@"(?:稅後每股(?:盈餘|純益|淨利)|每股稅後(?:盈餘|純益|淨利))(?:\(元\))?(?:為|:)?({Num})元");
    static readonly Regex NumbersOnly = new($@"^((?:\s*{Num}(?=\s|$)){{3,}})\s*$");

    // 各家公告是自由格式文字，但累計稅後 EPS 都是該列最後一個數字
    static decimal? ParseCumulativeEps(string text)
    {
        var sb = new StringBuilder(text.Length);
        foreach (var ch in text) sb.Append(ch is >= '\uFF01' and <= '\uFF5E' ? (char)(ch - 0xFEE0) : ch == '\u3000' ? ' ' : ch);
        var body = sb.ToString();
        var lines = body.Split('\n').Select(l => l.TrimEnd()).ToList();

        // 1. 金控：以「○○金控」開頭的表格列（取第一列，後面是註解的其他口徑）
        foreach (var l in lines) if (HoldingRow.Match(l) is { Success: true } m) return Last(m.Groups[1].Value);
        // 2. 銀行：「每股盈餘(元) …」列
        foreach (var l in lines) if (EpsRow.Match(l) is { Success: true } m) return Last(m.Groups[1].Value);
        // 3. 敘述句：「累計合併稅後每股盈餘1.70元」
        var p = Prose.Matches(Regex.Replace(body, @"\s", ""));
        if (p.Count > 0) return Last(p[^1].Groups[1].Value);
        // 4. 表頭有 EPS、下方只有一列數字
        var h = lines.FindIndex(l => l.Contains("EPS"));
        if (h >= 0) foreach (var l in lines.Skip(h + 1)) if (NumbersOnly.Match(l) is { Success: true } m) return Last(m.Groups[1].Value);
        return null;
    }

    static decimal? Last(string numbers)
    {
        var s = numbers.Split((char[]?)null, StringSplitOptions.RemoveEmptyEntries)[^1];
        var neg = s.StartsWith('(') || s.StartsWith('-');
        return decimal.TryParse(s.Trim('(', ')', '-').Replace(",", ""), NumberStyles.Number, CultureInfo.InvariantCulture, out var v) ? (neg ? -v : v) : null;
    }

    // ── 近三個盈餘年度的 EPS 與配息配股（FinMind）───────────────────────────

    static async Task<List<PayoutYear>> FetchPayouts(string code, int year, IHttpClientFactory f)
    {
        var key = $"{code}:{year}";
        if (PayoutCache.TryGetValue(key, out var c) && DateTime.UtcNow - c.At < TimeSpan.FromHours(12)) return c.Data;
        try
        {
            var client = f.CreateClient("finmind");
            var eTask = client.GetStringAsync($"/api/v4/data?dataset=TaiwanStockFinancialStatements&data_id={code}&start_date={year - 3}-01-01");
            var dTask = client.GetStringAsync($"/api/v4/data?dataset=TaiwanStockDividend&data_id={code}&start_date={year - 3}-01-01");
            await Task.WhenAll(eTask, dTask);

            var eps = new Dictionary<int, List<decimal>>();
            using (var doc = JsonDocument.Parse(eTask.Result))
                foreach (var e in doc.RootElement.GetProperty("data").EnumerateArray())
                {
                    if (e.GetProperty("type").GetString() != "EPS") continue;
                    var y = int.Parse(e.GetProperty("date").GetString()![..4]);
                    if (!eps.TryGetValue(y, out var l)) eps[y] = l = [];
                    l.Add(e.GetProperty("value").GetDecimal());
                }

            var div = new Dictionary<int, (decimal Cash, decimal Stock)>();
            using (var doc = JsonDocument.Parse(dTask.Result))
                foreach (var e in doc.RootElement.GetProperty("data").EnumerateArray())
                {
                    decimal N(string p) => e.TryGetProperty(p, out var v) && v.ValueKind == JsonValueKind.Number ? v.GetDecimal() : 0m;
                    // year 是盈餘所屬年度，例如「114年」
                    var ym = Regex.Match(e.GetProperty("year").GetString() ?? "", @"^\d{2,3}");
                    if (!ym.Success) continue;
                    var y = int.Parse(ym.Value) + 1911;
                    var prev = div.GetValueOrDefault(y);
                    div[y] = (prev.Cash + N("CashEarningsDistribution") + N("CashStatutorySurplus"),
                              prev.Stock + N("StockEarningsDistribution") + N("StockStatutorySurplus"));
                }

            var list = Enumerable.Range(year - 3, 3).Where(div.ContainsKey).Select(y => new PayoutYear(y,
                eps.TryGetValue(y, out var q) && q.Count == 4 ? q.Sum() : null,
                Math.Round(div[y].Cash, 4), Math.Round(div[y].Stock, 4))).ToList();
            PayoutCache[key] = (DateTime.UtcNow, list);
            return list;
        }
        catch { return []; }
    }

    const string Body = """
<style>
.fe td,.fe th{white-space:nowrap}
td.num,th.num{text-align:right}
.held-tag{font-size:.7rem;background:#e6f0ff;color:#0055cc;border-radius:4px;padding:1px 5px;margin-left:4px}
.note{font-size:.8rem;color:#888;margin:8px 0;line-height:1.6}
.muted{color:#bbb}
.sub{font-size:.75rem;color:#999;font-weight:normal}
.ctl{display:flex;gap:16px;align-items:center;flex-wrap:wrap;background:#fff;border-radius:8px;padding:12px 16px;box-shadow:0 1px 4px rgba(0,0,0,.08);margin-bottom:16px}
.total{font-weight:700}
.ctl label.chk{display:flex;align-items:center;gap:6px;margin:0;cursor:pointer}
.ctl label.chk input{width:auto;margin:0}
</style>
<h1>🏦 金融股預估</h1>
<div class='ctl'>
  <label>配發率基準
    <select id='basis' onchange='render()'><option value='avg'>近 3 年平均</option><option value='last'>去年</option></select>
  </label>
  <label class='chk'><input type='checkbox' id='heldOnly' onchange='render()'> 只看持有</label>
</div>
<div id='loading' class='loading'>讀取每月自結公告中…（第一次約需 20 秒）</div>
<div id='out' style='display:none'>
<h2 id='h-est'></h2>
<div class='table-wrap'><table class='fe' id='est'></table></div>
<p class='note' id='method'></p>
<h2 id='h-mon'></h2>
<div class='table-wrap'><table class='fe' id='mon'></table></div>
<p class='note'>單月 = 本月累計 − 上月累計，公告只到小數兩位，單月可能有 ±0.01 誤差。除權後股數增加，公司會重算累計 EPS，因此 7～9 月的單月數可能偏低，累計數才準。</p>
<h2>歷年配發（配發率依據）</h2>
<div class='table-wrap'><table class='fe' id='pay'></table></div>
</div>
<script>
let D, P = {};
const n = (v, d = 2) => v == null ? "<span class='muted'>—</span>" : v.toFixed(d);
const pct = (v, d = 2) => v == null ? "<span class='muted'>—</span>" : (v * 100).toFixed(d) + '%';
const label = x => `<td>${x.code}${x.held ? "<span class='held-tag'>持有</span>" : ''}</td><td>${x.name}</td>`;

function estimate(x) {
  let m = 0;
  x.cum.forEach((v, i) => { if (v != null) m = i + 1; });
  const ytd = m ? x.cum[m - 1] : null;
  const eps = m ? ytd / m * 12 : null;
  const last = x.payouts.find(p => p.year === D.year - 1);
  let ps = x.payouts.filter(p => p.eps > 0);
  if (document.getElementById('basis').value === 'last') ps = ps.filter(p => p.year === D.year - 1);
  const avg = k => ps.length ? ps.reduce((s, p) => s + p[k] / p.eps, 0) / ps.length : null;
  const cr = avg('cash'), sr = avg('stock');
  const base = eps == null ? null : Math.max(eps, 0);
  const cash = base == null || cr == null ? null : base * cr;
  const stock = base == null || sr == null ? null : base * sr;
  const price = P[x.code] ?? null;
  const cy = cash == null || !price ? null : cash / price;
  // 配股 1 元 = 每股多 0.1 股，以現價計值後除以現價即為 配股/10
  const sy = stock == null || !price ? null : stock / 10;
  return { ...x, m, ytd, eps, lastEps: last?.eps ?? null, cr, sr, cash, stock, price, cy, sy, ty: cy == null ? null : cy + sy };
}

function render() {
  const heldOnly = document.getElementById('heldOnly').checked;
  const rows = D.rows.filter(x => !heldOnly || x.held).map(estimate).sort((a, b) => (b.ty ?? -1) - (a.ty ?? -1));
  document.getElementById('h-est').textContent = `${D.year} 年預估（${D.year + 1} 年發放）`;
  document.getElementById('est').innerHTML = `<thead><tr><th>代號</th><th>名稱</th><th class='num'>股價</th><th class='num'>累計 EPS</th><th class='num'>預估全年 EPS</th><th class='num'>去年 EPS</th><th class='num'>配發率<br><span class='sub'>現金＋股票</span></th><th class='num'>預估配息</th><th class='num'>預估配股</th><th class='num'>現金殖利率</th><th class='num'>股票殖利率</th><th class='num'>合計殖利率</th></tr></thead><tbody>` +
    (rows.map(x => `<tr>${label(x)}<td class='num'>${n(x.price)}</td>
<td class='num'>${n(x.ytd)}${x.m ? ` <span class='sub'>${x.m} 月</span>` : ''}</td><td class='num total'>${n(x.eps)}</td><td class='num'>${n(x.lastEps)}</td>
<td class='num'>${x.cr == null ? n(null) : `${pct(x.cr, 0)}＋${pct(x.sr, 0)}${x.cr + x.sr > 1 ? " <span title='配發超過當年獲利（動用以前年度盈餘或公積），不一定能延續'>⚠️</span>" : ''}`}</td>
<td class='num'>${n(x.cash)}</td><td class='num'>${n(x.stock)}</td><td class='num'>${pct(x.cy)}</td><td class='num'>${pct(x.sy)}</td><td class='num total'>${pct(x.ty)}</td></tr>`).join('') || "<tr><td colspan='12' class='muted'>沒有符合的股票</td></tr>") + '</tbody>';
  document.getElementById('method').innerHTML =
    '預估全年 EPS = 累計 EPS ÷ 已公告月數 × 12。預估配息／配股 = 預估 EPS × 配發率（配息或配股 ÷ 該年度 EPS）。' +
    '<br>現金殖利率 = 配息 ÷ 股價；股票殖利率 = 配股 ÷ 10（配股 1 元 = 每張多 100 股，以現價計值，未計除權後股價調整）；合計為兩者相加。未扣稅與健保補充保費。⚠️ = 配發率超過 100%，不一定能延續。' +
    '<br>這是線性推估，不是公司公告：年底提存、壽險避險損益、股票處分利益（FVOCI，不計入 EPS 但可供分配）都可能讓實際配發不同。來源：公開資訊觀測站自結公告、FinMind、證交所。';

  const ms = Array.from({ length: 12 }, (_, i) => i);
  document.getElementById('h-mon').textContent = `${D.year} 年每月 EPS`;
  document.getElementById('mon').innerHTML = `<thead><tr><th>代號</th><th>名稱</th>${ms.map(i => `<th class='num'>${i + 1} 月</th>`).join('')}<th class='num'>累計</th></tr></thead><tbody>` +
    rows.map(x => `<tr>${label(x)}${ms.map(i => {
      const c = x.cum[i], prev = i ? x.cum[i - 1] : 0;
      const v = c == null || prev == null ? null : c - prev;
      return `<td class='num' title='${c == null ? '尚無公告' : '累計 ' + c.toFixed(2)}'>${v != null && v < -0.004 ? `<span class='neg'>${n(v)}</span>` : n(v == null ? null : Math.abs(v))}</td>`;
    }).join('')}<td class='num total'>${n(x.ytd)}</td></tr>`).join('') + '</tbody>';

  const ys = [3, 2, 1].map(k => D.year - k);
  document.getElementById('pay').innerHTML = `<thead><tr><th>代號</th><th>名稱</th>${ys.map(y => `<th class='num'>${y} 年度<br><span class='sub'>EPS｜配息＋配股</span></th>`).join('')}</tr></thead><tbody>` +
    rows.map(x => `<tr>${label(x)}${ys.map(y => {
      const p = x.payouts.find(p => p.year === y);
      return `<td class='num'>${p ? `${n(p.eps)}｜${n(p.cash)}＋${n(p.stock)}` : n(null)}</td>`;
    }).join('')}</tr>`).join('') + '</tbody>';
}

(async () => {
  const el = document.getElementById('loading');
  try {
    const r = await fetch('/api/stocks/financials');
    if (!r.ok) throw 0;
    D = await r.json();
  } catch { el.textContent = '載入失敗，請重新整理再試'; return; }
  try { P = await (await fetch('/api/stocks/prices?codes=' + D.rows.map(x => x.code).join(','))).json(); } catch { }
  render();
  el.style.display = 'none';
  document.getElementById('out').style.display = '';
})();
</script>
""";
}
