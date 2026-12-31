using System.Text.Json;

// 生活 › 退休計畫：以目前庫存為起點，試算市值型 ETF 累積到目標金額（預設 2 億）的逐年計畫（換股、再投入、質借再買）
public static class RetirementModule
{
    static readonly string SettingsFile = Path.Combine(Environment.GetEnvironmentVariable("DATA_DIR") ?? Path.Combine(AppContext.BaseDirectory, "data"), "retirement_plan.json");

    // 預設視為市值型的 ETF（頁面上可逐檔改勾選）
    static readonly HashSet<string> CapWeighted = ["0050", "006208", "0057", "006204", "00692", "00850", "00922", "00923"];
    static readonly string[] Targets = ["0050", "006208"];

    public static void MapRoutes(WebApplication app)
    {
        app.MapGet("/life/retire", Page);
        app.MapGet("/api/life/retire/data", GetData);
        app.MapPost("/api/life/retire/settings", SaveSettings);
    }

    static async Task Page(HttpContext ctx)
    {
        ctx.Response.ContentType = "text/html; charset=utf-8";
        await ctx.Response.WriteAsync(SharedLayout.Page("退休計畫", "life", "retire", Body));
    }

    static async Task<IResult> GetData(IHttpClientFactory f)
    {
        var holdings = StocksModule.CurrentHoldings().Where(h => h.Shares > 0).ToList();
        var codes = holdings.Select(h => h.Code).Concat(Targets).Distinct().ToList();
        var ret = codes.ToDictionary(c => c, c => TotalReturnModule.Compute(c, f));
        var divs = codes.ToDictionary(c => c, c => DividendPlanModule.FetchDivs(c, f));
        // 0050 上市（2003/6）以來，涵蓋 2008、2022 等空頭年
        var longRun = TotalReturnModule.Compute("0050", f, "2003-01-01");
        await Task.WhenAll(ret.Values.Cast<Task>().Concat(divs.Values).Append(longRun));

        // 近一年現金股利（350 天，避免同一期算到兩次）
        var today = DateTime.Today.ToString("yyyy-MM-dd");
        var cut = DateTime.Today.AddDays(-350).ToString("yyyy-MM-dd");
        var info = codes.ToDictionary(c => c, c => new
        {
            ret = ret[c].Result,
            cash = divs[c].Result?.Where(d => string.CompareOrdinal(d.Ex, cut) > 0 && string.CompareOrdinal(d.Ex, today) <= 0).Sum(d => d.Cash),
        });
        return Results.Json(new
        {
            holdings = holdings.Select(h => new { code = h.Code, name = h.Name, shares = h.Shares, cost = h.Cost, cap = CapWeighted.Contains(h.Code) }),
            pledges = PledgeModule.LoadPledges().Where(p => p.ClosedDate == null).Select(p => new
            { code = p.StockCode, shares = p.Shares, principal = p.Principal, rate = p.Rate, interestSince = p.InterestSince, accumulatedInterest = p.AccumulatedInterest }),
            info,
            longRun = longRun.Result,
            settings = LoadSettings(),
        });
    }

    static Dictionary<string, string> LoadSettings()
    {
        try { return File.Exists(SettingsFile) ? JsonSerializer.Deserialize<Dictionary<string, string>>(File.ReadAllText(SettingsFile)) ?? [] : []; }
        catch { return []; }
    }

    static IResult SaveSettings(Dictionary<string, string> req)
    {
        if (req.Count > 40 || req.Any(kv => kv.Key.Length > 40 || (kv.Value?.Length ?? 0) > 500)) return Results.BadRequest();
        File.WriteAllText(SettingsFile, JsonSerializer.Serialize(req));
        return Results.Ok();
    }

    const string Body = """
<style>
.params{display:grid;grid-template-columns:repeat(auto-fit,minmax(170px,1fr));gap:10px 14px;background:#fff;border-radius:8px;padding:14px 16px;box-shadow:0 1px 4px rgba(0,0,0,.08);margin-bottom:12px;align-items:end}
.params .field{margin:0}
td.num,th.num{text-align:right;white-space:nowrap}
.note{font-size:.8rem;color:#777;margin:8px 0;line-height:1.6}
.warn{background:#fff7e6;border:1px solid #ffd591;border-radius:8px;padding:10px 14px;font-size:.88rem;margin:12px 0;line-height:1.6}
.muted{color:#999}
tr.hit td{background:#e6f4ea;font-weight:600}
tr.cur td{background:#eef4ff;font-weight:600}
.danger{color:#c00;font-weight:700}
.todo{background:#fff;border-radius:8px;padding:12px 18px 12px 38px;box-shadow:0 1px 4px rgba(0,0,0,.08);margin:0}
.todo li{margin:7px 0;font-size:.92rem;line-height:1.55}
.chart{background:#fff;border-radius:8px;padding:12px 14px;box-shadow:0 1px 4px rgba(0,0,0,.08);position:relative}
.chart svg{display:block;width:100%;height:auto}
.legend{display:flex;gap:16px;flex-wrap:wrap;font-size:.82rem;color:#555;margin-bottom:6px}
.legend i{display:inline-block;width:14px;height:3px;border-radius:2px;margin-right:6px;vertical-align:middle}
.tip{position:absolute;pointer-events:none;background:#fff;border:1px solid #ccc;border-radius:6px;box-shadow:0 3px 12px rgba(0,0,0,.15);padding:8px 10px;font-size:.8rem;line-height:1.6;white-space:nowrap;display:none}
#hold-tbl input{width:auto}
#cp-tbl{font-variant-numeric:tabular-nums}
#cp-tbl th,#cp-tbl td{border:1px solid #cfd6de;padding:4px;text-align:right;white-space:nowrap;font-size:.8rem}
#cp-tbl th{background:#dcebf7;color:#333;text-align:left;white-space:normal;vertical-align:bottom}
#cp-tbl td.total{color:#d0021b}
#cp-tbl tr.retire td{background:#fbe0d8}
#cp-tbl tr.goal td:nth-child(3){background:#d8f0dd;font-weight:700}
.wrap-check{display:flex;align-items:center;gap:8px;margin:0;padding:9px 0}
.wrap-check input{width:auto}
details.more{margin-top:28px}
details.more>summary{cursor:pointer;color:#0055cc;font-weight:600;padding:10px 0}
</style>
<h1>🏖️ 退休計畫</h1>
<div id='loading' class='loading'>載入庫存、質借與歷史報酬中…（第一次約需數秒）</div>
<div id='app' style='display:none'>
<p id='cp-sum' style='margin:12px 0;line-height:1.7'></p>
<div class='table-wrap' style='max-height:none'><table id='cp-tbl'><thead></thead><tbody></tbody></table></div>
<p class='note' id='cp-note'></p>

<h2>表格條件</h2>
<div class='params' id='cp-params'>
  <div class='field'><label>起始市值（萬元，空白＝目前庫存）</label><input type='number' id='cp-mv' step='100' min='0'></div>
  <div class='field'><label>起始借款（萬元，空白＝目前質借）</label><input type='number' id='cp-debt' step='100' min='0'></div>
  <div class='field'><label>Rate of Return（%）</label><input type='number' id='cp-r' value='10' step='0.5'></div>
  <div class='field'><label>每年自有資金（萬元）</label><input type='number' id='cp-own' value='0' step='50' min='0'></div>
  <div class='field'><label>Percentage 借款比例（%）</label><input type='number' id='cp-pct' value='20' step='5' min='0' max='100'></div>
  <div class='field'><label>退休年齡（當年仍投入）</label><input type='number' id='cp-ret' value='50' min='1'></div>
  <div class='field'><label>退休後每年花費（萬元）</label><input type='number' id='cp-spend' value='0' step='60' min='0'></div>
  <div class='field'><label>試算到幾歲</label><input type='number' id='cp-end' value='65' min='1' max='110'></div>
  <div class='field'><label>我的出生年（西元）</label><input type='number' id='cp-by' min='1920' max='2100'></div>
  <div class='field'><label>小孩 1 名字</label><input id='cp-n1' maxlength='20'></div>
  <div class='field'><label>小孩 1 出生年</label><input type='number' id='cp-b1' min='1950' max='2100'></div>
  <div class='field'><label>小孩 2 名字</label><input id='cp-n2' maxlength='20'></div>
  <div class='field'><label>小孩 2 出生年</label><input type='number' id='cp-b2' min='1950' max='2100'></div>
  <label class='wrap-check'><input type='checkbox' id='cp-int'>扣除質借利息</label>
</div>
<div class='actions'><button class='btn btn-sm' onclick='save(this)'>儲存條件</button><button class='btn btn-sm btn-outline' onclick="exportTableToExcel('cp-tbl','退休計畫',{btn:this})">⬇ 下載Excel</button><span id='cp-msg' class='note'></span></div>

<details class='more' id='more'><summary>進階試算：換股步驟、質借成數比較、歷史重演、大跌測試</summary>
<p class='note'>以下用另一組條件（含稅費、利息、換股成本），年數會和上面的表不同。</p>
<div id='alerts'></div>
<div class='cards' id='summary'></div>

<h2>試算條件</h2>
<div class='params' id='params'>
  <div class='field'><label>目標金額（萬元）</label><input type='number' id='target' value='20000' step='1000' min='100'></div>
  <div class='field'><label>達標算法</label><select id='basis'><option value='gross'>ETF 總市值（含質借買的）</option><option value='net'>ETF 市值扣除質借</option></select></div>
  <div class='field'><label>買進標的</label><select id='etf'><option value='006208'>006208 富邦台50</option><option value='0050'>0050 元大台灣50</option></select></div>
  <div class='field'><label>ETF 年化報酬（含息）</label><select id='rmode'></select></div>
  <div class='field' id='rcustom-f'><label>自訂年化報酬（%）</label><input type='number' id='rcustom' value='8' step='0.5'></div>
  <div class='field'><label>每月另外投入（萬元）</label><input type='number' id='monthly' value='0' step='1' min='0'></div>
  <div class='field'><label>投入金額每年成長（%）</label><input type='number' id='cgrow' value='0' step='1'></div>
  <div class='field'><label>其他持股換成 ETF</label><select id='conv'><option value='1'>第 1 年全部換完</option><option value='3' selected>分 3 年換完</option><option value='5'>分 5 年換完</option><option value='0'>不換，續抱</option></select></div>
  <div class='field'><label>質借目標（借款 ÷ 持股總市值 %）</label><input type='number' id='ltv' value='30' step='5' min='0' max='60'></div>
  <div class='field'><label>質借利率（%）</label><input type='number' id='rate' value='3.92' step='0.01' min='0'></div>
  <div class='field'><label>追繳線（維持率 %）</label><input type='number' id='call' value='130' step='5' min='105'></div>
  <div class='field'><label>股利稅費率（%）</label><input type='number' id='dtax' value='30.11' step='1' min='0' max='60'></div>
  <div class='field'><label>通膨率（%）</label><input type='number' id='infl' value='2' step='0.5' min='0'></div>
  <div class='field'><label>退休後每年提領（%）</label><input type='number' id='wd' value='4' step='0.5' min='0'></div>
</div>
<button class='btn btn-sm' onclick='save(this)'>儲存條件</button> <span id='msg' class='note'></span>
<p class='note'>股利稅費率預設為分開計稅 28%＋補充保費 2.11%，是偏保守的上限。質借利率預設取目前各筆的加權平均。</p>

<h2>目前庫存（起點）</h2>
<div class='table-wrap'><table id='hold-tbl'><thead><tr><th>計入市值型 ETF</th><th>股票</th><th class='num'>張數</th><th class='num'>股價</th><th class='num'>市值</th><th class='num'>歷史年化（含息）</th><th class='num'>近一年現金殖利率</th></tr></thead><tbody></tbody><tfoot></tfoot></table></div>

<h2>第 1 年要做的事</h2>
<ol class='todo' id='todo'></ol>

<h2>逐年計畫</h2>
<div class='chart'><div class='legend' id='legend'></div><svg id='svg' viewBox='0 0 1000 340' role='img' aria-label='逐年 ETF 市值、扣除質借後淨額與質借餘額'></svg><div class='tip' id='tip'></div></div>
<div class='table-wrap' style='margin-top:12px'><table id='plan-tbl'><thead><tr><th>年度</th><th class='num'>賣其他持股</th><th class='num'>新增質借</th><th class='num'>自有資金</th><th class='num'>稅後股利</th><th class='num'>質借利息</th><th class='num'>當年買進 ETF</th><th class='num'>約當張數</th><th class='num'>年底 ETF 市值</th><th class='num'>年底其他持股</th><th class='num'>質借餘額</th><th class='num'>ETF 扣質借</th><th class='num'>維持率</th></tr></thead><tbody></tbody></table></div>
<p class='note'>金額單位：萬元。每年以今天起算 12 個月為一期。年初先換股並把質借補到目標成數，全年投入自有資金、股利扣稅費與質借利息後再買 ETF；股利不夠付利息時，差額由自有資金支應，再不足則賣 ETF。股價每年以「年化報酬 − 殖利率」等速成長，實際不會這麼平滑。</p>

<h2>借多少差多少</h2>
<div class='table-wrap'><table id='ltv-tbl'><thead><tr><th>質借成數</th><th class='num'>ETF 市值達標</th><th class='num'>扣質借後達標</th><th class='num'>到達標時累計利息</th><th class='num'>借款最高時可承受跌幅</th><th class='num'>歷史重演：最快／中位／最慢</th><th class='num'>歷史重演：曾遭追繳</th></tr></thead><tbody></tbody></table></div>
<p class='note' id='replay-note'></p>

<h2>大跌時會怎樣</h2>
<div class='table-wrap'><table id='stress-tbl'><thead></thead><tbody></tbody></table></div>
<p class='note' id='stress-note'></p>

<h2>報酬率與每月投入的影響</h2>
<div class='table-wrap'><table id='sens-tbl'><thead></thead><tbody></tbody></table></div>
<p class='note'>表內為依「達標算法」算出的達標年數，其他條件同上。</p>

</details>
<p class='note'>※ 依假設條件的試算，不構成投資建議；過去報酬不代表未來。賣股手續費以 0.1425%、證交稅以股票 0.3%／ETF 0.1% 計。維持率以全部持股都能當擔保品計算，實際以各集保帳戶已質押的股票為準，會更早觸及追繳。質借成數、利率、期限與展期以證金公司核貸為準。質借以外的貸款（信貸、房貸）未計入。</p>
</div>
<script>
let D, px = {}, cap = {};
const $ = id => document.getElementById(id), v = id => parseFloat($(id).value) || 0;
const esc = s => String(s ?? '').replace(/[&<>"']/g, c => '&#' + c.charCodeAt(0) + ';');
const ok = n => n != null && isFinite(n);
const fmt = n => ok(n) ? Math.round(n).toLocaleString('zh-TW') : '—';
const w = n => ok(n) ? (Math.round(n / 1e4) || 0).toLocaleString('zh-TW') : '—';
const big = n => !ok(n) ? '—' : Math.abs(n) >= 1e8 ? (n / 1e8).toFixed(2) + ' 億' : w(n) + ' 萬';
const pct = (n, d = 1) => ok(n) ? n.toFixed(d) + '%' : '—';
const MAX = 60, FEE = 0.001425, Y0 = new Date().getFullYear(), M0 = new Date().getMonth() + 1;
const IDS = [...document.querySelectorAll('#params input,#params select')].map(e => e.id);
const CP = [...document.querySelectorAll('#cp-params input')].map(e => e.id);
const cagr = c => { const r = D.info[c]?.ret; return r ? (r.w10 ?? r.since).cagr : null; };
const yld = c => ok(D.info[c]?.cash) && px[c] ? D.info[c].cash / px[c] : 0;

async function init() {
  const res = await fetch('/api/life/retire/data');
  if (!res.ok) throw new Error('HTTP ' + res.status);
  D = await res.json();
  const codes = Object.keys(D.info);
  let live = {};
  try { live = await (await fetch('/api/stocks/prices?codes=' + codes.join(','))).json(); } catch (e) {}
  for (const c of codes) px[c] = +live[c] || D.info[c].ret?.lastClose || 0;

  const debt = D.pledges.reduce((a, p) => a + p.principal, 0);
  if (debt) $('rate').value = (D.pledges.reduce((a, p) => a + p.principal * p.rate, 0) / debt).toFixed(2);
  rateOptions();
  const s = D.settings || {};
  for (const id of IDS) if (s[id] != null) $(id).value = s[id];
  for (const id of CP) if (s[id] != null) { if ($(id).type === 'checkbox') $(id).checked = s[id] === '1'; else $(id).value = s[id]; }
  rateOptions();
  if (s.rmode && [...$('rmode').options].some(o => o.value === s.rmode)) $('rmode').value = s.rmode;
  const saved = s.caps ? JSON.parse(s.caps) : {};
  for (const h of D.holdings) cap[h.code] = saved[h.code] ?? h.cap;

  $('hold-tbl').tBodies[0].innerHTML = D.holdings.map(h => { const r = D.info[h.code].ret;
    return `<tr><td><input type='checkbox' data-code='${esc(h.code)}' aria-label='${esc(h.code)} 計入市值型 ETF' ${cap[h.code] ? 'checked' : ''}></td><td>${esc(h.code)} ${esc(h.name)}</td><td class='num'>${fmt(h.shares)}</td><td class='num'>${px[h.code] ? px[h.code].toFixed(2) : "<span class='danger'>抓不到</span>"}</td><td class='num'>${fmt(h.shares * 1000 * px[h.code])}</td><td class='num'>${pct(cagr(h.code))} <span class='muted'>${r ? (r.w10 ? '10 年' : r.sinceYears + ' 年') : ''}</span></td><td class='num'>${pct(yld(h.code) * 100)}</td></tr>`; }).join('')
    || "<tr><td colspan='7' class='muted'>目前沒有庫存</td></tr>";
  $('hold-tbl').addEventListener('change', e => { if (e.target.dataset.code) { cap[e.target.dataset.code] = e.target.checked; render(); } });
  IDS.forEach(id => $(id).addEventListener('input', () => { if (id === 'etf') rateOptions(); render(); if (id === 'target' || id === 'rate') compound(); }));
  CP.forEach(id => $(id).addEventListener('input', compound));
  $('more').addEventListener('toggle', () => { if ($('more').open) render(); });
  $('loading').style.display = 'none'; $('app').style.display = '';
  compound(); render();
}

function rateOptions() {
  const c = $('etf').value, r = D.info[c]?.ret, L = D.longRun, old = $('rmode').value, o = [];
  if (L) o.push(['long', `${pct(L.since.cagr)}（0050 近 ${L.sinceYears} 年）`]);
  if (r?.w10) o.push(['w10', `${pct(r.w10.cagr)}（${c} 近 10 年）`]);
  if (r?.w5) o.push(['w5', `${pct(r.w5.cagr)}（${c} 近 5 年）`]);
  o.push(['custom', '自訂']);
  $('rmode').innerHTML = o.map(([k, t]) => `<option value='${k}'>${t}</option>`).join('');
  if (o.some(x => x[0] === old)) $('rmode').value = old;
}
function etfRate() {
  const m = $('rmode').value, r = D.info[$('etf').value]?.ret;
  return m === 'long' ? D.longRun.since.cagr : m === 'w10' ? r.w10.cagr : m === 'w5' ? r.w5.cagr : v('rcustom');
}

function params() {
  const days = s => Math.max(0, Math.floor((new Date() - new Date(s)) / 864e5));
  const E = [], O = [];
  for (const h of D.holdings) (cap[h.code] ? E : O).push({...h, mv: h.shares * 1000 * px[h.code]});
  const sum = a => a.reduce((t, x) => t + x.mv, 0), avg = (a, f) => sum(a) ? a.reduce((t, x) => t + x.mv * f(x), 0) / sum(a) : 0;
  const etf = $('etf').value, r = etfRate() / 100;
  return {E: sum(E), O: sum(O), others: O, etf, r, y: yld(etf),
    rO: avg(O, x => (cagr(x.code) ?? r * 100) / 100), yO: avg(O, x => yld(x.code)), sellTax: avg(O, x => x.code.startsWith('00') ? .001 : .003),
    L: D.pledges.reduce((a, p) => a + p.principal + (p.accumulatedInterest || 0) + p.principal * p.rate / 36500 * days(p.interestSince), 0),
    target: v('target') * 1e4, basis: $('basis').value, C: v('monthly') * 12e4, g: v('cgrow') / 100, conv: +$('conv').value,
    ltv: Math.min(60, Math.max(0, v('ltv'))) / 100, rate: v('rate') / 100, call: Math.max(105, v('call') || 130) / 100, tax: v('dtax') / 100};
}

// 逐年模擬。seq：指定每年 ETF 報酬（歷史重演），其他持股同步加減與基準報酬的差額
function sim(P, seq) {
  let {E, O, L} = P, price = px[P.etf], calls = 0, bust = false, int = 0;
  const rows = [], hit = {gross: null, net: null}, intAt = {gross: null, net: null}; let peak = E + O > 0 ? L / (E + O) : 0;
  for (let n = 1; n <= MAX; n++) {
    const r = seq ? seq[(n - 1) % seq.length] : P.r, rO = seq ? Math.max(-.95, P.rO + r - P.r) : P.rO;
    const sell = P.conv && n <= P.conv ? O / (P.conv - n + 1) : 0;
    const got = sell * (1 - FEE - P.sellTax) / (1 + FEE);
    O -= sell; E += got;
    const M = E + O, bor = Math.max(0, Math.floor((P.ltv * M - L) / (1 - P.ltv) / 1000) * 1000);
    L += bor; E += bor / (1 + FEE);
    const lev = E + O > 0 ? L / (E + O) : 0; peak = Math.max(peak, lev);
    const start = {E, O, L};
    const C = P.C * Math.pow(1 + P.g, n - 1), i = L * P.rate;
    const dE = E * P.y * (1 - P.tax), dO = O * P.yO * (1 - P.tax);
    int += i;
    E = E * (1 + r - P.y * P.tax) + dO + C * (1 + r / 2) - i;
    O = O * (1 + rO - P.yO);
    if (E < 0) { O += E; E = 0; }
    const avgPx = price * (1 + (r - P.y) / 2); price *= 1 + r - P.y;
    // 年底維持率低於追繳線：賣股還款，補回 166%
    if (L > 0 && E + O < P.call * L) {
      calls++;
      const x = Math.min(L, (1.66 * L - E - O) / .66);
      if (E + O <= L) { bust = true; E = O = L = 0; } else { L -= x; E -= x; if (E < 0) { O += E; E = 0; } }
    }
    const buy = got + bor / (1 + FEE) + dE + dO + C - i;
    const row = {n, sell, bor, C, div: dE + dO, i, buy, lots: buy / avgPx / 1000, E, O, L, net: E - L, mr: L > 0 ? (E + O) / L : null, start, lev};
    rows.push(row);
    for (const k of ['gross', 'net']) if (!hit[k] && (k === 'gross' ? E : E - L) >= P.target) { hit[k] = n; intAt[k] = int; }
    if (bust || (hit.gross && hit.net)) break;
  }
  return {rows, hit, intAt, calls, bust, peak};
}
function replay(P) {
  const L = D.longRun; if (!L) return null;
  const ys = Object.keys(L.years).map(Number).filter(y => y < Y0).sort((a, b) => a - b), rs = ys.map(y => L.years[y] / 100);
  const out = rs.map((_, i) => sim(P, rs.slice(i).concat(rs.slice(0, i))));
  const t = out.map(o => o.hit[P.basis] ?? Infinity).sort((a, b) => a - b);
  return {ys, n: out.length, min: t[0], med: t[Math.floor((t.length - 1) / 2)], max: t.at(-1), called: out.filter(o => o.calls).length, bust: out.filter(o => o.bust).length};
}
const yr = n => n && isFinite(n) ? `${n} 年` : `${MAX} 年內未達`;
const when = n => n ? `${Y0 + n} 年 ${M0} 月` : `${MAX} 年內未達`;

// 複利表（欄位與公式同 Excel「Compounding」）：
// Revenue = 市值×報酬率；Total = 市值＋Revenue invest＋自有資金；Borrow =（Revenue invest＋自有資金）×比例；次年市值 = Total＋Re-Invest
function compoundRows() {
  const P = params(), or = (id, d) => $(id).value.trim() === '' ? d : v(id) * 1e4;
  const by = v('cp-by'), ret = v('cp-ret'), end = v('cp-end'), n = by ? Math.min(90, Math.max(1, by + end - Y0 + 1)) : 28;
  const r = v('cp-r') / 100, pc = v('cp-pct') / 100, own = v('cp-own') * 1e4, spend = v('cp-spend') * 1e4, withInt = $('cp-int').checked;
  let mv = or('cp-mv', P.E + P.O), debt = or('cp-debt', P.L);
  const rows = [];
  for (let k = 0; k < n; k++) {
    const y = Y0 + k, age = by ? y - by : null, retired = age != null && age > ret;
    const rev = mv * r, spent = retired ? spend : 0, H = retired ? 0 : own, interest = debt * P.rate;
    const inv = rev - spent - (withInt ? interest : 0), total = mv + inv + H, bor = Math.max(0, inv + H) * pc;
    debt += bor;
    rows.push({y, age, mv, r, rev, spent, interest, inv, H, total, pc, bor, debt, retireYear: age != null && age === ret});
    mv = Math.max(0, total + bor);
  }
  return {rows, P, withInt};
}
function compound() {
  const {rows, P, withInt} = compoundRows(), goal = v('target') * 1e4;
  const kids = [1, 2].filter(i => v('cp-b' + i)).map(i => ({n: $('cp-n' + i).value.trim() || '小孩 ' + i, b: v('cp-b' + i)}));
  const heads = ['年度', 'Age', '市值', 'Rate of Return', 'Revenue', 'Revenue spent', ...(withInt ? ['Interest'] : []), 'Revenue invest', 'Own funds invest', 'Total', 'Percentage', 'Borrow', 'Re-Invest', 'Total Borrow', ...kids.map(k => k.n + ' age')];
  $('cp-tbl').tHead.innerHTML = '<tr>' + heads.map(h => `<th>${esc(h)}</th>`).join('') + '</tr>';
  const m = x => Math.round(x) ? fmt(x) : '-', hit = rows.find(x => x.mv >= goal);
  $('cp-tbl').tBodies[0].innerHTML = rows.map(x => {
    const c = [x.y, x.age ?? '-', m(x.mv), x.r.toFixed(x.r * 100 % 1 ? 3 : 2), m(x.rev), m(x.spent), ...(withInt ? [m(x.interest)] : []), m(x.inv), m(x.H), m(x.total), +x.pc.toFixed(3), m(x.bor), m(x.bor), m(x.debt), ...kids.map(k => x.y >= k.b ? x.y - k.b : '-')];
    const ti = withInt ? 9 : 8;
    return `<tr class='${x.retireYear ? 'retire ' : ''}${x === hit ? 'goal' : ''}'>` + c.map((q, i) => `<td${i === ti ? " class='total'" : ''}>${q}</td>`).join('') + '</tr>'; }).join('');
  const at = x => `${x.y} 年${x.age != null ? `（${x.age} 歲）` : ''}`, R = rows.find(x => x.retireYear), z = rows.at(-1);
  $('cp-sum').innerHTML = (hit ? `市值在 <b>${at(hit)}</b>年初達到 ${big(goal)}，當時累計借款 ${big(hit === rows[0] ? hit.debt - hit.bor : rows[rows.indexOf(hit) - 1].debt)}。` : `到 ${at(z)}市值還沒到 ${big(goal)}。`)
    + (R ? `${at(R)}是最後一年投入，年底 Total ${big(R.total)}、累計借款 ${big(R.debt)}。` : '')
    + (v('cp-by') ? '' : '<br><span class="danger">填入出生年後，才會顯示年齡並從退休隔年起扣花費。</span>');
  const sum = a => a.reduce((t, x) => t + x.interest, 0), till = R ? rows.slice(0, rows.indexOf(R) + 1) : rows;
  $('cp-note').innerHTML = `粉紅底是退休年，綠底是市值首次達到目標的年度。借款只借不還。`
    + (withInt ? `已用 ${pct(P.rate * 100, 2)} 計息，從 Revenue invest 扣除。` : `<b>這張表沒有扣質借利息</b>：以 ${pct(P.rate * 100, 2)} 計，${rows[0].y} 年約 ${big(rows[0].interest)}，到 ${till.at(-1).y} 年累計約 ${big(sum(till))}。勾選「扣除質借利息」可看差別。`);
}

function render() {
  const P = params(), S = sim(P), R = replay(P), h = S.hit[P.basis], M = P.E + P.O;
  $('rcustom-f').style.display = $('rmode').value === 'custom' ? '' : 'none';
  const shown = S.rows.slice(0, h || Math.min(30, S.rows.length)), last = shown.at(-1), real = P.target / Math.pow(1 + v('infl') / 100, h || 0);
  const card = (l, x, s) => `<div class='card'><div class='lbl'>${l}</div><div class='val'>${x}</div>${s ? `<div class='note' style='margin:4px 0 0'>${s}</div>` : ''}</div>`;
  $('summary').innerHTML = card('目前市值型 ETF', big(P.E), `達成 ${pct(P.E / P.target * 100)}；其他持股 ${big(P.O)}`)
    + card('目前質借', big(P.L), M ? `佔持股 ${pct(P.L / M * 100)}` : '')
    + card(`ETF 市值達 ${big(P.target)}`, yr(S.hit.gross), S.hit.gross ? when(S.hit.gross) : '')
    + card('扣除質借後達標', yr(S.hit.net), S.hit.net ? when(S.hit.net) : '')
    + (R ? card('照歷史行情重演', `${isFinite(R.min) ? R.min : '—'}～${isFinite(R.max) ? R.max : MAX + '+'} 年`, `中位數 ${yr(R.med)}`) : '')
    + (h ? card('達標時的實質購買力', big(real), `以今天的錢計，通膨 ${v('infl')}%`)
      + card('達標後每年可提領', big(last.net * v('wd') / 100), `還清質借後淨額 ${big(last.net)} × ${v('wd')}%，每月約 ${big(last.net * v('wd') / 1200)}`) : '');

  const miss = D.holdings.filter(x => !px[x.code]).map(x => x.code), warns = [];
  if (miss.length) warns.push(`抓不到 ${miss.map(esc).join('、')} 的股價，該股以 0 元計，請重新整理。`);
  if (!M) warns.push('目前庫存市值為 0，只會以每月投入試算。');
  if (M && P.L / M > P.ltv + .005) warns.push(`目前質借佔持股 ${pct(P.L / M * 100)}，已高於設定的 ${v('ltv')}%。在比例降到目標以下之前，計畫不會新增質借。`);
  if (P.ltv && P.rate >= P.r) warns.push('質借利率高於或等於假設報酬率，借錢買進在這組條件下只會拖慢進度。');
  if (!P.C) warns.push('每月另外投入目前是 0，只靠現有庫存、股利與質借。填入實際可存金額後，結果才會貼近你的狀況。');
  $('alerts').innerHTML = warns.map(x => `<div class='warn'>${x}</div>`).join('');

  $('hold-tbl').tFoot.innerHTML = `<tr><td colspan='4'>合計（市值型 ${w(P.E)} 萬、其他 ${w(P.O)} 萬）</td><td class='num'>${fmt(M)}</td><td colspan='2'></td></tr>`;
  renderTodo(P, S.rows[0]);
  $('plan-tbl').tBodies[0].innerHTML = shown.map(x => `<tr class='${x.n === h ? 'hit' : ''}'><td style='white-space:nowrap'>第 ${x.n} 年 <span class='muted'>${Y0 + x.n}/${M0}</span></td>${[x.sell, x.bor, x.C, x.div, x.i, x.buy].map(k => `<td class='num'>${w(k)}</td>`).join('')}<td class='num'>${fmt(x.lots)}</td><td class='num'>${w(x.E)}</td><td class='num'>${w(x.O)}</td><td class='num'>${w(x.L)}</td><td class='num'>${w(x.net)}</td><td class='num'>${x.mr ? pct(x.mr * 100, 0) : '—'}</td></tr>`).join('');
  chart(P, shown);

  const steps = [...new Set([0, 10, 20, 30, 40, 50, Math.round(P.ltv * 100)])].sort((a, b) => a - b);
  $('ltv-tbl').tBodies[0].innerHTML = steps.map(k => {
    const p = {...P, ltv: k / 100}, s = sim(p), r = replay(p), safe = s.peak ? (1 - P.call * s.peak) * 100 : null;
    return `<tr class='${k === Math.round(P.ltv * 100) ? 'cur' : ''}'><td>${k ? k + '%' : '不再新增質借'}</td><td class='num'>${yr(s.hit.gross)}</td><td class='num'>${yr(s.hit.net)}</td><td class='num'>${big(s.intAt[P.basis])}</td><td class='num'>${safe == null ? '無質借' : safe <= 0 ? "<span class='danger'>已低於追繳線</span>" : '−' + pct(safe, 0)}</td><td class='num'>${r ? [r.min, r.med, r.max].map(x => isFinite(x) ? x : MAX + '+').join('／') + ' 年' : '—'}</td><td class='num'>${r ? (r.called ? `<span class='danger'>${r.called}／${r.n} 次</span>` : `0／${r.n} 次`) + (r.bust ? `，${r.bust} 次賠光` : '') : '—'}</td></tr>`; }).join('');
  $('replay-note').innerHTML = R ? `歷史重演：把 0050 在 ${R.ys[0]}～${R.ys.at(-1)} 年每一年的實際含息報酬，分別從不同年份開始依序套用，用完再從頭接續，共 ${R.n} 種順序，達標年數依上方「達標算法」。維持率只在每年年底檢查，年中急跌未計入，實際追繳次數會更多。不再新增質借時，既有借款視為續借。` : '抓不到 0050 長期資料，無法做歷史重演。';

  const a = S.rows[0].start, b = shown.reduce((x, y) => y.start.L > x.start.L ? y : x);
  const mdd = D.longRun ? Math.abs(D.longRun.mdd) : null, drops = [10, 20, 30, 40, 50, 60];
  if (mdd) drops.push(mdd); drops.sort((x, y) => x - y);
  const cells = (s, d) => { const m = (s.E + s.O) * (1 - d / 100), q = s.L ? m / s.L : null, bad = q != null && q < P.call;
    return `<td class='num'>${w(m)}</td><td class='num'>${q == null ? '—' : bad ? `<span class='danger'>${pct(q * 100, 0)} ⚠️</span>` : pct(q * 100, 0)}</td><td class='num'>${bad ? w(s.L - m / P.call) : '—'}</td>`; };
  $('stress-tbl').tHead.innerHTML = `<tr><th>持股同步下跌</th>${[`第 1 年借款後`, `第 ${b.n} 年（借款最多）`].map(t => `<th class='num'>${t}<br>持股市值</th><th class='num'>維持率</th><th class='num'>需還款</th>`).join('')}</tr>`;
  $('stress-tbl').tBodies[0].innerHTML = drops.map(d => `<tr><td>−${d === mdd ? pct(d) + `（0050 最大回檔，${esc(D.longRun.mddAt.slice(0, 7))}）` : d + '%'}</td>${cells(a, d)}${cells(b.start, d)}</tr>`).join('');
  $('stress-note').textContent = `金額單位：萬元。「需還款」是把維持率補回 ${v('call')}% 要拿出的現金；補不出來，券商可以處分擔保品。`;

  const ms = [...new Set([0, 3, 5, 10, 20, v('monthly')])].sort((x, y) => x - y), r0 = P.r * 100;
  const rs = [...new Set([4, 6, 8, 10, 12, +r0.toFixed(1)])].sort((x, y) => x - y);
  $('sens-tbl').tHead.innerHTML = `<tr><th>年化報酬＼每月投入</th>${ms.map(m => `<th class='num'>${m} 萬</th>`).join('')}</tr>`;
  $('sens-tbl').tBodies[0].innerHTML = rs.map(r => { const cur = r === +r0.toFixed(1);
    return `<tr class='${cur ? 'cur' : ''}'><td>${r}%${cur ? '（目前設定）' : ''}</td>${ms.map(m => `<td class='num'>${yr(sim({...P, r: cur ? P.r : r / 100, C: m * 12e4}).hit[P.basis])}</td>`).join('')}</tr>`; }).join('');
}

function renderTodo(P, x) {
  const li = [], lots = m => fmt(m / px[P.etf] / 1000), pl = {};
  for (const p of D.pledges) pl[p.code] = (pl[p.code] || 0) + p.shares;
  if (P.conv && P.others.length) {
    const part = P.others.filter(o => o.mv > 0).map(o => { const n = Math.ceil(o.shares / P.conv), need = Math.max(0, n - Math.max(0, o.shares - (pl[o.code] || 0)));
      return `${esc(o.code)} ${esc(o.name)} ${fmt(n)} 張${need ? `（其中 ${fmt(need)} 張質押中，要先還款撥回）` : ''}`; });
    li.push(`賣出 ${part.join('、')}，約 ${big(x.sell)}，換成 ${P.etf}。`);
  }
  if (x.bor) li.push(`新增質借約 ${big(x.bor)}，把借款補到持股的 ${v('ltv')}%，可買 ${P.etf} 約 ${lots(x.bor)} 張。`);
  else if (P.L) li.push('這一年不新增質借，既有借款到期前先確認展期或換單條件。');
  if (x.C) li.push(`每月投入 ${v('monthly')} 萬，全年 ${big(x.C)}，約 ${lots(x.C)} 張。`);
  const net = x.div - x.i;
  li.push(`稅後股利約 ${big(x.div)}，質借利息約 ${big(x.i)}。${net >= 0 ? `扣掉利息後的 ${big(net)} 再買 ${P.etf}。` : `<b>股利不夠付利息，差 ${big(-net)}</b>，要另外準備現金。`}`);
  if (x.start.L) li.push(`借款後維持率約 ${pct((x.start.E + x.start.O) / x.start.L * 100, 0)}，持股再跌 ${pct(Math.max(0, 1 - P.call * x.lev) * 100, 0)} 會碰到 ${v('call')}% 追繳線。`);
  li.push(`一年後的目標：ETF ${big(x.E)}、質借 ${big(x.L)}。這頁每次都用最新庫存重算，可以直接對照進度。`);
  $('todo').innerHTML = li.map(t => `<li>${t}</li>`).join('');
}

function chart(P, rows) {
  const ser = [['ETF 市值', '#257de0', x => x.E], ['ETF 扣質借', '#00b894', x => x.net], ['質借餘額', '#f47230', x => x.L]];
  const pts = [{n: 0, E: P.E, L: P.L, net: P.E - P.L}, ...rows], W = Math.max(300, $('svg').clientWidth || 1000), H = W < 600 ? 260 : 340, l = 62, r = 16, t = 14, b = 30;
  const hi = Math.max(P.target, ...pts.map(p => Math.max(p.E, p.L))) * 1.05, lo = Math.min(0, ...pts.map(p => p.net)) * 1.05;
  const X = n => l + n / pts.at(-1).n * (W - l - r), Y = m => t + (hi - m) / (hi - lo) * (H - t - b);
  const raw = (hi - lo) / 5, mag = Math.pow(10, Math.floor(Math.log10(raw))), st = [1, 2, 5, 10].map(k => k * mag).find(k => k >= raw);
  let s = '';
  for (let m = Math.ceil(lo / st) * st; m <= hi; m += st) s += `<line x1='${l}' x2='${W - r}' y1='${Y(m)}' y2='${Y(m)}' stroke='${Math.abs(m) < 1 ? '#bbb' : '#eee'}'/><text x='${l - 8}' y='${Y(m) + 4}' text-anchor='end' font-size='12' fill='#666'>${Math.abs(m) < 1 ? 0 : (m / 1e8).toFixed(st < 1e7 ? 2 : 1) + ' 億'}</text>`;
  const ev = Math.max(1, Math.ceil(pts.length / (W / 80)));
  for (const p of pts) if (p.n % ev === 0) s += `<text x='${X(p.n)}' y='${H - 8}' text-anchor='middle' font-size='12' fill='#666'>${Y0 + p.n}</text>`;
  s += `<line x1='${l}' x2='${W - r}' y1='${Y(P.target)}' y2='${Y(P.target)}' stroke='#666' stroke-dasharray='5 4'/><text x='${l + 6}' y='${Y(P.target) - 6}' font-size='12' fill='#444'>目標 ${big(P.target)}</text>`;
  for (const [, c, f] of ser) s += `<polyline fill='none' stroke='${c}' stroke-width='2' stroke-linejoin='round' points='${pts.map(p => X(p.n) + ',' + Y(f(p))).join(' ')}'/>`;
  $('svg').setAttribute('viewBox', `0 0 ${W} ${H}`);
  $('svg').innerHTML = s + `<g id='xh'></g>`;
  $('legend').innerHTML = ser.map(([n, c]) => `<span><i style='background:${c}'></i>${n}</span>`).join('');
  $('svg').onpointermove = e => {
    const box = $('svg').getBoundingClientRect(), n = Math.max(0, Math.min(pts.length - 1, Math.round(((e.clientX - box.left) / box.width * W - l) / (W - l - r) * pts.at(-1).n))), p = pts[n];
    $('xh').innerHTML = `<line x1='${X(n)}' x2='${X(n)}' y1='${t}' y2='${H - b}' stroke='#999'/>` + ser.map(([, c, f]) => `<circle cx='${X(n)}' cy='${Y(f(p))}' r='4.5' fill='${c}' stroke='#fff' stroke-width='2'/>`).join('');
    const tip = $('tip'); tip.style.display = 'block';
    tip.innerHTML = `<b>${n ? `第 ${n} 年（${Y0 + n}）` : '現在'}</b><br>` + ser.map(([k, , f]) => `${k}：${big(f(p))}`).join('<br>');
    const x = X(n) / W * box.width + 14; tip.style.left = Math.max(4, x + 14 + tip.offsetWidth > box.width ? x - tip.offsetWidth - 14 : x + 14) + 'px'; tip.style.top = '50px';
  };
  $('svg').onpointerleave = () => { $('tip').style.display = 'none'; $('xh').innerHTML = ''; };
}

async function save(btn) {
  btn.disabled = true;
  try {
    const q = Object.fromEntries(IDS.map(id => [id, $(id).value])); q.caps = JSON.stringify(cap);
    for (const id of CP) q[id] = $(id).type === 'checkbox' ? ($(id).checked ? '1' : '0') : $(id).value;
    const r = await fetch('/api/life/retire/settings', {method: 'POST', headers: {'Content-Type': 'application/json'}, body: JSON.stringify(q)});
    if (!r.ok) throw new Error('HTTP ' + r.status);
    $('msg').textContent = $('cp-msg').textContent = '已儲存';
  } catch (e) { $('msg').textContent = $('cp-msg').textContent = '儲存失敗：' + e.message; }
  btn.disabled = false;
}
let rz; addEventListener('resize', () => { clearTimeout(rz); rz = setTimeout(() => D && $('app').style.display !== 'none' && render(), 150); });
init().catch(e => { $('loading').textContent = '載入失敗：' + e.message; });
</script>
""";
}
