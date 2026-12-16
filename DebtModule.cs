using System.Text.Json;
using System.Text.Json.Serialization;

public static class DebtModule
{
    static readonly string DataDir = Environment.GetEnvironmentVariable("DATA_DIR") ?? Path.Combine(AppContext.BaseDirectory, "data");
    static readonly string DebtsFile = Path.Combine(DataDir, "debts.json");
    static readonly JsonSerializerOptions JsonOpts = new() { WriteIndented = true, PropertyNameCaseInsensitive = true };

    public static void MapRoutes(WebApplication app)
    {
        app.MapGet("/debt", ListPage);
        app.MapGet("/debt/add", AddPage);
        app.MapPost("/api/debt", AddLoan);
        app.MapPut("/api/debt/{id}", UpdateLoan);
        app.MapDelete("/api/debt/{id}", DeleteLoan);
        app.MapPatch("/api/debt/{id}/balance", UpdateBalance);
        app.MapPost("/api/debt/{id}/rate", UpdateRate);
        app.MapPost("/api/debt/{id}/payoff", PayOff);
        app.MapDelete("/api/debt/{id}/payoff", CancelPayOff);
        app.MapGet("/api/debt/loans", GetLoans);
        app.MapGet("/api/debt/investment-interest", GetInvestmentInterest);
        app.MapGet("/debt/{id}/edit", EditPage);
    }

    // ── List page ──────────────────────────────────────────────────────────

    static async Task ListPage(HttpContext ctx)
    {
        var loans = LoadLoans();
        var regularLoans = loans.Where(l => l.LoanType != "股票質押").ToList();
        var stockLoans = loans.Where(l => l.LoanType == "股票質押").ToList();
        var stockCodes = stockLoans.Select(l => l.StockCode).Where(c => !string.IsNullOrEmpty(c)).Distinct().ToList();

        // ── Regular loans table ────────────────────────────────────────────
        var regRows = regularLoans.Count == 0
            ? "<tr><td colspan='13' style='text-align:center;padding:20px;color:#999'>尚無一般貸款資料</td></tr>"
            : string.Join("", regularLoans.Select(l =>
            {
                var repayTag = string.IsNullOrEmpty(l.RepaymentMethod) ? "" : $"<span class='tag' style='margin-left:4px'>{l.RepaymentMethod}</span>";
                if (IsForInvestment(l)) repayTag += "<span class='tag' style='margin-left:4px;background:#e8f4ff;color:#0066cc'>投資</span>";
                var graceTag = l.LoanType == "房貸" && l.GracePeriodMonths > 0
                    ? $"<br><small style='color:#888'>寬限期 {l.GracePeriodMonths} 個月</small>" : "";
                var computedId = $"bal-{l.Id}";
                var paid = !string.IsNullOrEmpty(l.PaidOffDate);
                if (paid) repayTag += "<span class='tag' style='margin-left:4px;background:#eee;color:#666'>已結清</span>";
                var actions = paid
                    ? $@"<button class='btn btn-sm btn-outline' onclick='cancelPayoff(""{l.Id}"")'>取消結清</button>"
                    : $@"<button class='btn btn-sm btn-outline' onclick='saveBalance(""{l.Id}"")'>更新餘額</button>
      <button class='btn btn-sm btn-outline' onclick='togglePayoff(""{l.Id}"")'>提前結清</button>";
                return $@"<tr{(paid ? " data-paid='1' style='color:#999'" : "")}>
  <td>{System.Net.WebUtility.HtmlEncode(l.Name)}{repayTag}{graceTag}</td>
  <td><span class='tag'>{l.LoanType}</span></td>
  <td>{System.Net.WebUtility.HtmlEncode(l.Bank)}</td>
  <td>{System.Net.WebUtility.HtmlEncode(l.Borrower)}</td>
  <td class='num'>{l.Principal:N0}</td>
  <td class='num' id='{computedId}'><span class='loading'>計算中…</span></td>
  <td class='num'>{l.Rate:F2}%</td>
  <td class='num' id='mp-{l.Id}'>{(l.MonthlyPayment > 0 ? l.MonthlyPayment.ToString("N0") : "—")}</td>
  <td class='num' id='int-{l.Id}'>—</td>
  <td class='num'>{AccruedInterest(l, DateTime.Today):N0}</td>
  <td>{l.StartDate}{(l.LoanType == "房貸" && !string.IsNullOrEmpty(l.GracePeriodEndDate) ? $"<br><small style='color:#888'>寬限至 {l.GracePeriodEndDate}</small>" : "")}</td>
  <td>{l.EndDate}{(paid ? "<br>" + PayoffNote(l) : "")}</td>
  <td>
    <div class='actions'>
      <a href='/debt/{l.Id}/edit' class='btn btn-sm btn-outline'>編輯</a>
      {actions}
      <button class='btn btn-sm btn-danger' onclick='del(""{l.Id}"")'>刪除</button>
    </div>
  </td>
</tr>{(paid ? "" : PayoffFormRow(l, 13))}";
            }));

        // ── Stock pledge section ───────────────────────────────────────────
        var stockRows = stockLoans.Count == 0 ? "" : string.Join("", stockLoans.Select(l => !string.IsNullOrEmpty(l.PaidOffDate) ? $@"
<tr id='srow-{l.Id}' data-paid='1' style='color:#999'>
  <td>{System.Net.WebUtility.HtmlEncode(l.Name)}<span class='tag' style='margin-left:4px;background:#eee;color:#666'>已結清</span><br>{PayoffNote(l)}</td>
  <td>{System.Net.WebUtility.HtmlEncode(l.Bank)}</td>
  <td>{System.Net.WebUtility.HtmlEncode(l.Borrower)}</td>
  <td>{l.StockCode} <span>{System.Net.WebUtility.HtmlEncode(l.StockName ?? "")}</span></td>
  <td class='num'>{l.StockShares:N0}</td>
  <td class='num' id='sprice-{l.Id}'>—</td>
  <td class='num' id='smv-{l.Id}'>—</td>
  <td class='num'>{l.Principal:N0}</td>
  <td class='num' id='scurrate-{l.Id}'>{l.Rate:F2}%</td>
  <td class='num' id='sdaily-{l.Id}'>—</td>
  <td class='num' id='sinterest-{l.Id}'>—</td>
  <td class='num' id='sowed-{l.Id}'>—</td>
  <td class='num' id='smr-{l.Id}'>—</td>
  <td>{l.InterestStartDate}</td>
  <td>
    <div class='actions'>
      <button class='btn btn-sm btn-outline' onclick='cancelPayoff(""{l.Id}"")'>取消結清</button>
      <button class='btn btn-sm btn-danger' onclick='del(""{l.Id}"")'>刪除</button>
    </div>
  </td>
</tr>" : $@"
<tr id='srow-{l.Id}'>
  <td>{System.Net.WebUtility.HtmlEncode(l.Name)}</td>
  <td>{System.Net.WebUtility.HtmlEncode(l.Bank)}</td>
  <td>{System.Net.WebUtility.HtmlEncode(l.Borrower)}</td>
  <td>{l.StockCode} <span style='color:#666'>{System.Net.WebUtility.HtmlEncode(l.StockName ?? "")}</span></td>
  <td class='num'>{l.StockShares:N0}</td>
  <td class='num' id='sprice-{l.Id}'><span class='loading'>—</span></td>
  <td class='num' id='smv-{l.Id}'>—</td>
  <td class='num'>{l.Principal:N0}</td>
  <td class='num' id='scurrate-{l.Id}'>{l.Rate:F2}%</td>
  <td class='num' id='sdaily-{l.Id}'>—</td>
  <td class='num' id='sinterest-{l.Id}'>—</td>
  <td class='num' id='sowed-{l.Id}'>—</td>
  <td class='num' id='smr-{l.Id}'>—</td>
  <td>{l.InterestStartDate}</td>
  <td>
    <div class='actions'>
      <button class='btn btn-sm btn-outline' onclick='toggleRateForm(""{l.Id}"")'>更改利率</button>
      <button class='btn btn-sm btn-outline' onclick='togglePayoff(""{l.Id}"")'>提前結清</button>
      <button class='btn btn-sm btn-danger' onclick='del(""{l.Id}"")'>刪除</button>
    </div>
  </td>
</tr>{PayoffFormRow(l, 15)}
<tr id='rateDetail-{l.Id}' style='display:none' data-nofilter='1'>
  <td colspan='15' style='background:#fffbe6;border-bottom:2px solid #e6d87a;padding:0'>
    <div style='padding:14px 18px'>
      <div id='rateHist-{l.Id}'></div>
      <div style='display:flex;gap:10px;align-items:flex-end;flex-wrap:wrap;margin-top:12px'>
        <div class='field' style='margin:0'>
          <label style='font-size:.82rem'>新利率（%）</label>
          <input type='number' id='nr-{l.Id}' step='0.001' placeholder='如：2.500' style='width:130px'>
        </div>
        <div class='field' style='margin:0'>
          <label style='font-size:.82rem'>生效日期</label>
          <input type='date' id='nrd-{l.Id}' style='width:150px'>
        </div>
        <button class='btn btn-sm' onclick='submitRate(""{l.Id}"")'>確認更改</button>
        <button class='btn btn-sm btn-outline' onclick='toggleRateForm(""{l.Id}"")'>取消</button>
      </div>
    </div>
  </td>
</tr>"));

        var loansJson = JsonSerializer.Serialize(loans, JsonOpts);

        var body = $@"
<div class='actions' style='margin-bottom:16px'>
  <h1 style='margin:0;flex:1'>💳 貸款管理</h1>
  <a href='/debt/add' class='btn'>＋ 新增貸款</a>
</div>
<div class='cards' id='summaryCards'>
  <div class='card'><div class='lbl'>一般貸款餘額合計</div><div class='val pos' id='s-balance'>計算中…</div></div>
  <div class='card'><div class='lbl'>每月還款合計</div><div class='val' id='s-monthly'>—</div></div>
  <div class='card'><div class='lbl'>年利息合計</div><div class='val pos' id='s-interest'>—</div></div>
  <div class='card'><div class='lbl'>累計利息合計</div><div class='val pos' id='s-accint'>{regularLoans.Sum(l => AccruedInterest(l, DateTime.Today)):N0} 元</div></div>
  {(stockLoans.Count > 0 ? @"<div class='card'><div class='lbl'>股票質押借款</div><div class='val pos' id='s-pledge'>—</div></div>
  <div class='card'><div class='lbl'>平均維持率</div><div class='val' id='s-mr'>—</div></div>" : "")}
</div>

{(regularLoans.Count > 0 ? $@"
<div class='actions'>
  <h2 style='flex:1'>💳 一般貸款</h2>
  <button class='btn btn-sm btn-outline' onclick=""exportTableToExcel('reg-table','一般貸款',{{skipCols:[12],btn:this}})"">⬇ 下載Excel</button>
</div>
<div class='table-wrap'>
<table id='reg-table'>
<thead><tr>
  <th>貸款名稱</th><th>類型</th><th>銀行</th><th>借款人</th>
  <th class='num'>原始金額</th><th class='num'>目前餘額</th>
  <th class='num'>年利率</th><th class='num'>月付金</th><th class='num'>年利息</th><th class='num'>累計利息</th>
  <th>起始日</th><th>預計結清</th><th></th>
</tr></thead>
<tbody>{regRows}</tbody>
<tfoot><tr>
  <td>篩選合計</td><td></td><td></td><td></td>
  <td class='num' id='rt-principal'>—</td>
  <td class='num' id='rt-balance'>—</td>
  <td class='num'></td>
  <td class='num' id='rt-monthly'>—</td>
  <td class='num' id='rt-interest'>—</td>
  <td class='num' id='rt-accint'>—</td>
  <td></td><td></td><td></td>
</tr></tfoot>
</table>
</div>" : "")}

{(stockLoans.Count > 0 ? $@"
<div class='actions'>
  <h2 style='flex:1'>📊 股票質押</h2>
  <button class='btn btn-sm btn-outline' onclick=""exportTableToExcel('stock-table','股票質押',{{skipCols:[14],btn:this}})"">⬇ 下載Excel</button>
</div>
<div class='table-wrap'>
<table id='stock-table'>
<thead><tr>
  <th>名稱</th><th>機構</th><th>借款人</th><th>股票</th>
  <th class='num'>張數</th><th class='num'>即時股價</th><th class='num'>市值</th>
  <th class='num'>借款金額</th><th class='num'>目前利率</th>
  <th class='num'>日利息</th><th class='num'>累計利息</th><th class='num'>應償還金額</th>
  <th class='num'>維持率</th><th>起息日</th><th></th>
</tr></thead>
<tbody>{stockRows}</tbody>
<tfoot><tr>
  <td>篩選合計</td><td></td><td></td><td></td><td></td><td></td><td></td>
  <td class='num' id='st-pledge'>—</td>
  <td></td><td></td><td></td><td></td><td></td><td></td><td></td>
</tr></tfoot>
</table>
</div>
<p style='font-size:.8rem;color:#999;margin-top:8px'>維持率 = 市值 ÷ 應償還金額 × 100%。一般追繳線：130%，警戒線：140%，請依各券商規定為準。</p>" : "")}

{(loans.Count == 0 ? "<div class='empty-state'><div class='icon'>💳</div><p>尚無貸款資料</p><a href='/debt/add' class='btn'>新增貸款</a></div>" : "")}

<div id='msg' style='margin-top:16px'></div>
<style>
th.num,td.num{{text-align:right}}
.mr-ok{{color:#080;font-weight:700}}
.mr-warn{{color:#d80;font-weight:700}}
.mr-danger{{color:#c00;font-weight:700}}
</style>
<script>
const loans = {loansJson};
const today = new Date();

function monthsDiff(from, to) {{
  const f = new Date(from);
  return (to.getFullYear() - f.getFullYear()) * 12 + (to.getMonth() - f.getMonth());
}}

function daysDiff(from, to) {{
  const f = new Date(from);
  return Math.max(0, Math.floor((to - f) / 86400000));
}}

// 已提前結清者計息只到結清日
function loanEnd(loan) {{
  if (!loan.paidOffDate) return today;
  const d = new Date(loan.paidOffDate);
  return d < today ? d : today;
}}

function fmt(n) {{ return (isNaN(n) || n == null) ? '0' : Math.round(n).toLocaleString('zh-TW'); }}
function fmtD(n) {{ return n.toFixed(1) + '%'; }}

// ── 計算一般貸款餘額 ─────────────────────────────────────────────────────
function calcBalance(loan, at) {{
  if (loan.paidOffDate) return 0;
  const r = loan.rate / 100 / 12;
  const elapsed = monthsDiff(loan.startDate, at || today);
  if (!loan.startDate || isNaN(elapsed) || elapsed <= 0) return loan.balance || loan.principal;

  let P = loan.principal;
  let N = loan.totalMonths || 0;
  let n = elapsed;

  // 房貸寬限期處理
  if (loan.loanType === '房貸' && loan.gracePeriodMonths > 0) {{
    if (elapsed <= loan.gracePeriodMonths) return P; // 仍在寬限期，餘額不變
    n = elapsed - loan.gracePeriodMonths;
    N = N - loan.gracePeriodMonths;
  }}

  if (N <= 0) return Math.max(0, loan.balance || loan.principal);
  n = Math.min(n, N);

  const method = loan.repaymentMethod || '';
  if (method === '本息均攤') {{
    if (r < 0.000001) return Math.max(0, P * (1 - n / N));
    const pN = Math.pow(1 + r, N);
    const pn = Math.pow(1 + r, n);
    return Math.max(0, P * (pN - pn) / (pN - 1));
  }} else if (method === '本金均攤') {{
    return Math.max(0, P * (N - n) / N);
  }} else {{
    return loan.balance || loan.principal;
  }}
}}

// ── 計算月付金 ───────────────────────────────────────────────────────────
function calcMonthlyPayment(P, r_annual, N) {{
  const r = r_annual / 100 / 12;
  if (r < 0.000001) return P / N;
  return P * r * Math.pow(1 + r, N) / (Math.pow(1 + r, N) - 1);
}}

// ── 更新一般貸款顯示 ─────────────────────────────────────────────────────
const computedBalances = {{}};

function updateRegularLoans() {{
  let totalBal = 0, totalMonthly = 0, totalInt = 0;
  for (const l of loans.filter(x => x.loanType !== '股票質押')) {{
    const bal = isNaN(calcBalance(l)) ? (l.balance || l.principal || 0) : calcBalance(l);
    computedBalances[l.id] = bal;
    const balEl = document.getElementById('bal-' + l.id);
    if (balEl) balEl.innerHTML = '<strong>' + fmt(bal) + '</strong>';

    const annualInt = bal * l.rate / 100;
    const intEl = document.getElementById('int-' + l.id);
    if (intEl) intEl.textContent = fmt(annualInt);

    let mp = l.monthlyPayment || 0;
    if (l.paidOffDate) {{
      mp = 0;
      const mpEl = document.getElementById('mp-' + l.id);
      if (mpEl) mpEl.textContent = '—';
    }} else if (!mp && l.repaymentMethod === '本息均攤' && l.totalMonths > 0) {{
      const N = l.loanType === '房貸' && l.gracePeriodMonths > 0
        ? l.totalMonths - l.gracePeriodMonths : l.totalMonths;
      mp = calcMonthlyPayment(l.principal, l.rate, N);
      const mpEl = document.getElementById('mp-' + l.id);
      if (mpEl) mpEl.textContent = fmt(mp);
    }} else if (!mp && l.repaymentMethod === '本金均攤' && l.totalMonths > 0) {{
      const N = l.loanType === '房貸' && l.gracePeriodMonths > 0
        ? l.totalMonths - l.gracePeriodMonths : l.totalMonths;
      mp = l.principal / N + l.principal * l.rate / 100 / 12;
    }} else if (!mp && l.repaymentMethod === '只還利息') {{
      mp = l.principal * l.rate / 100 / 12;
      const mpEl = document.getElementById('mp-' + l.id);
      if (mpEl) mpEl.textContent = fmt(mp);
    }}

    totalBal += bal;
    totalMonthly += mp;
    totalInt += annualInt;
  }}
  document.getElementById('s-balance').textContent = fmt(totalBal) + ' 元';
  document.getElementById('s-monthly').textContent = fmt(totalMonthly) + ' 元';
  document.getElementById('s-interest').textContent = fmt(totalInt) + ' 元';
  return totalBal;
}}

// ── 分段利率累計利息計算 ─────────────────────────────────────────────────
function calcAccumulatedInterest(loan) {{
  const P = loan.principal;
  const hist = loan.rateHistory;
  if (!hist || hist.length === 0) {{
    const startDate = loan.interestStartDate || loan.startDate;
    if (!startDate) return {{ interest: 0, dailyRate: loan.rate }};
    const days = daysDiff(startDate, loanEnd(loan));
    return {{ interest: P * loan.rate / 100 / 365 * days, dailyRate: loan.rate }};
  }}
  let total = 0;
  const stop = loanEnd(loan);
  for (const h of hist) {{
    const start = new Date(h.startDate);
    const end = h.endDate && new Date(h.endDate) < stop ? new Date(h.endDate) : stop;
    const days = Math.max(0, Math.floor((end - start) / 86400000));
    total += P * h.rate / 100 / 365 * days;
  }}
  const currentRate = hist[hist.length - 1].rate;
  return {{ interest: total, dailyRate: currentRate }};
}}

// ── 更新股票質押顯示 ─────────────────────────────────────────────────────
async function updateStockLoans() {{
  const sl = loans.filter(x => x.loanType === '股票質押');
  if (!sl.length) return;

  const codes = [...new Set(sl.filter(l => !l.paidOffDate).map(l => l.stockCode).filter(Boolean))].join(',');
  let prices = {{}};
  try {{
    const r = await fetch('/api/stocks/prices?codes=' + codes);
    prices = await r.json();
  }} catch(e) {{}}

  let totalPledge = 0, totalMRNum = 0, mrCount = 0;

  for (const l of sl) {{
    const {{ interest, dailyRate }} = calcAccumulatedInterest(l);
    const set = (id, val) => {{ const el = document.getElementById(id); if (el) el.innerHTML = val; }};
    if (l.paidOffDate) {{
      const extra = l.payoffAmount && l.payoffBalance ? Math.max(0, l.payoffAmount - l.payoffBalance) : 0;
      set('sinterest-' + l.id, '<strong>' + fmt(interest + extra) + '</strong>');
      set('sowed-' + l.id, fmt(l.payoffAmount || l.principal + interest));
      continue;
    }}
    const dailyInt = l.principal * dailyRate / 100 / 365;
    const owed = l.principal + interest;
    const price = prices[l.stockCode] || l.stockPrice || 0;
    const mv = price * (l.stockShares || 0) * 1000;
    const mr = owed > 0 ? mv / owed * 100 : 0;

    set('sprice-' + l.id, price ? price.toFixed(2) : '<span class=loading>—</span>');
    set('smv-' + l.id, mv > 0 ? fmt(mv) : '—');
    set('scurrate-' + l.id, dailyRate.toFixed(3) + '%');
    set('sdaily-' + l.id, dailyInt.toFixed(2) + ' 元');
    set('sinterest-' + l.id, '<strong>' + fmt(interest) + '</strong>');
    set('sowed-' + l.id, '<strong style=\'color:#c00\'>' + fmt(owed) + '</strong>');

    if (mr > 0) {{
      const cls = mr < 130 ? 'mr-danger' : mr < 140 ? 'mr-warn' : 'mr-ok';
      const warn = mr < 130 ? ' ⚠️追繳' : mr < 140 ? ' ⚠️警戒' : '';
      set('smr-' + l.id, `<span class='${{cls}}'>${{fmtD(mr)}}${{warn}}</span>`);
      totalMRNum += mr; mrCount++;
    }}
    totalPledge += l.principal;
  }}

  const pledgeEl = document.getElementById('s-pledge');
  if (pledgeEl) pledgeEl.textContent = fmt(totalPledge) + ' 元';
  const mrEl = document.getElementById('s-mr');
  if (mrEl && mrCount > 0) {{
    const avgMR = totalMRNum / mrCount;
    mrEl.className = 'val ' + (avgMR < 130 ? 'mr-danger' : avgMR < 140 ? 'mr-warn' : 'mr-ok');
    mrEl.textContent = fmtD(avgMR);
  }}
}}

// ── 利率異動 UI ──────────────────────────────────────────────────────────
function toggleRateForm(id) {{
  const row = document.getElementById('rateDetail-' + id);
  const isHidden = row.style.display === 'none';
  if (isHidden) {{
    renderRateHistory(id);
    document.getElementById('nrd-' + id).value = today.toISOString().slice(0,10);
    row.style.display = '';
  }} else {{
    row.style.display = 'none';
  }}
}}

function renderRateHistory(id) {{
  const loan = loans.find(l => l.id === id);
  const hist = loan.rateHistory;
  const el = document.getElementById('rateHist-' + id);
  if (!hist || hist.length === 0) {{
    el.innerHTML = '<p style=\'color:#888;font-size:.85rem;margin:0 0 4px\'>' +
      '目前為初始利率 <strong>' + loan.rate + '%</strong>' +
      '（自 ' + (loan.interestStartDate || loan.startDate) + '），尚無異動記錄。</p>';
    return;
  }}
  let html = '<strong style=\'font-size:.88rem\'>利率異動紀錄</strong>' +
    '<table style=\'width:auto;font-size:.83rem;border-collapse:collapse;margin:6px 0;background:transparent;box-shadow:none\'>' +
    '<thead><tr style=\'background:#f0f4ff\'>' +
    '<th style=\'padding:4px 10px;text-align:left\'>生效日</th>' +
    '<th style=\'padding:4px 10px;text-align:left\'>結束日</th>' +
    '<th style=\'padding:4px 10px;text-align:right\'>利率</th>' +
    '<th style=\'padding:4px 10px;text-align:right\'>天數</th>' +
    '<th style=\'padding:4px 10px;text-align:right\'>期間利息</th>' +
    '</tr></thead><tbody>';
  for (const h of hist) {{
    const s = new Date(h.startDate), e = h.endDate ? new Date(h.endDate) : today;
    const days = Math.max(0, Math.floor((e - s) / 86400000));
    const pInt = loan.principal * h.rate / 100 / 365 * days;
    const endCell = h.endDate ? h.endDate : '<em style=\'color:#999\'>至今</em>';
    html += '<tr>' +
      '<td style=\'padding:4px 10px\'>' + h.startDate + '</td>' +
      '<td style=\'padding:4px 10px\'>' + endCell + '</td>' +
      '<td style=\'padding:4px 10px;text-align:right\'>' + h.rate + '%</td>' +
      '<td style=\'padding:4px 10px;text-align:right\'>' + days + '</td>' +
      '<td style=\'padding:4px 10px;text-align:right\'>' + fmt(pInt) + ' 元</td>' +
      '</tr>';
  }}
  html += '</tbody></table>';
  el.innerHTML = html;
}}

async function submitRate(id) {{
  const newRate = parseFloat(document.getElementById('nr-' + id).value);
  const effectiveDate = document.getElementById('nrd-' + id).value;
  if (!newRate || newRate <= 0) {{ alert('請輸入有效的新利率'); return; }}
  if (!effectiveDate) {{ alert('請輸入生效日期'); return; }}
  const r = await fetch('/api/debt/' + id + '/rate', {{
    method: 'POST',
    headers: {{'Content-Type': 'application/json'}},
    body: JSON.stringify({{ rate: newRate, effectiveDate }})
  }});
  if (r.ok) location.reload();
  else alert('更新失敗，請確認生效日期不早於起息日');
}}

async function saveBalance(id) {{
  const bal = computedBalances[id];
  if (bal == null) {{ alert('請等待餘額計算完成'); return; }}
  if (!confirm('將已計算的餘額 ' + fmt(bal) + ' 元儲存至資料庫？')) return;
  const r = await fetch('/api/debt/' + id + '/balance', {{
    method:'PATCH', headers:{{'Content-Type':'application/json'}},
    body: JSON.stringify({{balance: bal}})
  }});
  if (r.ok) {{
    document.getElementById('msg').innerHTML = '<div class=""alert ok"">✓ 餘額已更新</div>';
    setTimeout(() => document.getElementById('msg').innerHTML='', 3000);
  }}
}}

// ── 提前結清 ─────────────────────────────────────────────────────────────
// 結清日當下系統計算的應還金額：一般貸款為餘額，股票質押為本金＋累計利息
function payoffBase(id) {{
  const loan = loans.find(l => l.id === id);
  const date = document.getElementById('pod-' + id).value;
  if (!date) return null;
  if (loan.loanType === '股票質押')
    return loan.principal + calcAccumulatedInterest({{ ...loan, paidOffDate: date }}).interest;
  return calcBalance(loan, new Date(date));
}}

function togglePayoff(id) {{
  const row = document.getElementById('payoff-' + id);
  if (row.style.display === 'none') {{
    document.getElementById('pod-' + id).value = today.toLocaleDateString('sv');
    onPayoffDate(id);
    row.style.display = '';
  }} else {{
    row.style.display = 'none';
  }}
}}

function onPayoffDate(id) {{
  const base = payoffBase(id);
  if (base != null) document.getElementById('poa-' + id).value = Math.round(base);
  showPayoffDiff(id);
}}

function showPayoffDiff(id) {{
  const base = payoffBase(id);
  const amount = parseFloat(document.getElementById('poa-' + id).value) || 0;
  const el = document.getElementById('podiff-' + id);
  if (base == null) {{ el.innerHTML = ''; return; }}
  const diff = amount ? Math.round(amount - base) : 0;
  el.innerHTML = '系統計算應還 <strong>' + fmt(base) + '</strong> 元' +
    (diff > 0 ? '，多付 <strong style=\'color:#c00\'>' + fmt(diff) + '</strong> 元將視為結清費用計入累計利息'
      : diff < 0 ? '，少付 ' + fmt(-diff) + ' 元（多半是估算誤差，不計入）' : '');
}}

async function submitPayoff(id) {{
  const date = document.getElementById('pod-' + id).value;
  const amount = parseFloat(document.getElementById('poa-' + id).value) || 0;
  if (!date) {{ alert('請輸入結清日期'); return; }}
  const balance = payoffBase(id) || 0;
  if (!confirm('確定於 ' + date + ' 提前結清？結清前的累計利息會保留。')) return;
  const r = await fetch('/api/debt/' + id + '/payoff', {{
    method: 'POST',
    headers: {{'Content-Type': 'application/json'}},
    body: JSON.stringify({{ date, amount, balance }})
  }});
  if (r.ok) location.reload();
  else alert((await r.text()).replace(/""/g, '') || '結清失敗');
}}

async function cancelPayoff(id) {{
  if (!confirm('取消結清，恢復為未結清狀態？')) return;
  const r = await fetch('/api/debt/' + id + '/payoff', {{method:'DELETE'}});
  if (r.ok) location.reload();
  else alert('取消失敗');
}}

async function del(id) {{
  if (!confirm('確定刪除此貸款？')) return;
  const r = await fetch('/api/debt/' + id, {{method:'DELETE'}});
  if (r.ok) location.reload();
  else document.getElementById('msg').innerHTML = '<div class=""alert err"">刪除失敗</div>';
}}

updateRegularLoans();
updateStockLoans();

// 初始化篩選（initTable 由 SharedLayout.Page 注入）
function debtPn(s) {{ return parseFloat(String(s || '').replace(/,/g, '')) || 0; }}
function debtSet(id, v) {{ const el = document.getElementById(id); if (el) el.textContent = fmt(v); }}
function debtCard(id, v) {{ const el = document.getElementById(id); if (el) el.textContent = fmt(v) + ' 元'; }}

setupColumns('reg-table', 'debt-reg', {{ labels: {{ 12: '操作' }} }});
initTable('reg-table', {{
  cols: 13,
  noFilter: [6, 12],
  onFilter: function(vis) {{
    let totP = 0, totB = 0, totM = 0, totI = 0, totA = 0;
    for (const r of vis) {{
      if (!r.dataset.paid) totP += debtPn(cellByCi(r, 4) ? cellByCi(r, 4).textContent : '');
      totB += debtPn(cellByCi(r, 5) ? cellByCi(r, 5).textContent : '');
      totM += debtPn(cellByCi(r, 7) ? cellByCi(r, 7).textContent : '');
      totI += debtPn(cellByCi(r, 8) ? cellByCi(r, 8).textContent : '');
      totA += debtPn(cellByCi(r, 9) ? cellByCi(r, 9).textContent : '');
    }}
    debtSet('rt-principal', totP);
    debtSet('rt-balance', totB);
    debtSet('rt-monthly', totM);
    debtSet('rt-interest', totI);
    debtSet('rt-accint', totA);
    debtCard('s-balance', totB);
    debtCard('s-monthly', totM);
    debtCard('s-interest', totI);
    debtCard('s-accint', totA);
  }}
}});

setupColumns('stock-table', 'debt-stock', {{ labels: {{ 14: '操作' }} }});
initTable('stock-table', {{
  cols: 15,
  noFilter: [5, 6, 8, 9, 10, 11, 12, 14],
  onFilter: function(vis) {{
    let tot = 0;
    for (const r of vis) if (!r.dataset.paid) tot += debtPn(cellByCi(r, 7) ? cellByCi(r, 7).textContent : '');
    debtSet('st-pledge', tot);
    debtCard('s-pledge', tot);
  }}
}});
</script>";

        ctx.Response.ContentType = "text/html; charset=utf-8";
        await ctx.Response.WriteAsync(SharedLayout.Page("貸款管理", "debt", "list", body));
    }

    static string PayoffNote(Loan l)
    {
        var diff = PayoffDiff(l);
        var amount = l.PayoffAmount > 0 ? $"（{l.PayoffAmount:N0} 元）" : "";
        var diffNote = diff > 0 ? $"<br>額外費用 {diff:N0} 元已計入累計利息"
            : diff < 0 ? $"<br>較計算少 {-diff:N0} 元，未計入" : "";
        return $"<small style='color:#c60'>{l.PaidOffDate} 提前結清{amount}{diffNote}</small>";
    }

    // 列表中每筆未結清貸款下方的「提前結清」展開列
    static string PayoffFormRow(Loan l, int colspan) => $@"
<tr id='payoff-{l.Id}' style='display:none' data-nofilter='1'>
  <td colspan='{colspan}' style='background:#f3faf3;border-bottom:2px solid #9ccf9c;padding:0'>
    <div style='padding:14px 18px'>
      <p style='font-size:.85rem;color:#666;margin:0 0 10px'>結清後餘額歸零、不再計息；結清日前已發生的利息會保留在累計利息中。</p>
      <div style='display:flex;gap:10px;align-items:flex-end;flex-wrap:wrap'>
        <div class='field' style='margin:0'>
          <label style='font-size:.82rem'>結清日期</label>
          <input type='date' id='pod-{l.Id}' style='width:150px' onchange='onPayoffDate(""{l.Id}"")'>
        </div>
        <div class='field' style='margin:0'>
          <label style='font-size:.82rem'>實際結清金額（元）</label>
          <input type='number' id='poa-{l.Id}' style='width:160px' oninput='showPayoffDiff(""{l.Id}"")'>
        </div>
        <button class='btn btn-sm' onclick='submitPayoff(""{l.Id}"")'>確認結清</button>
        <button class='btn btn-sm btn-outline' onclick='togglePayoff(""{l.Id}"")'>取消</button>
      </div>
      <div id='podiff-{l.Id}' style='font-size:.85rem;margin-top:8px'></div>
    </div>
  </td>
</tr>";

    // ── Add page ──────────────────────────────────────────────────────────

    static async Task AddPage(HttpContext ctx)
    {
        var body = @"
<h1>💳 新增貸款</h1>
<div class='form-card' style='max-width:680px'>
<div id='msg'></div>

<div class='row2'>
  <div class='field'>
    <label>貸款類型</label>
    <select id='loanType' onchange='onTypeChange()'>
      <option value='房貸'>房貸</option>
      <option value='車貸'>車貸</option>
      <option value='信貸'>信貸</option>
      <option value='股票質押'>股票質押</option>
      <option value='其他'>其他</option>
    </select>
  </div>
  <div class='field'>
    <label>借款人</label>
    <input id='borrower' value='周俊佑' placeholder='借款人姓名'>
  </div>
</div>
<div class='row2'>
  <div class='field'>
    <label>貸款名稱</label>
    <input id='name' placeholder='如：自住房貸、元大質押'>
  </div>
  <div class='field'>
    <label>銀行／機構</label>
    <input id='bank' placeholder='如：國泰世華銀行、元大證金'>
  </div>
</div>

<!-- ═══ 一般貸款欄位 ═══ -->
<div id='regularFields'>
  <div class='row3'>
    <div class='field'>
      <label>原始貸款金額（元）</label>
      <input type='number' id='principal' placeholder='如：10000000' oninput='onRegularInput()'>
    </div>
    <div class='field'>
      <label>年利率（%）</label>
      <input type='number' id='rate' step='0.001' placeholder='如：1.800' oninput='onRegularInput()'>
    </div>
    <div class='field'>
      <label>貸款總期數（月）</label>
      <input type='number' id='totalMonths' placeholder='如：360' oninput='onRegularInput()'>
    </div>
  </div>
  <div class='row2'>
    <div class='field'>
      <label>還本方式</label>
      <select id='repaymentMethod' onchange='onRegularInput()'>
        <option value='本息均攤'>本息均攤（每月等額還款）</option>
        <option value='本金均攤'>本金均攤（每月等額還本）</option>
        <option value='只還利息'>只還利息（到期還本）</option>
        <option value='其他'>其他</option>
      </select>
    </div>
    <div class='field'>
      <label>每月還款金額（元）</label>
      <div style='display:flex;gap:6px'>
        <input type='number' id='monthlyPayment' placeholder='可自動計算' style='flex:1'>
        <button type='button' class='btn btn-sm btn-outline' onclick='calcMP()' id='calcMPBtn'>計算月付金</button>
      </div>
    </div>
  </div>

  <!-- 寬限期（僅房貸顯示） -->
  <div id='graceFields' style='display:none'>
    <div style='background:#fff9e6;border:1px solid #e6d87a;border-radius:6px;padding:12px 14px;margin-bottom:16px'>
      <strong>🏠 房貸寬限期設定</strong>
      <div class='row2' style='margin-top:10px'>
        <div class='field' style='margin-bottom:0'>
          <label>寬限期月數</label>
          <input type='number' id='gracePeriodMonths' placeholder='如：24' min='0' oninput='onGraceInput()'>
        </div>
        <div class='field' style='margin-bottom:0'>
          <label>寬限期結束日</label>
          <input type='date' id='gracePeriodEndDate'>
        </div>
      </div>
      <p style='font-size:.82rem;color:#888;margin:8px 0 0'>寬限期內只還利息，利率 × 借款金額 ÷ 12。寬限期結束後開始還本。</p>
    </div>
  </div>

  <!-- 計算預覽 -->
  <div class='calc-box' id='calcBox' style='display:none'>
    <div><span>月付金（本息均攤）</span><span id='c-mp'>—</span></div>
    <div id='c-grace-row' style='display:none'><span>寬限期月利息</span><span id='c-grace-int'>—</span></div>
    <div><span>計算目前餘額</span><span id='c-bal'><em>請填妥貸款日期</em></span></div>
    <div class='total'><span>估計年利息</span><span id='c-annual-int'>—</span></div>
  </div>

  <div class='row2'>
    <div class='field'>
      <label>起始日期</label>
      <input type='date' id='startDate' oninput='onRegularInput()'>
    </div>
    <div class='field'>
      <label>預計結清日期</label>
      <input type='date' id='endDate'>
    </div>
  </div>
  <div class='field'>
    <label>目前餘額（元）<small style='color:#888;font-weight:400'>　可自動計算後填入</small></label>
    <div style='display:flex;gap:6px'>
      <input type='number' id='balance' placeholder='可由下方自動計算' style='flex:1'>
      <button type='button' class='btn btn-sm btn-outline' onclick='fillBalance()'>帶入計算值</button>
    </div>
  </div>
</div>

<!-- ═══ 股票質押欄位 ═══ -->
<div id='stockFields' style='display:none'>
  <div style='background:#f0f4ff;border:1px solid #c0d0f0;border-radius:6px;padding:12px 14px;margin-bottom:16px'>
    <strong>📊 股票資訊</strong>
    <div class='row3' style='margin-top:10px'>
      <div class='field' style='margin-bottom:0'>
        <label>股號</label>
        <input id='stockCode' placeholder='如：0050' oninput='onStockInput()'>
      </div>
      <div class='field' style='margin-bottom:0'>
        <label>股名</label>
        <input id='stockName' placeholder='自動帶入'>
      </div>
      <div class='field' style='margin-bottom:0'>
        <label>張數</label>
        <input type='number' id='stockShares' placeholder='如：30' oninput='calcStockPreview()'>
      </div>
    </div>
    <div class='row3' style='margin-top:10px'>
      <div class='field' style='margin-bottom:0'>
        <label>即時股價</label>
        <div style='display:flex;gap:4px'>
          <input type='number' id='stockPrice' step='0.01' placeholder='自動帶入' style='flex:1' oninput='calcStockPreview()'>
          <button type='button' class='btn btn-sm btn-outline' onclick='fetchStockPrice()' id='fetchPriceBtn'>抓取</button>
        </div>
      </div>
      <div class='field' style='margin-bottom:0'>
        <label>市值（元）</label>
        <input id='stockMV' readonly style='background:#f8f8f8'>
      </div>
      <div class='field' style='margin-bottom:0'>
        <label>起息日</label>
        <input type='date' id='interestStartDate'>
      </div>
    </div>
  </div>
  <div style='background:#fff5f5;border:1px solid #f5b8b8;border-radius:6px;padding:12px 14px;margin-bottom:16px'>
    <strong>💰 借款資訊</strong>
    <div class='row3' style='margin-top:10px'>
      <div class='field' style='margin-bottom:0'>
        <label>借款金額（元）</label>
        <input type='number' id='s-principal' placeholder='如：3000000' oninput='calcStockPreview()'>
      </div>
      <div class='field' style='margin-bottom:0'>
        <label>借款利率（%）</label>
        <input type='number' id='s-rate' step='0.001' placeholder='如：2.500' oninput='calcStockPreview()'>
      </div>
      <div class='field' style='margin-bottom:0'>
        <label>起始日期</label>
        <input type='date' id='s-startDate'>
      </div>
    </div>
  </div>
  <div class='calc-box' id='stockCalcBox' style='display:none'>
    <div><span>日利息</span><span id='sc-daily'>—</span></div>
    <div><span>累計利息（自起息日）</span><span id='sc-interest'>—</span></div>
    <div><span>應償還金額</span><span id='sc-owed'>—</span></div>
    <div><span>維持率</span><span id='sc-mr'>—</span></div>
    <div class='total'><span>市值</span><span id='sc-mv2'>—</span></div>
  </div>
</div>

<div class='field'>
  <label style='display:flex;gap:6px;align-items:center'><input type='checkbox' id='forInvestment' style='width:auto'> 用於投資（累計利息計入股票投資淨利）</label>
</div>
<div class='field'>
  <label>備註</label>
  <textarea id='notes' rows='2' placeholder='選填'></textarea>
</div>
<div class='actions'>
  <button class='btn' onclick='submitForm()'>確認新增</button>
  <a href='/debt' class='btn btn-outline'>取消</a>
</div>
</div>

<script>
const isStock = () => document.getElementById('loanType').value === '股票質押';

function onTypeChange() {
  const type = document.getElementById('loanType').value;
  const isS = type === '股票質押';
  document.getElementById('regularFields').style.display = isS ? 'none' : '';
  document.getElementById('stockFields').style.display = isS ? '' : 'none';
  document.getElementById('graceFields').style.display = (type === '房貸' && !isS) ? '' : 'none';
  document.getElementById('forInvestment').checked = ['信貸', '股票質押', '其他'].includes(type);
  const nameEl = document.getElementById('name');
  const bankEl = document.getElementById('bank');
  nameEl.value = '';
  bankEl.value = '';
  if (isS) {
    nameEl.value = '元大質借';
    bankEl.value = '元大證金';
  }
}

function onRegularInput() {
  const P = parseFloat(document.getElementById('principal').value) || 0;
  const r = parseFloat(document.getElementById('rate').value) || 0;
  const N = parseInt(document.getElementById('totalMonths').value) || 0;
  const method = document.getElementById('repaymentMethod').value;
  const startDate = document.getElementById('startDate').value;
  const graceMo = parseInt(document.getElementById('gracePeriodMonths')?.value) || 0;

  if (P > 0 && r > 0 && N > 0) {
    document.getElementById('calcBox').style.display = '';
    const rMo = r / 100 / 12;

    // 月付金
    let mp = 0;
    const Nadjust = (document.getElementById('loanType').value === '房貸' && graceMo > 0) ? N - graceMo : N;
    if (method === '本息均攤' && rMo > 0) {
      mp = P * rMo * Math.pow(1+rMo, Nadjust) / (Math.pow(1+rMo, Nadjust) - 1);
    } else if (method === '本金均攤') {
      mp = P / Nadjust + P * rMo; // first payment (decreases over time)
    } else if (method === '只還利息') {
      mp = P * rMo;
    }
    document.getElementById('c-mp').textContent = mp > 0 ? Math.round(mp).toLocaleString() + ' 元' : '—';

    // 寬限期利息
    const graceRow = document.getElementById('c-grace-row');
    const graceInt = document.getElementById('c-grace-int');
    if (document.getElementById('loanType').value === '房貸' && graceMo > 0) {
      graceRow.style.display = '';
      graceInt.textContent = Math.round(P * rMo).toLocaleString() + ' 元/月';
    } else {
      graceRow.style.display = 'none';
    }

    // 計算目前餘額
    const balEl = document.getElementById('c-bal');
    if (startDate) {
      const elapsed = monthsDiff(startDate);
      let bal = P;
      if (elapsed > 0) {
        let n = elapsed, Neff = Nadjust;
        if (document.getElementById('loanType').value === '房貸' && graceMo > 0) {
          if (elapsed <= graceMo) { bal = P; }
          else { n = elapsed - graceMo; Neff = N - graceMo; }
        }
        n = Math.min(n, Neff);
        if (method === '本息均攤' && rMo > 0) {
          const pN = Math.pow(1+rMo, Neff), pn = Math.pow(1+rMo, n);
          bal = Math.max(0, P * (pN - pn) / (pN - 1));
        } else if (method === '本金均攤') {
          bal = Math.max(0, P * (Neff - n) / Neff);
        }
      }
      balEl.textContent = Math.round(bal).toLocaleString() + ' 元';
      balEl.dataset.computed = bal;
    } else {
      balEl.textContent = '（請填入起始日期）';
      balEl.dataset.computed = '';
    }

    const annualInt = P * r / 100;
    document.getElementById('c-annual-int').textContent = Math.round(annualInt).toLocaleString() + ' 元';
  } else {
    document.getElementById('calcBox').style.display = 'none';
  }

  // 自動填入預計結清日期
  const sd = document.getElementById('startDate').value;
  const nm = parseInt(document.getElementById('totalMonths').value) || 0;
  if (sd && nm > 0) {
    const ed = new Date(sd);
    ed.setMonth(ed.getMonth() + nm);
    document.getElementById('endDate').value = ed.toISOString().slice(0,10);
  }
}

function onGraceInput() {
  const months = parseInt(document.getElementById('gracePeriodMonths').value) || 0;
  const start = document.getElementById('startDate').value;
  if (start && months > 0) {
    const d = new Date(start);
    d.setMonth(d.getMonth() + months);
    document.getElementById('gracePeriodEndDate').value = d.toISOString().slice(0,10);
  }
  onRegularInput();
}

function calcMP() {
  const P = parseFloat(document.getElementById('principal').value) || 0;
  const r = parseFloat(document.getElementById('rate').value) || 0;
  const N = parseInt(document.getElementById('totalMonths').value) || 0;
  const method = document.getElementById('repaymentMethod').value;
  const graceMo = parseInt(document.getElementById('gracePeriodMonths')?.value) || 0;
  const Neff = (document.getElementById('loanType').value === '房貸' && graceMo > 0) ? N - graceMo : N;
  if (!P || !r || !Neff) { alert('請填入借款金額、利率、期數'); return; }
  const rMo = r / 100 / 12;
  let mp = 0;
  if (method === '本息均攤') mp = P * rMo * Math.pow(1+rMo,Neff) / (Math.pow(1+rMo,Neff)-1);
  else if (method === '本金均攤') mp = P / Neff + P * rMo;
  if (mp > 0) document.getElementById('monthlyPayment').value = Math.round(mp);
}

function fillBalance() {
  const computed = document.getElementById('c-bal').dataset.computed;
  if (computed) document.getElementById('balance').value = Math.round(parseFloat(computed));
  else alert('請先填入起始日期及借款資料');
}

function monthsDiff(from) {
  const f = new Date(from); const t = new Date();
  return (t.getFullYear()-f.getFullYear())*12+(t.getMonth()-f.getMonth());
}

// ── 股票質押計算 ────────────────────────────────────────────────────────
async function fetchStockPrice() {
  const code = document.getElementById('stockCode').value.trim();
  if (!code) { alert('請輸入股號'); return; }
  const btn = document.getElementById('fetchPriceBtn');
  btn.textContent = '抓取中…'; btn.disabled = true;
  try {
    const r = await fetch('/api/stocks/info?codes=' + code);
    const data = await r.json();
    if (data[code]) {
      if (data[code].name) document.getElementById('stockName').value = data[code].name;
      if (data[code].price) document.getElementById('stockPrice').value = data[code].price;
      calcStockPreview();
    } else { alert('查無此股票，請手動填入股名與股價'); }
  } catch(e) { alert('抓取失敗，請手動填入'); }
  btn.textContent = '抓取'; btn.disabled = false;
}

async function onStockInput() {
  const code = document.getElementById('stockCode').value.trim();
  if (code.length < 4) return;
  try {
    const r = await fetch('/api/stocks/info?codes=' + code);
    const data = await r.json();
    if (data[code]) {
      if (data[code].name) document.getElementById('stockName').value = data[code].name;
      if (data[code].price) document.getElementById('stockPrice').value = data[code].price;
      calcStockPreview();
    }
  } catch(e) {}
}

function calcStockPreview() {
  const P = parseFloat(document.getElementById('s-principal').value) || 0;
  const r = parseFloat(document.getElementById('s-rate').value) || 0;
  const shares = parseFloat(document.getElementById('stockShares').value) || 0;
  const price = parseFloat(document.getElementById('stockPrice').value) || 0;
  const startDate = document.getElementById('interestStartDate').value || document.getElementById('s-startDate').value;

  const mv = price * shares * 1000;
  document.getElementById('stockMV').value = mv > 0 ? Math.round(mv).toLocaleString() + ' 元' : '';

  if (P > 0 && r > 0) {
    document.getElementById('stockCalcBox').style.display = '';
    const dailyInt = P * r / 100 / 365;
    const days = startDate ? Math.max(0, Math.floor((new Date()-new Date(startDate))/86400000)) : 0;
    const interest = dailyInt * days;
    const owed = P + interest;
    const mratio = owed > 0 && mv > 0 ? mv / owed * 100 : 0;

    document.getElementById('sc-daily').textContent = dailyInt.toFixed(2) + ' 元/天';
    document.getElementById('sc-interest').textContent = Math.round(interest).toLocaleString() + ' 元';
    document.getElementById('sc-owed').textContent = Math.round(owed).toLocaleString() + ' 元';
    document.getElementById('sc-mv2').textContent = mv > 0 ? Math.round(mv).toLocaleString() + ' 元' : '—';
    if (mratio > 0) {
      const cls = mratio < 130 ? 'mr-danger' : mratio < 140 ? 'mr-warn' : 'mr-ok';
      document.getElementById('sc-mr').innerHTML = `<span class='${cls}'>${mratio.toFixed(1)}%${mratio<130?' ⚠️追繳':mratio<140?' ⚠️警戒':''}</span>`;
    } else {
      document.getElementById('sc-mr').textContent = '—';
    }
  } else {
    document.getElementById('stockCalcBox').style.display = 'none';
  }
}

// ── 送出 ───────────────────────────────────────────────────────────────
async function submitForm() {
  const type = document.getElementById('loanType').value;
  const isS = type === '股票質押';

  const gv = id => { const el = document.getElementById(id); return el ? el.value : ''; };
  const gn = id => parseFloat(gv(id)) || 0;
  const gi = id => parseInt(gv(id)) || 0;

  const principal = isS ? gn('s-principal') : gn('principal');
  const rate      = isS ? gn('s-rate')      : gn('rate');
  const startDate = isS ? gv('s-startDate') : gv('startDate');

  const req = {
    name: gv('name').trim(),
    bank: gv('bank').trim(),
    borrower: gv('borrower').trim() || '周俊佑',
    loanType: type,
    principal,
    rate,
    startDate,
    endDate: gv('endDate'),
    notes: gv('notes').trim(),
    repaymentMethod: isS ? '只還利息' : gv('repaymentMethod'),
    monthlyPayment: gn('monthlyPayment'),
    totalMonths: gi('totalMonths'),
    gracePeriodMonths: gi('gracePeriodMonths'),
    gracePeriodEndDate: gv('gracePeriodEndDate'),
    balance: gn('balance'),
    stockCode: isS ? gv('stockCode').trim() : '',
    stockName: isS ? gv('stockName').trim() : '',
    stockPrice: isS ? gn('stockPrice') : 0,
    stockShares: isS ? gi('stockShares') : 0,
    interestStartDate: isS ? (gv('interestStartDate') || startDate) : '',
    forInvestment: document.getElementById('forInvestment').checked
  };

  if (!req.name || !req.bank || req.principal <= 0) {
    showMsg('請填寫貸款名稱、銀行及借款金額', 'err'); return;
  }
  if (isS && !req.stockCode) { showMsg('請填寫股號', 'err'); return; }

  const r = await fetch('/api/debt', {method:'POST', headers:{'Content-Type':'application/json'}, body:JSON.stringify(req)});
  if (r.ok) { showMsg('✓ 已新增！', 'ok'); setTimeout(() => location.href='/debt', 1200); }
  else { const t = await r.text(); showMsg(t || '新增失敗', 'err'); }
}
function showMsg(m,t){document.getElementById('msg').innerHTML=`<div class='alert ${t}'>${m}</div>`;}

// 預設今天日期
const todayStr = new Date().toISOString().slice(0,10);
document.getElementById('interestStartDate').value = todayStr;
document.getElementById('s-startDate').value = todayStr;
</script>
<style>
.mr-ok{color:#080;font-weight:700}
.mr-warn{color:#d80;font-weight:700}
.mr-danger{color:#c00;font-weight:700}
</style>";

        ctx.Response.ContentType = "text/html; charset=utf-8";
        await ctx.Response.WriteAsync(SharedLayout.Page("新增貸款", "debt", "add", body));
    }

    // ── Edit page ─────────────────────────────────────────────────────────

    static async Task EditPage(string id, HttpContext ctx)
    {
        var loans = LoadLoans();
        var loan = loans.FirstOrDefault(l => l.Id == id);
        if (loan == null) { ctx.Response.StatusCode = 404; await ctx.Response.WriteAsync("貸款不存在"); return; }

        var loanJson = JsonSerializer.Serialize(loan, JsonOpts);

        var body = $@"
<div>
  <a href='/debt' style='color:#888;font-size:.88rem;text-decoration:none'>← 返回貸款列表</a>
  <h1 style='margin:4px 0 20px'>💳 編輯貸款</h1>
</div>
<div class='form-card' style='max-width:680px'>
<div id='msg'></div>

<div class='row2'>
  <div class='field'>
    <label>貸款類型</label>
    <select id='loanType' onchange='onTypeChange()'>
      <option value='房貸'>房貸</option>
      <option value='車貸'>車貸</option>
      <option value='信貸'>信貸</option>
      <option value='股票質押'>股票質押</option>
      <option value='其他'>其他</option>
    </select>
  </div>
  <div class='field'>
    <label>借款人</label>
    <input id='borrower' placeholder='借款人姓名'>
  </div>
</div>
<div class='row2'>
  <div class='field'>
    <label>貸款名稱</label>
    <input id='name' placeholder='如：自住房貸'>
  </div>
  <div class='field'>
    <label>銀行／機構</label>
    <input id='bank' placeholder='如：國泰世華銀行'>
  </div>
</div>

<div id='regularFields'>
  <div class='row3'>
    <div class='field'>
      <label>原始貸款金額（元）</label>
      <input type='number' id='principal' oninput='onRegularInput()'>
    </div>
    <div class='field'>
      <label>年利率（%）</label>
      <input type='number' id='rate' step='0.001' oninput='onRegularInput()'>
    </div>
    <div class='field'>
      <label>貸款總期數（月）</label>
      <input type='number' id='totalMonths' oninput='onRegularInput()'>
    </div>
  </div>
  <div class='row2'>
    <div class='field'>
      <label>還本方式</label>
      <select id='repaymentMethod' onchange='onRegularInput()'>
        <option value='本息均攤'>本息均攤</option>
        <option value='本金均攤'>本金均攤</option>
        <option value='只還利息'>只還利息</option>
        <option value='其他'>其他</option>
      </select>
    </div>
    <div class='field'>
      <label>每月還款金額（元）</label>
      <input type='number' id='monthlyPayment' placeholder='可留空自動計算'>
    </div>
  </div>

  <div id='graceFields' style='display:none'>
    <div style='background:#fff9e6;border:1px solid #e6d87a;border-radius:6px;padding:12px 14px;margin-bottom:16px'>
      <strong>🏠 房貸寬限期設定</strong>
      <div class='row2' style='margin-top:10px'>
        <div class='field' style='margin-bottom:0'>
          <label>寬限期月數</label>
          <input type='number' id='gracePeriodMonths' min='0' oninput='onGraceInput()'>
        </div>
        <div class='field' style='margin-bottom:0'>
          <label>寬限期結束日</label>
          <input type='date' id='gracePeriodEndDate'>
        </div>
      </div>
    </div>
  </div>

  <div class='row2'>
    <div class='field'>
      <label>起始日期</label>
      <input type='date' id='startDate' oninput='onRegularInput()'>
    </div>
    <div class='field'>
      <label>預計結清日期</label>
      <input type='date' id='endDate'>
    </div>
  </div>
  <div class='field'>
    <label>目前餘額（元）</label>
    <input type='number' id='balance'>
  </div>
</div>

<div id='stockFields' style='display:none'>
  <div style='background:#f0f4ff;border:1px solid #c0d0f0;border-radius:6px;padding:12px 14px;margin-bottom:16px'>
    <strong>📊 股票資訊</strong>
    <div class='row3' style='margin-top:10px'>
      <div class='field' style='margin-bottom:0'><label>股號</label><input id='stockCode'></div>
      <div class='field' style='margin-bottom:0'><label>股名</label><input id='stockName'></div>
      <div class='field' style='margin-bottom:0'><label>張數</label><input type='number' id='stockShares'></div>
    </div>
    <div class='row3' style='margin-top:10px'>
      <div class='field' style='margin-bottom:0'><label>股價</label><input type='number' id='stockPrice' step='0.01'></div>
      <div class='field' style='margin-bottom:0'><label>起息日</label><input type='date' id='interestStartDate'></div>
    </div>
  </div>
  <div style='background:#fff5f5;border:1px solid #f5b8b8;border-radius:6px;padding:12px 14px;margin-bottom:16px'>
    <strong>💰 借款資訊</strong>
    <div class='row3' style='margin-top:10px'>
      <div class='field' style='margin-bottom:0'><label>借款金額（元）</label><input type='number' id='s-principal'></div>
      <div class='field' style='margin-bottom:0'><label>借款利率（%）</label><input type='number' id='s-rate' step='0.001'></div>
      <div class='field' style='margin-bottom:0'><label>起始日期</label><input type='date' id='s-startDate'></div>
    </div>
  </div>
</div>

<div class='field'>
  <label style='display:flex;gap:6px;align-items:center'><input type='checkbox' id='forInvestment' style='width:auto'> 用於投資（累計利息計入股票投資淨利）</label>
</div>
<div class='field'>
  <label>備註</label>
  <textarea id='notes' rows='2'></textarea>
</div>
<div class='actions'>
  <button class='btn' onclick='submitForm()'>儲存修改</button>
  <a href='/debt' class='btn btn-outline'>取消</a>
</div>
</div>

<script>
const loan = {loanJson};
const isStock = () => document.getElementById('loanType').value === '股票質押';

function onTypeChange() {{
  const type = document.getElementById('loanType').value;
  const isS = type === '股票質押';
  document.getElementById('regularFields').style.display = isS ? 'none' : '';
  document.getElementById('stockFields').style.display = isS ? '' : 'none';
  document.getElementById('graceFields').style.display = (type === '房貸' && !isS) ? '' : 'none';
}}

function onRegularInput() {{
  const sd = document.getElementById('startDate').value;
  const nm = parseInt(document.getElementById('totalMonths').value) || 0;
  if (sd && nm > 0) {{
    const ed = new Date(sd); ed.setMonth(ed.getMonth() + nm);
    document.getElementById('endDate').value = ed.toISOString().slice(0,10);
  }}
}}

function onGraceInput() {{
  const months = parseInt(document.getElementById('gracePeriodMonths').value) || 0;
  const start = document.getElementById('startDate').value;
  if (start && months > 0) {{
    const d = new Date(start); d.setMonth(d.getMonth() + months);
    document.getElementById('gracePeriodEndDate').value = d.toISOString().slice(0,10);
  }}
}}

function populate() {{
  const sv = (id, v) => {{ const el = document.getElementById(id); if (el && v != null) el.value = v; }};
  sv('loanType', loan.loanType);
  onTypeChange();
  sv('borrower', loan.borrower);
  sv('name', loan.name);
  sv('bank', loan.bank);
  sv('notes', loan.notes);
  document.getElementById('forInvestment').checked = {(IsForInvestment(loan) ? "true" : "false")};
  if (loan.loanType !== '股票質押') {{
    sv('principal', loan.principal);
    sv('rate', loan.rate);
    sv('totalMonths', loan.totalMonths);
    sv('repaymentMethod', loan.repaymentMethod);
    sv('monthlyPayment', loan.monthlyPayment || '');
    sv('startDate', loan.startDate);
    sv('endDate', loan.endDate);
    sv('balance', loan.balance);
    sv('gracePeriodMonths', loan.gracePeriodMonths || '');
    sv('gracePeriodEndDate', loan.gracePeriodEndDate);
  }} else {{
    sv('stockCode', loan.stockCode);
    sv('stockName', loan.stockName);
    sv('stockShares', loan.stockShares);
    sv('stockPrice', loan.stockPrice);
    sv('interestStartDate', loan.interestStartDate);
    sv('s-principal', loan.principal);
    sv('s-rate', loan.rate);
    sv('s-startDate', loan.startDate);
  }}
}}

async function submitForm() {{
  const type = document.getElementById('loanType').value;
  const isS = type === '股票質押';
  const gv = id => {{ const el = document.getElementById(id); return el ? el.value : ''; }};
  const gn = id => parseFloat(gv(id)) || 0;
  const gi = id => parseInt(gv(id)) || 0;

  const req = {{
    name: gv('name').trim(),
    bank: gv('bank').trim(),
    borrower: gv('borrower').trim(),
    loanType: type,
    principal: isS ? gn('s-principal') : gn('principal'),
    rate: isS ? gn('s-rate') : gn('rate'),
    startDate: isS ? gv('s-startDate') : gv('startDate'),
    endDate: gv('endDate'),
    notes: gv('notes').trim(),
    repaymentMethod: isS ? '只還利息' : gv('repaymentMethod'),
    monthlyPayment: gn('monthlyPayment'),
    totalMonths: gi('totalMonths'),
    gracePeriodMonths: gi('gracePeriodMonths'),
    gracePeriodEndDate: gv('gracePeriodEndDate'),
    balance: gn('balance'),
    stockCode: isS ? gv('stockCode').trim() : '',
    stockName: isS ? gv('stockName').trim() : '',
    stockPrice: isS ? gn('stockPrice') : 0,
    stockShares: isS ? gi('stockShares') : 0,
    interestStartDate: isS ? (gv('interestStartDate') || gv('s-startDate')) : '',
    forInvestment: document.getElementById('forInvestment').checked
  }};

  if (!req.name || !req.bank || req.principal <= 0) {{
    showMsg('請填寫貸款名稱、銀行及借款金額', 'err'); return;
  }}

  const r = await fetch('/api/debt/{id}', {{method:'PUT', headers:{{'Content-Type':'application/json'}}, body:JSON.stringify(req)}});
  if (r.ok) {{ showMsg('✓ 已儲存！', 'ok'); setTimeout(() => location.href='/debt', 1200); }}
  else {{ const t = await r.text(); showMsg(t || '儲存失敗', 'err'); }}
}}

function showMsg(m,t){{document.getElementById('msg').innerHTML=`<div class='alert ${{t}}'>${{m}}</div>`;}}

populate();
</script>";

        ctx.Response.ContentType = "text/html; charset=utf-8";
        await ctx.Response.WriteAsync(SharedLayout.Page("編輯貸款", "debt", "list", body));
    }

    // ── API ───────────────────────────────────────────────────────────────

    static async Task<IResult> AddLoan(LoanRequest req)
    {
        if (string.IsNullOrWhiteSpace(req.Name) || string.IsNullOrWhiteSpace(req.Bank) || req.Principal <= 0)
            return Results.BadRequest("請填寫必要資料");

        var balance = req.Balance > 0 ? req.Balance : req.Principal;
        var loan = new Loan(
            Guid.NewGuid().ToString("N")[..8],
            req.Name, req.Bank, req.LoanType ?? "其他",
            req.Principal, balance, req.Rate,
            req.StartDate ?? "", req.EndDate ?? "", req.Notes ?? "",
            req.RepaymentMethod ?? "其他",
            req.MonthlyPayment, req.TotalMonths,
            req.GracePeriodMonths, req.GracePeriodEndDate ?? "",
            req.StockCode ?? "", req.StockName ?? "",
            req.StockPrice, req.StockShares,
            req.InterestStartDate ?? "",
            string.IsNullOrWhiteSpace(req.Borrower) ? "周俊佑" : req.Borrower,
            null, req.ForInvestment);

        var loans = LoadLoans();
        loans.Add(loan);
        SaveLoans(loans);
        return Results.Ok();
    }

    static async Task<IResult> UpdateLoan(string id, LoanRequest req)
    {
        if (string.IsNullOrWhiteSpace(req.Name) || string.IsNullOrWhiteSpace(req.Bank) || req.Principal <= 0)
            return Results.BadRequest("請填寫必要資料");

        var loans = LoadLoans();
        var idx = loans.FindIndex(l => l.Id == id);
        if (idx < 0) return Results.NotFound("貸款不存在");

        var existing = loans[idx];
        var balance = req.Balance > 0 ? req.Balance : req.Principal;
        loans[idx] = existing with
        {
            Name = req.Name,
            Bank = req.Bank,
            LoanType = req.LoanType ?? existing.LoanType,
            Principal = req.Principal,
            Balance = balance,
            Rate = req.Rate,
            StartDate = req.StartDate ?? "",
            EndDate = req.EndDate ?? "",
            Notes = req.Notes ?? "",
            RepaymentMethod = req.RepaymentMethod ?? existing.RepaymentMethod,
            MonthlyPayment = req.MonthlyPayment,
            TotalMonths = req.TotalMonths,
            GracePeriodMonths = req.GracePeriodMonths,
            GracePeriodEndDate = req.GracePeriodEndDate ?? "",
            StockCode = req.StockCode ?? "",
            StockName = req.StockName ?? "",
            StockPrice = req.StockPrice,
            StockShares = req.StockShares,
            InterestStartDate = req.InterestStartDate ?? "",
            Borrower = string.IsNullOrWhiteSpace(req.Borrower) ? existing.Borrower : req.Borrower,
            ForInvestment = req.ForInvestment ?? existing.ForInvestment
        };
        SaveLoans(loans);
        return Results.Ok();
    }

    static IResult DeleteLoan(string id)
    {
        var loans = LoadLoans();
        var target = loans.FirstOrDefault(l => l.Id == id);
        if (target == null) return Results.NotFound();
        loans.Remove(target);
        SaveLoans(loans);
        return Results.Ok();
    }

    static async Task<IResult> UpdateBalance(string id, BalanceUpdateRequest req)
    {
        var loans = LoadLoans();
        var idx = loans.FindIndex(l => l.Id == id);
        if (idx < 0) return Results.NotFound();
        loans[idx] = loans[idx] with { Balance = req.Balance };
        SaveLoans(loans);
        return Results.Ok();
    }

    static IResult UpdateRate(string id, RateUpdateRequest req)
    {
        if (req.Rate <= 0) return Results.BadRequest("利率必須大於 0");
        var loans = LoadLoans();
        var idx = loans.FindIndex(l => l.Id == id);
        if (idx < 0) return Results.NotFound();

        var loan = loans[idx];
        var effectiveDate = req.EffectiveDate ?? DateTime.Today.ToString("yyyy-MM-dd");
        var history = loan.RateHistory?.ToList() ?? [];

        if (history.Count == 0)
        {
            // 從起息日到生效日建立初始紀錄
            var originStart = !string.IsNullOrEmpty(loan.InterestStartDate)
                ? loan.InterestStartDate
                : loan.StartDate;
            if (!string.IsNullOrEmpty(originStart))
                history.Add(new RateEntry(loan.Rate, originStart, effectiveDate));
        }
        else
        {
            // 關閉最後一筆開放紀錄
            var last = history[^1];
            if (last.EndDate == null)
                history[^1] = last with { EndDate = effectiveDate };
        }

        history.Add(new RateEntry(req.Rate, effectiveDate, null));
        loans[idx] = loan with { Rate = req.Rate, RateHistory = history };
        SaveLoans(loans);
        return Results.Ok();
    }

    // 提前結清：只記錄結清日與金額，不動原始資料，累計利息由 AccruedInterest 截至結清日
    static IResult PayOff(string id, PayoffRequest req)
    {
        if (!DateTime.TryParse(req.Date, out var date)) return Results.BadRequest("請輸入結清日期");
        var loans = LoadLoans();
        var idx = loans.FindIndex(l => l.Id == id);
        if (idx < 0) return Results.NotFound();

        var loan = loans[idx];
        var start = !string.IsNullOrEmpty(loan.InterestStartDate) ? loan.InterestStartDate : loan.StartDate;
        if (DateTime.TryParse(start, out var sd) && date.Date < sd.Date)
            return Results.BadRequest("結清日期不可早於起始日");

        loans[idx] = loan with
        {
            PaidOffDate = date.ToString("yyyy-MM-dd"),
            PayoffAmount = req.Amount > 0 ? req.Amount : null,
            PayoffBalance = req.Balance > 0 ? Math.Round(req.Balance) : null
        };
        SaveLoans(loans);
        return Results.Ok();
    }

    static IResult CancelPayOff(string id)
    {
        var loans = LoadLoans();
        var idx = loans.FindIndex(l => l.Id == id);
        if (idx < 0) return Results.NotFound();
        loans[idx] = loans[idx] with { PaidOffDate = null, PayoffAmount = null, PayoffBalance = null };
        SaveLoans(loans);
        return Results.Ok();
    }

    static IResult GetLoans() => Results.Json(LoadLoans());

    // 投資用途貸款與股票質借的累計利息，供股票庫存頁計算投資淨利
    static IResult GetInvestmentInterest()
    {
        var today = DateTime.Today;
        var items = LoadLoans().Where(IsForInvestment)
            .Select(l => new { source = "貸款", name = l.Name, interest = Math.Round(AccruedInterest(l, today)) })
            .ToList();
        items.AddRange(PledgeModule.LoadPledges()
            .Select(p => new { source = "質借", name = $"{p.StockCode} {p.StockName}".Trim(), interest = Math.Round(PledgeModule.TotalInterest(p, today)) }));
        return Results.Json(new { total = items.Sum(i => i.interest), items });
    }

    // ── Interest helpers ──────────────────────────────────────────────────

    // 未勾選時：信貸、股票質押、其他預設為投資用途；房貸、車貸預設不是
    public static bool IsForInvestment(Loan l) =>
        l.ForInvestment ?? l.LoanType is "信貸" or "股票質押" or "其他";

    static decimal RateAt(Loan l, DateTime date)
    {
        var hist = l.RateHistory;
        if (hist == null || hist.Count == 0) return l.Rate;
        var rate = hist[0].Rate;
        foreach (var h in hist)
            if (DateTime.TryParse(h.StartDate, out var s) && s.Date <= date.Date) rate = h.Rate;
        return rate;
    }

    // 自起始日至 asOf 已產生的累計利息。
    // 股票質押：本金 × 各段利率 ÷ 365 × 天數（與列表頁一致）。
    // 一般貸款：以已過完整月份逐月模擬「當期餘額 × 當期月利率」，寬限期只付息，
    // 本息均攤每月依剩餘期數重算月付金（可反映利率變動），本金均攤每月攤還固定本金。
    // 結清實付 − 結清時計算金額；正值為違約金、手續費等額外成本，負值多半是估算誤差、不計入
    // 所得稅估算用：各筆房貸在某一年度（1/1～12/31）繳的利息（依還款方式逐月模擬，與銀行利息證明可能有小差異）
    public static IEnumerable<object> HomeLoanInterest(int year) => LoadLoans()
        .Where(l => l.LoanType == "房貸")
        .Select(l => new
        {
            id = l.Id, name = l.Name, bank = l.Bank, borrower = l.Borrower, paidOffDate = l.PaidOffDate,
            interest = Math.Round(Math.Max(0, InterestUntil(l, new DateTime(year, 12, 31)) - InterestUntil(l, new DateTime(year - 1, 12, 31)))),
        });

    public static decimal PayoffDiff(Loan l) =>
        l.PayoffAmount > 0 && l.PayoffBalance > 0 ? l.PayoffAmount.Value - l.PayoffBalance.Value : 0;

    // 累計利息＋（已過結清日時）結清額外費用
    public static decimal AccruedInterest(Loan l, DateTime asOf)
    {
        var interest = InterestUntil(l, asOf);
        if (DateTime.TryParse(l.PaidOffDate, out var paidOff) && paidOff.Date <= asOf.Date)
            interest += Math.Max(0, PayoffDiff(l));
        return interest;
    }

    // 已提前結清者，利息只算到結清日；結清前最後未滿一個月的部分按日計息。
    static decimal InterestUntil(Loan l, DateTime asOf)
    {
        var settled = DateTime.TryParse(l.PaidOffDate, out var paidOff);
        if (settled && paidOff.Date < asOf.Date) asOf = paidOff.Date;

        if (l.LoanType == "股票質押")
        {
            var hist = l.RateHistory;
            if (hist == null || hist.Count == 0)
            {
                var s = !string.IsNullOrEmpty(l.InterestStartDate) ? l.InterestStartDate : l.StartDate;
                if (!DateTime.TryParse(s, out var sd)) return 0;
                return l.Principal * l.Rate / 100m / 365m * Math.Max(0, (asOf.Date - sd.Date).Days);
            }
            decimal sum = 0;
            foreach (var h in hist)
            {
                if (!DateTime.TryParse(h.StartDate, out var hs)) continue;
                var he = h.EndDate != null && DateTime.TryParse(h.EndDate, out var e) && e < asOf ? e : asOf;
                sum += l.Principal * h.Rate / 100m / 365m * Math.Max(0, (he.Date - hs.Date).Days);
            }
            return sum;
        }

        if (!DateTime.TryParse(l.StartDate, out var start)) return 0;
        var elapsed = (asOf.Year - start.Year) * 12 + asOf.Month - start.Month;
        // 結清者只算完整月份，剩下的天數另外按日計息
        if (settled && elapsed > 0 && start.AddMonths(elapsed) > asOf) elapsed--;
        if (elapsed <= 0 && !settled) return 0;
        elapsed = Math.Max(0, elapsed);
        var N = l.TotalMonths;
        var partial = !settled || (N > 0 && elapsed >= N) ? 0 : Math.Max(0, (asOf.Date - start.AddMonths(elapsed).Date).Days);
        if (N > 0) elapsed = Math.Min(elapsed, N);
        var grace = l.LoanType == "房貸" ? l.GracePeriodMonths : 0;
        var method = l.RepaymentMethod ?? "";
        var amortizes = N > 0 && (method == "本息均攤" || method == "本金均攤");

        decimal bal = amortizes ? l.Principal : (l.Balance > 0 ? l.Balance : l.Principal);
        decimal total = 0;
        for (var m = 0; m < elapsed && bal > 0; m++)
        {
            var rm = (double)RateAt(l, start.AddMonths(m)) / 100 / 12;
            var interest = bal * (decimal)rm;
            total += interest;
            if (!amortizes || m < grace) continue;

            decimal principalPart;
            if (method == "本息均攤")
            {
                var remaining = N - m;
                var pay = rm < 1e-9
                    ? (double)bal / remaining
                    : (double)bal * rm * Math.Pow(1 + rm, remaining) / (Math.Pow(1 + rm, remaining) - 1);
                principalPart = (decimal)pay - interest;
            }
            else principalPart = l.Principal / Math.Max(1, N - grace);
            bal = Math.Max(0, bal - principalPart);
        }
        if (partial > 0 && bal > 0)
            total += bal * RateAt(l, asOf) / 100m / 365m * partial;
        return total;
    }

    // ── Data helpers ──────────────────────────────────────────────────────

    static List<Loan> LoadLoans()
    {
        if (!File.Exists(DebtsFile)) return [];
        return JsonSerializer.Deserialize<List<Loan>>(File.ReadAllText(DebtsFile), JsonOpts) ?? [];
    }

    static void SaveLoans(List<Loan> loans) =>
        File.WriteAllText(DebtsFile, JsonSerializer.Serialize(loans, JsonOpts));
}

// ── Models ────────────────────────────────────────────────────────────────────

public record Loan(
    [property: JsonPropertyName("id")] string Id,
    [property: JsonPropertyName("name")] string Name,
    [property: JsonPropertyName("bank")] string Bank,
    [property: JsonPropertyName("loanType")] string LoanType,
    [property: JsonPropertyName("principal")] decimal Principal,
    [property: JsonPropertyName("balance")] decimal Balance,
    [property: JsonPropertyName("rate")] decimal Rate,
    [property: JsonPropertyName("startDate")] string StartDate,
    [property: JsonPropertyName("endDate")] string EndDate,
    [property: JsonPropertyName("notes")] string Notes,
    [property: JsonPropertyName("repaymentMethod")] string RepaymentMethod,
    [property: JsonPropertyName("monthlyPayment")] decimal MonthlyPayment,
    [property: JsonPropertyName("totalMonths")] int TotalMonths,
    [property: JsonPropertyName("gracePeriodMonths")] int GracePeriodMonths,
    [property: JsonPropertyName("gracePeriodEndDate")] string GracePeriodEndDate,
    [property: JsonPropertyName("stockCode")] string StockCode,
    [property: JsonPropertyName("stockName")] string StockName,
    [property: JsonPropertyName("stockPrice")] decimal StockPrice,
    [property: JsonPropertyName("stockShares")] long StockShares,
    [property: JsonPropertyName("interestStartDate")] string InterestStartDate,
    [property: JsonPropertyName("borrower")] string Borrower = "周俊佑",
    [property: JsonPropertyName("rateHistory")] List<RateEntry>? RateHistory = null,
    // 是否為投資用途（利息計入股票投資淨利）；null 時依貸款類型預設，見 DebtModule.IsForInvestment
    [property: JsonPropertyName("forInvestment")] bool? ForInvestment = null,
    // 提前結清日（yyyy-MM-dd）；有值時餘額視為 0，累計利息只算到這天為止
    [property: JsonPropertyName("paidOffDate")] string? PaidOffDate = null,
    [property: JsonPropertyName("payoffAmount")] decimal? PayoffAmount = null,
    // 結清當下系統算出的應還金額；實付高於此值的差額視為結清費用計入累計利息
    [property: JsonPropertyName("payoffBalance")] decimal? PayoffBalance = null);

public record RateEntry(
    [property: JsonPropertyName("rate")] decimal Rate,
    [property: JsonPropertyName("startDate")] string StartDate,
    [property: JsonPropertyName("endDate")] string? EndDate);

public record LoanRequest(
    string Name, string Bank, string? LoanType,
    decimal Principal, decimal Balance, decimal Rate,
    string? StartDate, string? EndDate, string? Notes,
    string? RepaymentMethod, decimal MonthlyPayment, int TotalMonths,
    int GracePeriodMonths, string? GracePeriodEndDate,
    string? StockCode, string? StockName, decimal StockPrice,
    long StockShares, string? InterestStartDate, string? Borrower, bool? ForInvestment = null);

public record BalanceUpdateRequest(decimal Balance);
public record RateUpdateRequest(decimal Rate, string? EffectiveDate);
public record PayoffRequest(string? Date, decimal Amount, decimal Balance);
