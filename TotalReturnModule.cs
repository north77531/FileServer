using System.Collections.Concurrent;
using System.Text.Json;

// 含息報酬回測：配息在除息日以當日收盤價再投入、配股照比例加股數、自動偵測股票分割
public static class TotalReturnModule
{
    static readonly string[] DefaultExtra = ["0056", "00878", "00919"];
    static readonly ConcurrentDictionary<string, (DateTime At, object Data)> Cache = new();

    public static void MapRoutes(WebApplication app)
    {
        app.MapGet("/stocks/returns", Page);
        app.MapGet("/api/stocks/returns", GetData);
    }

    static async Task Page(HttpContext ctx)
    {
        ctx.Response.ContentType = "text/html; charset=utf-8";
        await ctx.Response.WriteAsync(SharedLayout.Page("含息報酬", "stocks", "returns", Body));
    }

    internal record Window(decimal Total, decimal Cagr);
    internal record Result(string Code, string First, string Last, List<string> Splits,
        Window? W10, Window? W5, Window? W3, Window? W1, Window Since, decimal SinceYears,
        decimal Mdd, string MddAt, Dictionary<int, decimal> Years, bool CurrentYearPartial, decimal LastClose);

    // since：起算日，未指定時取近 11 年
    internal static async Task<Result?> Compute(string code, IHttpClientFactory f, string? since = null)
    {
        if (Cache.TryGetValue(code + since, out var c) && DateTime.UtcNow - c.At < TimeSpan.FromHours(12)) return (Result)c.Data;
        try
        {
            var client = f.CreateClient("finmind");
            var start = since ?? $"{DateTime.Today.Year - 11}-12-01";
            var pTask = client.GetStringAsync($"/api/v4/data?dataset=TaiwanStockPrice&data_id={code}&start_date={start}");
            var dTask = client.GetStringAsync($"/api/v4/data?dataset=TaiwanStockDividend&data_id={code}&start_date={start}");
            await Task.WhenAll(pTask, dTask);

            var prices = new List<(string D, double C)>();
            using (var doc = JsonDocument.Parse(pTask.Result))
            {
                if (!doc.RootElement.TryGetProperty("data", out var arr)) return null;
                foreach (var e in arr.EnumerateArray())
                    if (e.TryGetProperty("date", out var d) && e.TryGetProperty("close", out var cl) && cl.ValueKind == JsonValueKind.Number && cl.GetDouble() > 0)
                        prices.Add((d.GetString()!, cl.GetDouble()));
            }
            if (prices.Count < 2) return null;
            prices.Sort((a, b) => string.CompareOrdinal(a.D, b.D));

            var cash = new Dictionary<string, double>();
            var stock = new Dictionary<string, double>();
            using (var doc = JsonDocument.Parse(dTask.Result))
            {
                if (doc.RootElement.TryGetProperty("data", out var arr))
                    foreach (var e in arr.EnumerateArray())
                    {
                        static string S(JsonElement e, string p) => e.TryGetProperty(p, out var v) && v.ValueKind == JsonValueKind.String ? v.GetString() ?? "" : "";
                        static double N(JsonElement e, string p) => e.TryGetProperty(p, out var v) && v.ValueKind == JsonValueKind.Number ? v.GetDouble() : 0;
                        var ce = S(e, "CashExDividendTradingDate"); var se = S(e, "StockExDividendTradingDate");
                        var cv = N(e, "CashEarningsDistribution") + N(e, "CashStatutorySurplus");
                        var sv = N(e, "StockEarningsDistribution") + N(e, "StockStatutorySurplus");
                        if (cv > 0 && ce.Length >= 10 && !ce.StartsWith("0000")) cash[ce[..10]] = cash.GetValueOrDefault(ce[..10]) + cv;
                        if (sv > 0 && se.Length >= 10 && !se.StartsWith("0000")) stock[se[..10]] = stock.GetValueOrDefault(se[..10]) + sv;
                    }
            }

            // 含息指數：持有股數 × 收盤價
            double sh = 1;
            var idx = new List<(string D, double V)>();
            var splits = new List<string>();
            for (int i = 0; i < prices.Count; i++)
            {
                var (d, px) = prices[i];
                if (i > 0)
                {
                    var r = prices[i - 1].C / px;
                    if (r > 1.8 && !cash.ContainsKey(d) && !stock.ContainsKey(d))
                    {
                        var k = Math.Round(r);
                        sh *= k;
                        splits.Add($"{d} 1 拆 {k}");
                    }
                }
                if (stock.TryGetValue(d, out var sv)) sh *= 1 + sv / 10;
                if (cash.TryGetValue(d, out var cv)) sh += sh * cv / px;
                idx.Add((d, sh * px));
            }

            (string D, double V) At(string date)
            {
                var best = idx[0];
                foreach (var x in idx) { if (string.CompareOrdinal(x.D, date) <= 0) best = x; else break; }
                return best;
            }
            var first = idx[0]; var last = idx[^1];
            var lastDate = DateTime.Parse(last.D);
            static decimal R(double v) => Math.Round((decimal)v, 2);
            Window? Win(int yrs)
            {
                var sd = lastDate.AddYears(-yrs).ToString("yyyy-MM-dd");
                if (string.CompareOrdinal(first.D, sd) > 0) return null;
                var a = At(sd);
                return new Window(R((last.V / a.V - 1) * 100), R((Math.Pow(last.V / a.V, 1.0 / yrs) - 1) * 100));
            }

            double peak = 0, mdd = 0; string mddAt = "";
            foreach (var x in idx)
            {
                if (x.V > peak) peak = x.V;
                var dd = x.V / peak - 1;
                if (dd < mdd) { mdd = dd; mddAt = x.D; }
            }

            var years = new Dictionary<int, decimal>();
            var firstYear = int.Parse(first.D[..4]);
            for (int y = firstYear + 1; y <= lastDate.Year; y++)
            {
                // 上市當年不完整，從第一個完整年度起算
                var s = At($"{y - 1}-12-31"); var e = At($"{y}-12-31");
                years[y] = R((e.V / s.V - 1) * 100);
            }

            var sinceYrs = (lastDate - DateTime.Parse(first.D)).TotalDays / 365.25;
            var res = new Result(code, first.D, last.D, splits, Win(10), Win(5), Win(3), Win(1),
                new Window(R((last.V / first.V - 1) * 100), R((Math.Pow(last.V / first.V, 1 / sinceYrs) - 1) * 100)),
                Math.Round((decimal)sinceYrs, 1), R(mdd * 100), mddAt, years, last.D[5..] != "12-31", (decimal)prices[^1].C);
            Cache[code + since] = (DateTime.UtcNow, res);
            return res;
        }
        catch { return null; }
    }

    static async Task<IResult> GetData(string? extra, IHttpClientFactory f)
    {
        var holdings = StocksModule.CurrentHoldings().Where(h => h.Shares > 0).ToList();
        var extraList = (extra ?? string.Join(",", DefaultExtra)).Split(',', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries)
            .Where(c => c.Length <= 8 && c.All(char.IsLetterOrDigit)).Take(10).ToList();
        var codes = holdings.Select(h => h.Code).Concat(extraList).Distinct().ToList();
        var tasks = codes.Select(c => Compute(c, f)).ToList();
        await Task.WhenAll(tasks);
        var names = holdings.ToDictionary(h => h.Code, h => h.Name);
        var rows = codes.Select((c, i) => new
        {
            code = c,
            name = names.GetValueOrDefault(c) ?? KnownNames.GetValueOrDefault(c) ?? "",
            held = names.ContainsKey(c),
            r = tasks[i].Result,
        });
        return Results.Json(new { rows, extra = extraList });
    }

    static readonly Dictionary<string, string> KnownNames = new()
    {
        ["0050"] = "元大台灣50", ["0056"] = "元大高股息", ["00878"] = "國泰永續高股息", ["00919"] = "群益台灣精選高息",
        ["00713"] = "元大台灣高息低波", ["00929"] = "復華台灣科技優息", ["00940"] = "元大台灣價值高息", ["006208"] = "富邦台50",
    };

    const string Body = """
<style>
.tr-tbl td,.tr-tbl th{white-space:nowrap}
td.num,th.num{text-align:right}
.held-tag{font-size:.7rem;background:#e6f0ff;color:#0055cc;border-radius:4px;padding:1px 5px;margin-left:4px}
.note{font-size:.8rem;color:#888;margin:8px 0}
.muted{color:#bbb}
.ctl{display:flex;gap:8px;align-items:flex-end;flex-wrap:wrap;background:#fff;border-radius:8px;padding:12px 16px;box-shadow:0 1px 4px rgba(0,0,0,.08);margin-bottom:16px}
.ctl .field{margin:0;flex:1;min-width:220px}
.best{font-weight:700}
</style>
<h1>📊 含息報酬</h1>
<div class='ctl'>
  <div class='field'><label>比較標的（目前持股會自動列入，另外加：逗號分隔）</label><input id='extra' value='0056,00878,00919'></div>
  <button class='btn' onclick='load()'>重新計算</button>
</div>
<div id='loading' class='loading'>計算中…（第一次約需數秒）</div>
<div id='out' style='display:none'>
<h2>各期間</h2>
<div class='table-wrap'><table class='tr-tbl' id='win-tbl'><thead><tr>
<th>代號</th><th>名稱</th><th class='num'>10 年累計</th><th class='num'>10 年年化</th><th class='num'>5 年年化</th><th class='num'>3 年年化</th><th class='num'>近 1 年</th><th class='num'>上市以來年化<br><span class='muted' style='font-weight:normal;font-size:.75rem'>上市未滿 10 年者</span></th><th class='num'>最大回檔</th>
</tr></thead><tbody></tbody></table></div>
<p class='note'>「—」表示上市未滿該期間。年化 = 期間含息報酬換算成每年複利。最大回檔 = 含息指數從前高跌下來的最大幅度（近 10 年內）。粗體為該欄最佳。</p>
<h2>每年含息報酬</h2>
<div class='table-wrap'><table class='tr-tbl' id='yr-tbl'><thead></thead><tbody></tbody></table></div>
<p class='note' id='method'></p>
</div>
<script>
const fmt = (v, d = 1) => v == null ? "<span class='muted'>—</span>" : `<span class='${v >= 0 ? "pos" : "neg"}'>${v >= 0 ? '+' : ''}${v.toFixed(d)}%</span>`;
const esc = s => String(s ?? '').replace(/[&<>"']/g, c => ({'&':'&amp;','<':'&lt;','>':'&gt;','"':'&quot;',"'":'&#39;'}[c]));

async function load() {
  const extra = document.getElementById('extra').value;
  localStorage.setItem('tr-extra', extra);
  document.getElementById('loading').style.display = '';
  document.getElementById('out').style.display = 'none';
  let D;
  try { D = await (await fetch('/api/stocks/returns?extra=' + encodeURIComponent(extra))).json(); }
  catch (e) { document.getElementById('loading').textContent = '載入失敗'; return; }
  const rows = D.rows.filter(x => x.r);
  const failed = D.rows.filter(x => !x.r).map(x => x.code);

  // 各期間
  const cols = [r => r.w10?.total, r => r.w10?.cagr, r => r.w5?.cagr, r => r.w3?.cagr, r => r.w1?.total, r => r.sinceYears < 10.5 ? r.since.cagr : null, r => r.mdd];
  const best = cols.map(fn => { const v = rows.map(x => fn(x.r)).filter(v => v != null); return v.length > 1 ? Math.max(...v) : null; });
  document.querySelector('#win-tbl tbody').innerHTML = rows.map(x => {
    const r = x.r;
    const cells = cols.map((fn, i) => {
      const v = fn(r);
      let s = fmt(v);
      if (i === 5 && v != null) s += ` <span class='muted'>(${r.sinceYears} 年)</span>`;
      if (i === 6 && v != null) s += ` <span class='muted'>${r.mddAt.slice(0, 7)}</span>`;
      return `<td class='num${v != null && v === best[i] ? ' best' : ''}'>${s}</td>`;
    }).join('');
    return `<tr><td>${esc(x.code)}${x.held ? "<span class='held-tag'>持有</span>" : ''}</td><td>${esc(x.name)}</td>${cells}</tr>`;
  }).join('') + (failed.length ? `<tr><td colspan='9' class='muted'>抓不到資料：${failed.map(esc).join('、')}</td></tr>` : '');

  // 每年
  const ys = [...new Set(rows.flatMap(x => Object.keys(x.r.years).map(Number)))].sort((a, b) => a - b).slice(-10);
  const curY = new Date().getFullYear();
  document.querySelector('#yr-tbl thead').innerHTML = `<tr><th>年度</th>${rows.map(x => `<th class='num'>${esc(x.code)}<br><span class='muted' style='font-weight:normal;font-size:.75rem'>${esc(x.name)}</span></th>`).join('')}</tr>`;
  document.querySelector('#yr-tbl tbody').innerHTML = ys.slice().reverse().map(y => {
    const vals = rows.map(x => x.r.years[y]);
    const present = vals.filter(v => v != null);
    const mx = present.length > 1 ? Math.max(...present) : null;
    return `<tr><td>${y}${y === curY ? ' 至今' : ''}</td>${vals.map(v => `<td class='num${v != null && v === mx ? ' best' : ''}'>${fmt(v)}</td>`).join('')}</tr>`;
  }).join('');

  const splits = rows.filter(x => x.r.splits.length).map(x => `${x.code}（${x.r.splits.join('、')}）`);
  const lastDate = rows.map(x => x.r.last).sort().at(-1) ?? '';
  document.getElementById('method').innerHTML =
    `算法：現金股利在除息日以當日收盤價再買回，股票股利照比例增加股數${splits.length ? '，已調整分割：' + esc(splits.join('；')) : ''}。` +
    `未扣稅、手續費、健保補充保費。資料至 ${esc(lastDate)}，來源 FinMind，每 12 小時更新。過去報酬不代表未來。`;

  document.getElementById('loading').style.display = 'none';
  document.getElementById('out').style.display = '';
}
const saved = localStorage.getItem('tr-extra');
if (saved != null) document.getElementById('extra').value = saved;
load();
</script>
""";
}
