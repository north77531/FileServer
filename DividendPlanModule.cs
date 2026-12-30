using System.Collections.Concurrent;
using System.Text.Json;

// 執行計劃：把 5880 全部換成 006208，再以 006208 質借一定成數加碼的試算（每年配股配息、斷頭風險、步驟、成本與稅）
public static class DividendPlanModule
{
    const string SrcCode = "5880", DstCode = "006208";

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

    // Cash／Stock：每股現金股利、每股股票股利（元，面額 10 元 → 配股率 = Stock ÷ 10）
    internal record DivEv(string Ex, string Pay, decimal Cash, decimal Stock);
    record YearRow(int Year, decimal Cash, decimal Stock, int N, decimal AvgClose, decimal EndClose, decimal? Yield, decimal? TotalReturn, bool Partial);

    static async Task<T?> Cached<T>(string key, Func<Task<T?>> load) where T : class
    {
        if (Cache.TryGetValue(key, out var c) && DateTime.UtcNow - c.At < TimeSpan.FromHours(12)) return (T)c.Data;
        var v = await load();
        if (v != null) Cache[key] = (DateTime.UtcNow, v);
        return v;
    }

    internal static async Task<List<DivEv>?> FetchDivs(string code, IHttpClientFactory f) => await Cached($"div:{code}", async () =>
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
                var cash = D(e, "CashEarningsDistribution") + D(e, "CashStatutorySurplus");
                var stock = D(e, "StockEarningsDistribution") + D(e, "StockStatutorySurplus");
                static bool Real(string d) => d.Length >= 10 && !d.StartsWith("0000");
                // 除權、除息可能不同天（或分成兩筆）：以有值的那個日期為準
                var ex = S(e, "CashExDividendTradingDate");
                if (cash <= 0 || !Real(ex)) { cash = 0; ex = S(e, "StockExDividendTradingDate"); }
                if (!Real(ex) || (cash <= 0 && stock <= 0)) continue;
                var pay = S(e, "CashDividendPaymentDate");
                list.Add(new DivEv(ex[..10], Real(pay) ? pay[..10] : "", cash, stock));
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
                var stock = yearDivs.Sum(x => x.Stock);
                // 上市第一年不完整：不算殖利率與含息報酬
                bool firstYear = prevEnd == null && list[0].Date.Substring(5, 2) != "01";
                rows.Add(new YearRow(g.Key, cash, stock, yearDivs.Count, Math.Round(avg, 2), end,
                    firstYear ? null : Math.Round(cash / avg * 100, 2),
                    prevEnd is decimal pe ? Math.Round((end * (1 + stock / 10) + cash - pe) / pe * 100, 2) : null,
                    g.Key == DateTime.Today.Year || firstYear));
                prevEnd = end;
            }
            return rows.Where(r => r.Year > startYear).ToList();
        }
        catch { return null; }
    });

    static async Task<IResult> GetData(IHttpClientFactory f)
    {
        var holdings = StocksModule.CurrentHoldings()
            .Where(h => h.Shares > 0)
            .Select(h => new { code = h.Code, name = h.Name, shares = h.Shares, cost = h.Cost }).ToList();
        var pledges = PledgeModule.LoadPledges().Where(p => p.ClosedDate == null)
            .Select(p => new { code = p.StockCode, name = p.StockName, shares = p.Shares, principal = p.Principal, rate = p.Rate,
                interestSince = p.InterestSince, accumulatedInterest = p.AccumulatedInterest, custody = p.CustodyAccount }).ToList();

        var codes = holdings.Select(h => h.code).Concat([SrcCode, DstCode]).Distinct().ToList();
        var divTasks = codes.ToDictionary(c => c, c => FetchDivs(c, f));
        await Task.WhenAll(divTasks.Values);
        var divs = divTasks.ToDictionary(kv => kv.Key, kv => (object?)kv.Value.Result?.Select(d => new { ex = d.Ex, pay = d.Pay, cash = d.Cash, stock = d.Stock }));

        var years = new Dictionary<string, object?>();
        foreach (var code in new[] { SrcCode, DstCode })
            years[code] = (await FetchYearly(code, divTasks[code].Result ?? [], f))?.Select(y => new
            { year = y.Year, cash = y.Cash, stock = y.Stock, n = y.N, avgClose = y.AvgClose, endClose = y.EndClose, yld = y.Yield, tr = y.TotalReturn, partial = y.Partial });
        return Results.Json(new { holdings, pledges, divs, years, taxBaseline = LoadBaseline() });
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
.mr-danger{color:#c00;font-weight:700}.mr-warn{color:#c77700;font-weight:700}.mr-ok{color:#080}
tr.sum td{font-weight:600;background:#f8f8f8}
</style>
<h1>🗺️ 5880 換 006208＋質借加碼執行計劃</h1>
<div id='loading' class='loading'>載入持股、質借與配息資料中…</div>
<div id='app' style='display:none'>

<div class='params'>
  <div class='field'><label>質借成數（%，以質押的 006208 市值計）</label><input type='number' id='p-ratio' value='30' step='5' min='0' max='60'></div>
  <div class='field'><label>質借再買輪數</label><select id='p-rounds'>
    <option value='1'>1 輪（質借一次買進）</option><option value='2'>2 輪（買到的再質借）</option><option value='3'>3 輪</option></select></div>
  <div class='field'><label>質借利率（%）</label><input type='number' id='p-rate' value='3.92' step='0.01'></div>
  <div class='field'><label>追繳線（整戶維持率 %）</label><input type='number' id='p-call' value='130' step='5' min='100'></div>
  <div class='field'><label>新質借放在哪一戶</label><select id='p-acct'></select></div>
  <div class='field'><label>手續費折數（2.8 = 2.8 折）</label><input type='number' id='p-disc' value='2.8' step='0.1'></div>
  <div class='field'><label>5880、006208 配息估算基準</label><select id='p-basis'>
    <option value='ttm'>近一年實際配發</option>
    <option value='avg3'>近 3 個完整年度平均殖利率 × 現價</option></select></div>
  <div class='field'><label>006208 配息中須課稅比例（%）</label><input type='number' id='p-taxable' value='100' step='5' min='0' max='100'></div>
</div>

<h2>① 結果摘要</h2>
<div class='plan-grid' id='summary'></div>

<h2>② 換股與質借買進</h2>
<div class='table-wrap'><table id='swap-tbl'><thead><tr><th>項目</th><th class='num'>張數</th><th class='num'>價格</th><th class='num'>金額</th><th>說明</th></tr></thead><tbody></tbody></table></div>

<h2>③ 每年配股配息（換股前 vs 換股後）</h2>
<div class='table-wrap'><table id='div-tbl'><thead><tr><th>股票</th><th class='num'>每股現金</th><th class='num'>每股配股（元）</th>
  <th class='num'>換股前張數</th><th class='num'>現金股利</th><th class='num'>配股（張）</th><th class='num'>配股市值</th>
  <th class='num'>換股後張數</th><th class='num'>現金股利</th><th class='num'>配股（張）</th><th class='num'>配股市值</th></tr></thead><tbody></tbody></table></div>
<p class='note'>其他持股一律用近一年實際配發。配股市值以現價計，未扣除權後股價下修；006208 只配現金、不配股。</p>
<h3 style='font-size:1rem'>歷年殖利率套用到這次換股的規模</h3>
<div class='table-wrap'><table id='hist-tbl'><thead><tr><th>年度</th><th class='num'>5880 現金</th><th class='num'>5880 配股</th><th class='num'>5880 殖利率（含配股）</th><th class='num'>不換：全年價值</th>
  <th class='num'>006208 現金</th><th class='num'>006208 殖利率</th><th class='num'>換後：全年現金</th><th class='num'>5880 含息報酬</th><th class='num'>006208 含息報酬</th></tr></thead><tbody></tbody></table></div>
<p class='note'>殖利率 = 當年現金股利 ÷ 當年均價（5880 另加配股率 = 配股 ÷ 10）；金額 = 該年殖利率 × 目前 5880 市值／換股後 006208 市值，均未扣利息與稅。今年為至今數字。資料來源 FinMind。</p>

<h2>④ 質借斷頭風險</h2>
<div id='risk-note'></div>
<div class='table-wrap'><table id='acct-tbl'><thead><tr><th>集保帳戶</th><th>擔保品</th><th class='num'>擔保市值</th><th class='num'>應償還</th><th class='num'>換股前維持率</th><th class='num'>換股後維持率</th><th class='num'>一致下跌多少觸及追繳</th></tr></thead><tbody></tbody></table></div>
<h3 style='font-size:1rem'>壓力測試：所有股票同幅下跌（換股後）</h3>
<div class='table-wrap'><table id='stress-tbl'><thead></thead><tbody></tbody></table></div>
<h3 style='font-size:1rem'>歷史重演：近 7 年大盤跌逾 10% 的波段（換股後）</h3>
<div class='table-wrap'><table id='ep-tbl'><thead></thead><tbody><tr><td class='muted'>計算歷史波段中…（第一次約需數十秒）</td></tr></tbody></table></div>
<p class='note'>追繳以同一集保帳戶的整戶維持率（擔保市值 ÷ 應償還）判斷。低於追繳線未在期限內補足，券商可處分擔保品（斷頭）。「需還款」為把維持率補回追繳線的現金；未計未質借庫存可補的擔保品。歷史波段用各股當時實際跌幅，當時未上市者以相對大盤比例推估。</p>

<h2>⑤ 執行步驟（依序）</h2>
<div class='steps' id='steps'></div>

<h2>⑥ 轉換成本</h2>
<div class='table-wrap'><table id='cost-tbl'><thead><tr><th>項目</th><th class='num'>金額</th><th>說明</th></tr></thead><tbody></tbody></table></div>

<h2>⑦ 一整年領息與報稅估算</h2>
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
<div class='table-wrap'><table id='tax-tbl'><thead><tr><th>項目</th><th class='num'>不換股</th><th class='num'>換股後</th><th class='num'>差額</th><th>說明</th></tr></thead><tbody></tbody></table></div>

<p class='note'>※ 僅為試算，不構成投資建議。股價取盤中即時價；手續費以 0.1425% × 折數計、未計最低 20 元；證交稅股票 0.3%、ETF 0.1%。質借利息、可借成數與維持率以元大證金核貸為準。稅額以本人薪資分開計稅、股利擇優（併入綜所稅或 28% 分開計稅）試算，級距用 114 年度；實際請以國稅局試算為準。</p>
</div>

<script>
let D = null, prices = {};
const $ = id => document.getElementById(id);
const fmt = n => (n == null || isNaN(n)) ? '—' : Math.round(n).toLocaleString('zh-TW');
const fmt2 = n => (n == null || isNaN(n)) ? '—' : Number(n).toFixed(2);
const wan = n => (n == null || isNaN(n)) ? '—' : (n / 10000).toLocaleString('zh-TW', {maximumFractionDigits: 1}) + ' 萬';
const pct = n => (n == null || isNaN(n)) ? '—' : n.toFixed(2) + '%';
const SRC = '5880', DST = '006208', DST_NAME = '富邦台50';
const isEtf = c => c.startsWith('00');
const today = new Date();
const daysDiff = s => Math.max(0, Math.floor((today - new Date(s)) / 86400000));
const owedOf = p => p.principal + (p.accumulatedInterest || 0) + p.principal * p.rate / 100 / 365 * daysDiff(p.interestSince);
const v = id => parseFloat($(id).value) || 0;
const esc = s => String(s ?? '').replace(/[&<>"']/g, c => '&#' + c.charCodeAt(0) + ';');
const acctOf = p => p.custody || '（未填）';
const SEPARATE = '006208 新質借（獨立帳戶）';
let hist = null;

async function init() {
  const res = await fetch('/api/stocks/plan/data');
  if (!res.ok) throw new Error('HTTP ' + res.status);
  D = await res.json();
  const src = D.holdings.find(h => h.code === SRC);
  if (!src) { $('loading').textContent = '目前庫存沒有 5880，無需換股。'; return; }
  const codes = [...new Set([...D.holdings.map(h => h.code), ...D.pledges.map(p => p.code), SRC, DST])];
  try { prices = await (await fetch('/api/stocks/prices?codes=' + codes.join(','))).json(); } catch (e) {}
  // 即時價抓不到時，5880／006208 退回 FinMind 最近收盤價
  for (const c of [SRC, DST]) if (!prices[c] && D.years[c]?.length) prices[c] = D.years[c].at(-1).endClose;
  if (!prices[SRC] || !prices[DST]) throw new Error('抓不到 5880 或 006208 的股價，請稍後重新整理');

  // 新質借預設放在 5880 質借本金最多的那一戶
  const by = {};
  for (const p of D.pledges) by[acctOf(p)] = (by[acctOf(p)] || 0) + (p.code === SRC ? p.principal : 0);
  $('p-acct').innerHTML = Object.keys(by).sort((a, b) => by[b] - by[a]).concat(SEPARATE).map(a => `<option>${esc(a)}</option>`).join('');

  $('loading').style.display = 'none'; $('app').style.display = '';
  document.querySelectorAll('.params input,.params select').forEach(el => el.addEventListener('input', render));
  fillBaseline();
  render();
  try {
    const r = await fetch('/api/stocks/pledge/hist-ratio?codes=' + codes.join(','));
    hist = r.ok ? await r.json() : {error: 'HTTP ' + r.status};
  } catch (e) { hist = {error: e.message}; }
  render();
}

// 近一年（350 天，避免同一期配息算到兩次）的每股現金、每股配股
function ttm(code) {
  const cut = new Date(today.getTime() - 350 * 86400000);
  const ev = (D.divs[code] || []).filter(x => new Date(x.ex) > cut && new Date(x.ex) <= today);
  return {cash: ev.reduce((a, x) => a + x.cash, 0), stock: ev.reduce((a, x) => a + x.stock, 0), n: ev.filter(x => x.cash > 0).length || 1};
}
function perShare(code) {
  const t = ttm(code);
  if ($('p-basis').value !== 'avg3' || (code !== SRC && code !== DST)) return t;
  const ys = (D.years[code] || []).filter(y => !y.partial && y.yld != null).slice(-3);
  if (!ys.length) return t;
  const avg = f => ys.reduce((a, y) => a + f(y), 0) / ys.length;
  return {cash: avg(y => y.yld) / 100 * prices[code], stock: avg(y => y.stock), n: Math.max(1, Math.round(avg(y => y.n)))};
}

function render() {
  const r = v('p-ratio') / 100, rate = v('p-rate') / 100, fee = 0.001425 * v('p-disc') / 10, call = v('p-call') || 130;
  const pS = prices[SRC], pD = prices[DST], h = D.holdings.find(x => x.code === SRC);
  const srcLoans = D.pledges.filter(p => p.code === SRC), keepLoans = D.pledges.filter(p => p.code !== SRC);

  // ── 賣出 5880、償還其質借 ──
  const gross = pS * h.shares * 1000, sellFee = gross * fee, sellTax = gross * 0.003, net = gross - sellFee - sellTax;
  const owed = srcLoans.reduce((a, p) => a + owedOf(p), 0), cash = net - owed;

  // ── 買 006208：現金先買，質借所得（含上輪零頭）再買；每一輪只拿上一輪買到的去質押 ──
  const unit = pD * 1000 * (1 + fee), buys = [];
  let left = Math.max(0, cash), loan = 0, pledged = 0;
  const buy = src => { const lots = Math.floor(left / unit); left -= lots * unit; buys.push({src, lots, amt: lots * 1000 * pD}); return lots; };
  let last = buy('還款後現金');
  for (let i = 1; i <= +$('p-rounds').value && r > 0 && last > 0; i++) {
    const l = Math.floor(last * 1000 * pD * r / 1000) * 1000;
    buys[buys.length - 1].loan = l;
    loan += l; pledged += last; left += l;
    last = buy(`第 ${i} 輪質借`);
  }
  const lots = buys.reduce((a, b) => a + b.lots, 0), buyAmt = lots * 1000 * pD, buyFee = buyAmt * fee;

  // ── 配股配息 ──
  const rows = D.holdings.map(x => ({code: x.code, name: x.name, before: x.shares, after: x.code === SRC ? 0 : x.shares + (x.code === DST ? lots : 0)}));
  if (!rows.some(x => x.code === DST)) rows.push({code: DST, name: DST_NAME, before: 0, after: lots});
  for (const x of rows) Object.assign(x, perShare(x.code), {price: prices[x.code] || 0});
  const sum = side => rows.reduce((a, x) => {
    const n = x[side] * 1000;
    a.cash += x.cash * n; a.stockVal += x.stock / 10 * n * x.price; a.stockLots += x.stock / 10 * x[side];
    return a;
  }, {cash: 0, stockVal: 0, stockLots: 0});
  const B = sum('before'), A = sum('after');
  const intOf = ps => ps.reduce((a, p) => a + p.principal * p.rate / 100, 0);
  B.int = intOf(D.pledges); A.int = intOf(keepLoans) + loan * rate;

  const S = {r, rate, fee, call, pS, pD, h, srcLoans, keepLoans, gross, sellFee, sellTax, net, owed, cash, buys, left, loan, pledged, lots, buyAmt, buyFee, rows, B, A};
  renderSwap(S); renderDivs(S);
  const minTrig = renderRisk(S);
  renderSteps(S); renderCost(S);
  const tax = renderTax(S);

  const card = (l, val, cls) => `<div class='card'><div class='lbl'>${l}</div><div class='val ${cls || ''}'>${val}</div></div>`;
  $('summary').innerHTML = card('賣出 5880 淨額', wan(net)) + card('償還 5880 質借', wan(owed)) + card('還款後現金', wan(cash), cash < 0 ? 'mr-danger' : '')
    + card(`006208 質借 ${v('p-ratio')}%`, wan(loan)) + card('買進 006208', `${fmt(lots)} 張`)
    + card('全部持股年領現金（前 → 後）', `${wan(B.cash)} → ${wan(A.cash)}`) + card('全部質借年利息（前 → 後）', `${wan(B.int)} → ${wan(A.int)}`)
    + card('稅、健保、利息後年淨額（含配股，前 → 後）', `${wan(tax.before)} → ${wan(tax.after)}`)
    + card('006208 單獨追繳價', pledged ? `${fmt2(loan * call / 100 / (pledged * 1000))} 元` : '—')
    + card('最弱帳戶再跌多少追繳', minTrig == null ? '—' : pct(minTrig), minTrig == null ? '' : minTrig < 10 ? 'mr-danger' : minTrig < 20 ? 'mr-warn' : 'mr-ok');
}

function renderSwap(S) {
  const gain = S.net - S.h.cost, pl = S.srcLoans.reduce((a, p) => a + p.shares, 0);
  const row = (a, l, p, m, n, c) => `<tr class='${c || ''}'><td>${a}</td><td class='num'>${l == null ? '' : fmt(l)}</td><td class='num'>${p == null ? '' : fmt2(p)}</td><td class='num'>${fmt(m)}</td><td class='muted'>${n}</td></tr>`;
  $('swap-tbl').tBodies[0].innerHTML =
    row('賣出 5880 合庫金（全部）', S.h.shares, S.pS, S.net, `成本 ${fmt2(S.h.cost / S.h.shares / 1000)}，已扣手續費、證交稅；實現損益 <span class='${gain >= 0 ? 'pos' : 'neg'}'>${fmt(gain)}</span>`)
    + row('償還 5880 質借本息', pl, null, -S.owed, `${S.srcLoans.length} 筆；質押中的股票須先還款才能撥回賣出`)
    + row('還款後現金', null, null, S.cash, S.cash < 0 ? '<b class="mr-danger">賣股金額不足以還清質借，計劃不可行</b>' : '', 'sum')
    + S.buys.map(b => row(`買進 006208（${b.src}）`, b.lots, S.pD, b.amt, b.loan ? `質押後借出 ${fmt(b.loan)}` : '不再質押，可當補繳擔保品')).join('')
    + row('006208 合計', S.lots, S.pD, S.buyAmt, `其中質押 ${fmt(S.pledged)} 張、未質押 ${fmt(S.lots - S.pledged)} 張；新質借 ${fmt(S.loan)}；剩餘零頭 ${fmt(S.left)}`, 'sum');
}

function renderDivs(S) {
  const n1 = x => x ? x.toFixed(1) : '—', side = (x, k) => {
    const n = x[k] * 1000, sl = x.stock / 10 * x[k];
    return `<td class='num'>${fmt(x[k])}</td><td class='num'>${fmt(x.cash * n)}</td><td class='num'>${n1(sl)}</td><td class='num'>${sl ? fmt(sl * 1000 * x.price) : '—'}</td>`;
  };
  const tot = T => `<td></td><td class='num'>${fmt(T.cash)}</td><td class='num'>${n1(T.stockLots)}</td><td class='num'>${fmt(T.stockVal)}</td>`;
  const span = (l, b, a) => `<tr class='sum'><td colspan='3'>${l}</td><td colspan='4' class='num'>${fmt(b)}</td><td colspan='4' class='num'>${fmt(a)}</td></tr>`;
  $('div-tbl').tBodies[0].innerHTML = S.rows.map(x => `<tr><td>${esc(x.code)} ${esc(x.name)}</td><td class='num'>${fmt2(x.cash)}</td><td class='num'>${x.stock ? fmt2(x.stock) : '—'}</td>${side(x, 'before')}${side(x, 'after')}</tr>`).join('')
    + `<tr class='sum'><td colspan='3'>合計</td>${tot(S.B)}${tot(S.A)}</tr>`
    + span('質借利息（年）', -S.B.int, -S.A.int) + span('現金股利扣利息', S.B.cash - S.B.int, S.A.cash - S.A.int)
    + span('現金＋配股市值扣利息', S.B.cash + S.B.stockVal - S.B.int, S.A.cash + S.A.stockVal - S.A.int);

  const mvS = S.h.shares * 1000 * S.pS, d = Object.fromEntries((D.years[DST] || []).map(y => [y.year, y]));
  $('hist-tbl').tBodies[0].innerHTML = (D.years[SRC] || []).slice().reverse().map(y => {
    const e = d[y.year], ys = y.yld == null ? null : y.yld + y.stock * 10;
    return `<tr${y.partial ? " class='muted'" : ''}><td>${y.year}${y.year === today.getFullYear() ? '（至今）' : ''}</td><td class='num'>${fmt2(y.cash)}</td><td class='num'>${fmt2(y.stock)}</td><td class='num'>${pct(ys)}</td><td class='num'>${fmt(ys / 100 * mvS)}</td>
      <td class='num'>${fmt2(e?.cash)}</td><td class='num'>${pct(e?.yld)}</td><td class='num'>${e?.yld == null ? '—' : fmt(e.yld / 100 * S.buyAmt)}</td><td class='num'>${pct(y.tr)}</td><td class='num'>${pct(e?.tr)}</td></tr>`;
  }).join('') || "<tr><td colspan='10' class='muted'>無資料</td></tr>";
}

// 依集保帳戶彙總擔保品；drop(code) 回傳跌幅（0～1）
function accounts(S, after) {
  const m = new Map(), add = (a, code, shares, owed) => {
    if (!m.has(a)) m.set(a, {name: a, owed: 0, lots: {}});
    const g = m.get(a); g.owed += owed; g.lots[code] = (g.lots[code] || 0) + shares;
  };
  for (const p of after ? S.keepLoans : D.pledges) add(acctOf(p), p.code, p.shares, owedOf(p));
  if (after && S.pledged) add($('p-acct').value, DST, S.pledged, S.loan);
  return [...m.values()];
}
const mvOf = (a, drop) => Object.entries(a.lots).reduce((t, [c, l]) => t + l * 1000 * (prices[c] || 0) * (1 - (drop ? drop(c) : 0)), 0);

function renderRisk(S) {
  const call = S.call, k = call / 100, bef = accounts(S, false), aft = accounts(S, true);
  const missing = [...new Set([...bef, ...aft].flatMap(a => Object.keys(a.lots)))].filter(c => !prices[c]);
  const mr = (a, drop) => a && a.owed > 0 ? mvOf(a, drop) / a.owed * 100 : null;
  const mrTd = x => `<td class='num'>${x == null ? '—' : `<span class='${x < call ? 'mr-danger' : x < call + 10 ? 'mr-warn' : 'mr-ok'}'>${x.toFixed(0)}%${x < call ? ' ⚠️' : ''}</span>`}</td>`;
  const trig = a => (1 - k * a.owed / mvOf(a)) * 100;
  const names = [...new Set([...bef, ...aft].map(a => a.name))];
  $('acct-tbl').tBodies[0].innerHTML = names.map(n => {
    const b = bef.find(a => a.name === n), a = aft.find(x => x.name === n);
    return `<tr><td>${esc(n)}</td><td>${a ? Object.entries(a.lots).map(([c, l]) => `${esc(c)} ${fmt(l)} 張`).join('、') : '已全部還清'}</td><td class='num'>${a ? fmt(mvOf(a)) : '—'}</td><td class='num'>${a ? fmt(a.owed) : '—'}</td>${mrTd(mr(b))}${mrTd(mr(a))}<td class='num'>${a ? (trig(a) <= 0 ? '已低於追繳線' : pct(trig(a))) : '—'}</td></tr>`;
  }).join('') || "<tr><td colspan='7' class='muted'>沒有質借</td></tr>";

  const px = S.pledged ? S.loan * k / (S.pledged * 1000) : null, pxAll = S.lots ? S.loan * k / (S.lots * 1000) : null;
  const weak = aft.slice().sort((x, y) => trig(x) - trig(y))[0];
  $('risk-note').innerHTML = (missing.length ? `<div class='warn'>⚠️ 抓不到 ${missing.map(esc).join('、')} 的股價，該股以 0 元計，維持率會失真，請重新整理。</div>` : '')
    + (px == null ? '' : `<div class='warn'>006208 新質借<b>單獨看</b>：原始維持率 ${fmt(S.pledged * 1000 * S.pD / S.loan * 100)}%，跌到 <b>${fmt2(px)} 元</b>（−${pct((1 - px / S.pD) * 100)}）才觸及 ${call}%；若把未質押的 006208 也補進去，可撐到 ${fmt2(pxAll)} 元（−${pct((1 - pxAll / S.pD) * 100)}）。`
      + (weak ? `<br>但追繳看<b>整戶</b>：換股後最先觸及的是「${esc(weak.name)}」，全部擔保品一致下跌 <b>${pct(Math.max(0, trig(weak)))}</b> 就追繳。` : '') + '</div>');

  const head = first => `<tr>${first}${aft.map(a => `<th class='num'>${esc(a.name)} 維持率</th><th class='num'>需還款</th>`).join('')}</tr>`;
  const cells = drop => aft.map(a => { const x = mr(a, drop); return mrTd(x) + `<td class='num'>${x != null && x < call ? fmt(a.owed - mvOf(a, drop) / k) : '—'}</td>`; }).join('');
  $('stress-tbl').tHead.innerHTML = head(`<th>跌幅</th><th class='num'>006208 股價</th>`);
  $('stress-tbl').tBodies[0].innerHTML = [0, 10, 20, 30, 40, 50, 60].map(d => `<tr><td>${d ? `−${d}%` : "現價"}</td><td class='num'>${fmt2(S.pD * (1 - d / 100))}</td>${cells(() => d / 100)}</tr>`).join('');

  if (hist) {
    if (hist.error || !hist.episodes) $('ep-tbl').tBodies[0].innerHTML = `<tr><td class='muted'>歷史波段計算失敗：${esc(hist.error || '無資料')}</td></tr>`;
    else {
      const dropIn = (c, ep) => { const s = hist.stocks[c], e = s?.episodes?.find(x => x.peak === ep.peak); return (e ? e.drop : ep.drop * (s?.ratio ?? 1)) / 100; };
      $('ep-tbl').tHead.innerHTML = head(`<th>波段</th><th class='num'>大盤</th><th class='num'>006208</th>`);
      $('ep-tbl').tBodies[0].innerHTML = hist.episodes.map(ep => `<tr><td>${ep.peak} ～ ${ep.trough}</td><td class='num'>−${ep.drop}%</td><td class='num'>${pct(-dropIn(DST, ep) * 100)}</td>${cells(c => dropIn(c, ep))}</tr>`).join('') || "<tr><td class='muted'>近 7 年沒有跌逾 10% 的波段</td></tr>";
    }
  }
  return weak ? Math.max(0, trig(weak)) : null;
}

function renderSteps(S) {
  let html = '', n = 1;
  const step = (t, items, note) => html += `<div class='step'><h3>步驟 ${n++}：${t}</h3><ul>${items.map(i => `<li>${i}</li>`).join('')}</ul>${note ? `<div class='note'>${note}</div>` : ''}</div>`;
  const perLot = S.pS * 1000 * (1 - S.fee - 0.003);
  const free = Math.max(0, S.h.shares - S.srcLoans.reduce((a, p) => a + p.shares, 0));
  let avail = free * perLot;
  if (free) step('賣出未質借的 5880（T 日）', [`賣出 <b>5880 ${fmt(free)} 張</b>，T+2 入帳約 ${wan(avail)}`]);
  // 依維持率低→高逐筆還款，撥回後再賣
  const loans = S.srcLoans.map(p => ({...p, owed: owedOf(p)})).sort((a, b) => a.shares / a.owed - b.shares / b.owed);
  while (loans.length) {
    const batch = [];
    for (let i = 0; i < loans.length;) if (loans[i].owed <= avail) { avail -= loans[i].owed; batch.push(loans.splice(i, 1)[0]); } else i++;
    const direct = !batch.length, set = direct ? loans.splice(0) : batch;
    const l = set.reduce((a, b) => a + b.shares, 0), o = set.reduce((a, b) => a + b.owed, 0), list = set.map(b => `${esc(acctOf(b))} ${fmt(b.shares)} 張（${wan(b.owed)}）`).join('、');
    if (direct) {
      step('以賣出款償還剩餘 5880 質借', [`剩 ${set.length} 筆、應償還 ${wan(o)}：${list}`, `手上現金 ${wan(avail)} 不夠先還任何一筆：向證金公司洽詢「擔保品賣出還款」，或先用自有資金墊還最小的一筆（${wan(Math.min(...set.map(b => b.owed)))}）再逐筆滾動`, `<b>5880 ${fmt(l)} 張</b>賣出淨額約 ${wan(l * perLot)}`], '能否賣出還款、作業天數以證金公司規定為準，動手前先電話確認。');
      avail += l * perLot - o;
    } else {
      step('還款解除質押 → 撥回後賣出', [`還款 <b>${set.length} 筆</b>，合計 ${wan(o)}：${list}`, `撥回後賣出 <b>5880 ${fmt(l)} 張</b>，T+2 入帳約 ${wan(l * perLot)}`]);
      avail += l * perLot;
    }
  }
  for (const b of S.buys) if (b.lots) step(`用${b.src}買進 006208`, [`買進 <b>006208 ${fmt(b.lots)} 張</b>（約 ${wan(b.amt)}）`].concat(b.loan ? [`交割後把這 ${fmt(b.lots)} 張匯撥質押，借 ${Math.round(S.r * 100)}% ＝ <b>${wan(b.loan)}</b>`] : []));
  step('預留補繳空間並記帳', [`未質押的 006208 ${fmt(S.lots - S.pledged)} 張不要再拿去借，當作補繳擔保品`, '在「新增交易」補登賣出／買進，在「質借」頁登記還款與新借款']);
  $('steps').innerHTML = html;
}

function renderCost(S) {
  const one = S.sellFee + S.sellTax + S.buyFee, oldInt = S.srcLoans.reduce((a, p) => a + p.principal * p.rate / 100, 0), newInt = S.loan * S.rate;
  const rows = [
    ['賣出手續費', S.sellFee, '0.1425% × 折數'], ['證券交易稅', S.sellTax, '股票 0.3%'], ['買進手續費', S.buyFee, '0.1425% × 折數'],
    ['一次性轉換成本合計', one, `約佔賣出金額 ${(one / S.gross * 100).toFixed(2)}%`, 1],
    ['還掉 5880 質借，每年省下利息', -oldInt, '依各筆目前利率'], ['006208 新質借，每年利息', newInt, `${wan(S.loan)} × ${(S.rate * 100).toFixed(2)}%`],
    ['每年利息淨增減', newInt - oldInt, '負數 = 每年少付', 1],
  ];
  $('cost-tbl').tBodies[0].innerHTML = rows.map(([a, b, c, s]) => `<tr class='${s ? 'sum' : ''}'><td>${a}</td><td class='num'>${fmt(b)}</td><td class='muted'>${c}</td></tr>`).join('');
}

// 單一情境（before／after）的稅、健保與實拿
function taxOf(S, side) {
  const taxable = v('p-taxable') / 100, T = side === 'before' ? S.B : S.A, b = D.taxBaseline || {};
  let base = 0, nhi = 0;
  for (const x of S.rows) {
    const n = x[side] * 1000, cash = x.cash * n * (x.code === DST ? taxable : 1), stock = x.stock * n;   // 配股以面額計入股利所得
    base += cash + stock;
    // 二代健保：單次給付 ≥ 2 萬才扣 2.11%（配股與當次現金併計）
    if ((cash + stock) / x.n >= 20000) nhi += (cash + stock) * 0.0211;
  }
  const credit = d => Math.min(d * 0.085, 80000);
  const o = {gross: T.cash, stockVal: T.stockVal, base, nhi, int: T.int, hasBase: b.salaryTax > 0 || b.nonSalaryNet > 0};
  if (o.hasBase) {
    // 本人薪資分開計稅（固定），其餘所得淨額 = 基準年度 − 基準股利 + 本情境股利
    const other = b.nonSalaryNet - b.dividends;
    o.net = other + base;
    o.combined = b.salaryTax + Math.max(0, progressiveTax(o.net) - credit(base));
    o.separate = b.salaryTax + progressiveTax(other) + base * 0.28;
    o.best = Math.min(o.combined, o.separate);
    o.divTax = o.best - b.salaryTax - progressiveTax(other);
    o.due = o.best - b.withholding;
  } else o.divTax = base * 0.28;
  o.take = o.gross + o.stockVal - o.divTax - nhi - o.int;
  return o;
}

function renderTax(S) {
  const b = taxOf(S, 'before'), a = taxOf(S, 'after');
  const rows = [
    ['現金股利（年）', 'gross', '全部持股'], ['配股市值（年）', 'stockVal', '以現價計'],
    ['須申報股利所得（估）', 'base', '006208 依上方課稅比例，個股現金全額、配股按面額 10 元', 1],
    ...(a.hasBase ? [
      ['不含本人薪資所得淨額', 'net', `基準年度扣掉基準股利，再加上本情境股利；換股後適用 ${bracketOf(a.net) || '0%'} 級距`],
      ['A. 股利併入綜所稅', 'combined', '可抵減 8.5%，上限 8 萬'], ['B. 股利分開計稅 28%', 'separate', ''],
      ['應納稅額（A、B 取低）', 'best', '', 1], ['應自行繳納稅額', 'due', '假設扣繳與基準年度相同', 1],
    ] : []),
    ['股利相關稅額', 'divTax', a.hasBase ? '應納稅額 − 沒有股利時的稅額' : '暫以 28% 估；請在上方填入去年度稅額估算表精算'],
    ['二代健保補充保費', 'nhi', '單次給付 ≥ 2 萬，× 2.11%'], ['質借利息（年）', 'int', '全部質借；個人不可抵稅'],
    ['扣稅、健保、利息後淨額（含配股市值）', 'take', `換股後平均每月 ${wan(a.take / 12)}`, 1],
  ];
  $('tax-tbl').tBodies[0].innerHTML = rows.map(([l, k, n, s]) => `<tr class='${s ? 'sum' : ''}'><td>${l}</td><td class='num'>${fmt(b[k])}</td><td class='num'>${fmt(a[k])}</td><td class='num'>${fmt(a[k] - b[k])}</td><td class='muted'>${n}</td></tr>`).join('');
  return {before: b.take, after: a.take};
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

init().catch(e => { $('loading').textContent = '載入失敗：' + e; });
</script>
""";
}
