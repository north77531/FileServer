using System.Collections.Concurrent;
using System.Text.Json;

// 執行計劃：把賺錢的持股換成季配息 ETF、再以 ETF 質借一定成數的試算與步驟
public static class DividendPlanModule
{
    static readonly string[] DefaultEtfs = ["00919", "0056", "00878"];
    static readonly Dictionary<string, string> KnownNames = new()
    {
        ["00919"] = "群益台灣精選高息", ["0056"] = "元大高股息", ["00878"] = "國泰永續高股息",
        ["00713"] = "元大台灣高息低波", ["00918"] = "大華優利高填息30", ["00915"] = "凱基優選高股息30",
        ["00929"] = "復華台灣科技優息", ["00940"] = "元大台灣價值高息", ["0050"] = "元大台灣50",
    };

    // FinMind 資料快取 12 小時，避免每次開頁都打 API
    static readonly ConcurrentDictionary<string, (DateTime At, object Data)> Cache = new();

    public static void MapRoutes(WebApplication app)
    {
        app.MapGet("/stocks/plan", PlanPage);
        app.MapGet("/api/stocks/plan/data", GetData);
        app.MapPost("/api/stocks/plan/tax-baseline", SaveBaseline);
    }

    static async Task PlanPage(HttpContext ctx)
    {
        ctx.Response.ContentType = "text/html; charset=utf-8";
        await ctx.Response.WriteAsync(SharedLayout.Page("執行計劃", "stocks", "plan", Body));
    }

    record DivEv(string Ex, string Pay, decimal Cash);
    record YearRow(int Year, decimal Cash, int N, decimal AvgClose, decimal EndClose, decimal? Yield, decimal? TotalReturn, bool Partial);

    static async Task<T?> Cached<T>(string key, Func<Task<T?>> load) where T : class
    {
        if (Cache.TryGetValue(key, out var c) && DateTime.UtcNow - c.At < TimeSpan.FromHours(12)) return (T)c.Data;
        var v = await load();
        if (v != null) Cache[key] = (DateTime.UtcNow, v);
        return v;
    }

    static async Task<List<DivEv>?> FetchDivs(string code, IHttpClientFactory f) => await Cached($"div:{code}", async () =>
    {
        try
        {
            var client = f.CreateClient("finmind");
            var resp = await client.GetStringAsync($"/api/v4/data?dataset=TaiwanStockDividend&data_id={code}&start_date=2010-01-01");
            using var doc = JsonDocument.Parse(resp);
            if (!doc.RootElement.TryGetProperty("data", out var arr)) return null;
            static string S(JsonElement e, string p) => e.TryGetProperty(p, out var v) && v.ValueKind == JsonValueKind.String ? v.GetString() ?? "" : "";
            static decimal D(JsonElement e, string p) => e.TryGetProperty(p, out var v) && v.ValueKind == JsonValueKind.Number ? v.GetDecimal() : 0m;
            var list = new List<DivEv>();
            foreach (var e in arr.EnumerateArray())
            {
                var ex = S(e, "CashExDividendTradingDate");
                var cash = D(e, "CashEarningsDistribution") + D(e, "CashStatutorySurplus");
                if (ex.Length < 10 || ex.StartsWith("0000") || cash <= 0) continue;
                list.Add(new DivEv(ex[..10], S(e, "CashDividendPaymentDate") is var p && p.Length >= 10 && !p.StartsWith("0000") ? p[..10] : "", cash));
            }
            return list.OrderBy(x => x.Ex).ToList();
        }
        catch { return null; }
    });

    static async Task<List<YearRow>?> FetchYearly(string code, List<DivEv> divs, IHttpClientFactory f) => await Cached($"yr:{code}", async () =>
    {
        try
        {
            var client = f.CreateClient("finmind");
            var startYear = DateTime.Today.Year - 11;
            var resp = await client.GetStringAsync($"/api/v4/data?dataset=TaiwanStockPrice&data_id={code}&start_date={startYear}-01-01");
            using var doc = JsonDocument.Parse(resp);
            if (!doc.RootElement.TryGetProperty("data", out var arr)) return null;
            var closes = new List<(string Date, decimal Close)>();
            foreach (var e in arr.EnumerateArray())
            {
                if (!e.TryGetProperty("date", out var d) || !e.TryGetProperty("close", out var c) || c.ValueKind != JsonValueKind.Number) continue;
                var v = c.GetDecimal();
                if (v > 0) closes.Add((d.GetString()!, v));
            }
            var byYear = closes.GroupBy(x => int.Parse(x.Date[..4])).OrderBy(g => g.Key).ToList();
            var rows = new List<YearRow>();
            decimal? prevEnd = null;
            foreach (var g in byYear)
            {
                var list = g.OrderBy(x => x.Date).ToList();
                var avg = list.Average(x => x.Close);
                var end = list[^1].Close;
                var yearDivs = divs.Where(x => x.Ex.StartsWith(g.Key.ToString())).ToList();
                var cash = yearDivs.Sum(x => x.Cash);
                // 上市第一年不完整：不算殖利率與含息報酬
                bool firstYear = prevEnd == null && list[0].Date.Substring(5, 2) != "01";
                rows.Add(new YearRow(g.Key, cash, yearDivs.Count, Math.Round(avg, 2), end,
                    firstYear ? null : Math.Round(cash / avg * 100, 2),
                    prevEnd is decimal pe ? Math.Round((end + cash - pe) / pe * 100, 2) : null,
                    g.Key == DateTime.Today.Year || firstYear));
                prevEnd = end;
            }
            return rows.Where(r => r.Year > startYear).ToList();
        }
        catch { return null; }
    });

    static async Task<IResult> GetData(string? etfs, IHttpClientFactory f)
    {
        var etfList = (etfs ?? string.Join(",", DefaultEtfs)).Split(',', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries)
            .Where(c => c.All(char.IsLetterOrDigit)).Distinct().Take(6).ToList();
        var holdings = StocksModule.CurrentHoldings()
            .Where(h => h.Shares > 0)
            .Select(h => new { code = h.Code, name = h.Name, shares = h.Shares, cost = h.Cost }).ToList();
        var pledges = PledgeModule.LoadPledges().Where(p => p.ClosedDate == null)
            .Select(p => new { code = p.StockCode, name = p.StockName, shares = p.Shares, principal = p.Principal, rate = p.Rate,
                interestSince = p.InterestSince, accumulatedInterest = p.AccumulatedInterest, custody = p.CustodyAccount }).ToList();

        var codes = holdings.Select(h => h.code).Concat(etfList).Distinct().ToList();
        var divTasks = codes.ToDictionary(c => c, c => FetchDivs(c, f));
        await Task.WhenAll(divTasks.Values);
        var divs = divTasks.ToDictionary(kv => kv.Key, kv => (object?)kv.Value.Result?.Select(d => new { ex = d.Ex, pay = d.Pay, cash = d.Cash }));

        var etfStats = new List<object>();
        foreach (var code in etfList)
        {
            var dv = divTasks[code].Result ?? [];
            var years = await FetchYearly(code, dv, f);
            etfStats.Add(new
            {
                code,
                name = KnownNames.GetValueOrDefault(code) ?? holdings.FirstOrDefault(h => h.code == code)?.name ?? code,
                years = years?.Select(y => new { year = y.Year, cash = y.Cash, n = y.N, avgClose = y.AvgClose, endClose = y.EndClose, yld = y.Yield, tr = y.TotalReturn, partial = y.Partial })
            });
        }
        return Results.Json(new { holdings, pledges, divs, etfs = etfStats, etfList, taxBaseline = LoadBaseline() });
    }

    // 報稅基準存在 DATA_DIR（Fly volume），不放進 repo
    static readonly string BaselineFile = Path.Combine(Environment.GetEnvironmentVariable("DATA_DIR") ?? Path.Combine(AppContext.BaseDirectory, "data"), "tax_baseline.json");
    public record TaxBaseline(string? Year, decimal SalaryTax, decimal NonSalaryNet, decimal Dividends, decimal Withholding);
    static readonly JsonSerializerOptions BaselineJson = new() { PropertyNamingPolicy = JsonNamingPolicy.CamelCase, PropertyNameCaseInsensitive = true };

    static TaxBaseline? LoadBaseline()
    {
        try { return File.Exists(BaselineFile) ? JsonSerializer.Deserialize<TaxBaseline>(File.ReadAllText(BaselineFile), BaselineJson) : null; }
        catch { return null; }
    }

    static IResult SaveBaseline(TaxBaseline req)
    {
        if (req.SalaryTax < 0 || req.NonSalaryNet < 0 || req.Dividends < 0 || req.Withholding < 0) return Results.BadRequest();
        File.WriteAllText(BaselineFile, JsonSerializer.Serialize(req, BaselineJson));
        return Results.Ok();
    }

    const string Body = """
<style>
.plan-grid{display:grid;grid-template-columns:repeat(auto-fit,minmax(170px,1fr));gap:12px;margin-bottom:16px}
.plan-grid .card{background:#fff;border-radius:8px;padding:12px 16px;box-shadow:0 1px 4px rgba(0,0,0,.08)}
.plan-grid .lbl{font-size:.78rem;color:#777;margin-bottom:4px}
.plan-grid .val{font-size:1.25rem;font-weight:600}
.params{display:grid;grid-template-columns:repeat(auto-fit,minmax(150px,1fr));gap:10px 14px;background:#fff;border-radius:8px;padding:14px 16px;box-shadow:0 1px 4px rgba(0,0,0,.08);margin-bottom:16px}
.params .field{margin:0}
.num{text-align:right}
td.num,th.num{text-align:right}
.steps{background:#fff;border-radius:8px;padding:6px 18px;box-shadow:0 1px 4px rgba(0,0,0,.08)}
.step{border-bottom:1px solid #eee;padding:12px 0}
.step:last-child{border-bottom:none}
.step h3{margin:0 0 6px;font-size:1rem;color:#0055cc}
.step ul{margin:4px 0 0;padding-left:20px}
.step li{margin:3px 0;font-size:.9rem}
.note{font-size:.8rem;color:#888;margin:8px 0}
.warn{background:#fff7e6;border:1px solid #ffd591;border-radius:8px;padding:10px 14px;font-size:.88rem;margin:12px 0}
.muted{color:#999}
.yl-wrap{display:grid;grid-template-columns:repeat(auto-fit,minmax(340px,1fr));gap:14px}
</style>
<h1>🗺️ 季配息 ETF 轉換執行計劃</h1>
<div id='loading' class='loading'>載入持股、質借與配息資料中…</div>
<div id='app' style='display:none'>

<div class='params'>
  <div class='field'><label>質借成數（%，以 ETF 市值計）</label><input type='number' id='p-ratio' value='30' step='5' min='0' max='60'></div>
  <div class='field'><label>質借利率（%）</label><input type='number' id='p-rate' value='3.92' step='0.01'></div>
  <div class='field'><label>手續費折數（2.8 = 2.8 折）</label><input type='number' id='p-disc' value='2.8' step='0.1'></div>
  <div class='field'><label>配息估算基準</label><select id='p-basis'>
    <option value='ttm'>近四次配息平均</option>
    <option value='latest'>最新一次配息</option>
    <option value='avg3'>近 3 年平均殖利率 × 現價</option>
  </select></div>
  <div class='field'><label>每月目標（萬）</label><input type='number' id='p-target' value='100' step='10'></div>
  <div class='field'><label>ETF 配息中須課稅比例（%）</label><input type='number' id='p-taxable' value='65' step='5'></div>
</div>

<h2>① 要賣出的持股</h2>
<p class='note'>預設勾選「現價高於成本均價」的持股；虧損中的不勾。0050 等可自行勾選調整，結果即時重算。</p>
<div class='table-wrap'><table id='sell-tbl'><thead><tr>
  <th>賣</th><th>股票</th><th class='num'>張數</th><th class='num'>其中質借</th><th class='num'>成本均價</th><th class='num'>現價</th><th class='num'>損益</th>
  <th class='num'>賣出淨額</th><th class='num'>應償還質借</th><th class='num'>還款後可領</th></tr></thead><tbody></tbody><tfoot></tfoot></table></div>

<h2>② 結果摘要</h2>
<div class='plan-grid' id='summary'></div>
<div id='gap'></div>

<h2>③ 買進配置（每次配息金額拉齊，三檔錯開月份 → 每月都有一檔發）</h2>
<div class='table-wrap'><table id='buy-tbl'><thead><tr>
  <th>ETF</th><th>發息月份</th><th class='num'>現價</th><th class='num'>每次配息（估）</th><th class='num'>年化殖利率</th>
  <th class='num'>買進張數</th><th class='num'>買進金額</th><th class='num'>每次領息</th><th class='num'>可質借（成數）</th></tr></thead><tbody></tbody><tfoot></tfoot></table></div>

<h2>④ 執行步驟（依序）</h2>
<div class='steps' id='steps'></div>

<h2>⑤ 轉換成本</h2>
<div class='table-wrap'><table id='cost-tbl'><thead><tr><th>項目</th><th class='num'>金額</th><th>說明</th></tr></thead><tbody></tbody></table></div>

<h2>⑥ 一整年領息與報稅估算</h2>
<details class='params' style='display:block'>
  <summary style='cursor:pointer;font-size:.9rem;color:#0055cc'>報稅基準（填去年度「綜合所得稅稅額估算表」，採本人薪資分開計稅）</summary>
  <div style='display:grid;grid-template-columns:repeat(auto-fit,minmax(170px,1fr));gap:10px 14px;margin-top:10px'>
    <div class='field'><label>基準年度</label><input id='tb-year' placeholder='例：114'></div>
    <div class='field'><label>本人薪資所得應納稅額</label><input type='number' id='tb-sal'></div>
    <div class='field'><label>不含本人薪資所得淨額</label><input type='number' id='tb-non'></div>
    <div class='field'><label>當年度股利所得（含配股面額）</label><input type='number' id='tb-div'></div>
    <div class='field'><label>全部扣繳稅額</label><input type='number' id='tb-wh'></div>
  </div>
  <button class='btn btn-sm' onclick='saveBaseline(this)'>儲存</button> <span id='tb-msg' class='note'></span>
  <p class='note'>股利以外的其他所得、免稅額、扣除額視為不變；只把股利換成換股後的金額重算。資料存在網站資料夾，不會進 GitHub。</p>
</details>
<div class='table-wrap'><table id='tax-tbl'><thead><tr><th>項目</th><th class='num'>金額</th><th>說明</th></tr></thead><tbody></tbody></table></div>

<h2>⑦ 各 ETF 歷年殖利率表現</h2>
<p class='note'>殖利率 = 當年除息的現金股利合計 ÷ 當年平均收盤價；含息報酬 = （年底收盤 + 當年現金股利 − 前一年底收盤）÷ 前一年底收盤。今年為至今數字。資料來源 FinMind。</p>
<div class='yl-wrap' id='yields'></div>

<p class='note'>※ 僅為試算，不構成投資建議。股價取盤中即時價；手續費以 0.1425% × 折數計、未計最低 20 元；證交稅股票 0.3%、ETF 0.1%。質借利息、可借成數與維持率以元大證金核貸為準。稅額以本人薪資分開計稅、股利擇優（併入綜所稅或 28% 分開計稅）試算，級距用 114 年度；實際請以國稅局試算為準。</p>
</div>

<script>
let D = null, prices = {}, checked = {};
const $ = id => document.getElementById(id);
const fmt = n => (n == null || isNaN(n)) ? '—' : Math.round(n).toLocaleString('zh-TW');
const fmt2 = n => (n == null || isNaN(n)) ? '—' : Number(n).toFixed(2);
const wan = n => (n == null || isNaN(n)) ? '—' : (n / 10000).toLocaleString('zh-TW', {maximumFractionDigits: 1}) + ' 萬';
const pct = n => (n == null || isNaN(n)) ? '—' : n.toFixed(2) + '%';
const isEtf = c => c.startsWith('00');
const today = new Date();
const daysDiff = s => Math.max(0, Math.floor((today - new Date(s)) / 86400000));
const owedOf = p => p.principal + (p.accumulatedInterest || 0) + p.principal * p.rate / 100 / 365 * daysDiff(p.interestSince);
const v = id => parseFloat($(id).value) || 0;

async function init() {
  D = await (await fetch('/api/stocks/plan/data')).json();
  const codes = [...new Set([...D.holdings.map(h => h.code), ...D.etfList])].join(',');
  try { prices = await (await fetch('/api/stocks/prices?codes=' + codes)).json(); } catch (e) {}
  for (const h of D.holdings) checked[h.code] = !D.etfList.includes(h.code) && prices[h.code] && prices[h.code] * h.shares * 1000 > h.cost;
  $('loading').style.display = 'none'; $('app').style.display = '';
  document.querySelectorAll('.params input,.params select').forEach(el => el.addEventListener('input', render));
  renderYields();
  fillBaseline();
  render();
}

function etfQuarter(code, basis, price) {
  const ev = (D.divs[code] || []);
  if (!ev.length) return null;
  if (basis === 'latest') return ev[ev.length - 1].cash;
  if (basis === 'avg3') {
    const e = D.etfs.find(x => x.code === code);
    const ys = (e?.years || []).filter(y => !y.partial && y.yld != null).slice(-3);
    if (!ys.length) return null;
    const perYear = Math.max(1, Math.round(ys.reduce((a, y) => a + y.n, 0) / ys.length));
    return ys.reduce((a, y) => a + y.yld, 0) / ys.length / 100 * price / perYear;
  }
  const last = ev.slice(-4);
  return last.reduce((a, x) => a + x.cash, 0) / last.length;
}
function payMonths(code) {
  const ev = (D.divs[code] || []).slice(-4);
  const ms = [...new Set(ev.map(x => +((x.pay || x.ex).slice(5, 7))))].sort((a, b) => a - b);
  return ms.length ? ms.join('、') + ' 月' : '—';
}
function payPerYear(code) {
  const cut = new Date(today.getTime() - 350 * 86400000);
  const n = (D.divs[code] || []).filter(x => new Date(x.ex) > cut).length;
  return n || 4;
}
function ttmCash(code) {
  const cut = new Date(today.getTime() - 350 * 86400000);
  return (D.divs[code] || []).filter(x => new Date(x.ex) > cut).reduce((a, x) => a + x.cash, 0);
}

function render() {
  const r = v('p-ratio') / 100, rate = v('p-rate') / 100, fee = 0.001425 * v('p-disc') / 10;
  const basis = $('p-basis').value, target = v('p-target') * 10000, taxable = v('p-taxable') / 100;

  // ── 賣出 ──
  const pledgeBy = {};
  for (const p of D.pledges) (pledgeBy[p.code] = pledgeBy[p.code] || []).push(p);
  let tb = '', tot = {gross: 0, fee: 0, tax: 0, net: 0, owed: 0, gain: 0, curInt: 0};
  const sells = [];
  for (const h of D.holdings) {
    const price = prices[h.code], ps = pledgeBy[h.code] || [];
    const pl = ps.reduce((a, p) => a + p.shares, 0), owed = ps.reduce((a, p) => a + owedOf(p), 0);
    const gross = price ? price * h.shares * 1000 : 0, f = gross * fee, t = gross * (isEtf(h.code) ? 0.001 : 0.003), net = gross - f - t;
    const gain = gross - h.cost, avg = h.cost / h.shares / 1000;
    const on = !!checked[h.code];
    if (on) {
      sells.push({...h, price, pledgedLots: pl, pledges: ps, owed, net});
      tot.gross += gross; tot.fee += f; tot.tax += t; tot.net += net; tot.owed += owed; tot.gain += net - h.cost;
      tot.curInt += ps.reduce((a, p) => a + p.principal * p.rate / 100, 0);
    }
    tb += `<tr style='${on ? '' : 'color:#999'}'><td><input type='checkbox' style='width:auto' ${on ? 'checked' : ''} onchange="checked['${h.code}']=this.checked;render()"></td>
      <td>${h.code} ${h.name}</td><td class='num'>${fmt(h.shares)}</td><td class='num'>${pl ? fmt(pl) : '—'}</td>
      <td class='num'>${fmt2(avg)}</td><td class='num'>${price ? fmt2(price) : '—'}</td>
      <td class='num ${gain >= 0 ? 'pos' : 'neg'}'>${price ? fmt(gain) + ` (${(gain / h.cost * 100).toFixed(1)}%)` : '—'}</td>
      <td class='num'>${fmt(net)}</td><td class='num'>${owed ? fmt(owed) : '—'}</td><td class='num'>${fmt(net - owed)}</td></tr>`;
  }
  $('sell-tbl').tBodies[0].innerHTML = tb;
  $('sell-tbl').tFoot.innerHTML = `<tr><td></td><td>合計（勾選）</td><td></td><td></td><td></td><td></td><td class='num ${tot.gain >= 0 ? 'pos' : 'neg'}'>${fmt(tot.gain)}</td><td class='num'>${fmt(tot.net)}</td><td class='num'>${fmt(tot.owed)}</td><td class='num'>${fmt(tot.net - tot.owed)}</td></tr>`;
  const cash = tot.net - tot.owed;

  // ── 買進配置：每次配息金額相同 ──
  const etfs = D.etfList.map(c => {
    const price = prices[c], q = price ? etfQuarter(c, basis, price) : null;
    return {code: c, name: D.etfs.find(e => e.code === c)?.name || c, price, q, n: payPerYear(c)};
  }).filter(e => e.price && e.q);
  const unitCost = etfs.reduce((a, e) => a + e.price / e.q, 0);         // 每次配息 1 元所需市值合計
  const X = cash > 0 ? cash / (1 + fee - r) : 0;                       // 現金 + 質借 r·X = X·(1+手續費)
  const M = unitCost ? X / unitCost : 0;
  let bt = '', buyTot = 0, perPay = 0, loanCap = 0, annualDiv = 0;
  for (const e of etfs) {
    e.lots = Math.floor(M / e.q / 1000);
    e.amt = e.lots * 1000 * e.price;
    e.pay = e.lots * 1000 * e.q;
    buyTot += e.amt; perPay += e.pay; annualDiv += e.pay * e.n; loanCap += e.amt * r;
    bt += `<tr><td>${e.code} ${e.name}</td><td>${payMonths(e.code)}</td><td class='num'>${fmt2(e.price)}</td><td class='num'>${fmt2(e.q)}</td>
      <td class='num'>${pct(e.q * e.n / e.price * 100)}</td><td class='num'>${fmt(e.lots)}</td><td class='num'>${fmt(e.amt)}</td><td class='num'>${fmt(e.pay)}</td><td class='num'>${fmt(e.amt * r)}</td></tr>`;
  }
  const buyFee = buyTot * fee, loan = Math.floor(loanCap / 1000) * 1000;
  $('buy-tbl').tBodies[0].innerHTML = bt;
  $('buy-tbl').tFoot.innerHTML = `<tr><td>合計</td><td></td><td></td><td></td><td class='num'>${pct(annualDiv / buyTot * 100)}</td><td></td><td class='num'>${fmt(buyTot)}</td><td class='num'>${fmt(perPay)}</td><td class='num'>${fmt(loan)}</td></tr>`;

  const newInt = loan * rate, monthly = annualDiv / 12, netMonthly = (annualDiv - newInt) / 12;
  const card = (l, val, cls) => `<div class='card'><div class='lbl'>${l}</div><div class='val ${cls || ''}'>${val}</div></div>`;
  $('summary').innerHTML = card('賣出淨額', wan(tot.net)) + card('償還質借', wan(tot.owed)) + card('還款後現金', wan(cash))
    + card(`ETF 質借 ${v('p-ratio')}%`, wan(loan)) + card('買進 ETF 總額', wan(buyTot))
    + card('每月領息（平均）', wan(monthly), 'pos') + card('每年新質借利息', wan(newInt)) + card('扣利息後每月淨領', wan(netMonthly), 'pos');
  const needX = target * unitCost, needCash = needX * (1 + fee - r);
  $('gap').innerHTML = monthly >= target
    ? `<div class='warn' style='background:#f0fff4;border-color:#9ae6b4'>✅ 已達每月 ${wan(target)} 目標。</div>`
    : `<div class='warn'>⚠️ 距每月 ${wan(target)} 目標還差 <b>${wan(target - monthly)}</b>／月。以此基準需買進 ETF 約 ${wan(needX)}，在質借 ${v('p-ratio')}% 下需還款後現金約 <b>${wan(needCash)}</b>（目前 ${wan(cash)}，差 ${wan(needCash - cash)}）。</div>`;

  renderSteps(sells, etfs, r, fee, cash, loan);
  renderCost(tot, buyFee, newInt, loan, rate);
  renderTax(sells, etfs, annualDiv, taxable, newInt);
}

function renderSteps(sells, etfs, r, fee, cash, loan) {
  let html = '', n = 1;
  const free = sells.map(s => ({...s, free: s.shares - s.pledgedLots})).filter(s => s.free > 0);
  let avail = free.reduce((a, s) => a + s.free * 1000 * s.price * (1 - fee - (isEtf(s.code) ? 0.001 : 0.003)), 0);
  html += `<div class='step'><h3>步驟 ${n++}：賣出「未質借」的部位（T 日）</h3><ul>${free.map(s => `<li>賣出 <b>${s.code} ${s.name} ${fmt(s.free)} 張</b>（約 ${wan(s.free * 1000 * s.price)}）</li>`).join('') || '<li class="muted">無</li>'}</ul>
    <div class='note'>T+2 交割入帳約 ${wan(avail)}。注意：這些股票目前也是 0050 等質借部位的「未質借擔保緩衝」，賣出後若大盤下跌，只能用現金補繳。</div></div>`;

  // 依維持率低→高逐筆還款解除質押，撥回後再賣，直到全部處理完
  const loans = sells.flatMap(s => s.pledges.map(p => ({...p, price: s.price, name: s.name, owed: owedOf(p), mr: s.price * p.shares * 1000 / owedOf(p)}))).sort((a, b) => a.mr - b.mr);
  let round = 1, guard = 0;
  while (loans.length && guard++ < 30) {
    const batch = [];
    for (let i = 0; i < loans.length;) {
      if (loans[i].owed <= avail) { avail -= loans[i].owed; batch.push(loans.splice(i, 1)[0]); } else i++;
    }
    if (!batch.length) {
      html += `<div class='step'><h3>步驟 ${n++}：資金不足以還下一筆</h3><div class='warn'>剩 ${loans.length} 筆質借（最小一筆應償還 ${wan(Math.min(...loans.map(l => l.owed)))}）現金不夠。可向元大證金申請「擔保品賣出還款」，或以自有資金先還。</div></div>`;
      break;
    }
    const lots = {}; let proceeds = 0;
    for (const b of batch) { lots[b.code] = (lots[b.code] || 0) + b.shares; proceeds += b.shares * 1000 * b.price * (1 - fee - (isEtf(b.code) ? 0.001 : 0.003)); }
    html += `<div class='step'><h3>步驟 ${n++}：第 ${round} 輪還款解除質押 → 撥回後賣出</h3><ul>
      <li>向元大證金還款 <b>${batch.length} 筆</b>，合計 ${wan(batch.reduce((a, b) => a + b.owed, 0))}（維持率低的先還）：${batch.map(b => `${b.code} ${b.shares} 張`).join('、')}</li>
      <li>擔保品撥回證券帳戶後賣出：${Object.entries(lots).map(([c, l]) => `<b>${c} ${fmt(l)} 張</b>`).join('、')}，T+2 入帳約 ${wan(proceeds)}</li></ul></div>`;
    avail += proceeds; round++;
  }

  // 買進 ETF：先用現金買，交割後拿去質借，再買，直到總額
  const fr = [];
  let left = 1;
  for (let i = 0; i < 3 && r > 0; i++) { fr.push((1 - r) * Math.pow(r, i)); left -= fr[i]; }
  fr.push(left);
  const total = etfs.reduce((a, e) => a + e.lots, 0);
  const used = Object.fromEntries(etfs.map(e => [e.code, 0]));
  const rounds = r > 0 ? fr : [1];
  rounds.forEach((f, i) => {
    const last = i === rounds.length - 1;
    const parts = etfs.map(e => { const l = last ? e.lots - used[e.code] : Math.round(e.lots * f); used[e.code] += l; return {e, l}; }).filter(x => x.l > 0);
    if (!parts.length) return;
    const amt = parts.reduce((a, x) => a + x.l * 1000 * x.e.price, 0);
    html += `<div class='step'><h3>步驟 ${n++}：${i === 0 ? '用還款後現金' : `用第 ${i} 次質借款`}買進 ETF</h3><ul>
      ${parts.map(x => `<li>買進 <b>${x.e.code} ${x.e.name} ${fmt(x.l)} 張</b>（約 ${wan(x.l * 1000 * x.e.price)}）</li>`).join('')}
      ${!last || r === 0 ? '' : ''}</ul>
      ${r > 0 && !last ? `<div class='note'>T+2 交割後，把這批 ETF 匯撥到元大證金質借 ${Math.round(r * 100)}%，約可借 ${wan(amt * r)}，再進行下一步。</div>` : ''}</div>`;
  });
  if (r > 0) html += `<div class='step'><h3>步驟 ${n++}：最後一批 ETF 匯撥質借，確認總借款</h3><ul><li>ETF 質借合計約 <b>${wan(loan)}</b>，原始維持率約 ${fmt(1 / r * 100)}%</li><li>元大證金快馬貸 0056、00878、00919 為精選標的（3.92% 起，2026/12/30 專案結束後依 2027 年公告）</li></ul></div>`;
  html += `<div class='step'><h3>步驟 ${n++}：記帳</h3><ul><li>在「新增交易」補登每筆賣出／買進；在「質借」頁登記還款與新借款，庫存與維持率才會正確</li></ul></div>`;
  $('steps').innerHTML = html;
}

function renderCost(tot, buyFee, newInt, loan, rate) {
  const rows = [
    ['賣出手續費', tot.fee, '0.1425% × 折數'],
    ['證券交易稅', tot.tax, '股票 0.3%、ETF 0.1%'],
    ['買進手續費', buyFee, '0.1425% × 折數'],
    ['一次性轉換成本合計', tot.fee + tot.tax + buyFee, '約佔賣出金額 ' + (tot.gross ? ((tot.fee + tot.tax + buyFee) / tot.gross * 100).toFixed(2) : 0) + '%'],
    ['還掉的質借，每年省下利息', -tot.curInt, '依各筆目前利率'],
    ['新 ETF 質借，每年利息', newInt, `${wan(loan)} × ${(rate * 100).toFixed(2)}%`],
    ['每年利息淨增減', newInt - tot.curInt, '負數 = 每年少付'],
  ];
  $('cost-tbl').tBodies[0].innerHTML = rows.map(([a, b, c], i) => `<tr${i === 3 || i === 6 ? " style='font-weight:600;background:#f8f8f8'" : ''}><td>${a}</td><td class='num'>${fmt(b)}</td><td class='muted'>${c}</td></tr>`).join('')
    + `<tr><td colspan='3' class='note'>另有：集保匯撥費、匯費等小額費用未計；換股期間可能錯過一次除息（例如剛除息的 ETF 要等下一季）。</td></tr>`;
}

function renderTax(sells, etfs, annualEtf, taxable, newInt) {
  const keep = D.holdings.filter(h => !checked[h.code]);
  const keepDiv = keep.map(h => ({h, amt: ttmCash(h.code) * h.shares * 1000}));
  const keepTot = keepDiv.reduce((a, x) => a + x.amt, 0);
  const gross = annualEtf + keepTot;
  const taxBase = annualEtf * taxable + keepTot;
  // 二代健保：每次給付 ≥ 2 萬才扣 2.11%
  let nhi = 0;
  for (const e of etfs) if (e.pay * taxable >= 20000) nhi += e.pay * taxable * 0.0211 * e.n;
  for (const x of keepDiv) { const n = payPerYear(x.h.code), per = x.amt / n; if (per >= 20000) nhi += per * 0.0211 * n; }

  // 綜所稅：本人薪資分開計稅（固定），其餘所得淨額 = 基準年度的「不含本人薪資所得淨額」− 基準年度股利 + 新股利
  const b = D.taxBaseline || {};
  const hasBase = b.salaryTax > 0 || b.nonSalaryNet > 0;
  const credit = d => Math.min(d * 0.085, 80000);
  const rowsTax = [];
  let divTax;
  if (hasBase) {
    const other = b.nonSalaryNet - b.dividends;                     // 股利以外的其他所得淨額（扣完免稅額、扣除額）
    const lastYear = b.salaryTax + Math.max(0, progressiveTax(b.nonSalaryNet) - credit(b.dividends));
    const noDiv = b.salaryTax + progressiveTax(other);
    const combined = b.salaryTax + Math.max(0, progressiveTax(other + taxBase) - credit(taxBase));
    const separate = b.salaryTax + progressiveTax(other) + taxBase * 0.28;
    const best = Math.min(combined, separate);
    divTax = best - noDiv;
    rowsTax.push(
      ['不含本人薪資所得淨額（換股後）', other + taxBase, `基準 ${fmt(b.nonSalaryNet)} − 基準股利 ${fmt(b.dividends)} + 新股利 ${fmt(taxBase)}；適用 ${bracketOf(other + taxBase)} 級距`],
      ['A. 股利併入綜所稅（可抵減 8.5%，上限 8 萬）', combined, `本人薪資分開計稅 ${fmt(b.salaryTax)} + 其餘累進稅 − 抵減 ${fmt(credit(taxBase))}`],
      ['B. 股利分開計稅 28%', separate, `本人薪資 ${fmt(b.salaryTax)} + 其他所得累進稅 + 股利 × 28%`],
      [`應納稅額（採 ${combined <= separate ? 'A' : 'B'}，較低者）`, best, `基準年度 ${b.year || ''} 為 ${fmt(lastYear)}，增加 ${fmt(best - lastYear)}`],
      ['減：扣繳稅額', -b.withholding, '假設薪資扣繳與基準年度相同'],
      ['應自行繳納稅額', best - b.withholding, `基準年度 ${b.year || ''} 為 ${fmt(lastYear - b.withholding)}`],
    );
  } else {
    divTax = taxBase * 0.28;
    rowsTax.push(['股利稅額（暫以 28% 估）', divTax, '請在上方填入去年度稅額估算表的數字，改用薪資分開計稅＋股利合併計稅精算']);
  }
  const net = gross - divTax - nhi - newInt;
  const rows = [
    ['ETF 配息（年）', annualEtf, etfs.map(e => `${e.code} ${fmt(e.pay)} × ${e.n} 次`).join('、')],
    ...keepDiv.map(x => [`保留 ${x.h.code} ${x.h.name} 配息（年）`, x.amt, `${fmt(x.h.shares)} 張 × 近一年現金股利 ${fmt2(ttmCash(x.h.code))} 元`]),
    ['領息總額（年）', gross, ''],
    ['須申報股利所得（估）', taxBase, `ETF 以 ${Math.round(taxable * 100)}% 計（扣收益平準金／資本利得），個股全額`],
    ...rowsTax,
    ['二代健保補充保費', nhi, '單次給付 ≥ 2 萬，課稅部分 × 2.11%，發放時扣'],
    ['質借利息（年）', newInt, '個人不可抵稅'],
    ['扣股利相關稅、健保、利息後實拿（年）', net, `平均每月 ${wan(net / 12)}；股利相關稅 = 應納稅額 − 沒有股利時的稅額 = ${fmt(divTax)}`],
  ];
  $('tax-tbl').tBodies[0].innerHTML = rows.map(([a, b, c]) => `<tr${/總額|實拿|須申報|應自行繳納|應納稅額/.test(a) ? " style='font-weight:600;background:#f8f8f8'" : ''}><td>${a}</td><td class='num'>${fmt(b)}</td><td class='muted'>${c}</td></tr>`).join('');
}

// 綜合所得稅累進稅率（114 年度級距）
const BRACKETS = [[590000, .05, 0], [1330000, .12, 41300], [2660000, .20, 147700], [4980000, .30, 413700], [Infinity, .40, 911700]];
function progressiveTax(x) { if (x <= 0) return 0; for (const [lim, r, d] of BRACKETS) if (x <= lim) return x * r - d; }
function bracketOf(x) { for (const [lim, r] of BRACKETS) if (x <= lim) return Math.round(r * 100) + '%'; }

function fillBaseline() {
  const b = D.taxBaseline || {};
  $('tb-year').value = b.year || '';
  $('tb-sal').value = b.salaryTax || '';
  $('tb-non').value = b.nonSalaryNet || '';
  $('tb-div').value = b.dividends || '';
  $('tb-wh').value = b.withholding || '';
}
async function saveBaseline(btn) {
  const req = {year: $('tb-year').value.trim(), salaryTax: v('tb-sal'), nonSalaryNet: v('tb-non'), dividends: v('tb-div'), withholding: v('tb-wh')};
  btn.disabled = true;
  try {
    const r = await fetch('/api/stocks/plan/tax-baseline', {method: 'POST', headers: {'Content-Type': 'application/json'}, body: JSON.stringify(req)});
    if (!r.ok) throw new Error(r.status);
    D.taxBaseline = req; render();
    $('tb-msg').textContent = '已儲存';
  } catch (e) { $('tb-msg').textContent = '儲存失敗：' + e.message; }
  btn.disabled = false;
}

function renderYields() {
  $('yields').innerHTML = D.etfs.map(e => {
    const ys = (e.years || []).slice().reverse();
    const full = ys.filter(y => !y.partial && y.yld != null);
    const avg = arr => arr.length ? arr.reduce((a, y) => a + y.yld, 0) / arr.length : null;
    return `<div><h3 style='margin:4px 0 8px;font-size:1rem'>${e.code} ${e.name} <span class='muted' style='font-size:.8rem'>近3年平均 ${pct(avg(full.slice(0, 3)))}・近5年 ${pct(avg(full.slice(0, 5)))}</span></h3>
      <div class='table-wrap'><table><thead><tr><th>年度</th><th class='num'>現金股利</th><th class='num'>次數</th><th class='num'>年均價</th><th class='num'>殖利率</th><th class='num'>含息報酬</th></tr></thead><tbody>
      ${ys.map(y => `<tr${y.partial ? " class='muted'" : ''}><td>${y.year}${y.partial ? (y.year === today.getFullYear() ? '（至今）' : '（上市首年）') : ''}</td><td class='num'>${fmt2(y.cash)}</td><td class='num'>${y.n}</td><td class='num'>${fmt2(y.avgClose)}</td>
        <td class='num'>${pct(y.yld)}</td><td class='num ${y.tr >= 0 ? 'pos' : 'neg'}'>${pct(y.tr)}</td></tr>`).join('') || "<tr><td colspan='6' class='muted'>無資料</td></tr>"}
      </tbody></table></div></div>`;
  }).join('');
}

init().catch(e => { $('loading').textContent = '載入失敗：' + e; });
</script>
""";
}
