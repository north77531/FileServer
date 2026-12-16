using System.Text.Json;

// 綜合所得稅估算：比較「薪資分開計稅」與「股利合併／分開計稅」各種組合，取最低
public static class IncomeTaxModule
{
    // 輸入值只存在 DATA_DIR（Fly volume），不放進 repo
    static readonly string DataFile = Path.Combine(Environment.GetEnvironmentVariable("DATA_DIR") ?? Path.Combine(AppContext.BaseDirectory, "data"), "income_tax.json");

    public static void MapRoutes(WebApplication app)
    {
        app.MapGet("/life/tax", Page);
        app.MapGet("/api/life/tax", () => File.Exists(DataFile) ? Results.Text(File.ReadAllText(DataFile), "application/json") : Results.Json(new { }));
        app.MapGet("/api/life/tax/mortgage", (int year) => Results.Json(DebtModule.HomeLoanInterest(year)));
        app.MapPost("/api/life/tax", async (HttpContext ctx) =>
        {
            using var reader = new StreamReader(ctx.Request.Body);
            var text = await reader.ReadToEndAsync();
            if (text.Length > 20000) return Results.BadRequest();
            try { using var _ = JsonDocument.Parse(text); } catch { return Results.BadRequest(); }
            await File.WriteAllTextAsync(DataFile, text);
            return Results.Ok();
        });
    }

    static async Task Page(HttpContext ctx)
    {
        ctx.Response.ContentType = "text/html; charset=utf-8";
        await ctx.Response.WriteAsync(SharedLayout.Page("所得稅估算", "life", "tax", Body));
    }

    const string Body = """
<style>
.tx-sec{background:#fff;border-radius:8px;padding:14px 16px;box-shadow:0 1px 4px rgba(0,0,0,.08);margin-bottom:16px}
.tx-sec h2{margin:0 0 10px;font-size:1.05rem}
.tx-grid{display:grid;grid-template-columns:repeat(auto-fit,minmax(180px,1fr));gap:10px 14px}
.tx-grid .field{margin:0}
.tx-cards{display:grid;grid-template-columns:repeat(auto-fit,minmax(170px,1fr));gap:12px;margin-bottom:16px}
.tx-cards .card{background:#fff;border-radius:8px;padding:12px 16px;box-shadow:0 1px 4px rgba(0,0,0,.08)}
.tx-cards .lbl{font-size:.78rem;color:#777;margin-bottom:4px}
.tx-cards .val{font-size:1.3rem;font-weight:600}
td.num,th.num{text-align:right}
tr.best td{background:#eef6ff;font-weight:600}
.note{font-size:.8rem;color:#888;margin:8px 0}
.warn{background:#fff7e6;border:1px solid #ffd591;border-radius:8px;padding:8px 12px;font-size:.85rem;margin:8px 0}
.chk{display:flex;align-items:center;gap:6px;font-size:.9rem;align-self:end;padding-bottom:10px;white-space:nowrap}
.chk input{width:auto;margin:0}
details summary{cursor:pointer;color:#0055cc;font-size:.9rem}
#div-detail{font-size:.82rem;color:#555;margin-top:6px}
</style>
<h1>🧾 綜合所得稅估算</h1>

<div class='tx-sec'>
  <div class='tx-grid'>
    <div class='field'><label>所得年度（民國）</label><select id='year'><option value='115'>115 年度（116 年 5 月申報）</option><option value='114'>114 年度（115 年 5 月申報）</option></select></div>
    <label class='chk'><input type='checkbox' id='hasSpouse'> 有配偶（合併申報）</label>
    <div class='field'><label>受扶養親屬人數</label><input type='number' id='deps' value='0' min='0'></div>
    <div class='field'><label>其中（含本人、配偶）滿 70 歲人數</label><input type='number' id='n70' value='0' min='0'></div>
  </div>
</div>

<div class='tx-sec'>
  <h2>所得</h2>
  <div class='tx-grid'>
    <div class='field'><label>本人薪資收入</label><input type='number' id='salSelf' value='0'></div>
    <div class='field sp'><label>配偶薪資收入</label><input type='number' id='salSpouse' value='0'></div>
    <div class='field'><label>股利所得（含配股面額）</label><input type='number' id='div' value='0'></div>
    <div class='field'><label>利息所得</label><input type='number' id='interest' value='0'></div>
    <div class='field'><label>其他所得（租賃、執行業務等淨額）</label><input type='number' id='other' value='0'></div>
    <div class='field'><label>全部扣繳稅額</label><input type='number' id='withhold' value='0'></div>
  </div>
  <div style='margin-top:10px;display:flex;gap:10px;align-items:flex-end;flex-wrap:wrap'>
    <div class='field' style='margin:0;width:220px'><label>ETF 配息中屬股利的比例（%）</label><input type='number' id='etfRatio' value='65' step='5'></div>
    <button class='btn' onclick='importDiv()'>從股票配息紀錄帶入股利</button>
  </div>
  <div id='div-detail'></div>
</div>

<div class='tx-sec'>
  <h2>扣除額</h2>
  <div class='tx-grid'>
    <div class='field'><label>身心障礙人數</label><input type='number' id='nDis' value='0' min='0'></div>
    <div class='field'><label>就讀大專子女人數</label><input type='number' id='nEdu' value='0' min='0'></div>
    <div class='field'><label>6 歲以下子女人數</label><input type='number' id='nKid' value='0' min='0'></div>
    <div class='field'><label>長照需要人數</label><input type='number' id='nLtc' value='0' min='0'></div>
    <div class='field'><label>自住房屋租金支出（全年）</label><input type='number' id='rent' value='0'></div>
  </div>
  <p class='note'>長期照顧、房屋租金特別扣除有排富條款：適用稅率 20% 以上、或股利選擇分開計稅時不能扣，下方試算會自動判斷（幼兒學前已無排富）。</p>
  <h2 style='margin-top:14px'>列舉扣除額 <span id='genPick' style='font-size:.85rem;font-weight:normal;color:#0055cc'></span></h2>
  <div class='tx-grid'>
    <div class='field'><label>捐贈：機關團體（上限所得總額 20%）</label><input type='number' id='donOrg' value='0'></div>
    <div class='field'><label>捐贈：政府（無上限）</label><input type='number' id='donGov' value='0'></div>
    <div class='field'><label>人身保險費（非健保，每人上限 2.4 萬後）</label><input type='number' id='insur' value='0'></div>
    <div class='field'><label>健保費（無上限）</label><input type='number' id='nhi' value='0'></div>
    <div class='field'><label>醫藥及生育費</label><input type='number' id='medical' value='0'></div>
    <div class='field'><label>其他列舉（災害損失等）</label><input type='number' id='itemOther' value='0'></div>
    <div class='field'><label>自用住宅購屋借款利息（全年）</label><input type='number' id='mortgage' value='0'></div>
  </div>
  <div style='margin-top:10px'><button class='btn' onclick='importMortgage()'>從負債的房貸帶入利息</button></div>
  <div id='mort-detail' style='font-size:.82rem;color:#555;margin-top:6px'></div>
  <p class='note'>購屋借款利息：每戶限一屋、須本人／配偶／受扶養親屬設籍且未出租；可扣 = min(利息, 30 萬) − 儲蓄投資特別扣除額。列舉合計比標準扣除額高時才會採用。</p>
</div>

<div class='tx-sec' id='bracket-box'>
  <h2>距離 30% 級距</h2>
  <div id='bracket'></div>
</div>

<div class='tx-cards'>
  <div class='card'><div class='lbl'>最低應納稅額</div><div class='val' id='c-tax'>—</div></div>
  <div class='card'><div class='lbl'>扣掉扣繳後應自行繳納</div><div class='val' id='c-pay'>—</div></div>
  <div class='card'><div class='lbl'>最佳申報方式</div><div class='val' id='c-way' style='font-size:1rem'>—</div></div>
  <div class='card'><div class='lbl'>有效稅率（占總所得）</div><div class='val' id='c-rate'>—</div></div>
</div>
<div id='warns'></div>

<div class='tx-sec'>
  <h2>各申報方式比較</h2>
  <div class='table-wrap'><table id='cmp'><thead><tr>
    <th>薪資</th><th>股利</th><th class='num'>分開計稅薪資稅額</th><th class='num'>合併部分淨額</th><th class='num'>合併部分稅額</th><th class='num'>股利抵減</th><th class='num'>股利分開稅額</th><th class='num'>應納稅額</th>
  </tr></thead><tbody></tbody></table></div>
  <details style='margin-top:10px'><summary>最佳方式的計算明細</summary><div class='table-wrap'><table id='detail'><tbody></tbody></table></div></details>
</div>

<div class='tx-sec'>
  <details><summary>稅制參數（可修改，只用於這次試算）</summary>
  <div class='tx-grid' style='margin-top:10px' id='params'></div>
  <p class='note'>115 年度免稅額、標準扣除額、薪資與身障特別扣除額、課稅級距依財政部 2025/11 公告；115 年度每人基本生活費尚未公告，先沿用 114 年度的 21.3 萬。</p>
  </details>
</div>
<p class='note'>估算未含：最低稅負制、海外所得、財產交易所得、二代健保補充保費。股利抵減為 8.5%、每戶上限 8 萬，可退稅；股利分開計稅為 28%。實際以財政部報稅系統為準。</p>

<script>
const PRESETS = {
  '115': {ex: 101000, ex70: 151500, std: 136000, sal: 227000, dis: 227000, base: 213000, br1: 610000, br2: 1380000, br3: 2770000, br4: 5190000},
  '114': {ex: 97000, ex70: 145500, std: 131000, sal: 218000, dis: 218000, base: 213000, br1: 590000, br2: 1330000, br3: 2660000, br4: 4980000},
};
const COMMON = {save: 270000, kid1: 150000, kid2: 225000, ltc: 180000, rent: 180000, edu: 25000};
const PARAM_LABELS = {ex: '免稅額', ex70: '免稅額（70 歲以上）', std: '標準扣除額（單身）', sal: '薪資特別扣除額', dis: '身障特別扣除額', base: '每人基本生活費',
  br1: '5% 級距上限', br2: '12% 級距上限', br3: '20% 級距上限', br4: '30% 級距上限',
  save: '儲蓄投資特別扣除上限', kid1: '幼兒學前（第 1 名）', kid2: '幼兒學前（第 2 名起）', ltc: '長照特別扣除（每人）', rent: '房屋租金特別扣除上限', edu: '教育學費（每人）'};
let P = {};
const $ = id => document.getElementById(id);
const n = id => Math.max(0, Number($(id).value) || 0);
const money = v => (v < 0 ? '−' : '') + Math.round(Math.abs(v)).toLocaleString();
const INPUTS = ['year', 'hasSpouse', 'deps', 'n70', 'salSelf', 'salSpouse', 'div', 'interest', 'other', 'withhold', 'etfRatio', 'donOrg', 'donGov', 'insur', 'nhi', 'medical', 'itemOther', 'mortgage', 'nDis', 'nEdu', 'nKid', 'nLtc', 'rent'];

function renderParams() {
  P = {...PRESETS[$('year').value], ...COMMON};
  $('params').innerHTML = Object.keys(P).map(k => `<div class='field'><label>${PARAM_LABELS[k]}</label><input type='number' data-p='${k}' value='${P[k]}'></div>`).join('');
  $('params').querySelectorAll('input').forEach(el => el.addEventListener('input', () => { P[el.dataset.p] = Number(el.value) || 0; calc(); }));
}

const RATES = [0.05, 0.12, 0.20, 0.30, 0.40];
function brackets() { return [P.br1, P.br2, P.br3, P.br4, Infinity]; }
function prog(x) {
  if (x <= 0) return 0;
  let tax = 0, prev = 0;
  brackets().forEach((cap, i) => { if (x > prev) tax += (Math.min(x, cap) - prev) * RATES[i]; prev = cap; });
  return Math.round(tax);
}
function marginal(x) { const b = brackets(); for (let i = 0; i < 5; i++) if (x <= b[i]) return RATES[i]; return 0.4; }

function scenario(split, divMode, allowRich) {
  const spouse = $('hasSpouse').checked;
  const N = 1 + (spouse ? 1 : 0) + n('deps');
  const n70 = Math.min(n('n70'), N);
  const exTotal = (N - n70) * P.ex + n70 * P.ex70;
  const netSal = s => Math.max(0, s - Math.min(s, P.sal));
  const salSelf = netSal(n('salSelf')), salSp = spouse ? netSal(n('salSpouse')) : 0;
  const D = n('div'), interest = n('interest'), other = n('other');

  const sepIncome = split === 'self' ? salSelf : split === 'spouse' ? salSp : 0;
  const sepNet = split ? Math.max(0, sepIncome - P.ex) : 0;
  const sepTax = prog(sepNet);

  const save = Math.min(interest, P.save);
  const grossInc = salSelf + salSp + interest + other + (divMode === 'comb' ? D : 0);
  const mortDed = Math.max(0, Math.min(n('mortgage'), 300000) - save);
  const donOrgDed = Math.min(n('donOrg'), Math.round(grossInc * 0.2));
  const itemized = n('donGov') + donOrgDed + n('insur') + n('nhi') + n('medical') + n('itemOther') + mortDed;
  const std = P.std * (spouse ? 2 : 1);
  const useItem = itemized > std;
  const general = useItem ? itemized : std;
  const dis = n('nDis') * P.dis, edu = n('nEdu') * P.edu;
  const kids = n('nKid'), rich = allowRich && divMode === 'comb';
  const kid = kids > 0 ? P.kid1 + (kids - 1) * P.kid2 : 0; // 幼兒學前已無排富
  const ltc = rich ? n('nLtc') * P.ltc : 0;
  const rent = rich ? Math.min(n('rent'), P.rent) : 0;
  const baseDiff = Math.max(0, P.base * N - (exTotal + general + save + dis + edu + kid + ltc + rent));

  const remainIncome = salSelf + salSp - sepIncome + interest + other + (divMode === 'comb' ? D : 0);
  const exRemain = exTotal - (split ? P.ex : 0);
  const ded = general + save + dis + edu + kid + ltc + rent + baseDiff;
  const net = Math.max(0, remainIncome - exRemain - ded);
  const tax = prog(net);
  const credit = divMode === 'comb' ? Math.min(Math.round(D * 0.085), 80000) : 0;
  const divTax = divMode === 'sep' ? Math.round(D * 0.28) : 0;
  const total = sepTax + tax - credit + divTax;
  const richBlocked = Math.max(marginal(net), split ? marginal(sepNet) : 0) >= 0.2;
  return {split, divMode, N, exTotal, itemized, std, useItem, mortDed, donOrgDed, grossInc, sepIncome, sepNet, sepTax, general, save, dis, edu, kid, ltc, rent, baseDiff, remainIncome, exRemain, net, tax, credit, divTax, total, richBlocked, rich,
    gross: n('salSelf') + (spouse ? n('salSpouse') : 0) + D + interest + other};
}
function best(split, divMode) {
  // 排富：先算可扣的版本，若適用稅率達 20% 則改用不能扣的版本
  const a = scenario(split, divMode, true);
  return a.rich && a.richBlocked ? scenario(split, divMode, false) : a;
}

const SPLIT_LABEL = {'': '全部合併', self: '本人薪資分開', spouse: '配偶薪資分開'};
const DIV_LABEL = {comb: '併入綜所稅', sep: '分開 28%'};

function calc() {
  const spouse = $('hasSpouse').checked;
  document.querySelectorAll('.sp').forEach(el => el.style.display = spouse ? '' : 'none');
  const splits = ['', 'self', ...(spouse ? ['spouse'] : [])];
  const list = [];
  for (const s of splits) for (const d of ['comb', 'sep']) list.push(best(s, d));
  const min = list.reduce((a, b) => b.total < a.total ? b : a);
  $('cmp').querySelector('tbody').innerHTML = list.map(r => `<tr class='${r === min ? 'best' : ''}'>
    <td>${SPLIT_LABEL[r.split]}</td><td>${DIV_LABEL[r.divMode]}</td>
    <td class='num'>${r.split ? money(r.sepTax) : '—'}</td><td class='num'>${money(r.net)}</td><td class='num'>${money(r.tax)}</td>
    <td class='num'>${r.credit ? money(-r.credit) : '—'}</td><td class='num'>${r.divTax ? money(r.divTax) : '—'}</td><td class='num'>${money(r.total)}</td></tr>`).join('');

  const pay = min.total - n('withhold');
  $('c-tax').textContent = money(min.total);
  $('c-pay').innerHTML = pay >= 0 ? `<span class='pos'>${money(pay)}</span>` : `<span class='neg'>退 ${money(-pay)}</span>`;
  $('c-way').textContent = `${SPLIT_LABEL[min.split]}／股利${DIV_LABEL[min.divMode]}`;
  $('c-rate').textContent = min.gross > 0 ? (min.total / min.gross * 100).toFixed(1) + '%' : '—';

  const w = [];
  if ((n('nLtc') || n('rent')) && !min.rich) w.push('最佳方式下，長照、房屋租金特別扣除因排富條款不能扣。');
  if (min.split && min.exRemain + min.general > min.remainIncome) w.push('合併部分的所得不夠扣完免稅額和扣除額，多出來的部分不能拿去扣分開計稅的薪資。');
  $('warns').innerHTML = w.map(x => `<div class='warn'>${x}</div>`).join('');

  const rows = [
    ['申報人數', min.N + ' 人'],
    ...(min.split ? [['分開計稅薪資所得（已減薪資特別扣除）', money(min.sepIncome)], ['　減：該人免稅額', money(-P.ex)], ['　分開計稅淨額 → 稅額', money(min.sepNet) + ' → ' + money(min.sepTax)]] : []),
    ['合併部分所得總額', money(min.remainIncome)],
    ['　減：免稅額', money(-min.exRemain)],
    ['　減：' + (min.useItem ? '列舉' : '標準') + '扣除額', money(-min.general)],
    ...(min.useItem ? [['　　其中購屋借款利息（已減儲蓄投資）', money(min.mortDed)], ['　　其中機關團體捐贈（20% 上限內）', money(min.donOrgDed)]] : []),
    ['　減：儲蓄投資特別扣除', money(-min.save)],
    ['　減：身障／教育學費特別扣除', money(-(min.dis + min.edu))],
    ['　減：幼兒學前／長照／房租特別扣除', money(-(min.kid + min.ltc + min.rent))],
    ['　減：基本生活費差額', money(-min.baseDiff)],
    ['合併部分淨額 → 稅額', money(min.net) + ' → ' + money(min.tax) + `（適用 ${Math.round(marginal(min.net) * 100)}%）`],
    ['股利可抵減稅額', money(-min.credit)],
    ['股利分開計稅稅額', money(min.divTax)],
    ['應納稅額', money(min.total)],
    ['減：扣繳稅額', money(-n('withhold'))],
    ['應自行繳納（負數為退稅）', money(pay)],
  ];
  $('detail').querySelector('tbody').innerHTML = rows.map(([a, b]) => `<tr><td>${a}</td><td class='num'>${b}</td></tr>`).join('');
  renderBracket(min);
  scheduleSave();
}

function renderBracket(m) {
  $('genPick').textContent = `合計 ${money(m.itemized)}，標準扣除額 ${money(m.std)} → 採${m.useItem ? '列舉' : '標準'}`;
  const lim = P.br3, out = [];
  const line = (label, net) => {
    const room = lim - net;
    return room >= 0
      ? `<div>${label}：淨額 <b>${money(net)}</b>，適用 ${Math.round(marginal(net) * 100)}%，距 30% 級距（${money(lim)}）還有 <b class='neg'>${money(room)}</b></div>`
      : `<div>${label}：淨額 <b>${money(net)}</b>，已有 <b class='pos'>${money(-room)}</b> 落在 30% 以上</div>`;
  };
  if (m.split) out.push(line('分開計稅的薪資', m.sepNet));
  out.push(line(m.split ? '合併部分（股利、利息、配偶薪資等）' : '綜合所得淨額', m.net));
  // 捐款只會減少合併部分
  const over = m.net - lim;
  if (over > 0) {
    const needItem = over + (m.useItem ? 0 : m.std - m.itemized);
    out.push(`<div class='warn'>合併部分要壓到 30% 以下，列舉扣除要再增加約 <b>${money(needItem)}</b>（例如捐款；機關團體捐贈上限為所得總額 20%，約 ${money(m.grossInc * 0.2)}）。${m.useItem ? '' : '目前列舉還沒超過標準扣除額，前面的 ' + money(m.std - m.itemized) + ' 沒有節稅效果。'}</div>`);
  }
  if (m.split && m.sepNet > lim) out.push(`<div class='warn'>分開計稅的薪資部分已超過 30% 級距。捐款、保險等列舉扣除只能減合併部分，壓不到這一塊。</div>`);
  const r = marginal(m.net);
  out.push(`<p class='note'>以目前的最佳方式，${m.useItem ? '每多 1 萬元列舉扣除（捐款、保險費等）約少繳 ' + money(10000 * r) + ' 元稅（' + Math.round(r * 100) + '%）' : '列舉扣除還低於標準扣除額 ' + money(m.std - m.itemized) + '，超過這個數字之後每多 1 萬元才少繳約 ' + money(10000 * r) + ' 元'}。捐款的錢本身是支出，節稅只會回來一部分。</p>`);
  $('bracket').innerHTML = out.join('');
}

async function importMortgage() {
  const yr = Number($('year').value) + 1911;
  $('mort-detail').textContent = '讀取房貸資料中…';
  let list;
  try { list = await (await fetch('/api/life/tax/mortgage?year=' + yr)).json(); }
  catch (e) { $('mort-detail').textContent = '讀取失敗'; return; }
  if (!list.length) { $('mort-detail').textContent = '負債裡沒有房貸。'; return; }
  window._mort = list;
  $('mort-detail').innerHTML = `${yr} 年各筆房貸利息（依還款方式逐月推算，請以銀行的利息證明為準；每戶只能選一屋）：<br>` +
    list.map((l, i) => `<label class='chk' style='padding:2px 0'><input type='radio' name='mort' value='${i}'> ${esc(l.name)}｜${esc(l.bank)}｜借款人 ${esc(l.borrower)}：<b>${money(l.interest)}</b>${l.paidOffDate ? '（' + esc(l.paidOffDate) + ' 結清）' : ''}</label>`).join('');
  $('mort-detail').querySelectorAll('input[name=mort]').forEach(el => el.addEventListener('change', () => { $('mortgage').value = list[el.value].interest; calc(); }));
}
const esc = s => String(s ?? '').replace(/[&<>"']/g, c => ({'&':'&amp;','<':'&lt;','>':'&gt;','"':'&quot;',"'":'&#39;'}[c]));

let saveTimer;
function scheduleSave() {
  clearTimeout(saveTimer);
  saveTimer = setTimeout(() => {
    const data = {};
    INPUTS.forEach(id => data[id] = $(id).type === 'checkbox' ? $(id).checked : $(id).value);
    fetch('/api/life/tax', {method: 'POST', headers: {'Content-Type': 'application/json'}, body: JSON.stringify(data)});
  }, 800);
}

async function importDiv() {
  const yr = String(Number($('year').value) + 1911);
  $('div-detail').textContent = '讀取配息紀錄中…';
  let d;
  try { d = await (await fetch('/api/stocks/dividends/received')).json(); }
  catch (e) { $('div-detail').textContent = '讀取失敗'; return; }
  const ratio = n('etfRatio') / 100;
  const by = {};
  for (const it of d.items) {
    const date = it.payDate && !it.payDate.startsWith('0000') && it.payDate.length >= 10 ? it.payDate : it.exDate;
    if (!date.startsWith(yr)) continue;
    const isEtf = it.code.startsWith('00');
    const amt = it.cash * (isEtf ? ratio : 1) + it.stockShares * 10;
    by[it.code] = by[it.code] || {name: it.name, amt: 0, cash: 0, isEtf};
    by[it.code].amt += amt; by[it.code].cash += it.cash + it.stockShares * 10;
  }
  const total = Object.values(by).reduce((s, x) => s + x.amt, 0);
  $('div').value = Math.round(total);
  $('div-detail').innerHTML = `${yr} 年（依發放日）：` + (Object.keys(by).length
    ? Object.entries(by).map(([c, x]) => `${c} ${x.name} ${money(x.amt)}${x.isEtf ? `（配息 ${money(x.cash)} × ${Math.round(ratio * 100)}%）` : ''}`).join('、')
    : '沒有配息紀錄') + `。合計 ${money(total)}。還沒發放的配息也算在內，ETF 實際股利比例以年初寄來的扣繳憑單為準。`;
  calc();
}

INPUTS.forEach(id => $(id).addEventListener(id === 'year' ? 'change' : 'input', () => { if (id === 'year') renderParams(); calc(); }));
$('hasSpouse').addEventListener('change', calc);

(async () => {
  try {
    const s = await (await fetch('/api/life/tax')).json();
    INPUTS.forEach(id => { if (s[id] !== undefined) { if ($(id).type === 'checkbox') $(id).checked = !!s[id]; else $(id).value = s[id]; } });
  } catch (e) {}
  renderParams();
  calc();
})();
</script>
""";
}
