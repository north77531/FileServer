using System.Text.Json;

// 證金 App「申請紀錄」還款截圖匯入：
// 卡片式中文版面（日期、股號、現金還款、還款本金、償還利息、預計退還／保留於證金張數），
// 在瀏覽器內以 tesseract.js 中文模型（chi_tra）辨識並解析成欄位（不呼叫任何外部 AI API），
// 這裡負責與現有質借比對產生預覽，使用者確認（可修正辨識結果）後才寫入。
public static class PledgeAppRepayImport
{
    static readonly JsonSerializerOptions WebJson = new(JsonSerializerDefaults.Web);

    public static void MapRoutes(WebApplication app)
    {
        app.MapPost("/api/stocks/pledge/app-repay/preview", Preview);
        app.MapPost("/api/stocks/pledge/app-repay/apply", Apply);
    }

    // ── 1. 瀏覽器辨識出的還款紀錄 → 比對預覽 ─────────────────────────────

    public record ExtractedItem(string Date, string StockCode, string StockName, string RepayType, decimal Rate,
        decimal Principal, decimal Interest, int ReturnedShares, int RetainedShares);
    public record PreviewRequest(List<ExtractedItem> Items);

    static IResult Preview(PreviewRequest req) =>
        Results.Json(new { items = BuildPreview(req.Items ?? [], PledgeModule.LoadPledges()) }, WebJson);

    public record Candidate(string Id, string LoanDate, int Shares, decimal Principal, decimal ExpectedInterest);

    // status：match 對到未結清質借｜already 已登錄過｜nomatch 找不到可對應的質借
    public record PreviewItem(
        string Date, string StockCode, string StockName, string RepayType, decimal Principal, decimal Interest,
        int ReturnedShares, int RetainedShares, string Status, string? PledgeId, List<Candidate> Candidates,
        string? RetainTargetId, List<Candidate> RetainTargets);

    static List<PreviewItem> BuildPreview(List<ExtractedItem> raw, List<PledgeLoan> pledges)
    {
        var today = DateTime.UtcNow.AddHours(8).Date;
        var items = raw
            .Select(x => x with { StockCode = x.StockCode.Trim(), StockName = x.StockName.Replace(" ", "").Trim() })
            .ToList();
        var taken = new HashSet<string>();
        var result = new List<PreviewItem>();

        foreach (var x in items)
        {
            var date = ResolveDate(x.Date, today);
            var sameCode = pledges.Where(p => p.StockCode == x.StockCode).ToList();
            var name = sameCode.Select(p => p.StockName).FirstOrDefault(n => !string.IsNullOrEmpty(n)) ?? x.StockName;

            // 同一天、同金額的還款事件已存在 → 已登錄過
            var already = date == null ? null : sameCode.FirstOrDefault(p => !taken.Contains(p.Id) &&
                (p.Events ?? []).Any(e => e.Date == date && e.Amount == x.Principal && e.Type.Contains("還款")));
            if (already != null)
            {
                taken.Add(already.Id);
                result.Add(new PreviewItem(date ?? x.Date, x.StockCode, name, x.RepayType, x.Principal, x.Interest,
                    x.ReturnedShares, x.RetainedShares, "already", already.Id, [], null, []));
                continue;
            }

            var asOf = date != null ? DateTime.Parse(date) : today;
            var candidates = sameCode
                .Where(p => p.ClosedDate == null && p.Principal >= x.Principal && (date == null || string.CompareOrdinal(date, p.InterestSince) >= 0))
                .Select(p => new Candidate(p.Id, LoanDate(p), p.Shares, p.Principal,
                    Math.Round(p.Principal == x.Principal ? PledgeModule.TotalInterest(p, asOf) : PledgeModule.TotalInterest(p, asOf) * x.Principal / p.Principal)))
                .OrderByDescending(c => c.Principal == x.Principal)
                .ThenBy(c => x.Interest < 0 ? 0 : Math.Abs(c.ExpectedInterest - x.Interest))
                .ThenBy(c => c.LoanDate)
                .ToList();
            var chosen = candidates.FirstOrDefault(c => !taken.Contains(c.Id));
            if (chosen != null) taken.Add(chosen.Id);
            result.Add(new PreviewItem(date ?? x.Date, x.StockCode, name, x.RepayType, x.Principal, x.Interest,
                x.ReturnedShares, x.RetainedShares, chosen != null && date != null ? "match" : "nomatch", chosen?.Id, candidates, null, []));
        }

        // 保留於證金的張數：預設加到同股票、本批沒有要結清的未結清質借中本金最大的一筆
        var closing = result.Where(r => r.Status == "match").Select(r => r.PledgeId).ToHashSet();
        for (var k = 0; k < result.Count; k++)
        {
            var r = result[k];
            if (r.Status != "match" || r.RetainedShares <= 0) continue;
            var targets = pledges
                .Where(p => p.StockCode == r.StockCode && p.ClosedDate == null && !closing.Contains(p.Id))
                .OrderByDescending(p => p.Principal).ThenBy(LoanDate)
                .Select(p => new Candidate(p.Id, LoanDate(p), p.Shares, p.Principal, 0))
                .ToList();
            result[k] = r with { RetainTargets = targets, RetainTargetId = targets.FirstOrDefault()?.Id };
        }
        return result;
    }

    // 卡片只有月/日：取今年，若晚於今天則視為去年
    static string? ResolveDate(string mmdd, DateTime today)
    {
        var m = System.Text.RegularExpressions.Regex.Match(mmdd ?? "", @"(\d{1,2})\s*/\s*(\d{1,2})");
        if (!m.Success) return null;
        try
        {
            var d = new DateTime(today.Year, int.Parse(m.Groups[1].Value), int.Parse(m.Groups[2].Value));
            if (d > today) d = d.AddYears(-1);
            return d.ToString("yyyy-MM-dd");
        }
        catch (ArgumentOutOfRangeException) { return null; }
    }

    static string LoanDate(PledgeLoan p) => p.LoanDate ?? p.Events?.FirstOrDefault()?.Date ?? p.InterestSince;

    // ── 2. 套用勾選的項目 ─────────────────────────────────────────────────

    public record ApplyItem(string PledgeId, string Date, string RepayType, decimal Principal, decimal Interest,
        int ReturnedShares, int RetainedShares, string? RetainTargetId);
    public record ApplyRequest(List<ApplyItem> Items);

    static IResult Apply(ApplyRequest req)
    {
        var pledges = PledgeModule.LoadPledges();
        var applied = 0;
        foreach (var it in req.Items ?? [])
        {
            var idx = pledges.FindIndex(p => p.Id == it.PledgeId);
            if (idx < 0) return Results.BadRequest($"找不到質借紀錄 {it.PledgeId}");
            var p = pledges[idx];
            if (p.ClosedDate != null) return Results.BadRequest($"{p.StockCode}（{LoanDate(p)} 借款）已結清");
            if (!DateTime.TryParse(it.Date, out var date)) return Results.BadRequest($"還款日期錯誤：{it.Date}");
            if (date.Date < DateTime.Parse(p.InterestSince).Date) return Results.BadRequest($"{p.StockCode}（{LoanDate(p)} 借款）還款日早於目前起息（結算）日");
            if (it.Principal <= 0 || it.Principal > p.Principal) return Results.BadRequest($"{p.StockCode}（{LoanDate(p)} 借款）還款本金不合理");

            var full = it.Principal >= p.Principal;
            // 全額還款以 App 上的實際償還利息為準；部分還款依系統利率結算
            var settled = full && it.Interest >= 0
                ? it.Interest - p.AccumulatedInterest
                : PledgeModule.SettleInterest(p, date);
            var newPrincipal = p.Principal - it.Principal;
            var sell = it.RepayType.Contains("賣出");
            var released = !full && it.ReturnedShares > 0 ? Math.Min(it.ReturnedShares, p.Shares) : 0;

            var events = (p.Events ?? []).ToList();
            events.Add(new PledgeEvent(it.Date, sell ? "賣出還款" : "現金還款", null, it.Principal,
                sell && released > 0 ? released : null, settled, newPrincipal));
            pledges[idx] = p with
            {
                Principal = newPrincipal,
                Shares = p.Shares - released,
                InterestSince = it.Date,
                AccumulatedInterest = p.AccumulatedInterest + settled,
                Events = events,
                ClosedDate = newPrincipal <= 0 ? it.Date : null,
                Notes = AppendNote(p.Notes, $"{it.Date} 由 App 還款截圖匯入" +
                    (it.RetainedShares > 0 ? $"，保留於證金 {it.RetainedShares} 張" : "")),
            };

            if (it.RetainedShares > 0 && !string.IsNullOrEmpty(it.RetainTargetId))
            {
                var t = pledges.FindIndex(x => x.Id == it.RetainTargetId);
                if (t < 0 || pledges[t].ClosedDate != null || t == idx) return Results.BadRequest("保留張數要加入的質借不存在或已結清");
                pledges[t] = pledges[t] with
                {
                    Shares = pledges[t].Shares + it.RetainedShares,
                    Notes = AppendNote(pledges[t].Notes, $"{it.Date} 加入保留於證金 {it.RetainedShares} 張（原 {LoanDate(p)} 借款{(full ? "還款結清" : "部分還款")}）"),
                };
            }
            applied++;
        }
        PledgeModule.SavePledges(pledges);
        return Results.Json(new { applied }, WebJson);
    }

    static string AppendNote(string? notes, string add) => string.IsNullOrEmpty(notes) ? add : notes + "；" + add;

    // ── 前端腳本（插入質借頁）────────────────────────────────────────────
    public const string Js = """
// ── 證金 App「申請紀錄」還款截圖（卡片式中文版面）──────────────────────────
// 在瀏覽器內用 tesseract.js 中文模型（chi_tra，約 2.4MB，第一次下載後快取）辨識，不呼叫外部 AI API
let chiWorker = null;
async function getChiWorker() {
  await loadScript(TESSERACT);
  if (!chiWorker) {
    chiWorker = await Tesseract.createWorker('chi_tra+eng', 1, {
      logger: m => { if (m.status === 'recognizing text') ocrProgress(m.progress); }
    });
    // 單一文字區塊：「標籤……數值」才會在同一行
    await chiWorker.setParameters({ tessedit_pageseg_mode: '6', preserve_interword_spaces: '1' });
  }
  return chiWorker;
}

// OCR 常把標籤讀錯字（二款本金、價還利息、億款利率）、$ 讀成 S、日期的「日」讀漏，
// 所以標籤用寬鬆關鍵字判斷，數值取該行最後一個數字
function parseAppRepayText(text) {
  const cards = [];
  let cur = null, pendingDay = false;
  const lastNum = s => { const m = s.match(/\d[\d,]*/g); return m ? +m[m.length - 1].replace(/,/g, '') : null; };
  const month = s => {
    const d = s.replace(/[iIl|!]/g, '1').replace(/\D/g, '');
    if (!d) return null;
    // 12 常被讀成 42、142、i2：兩位數不合理時把十位數當成 1
    return [d.slice(-2), '1' + d.slice(-1), d.slice(-1)].map(Number).find(v => v >= 1 && v <= 12) ?? null;
  };
  for (const raw of text.split('\n')) {
    const line = raw.trim();
    if (!line) continue;
    // 卡片標題：[月/] 股號 股名 擔保N張
    const head = line.match(/(?:^|\s)(\d{4,6}[A-Z]?)\s+([\u4e00-\u9fff][^擔]*?)\s*(?:擔保\s*(\d+)\s*張|$)/);
    if (head && !/本金|利息|利率|張數|銀行/.test(line)) {
      const before = line.slice(0, line.indexOf(head[1]));
      const mm = before.match(/([\diIl|!]{1,3})\s*\/\s*(\d{1,2})?\s*$/);
      cur = { month: mm ? month(mm[1]) : null, day: mm && mm[2] ? +mm[2] : null, stockCode: head[1],
              stockName: head[2].replace(/\s+/g, ''), repayType: '', amount: 0, rate: 0, principal: 0,
              interest: -1, returnedShares: -1, retainedShares: -1 };
      cards.push(cur); pendingDay = cur.day == null; continue;
    }
    if (!cur) continue;
    if (pendingDay) {
      pendingDay = false;
      const dm = line.match(/^(\d{1,2})(?:\s|$)/);
      if (dm && +dm[1] >= 1 && +dm[1] <= 31) { cur.day = +dm[1]; if (line.length <= 3) continue; }
    }
    if (/交割|銀行|分行/.test(line) || /^[\d\s\/|.,-]{8,}$/.test(line)) continue;  // 交割帳號
    if (/%/.test(line) || /利率|款利|率/.test(line)) { const m = line.match(/(\d+\.\d+)/); if (m) cur.rate = +m[1]; continue; }
    if (/退還|總張/.test(line)) { cur.returnedShares = lastNum(line) ?? -1; continue; }
    if (/保留|證金|留於/.test(line)) { cur.retainedShares = lastNum(line) ?? -1; continue; }
    if (/利息|還利|息/.test(line)) { cur.interest = lastNum(line) ?? -1; continue; }
    if (/本金|款本/.test(line)) { cur.principal = lastNum(line) || 0; continue; }
    const tm = line.match(/(現金|賣出|[\u4e00-\u9fff]{0,2})還款/);
    if (tm && !cur.repayType) { cur.repayType = /賣出/.test(line) ? '賣出還款' : '現金還款'; cur.amount = lastNum(line.slice(tm.index)) || 0; }
  }
  return cards.filter(c => (c.principal || c.amount) > 0)
    .map(c => ({ ...c, principal: c.principal || c.amount, repayType: c.repayType || '現金還款' }));
}

// 多張截圖合併：重疊的卡片只留一次；日期讀不完整時借用同批其他卡片的日期並提示
function finalizeAppCards(cards) {
  const seen = new Set(), out = [], problems = [];
  for (const c of cards) {
    const key = [c.stockCode, c.principal, c.interest].join('|');
    if (seen.has(key)) continue;
    seen.add(key); out.push(c);
  }
  const known = out.find(c => c.month && c.day);
  out.forEach((c, i) => {
    if (!(c.month && c.day) && known) {
      c.month = c.month || known.month; c.day = c.day || known.day;
      problems.push(`第 ${i + 1} 筆日期讀不完整，暫用 ${c.month}/${c.day}，請確認`);
    }
    c.date = c.month && c.day ? `${String(c.month).padStart(2, '0')}/${String(c.day).padStart(2, '0')}` : '';
    if (!c.date) problems.push(`第 ${i + 1} 筆讀不到日期，請手動填入（月/日）`);
    if (c.interest < 0) problems.push(`第 ${i + 1} 筆讀不到償還利息，請手動填入`);
    if (c.returnedShares < 0 || c.retainedShares < 0) problems.push(`第 ${i + 1} 筆讀不到退還／保留張數，請手動填入`);
  });
  return { cards: out, problems };
}

// 讀不到月對帳單表格的截圖，改試 App 還款卡片；有讀到卡片就接手顯示預覽，回傳 true
// 中文模型在放大過頭（對帳單用的 5000px）時反而讀錯，另外以 1～2 倍、長邊不超過 3000px 重繪
async function appRepayCanvas(file) {
  const img = await createImageBitmap(file);
  const k = Math.max(1, Math.min(2, 3000 / Math.max(img.width, img.height)));
  const c = document.createElement('canvas');
  c.width = Math.round(img.width * k); c.height = Math.round(img.height * k);
  const ctx = c.getContext('2d');
  ctx.fillStyle = '#fff'; ctx.fillRect(0, 0, c.width, c.height);
  ctx.imageSmoothingQuality = 'high';
  ctx.drawImage(img, 0, 0, c.width, c.height);
  return c;
}

async function tryAppRepay(files) {
  impStatus('看起來不是月對帳單，改用中文模型辨識 App 還款截圖（第一次需下載模型）…');
  const pages = [];
  for (const f of files) pages.push(await appRepayCanvas(f));
  const worker = await getChiWorker();
  const all = [], images = [];
  for (let p = 0; p < pages.length; p++) {
    ocrProgress = v => impStatus(`辨識 App 還款截圖 ${p + 1}/${pages.length}：${Math.round(v * 100)}%`);
    const { data } = await worker.recognize(pages[p]);
    const cards = parseAppRepayText(data.text);
    all.push(...cards);
    if (cards.length) images.push(pages[p].toDataURL('image/jpeg', 0.6));
  }
  impStatus('');
  if (!all.length) return false;
  const { cards, problems } = finalizeAppCards(all);
  appRepayEdits = cards.map(c => ({ date: c.date, stockCode: c.stockCode, stockName: c.stockName, repayType: c.repayType,
    rate: c.rate, principal: c.principal, interest: c.interest, returnedShares: c.returnedShares, retainedShares: c.retainedShares }));
  appRepayProblems = problems;
  appRepayImages = images;
  appRepayItems = [];
  await refreshAppRepay();
  return true;
}

let appRepayEdits = [], appRepayItems = [], appRepayProblems = [], appRepayImages = [], appRepayTimer = null;

async function refreshAppRepay() {
  const r = await fetch('/api/stocks/pledge/app-repay/preview', {
    method: 'POST', headers: {'Content-Type': 'application/json'}, body: JSON.stringify({ items: appRepayEdits })
  });
  if (!r.ok) { document.getElementById('imp-result').innerHTML = `<div class='alert err'>產生預覽失敗</div>`; return; }
  const prev = appRepayItems;
  appRepayItems = (await r.json()).items;
  // 修正辨識結果後重新比對：保留使用者原本選的對應質借／保留張數去處
  appRepayItems.forEach((it, i) => {
    const old = prev[i];
    if (!old) return;
    if (it.status === 'match' && it.candidates.some(c => c.id === old.pledgeId)) it.pledgeId = old.pledgeId;
    if (it.retainTargets.some(c => c.id === old.retainTargetId) || old.retainTargetId === null) it.retainTargetId = old.retainTargetId;
  });
  renderAppRepay();
}

function onAppRepayEdit(el) {
  const i = +el.dataset.i, k = el.dataset.k, v = el.value.trim();
  appRepayEdits[i][k] = ['date', 'stockCode'].includes(k) ? v : (v === '' ? -1 : (parseInt(v.replace(/,/g, '')) || 0));
  appRepayProblems = appRepayProblems.filter(p => !p.startsWith(`第 ${i + 1} 筆`));
  clearTimeout(appRepayTimer);
  appRepayTimer = setTimeout(refreshAppRepay, 500);
}

function renderAppRepay() {
  const statusLbl = { match: ['還款', '#c60'], already: ['已登錄過', '#aaa'], nomatch: ['找不到對應質借', '#c00'] };
  const opt = (c, sel) => `<option value='${c.id}' ${c.id === sel ? 'selected' : ''}>${esc(c.loanDate)} 借款｜${fmt(c.principal)} 元｜${c.shares} 張</option>`;
  const inp = (i, k, w) => {
    const v = appRepayEdits[i][k];
    return `<input data-i='${i}' data-k='${k}' value='${esc(typeof v === 'number' && v < 0 ? '' : v)}' style='width:${w}px;padding:2px 4px;font-size:.8rem;text-align:right' oninput='onAppRepayEdit(this)'>`;
  };
  let html = `<div style='margin:12px 0 6px'>辨識到 <strong>${appRepayItems.length}</strong> 筆 App 還款申請紀錄（數字欄可直接修正）。請確認對應的質借後勾選寫入。</div>`;
  if (appRepayProblems.length) html += `<div class='alert err' style='font-size:.85rem'>${appRepayProblems.map(esc).join('<br>')}</div>`;
  html += `<div style='display:flex;gap:16px;flex-wrap:wrap;align-items:flex-start'><div class='table-wrap' style='flex:1 1 600px;min-width:0'><table class='hist-table'><thead><tr><th></th><th>還款日(月/日)</th><th>股號</th><th>類型</th>
  <th class='num'>還款本金</th><th class='num'>償還利息</th><th class='num'>系統估算利息</th><th>對應質借</th><th>退還張數</th><th>保留於證金</th><th>保留張數加到</th><th>狀態</th></tr></thead><tbody>`;
  appRepayItems.forEach((it, i) => {
    const ok = it.status === 'match';
    const cand = it.candidates.find(c => c.id === it.pledgeId);
    const partial = cand && it.principal < cand.principal;
    const exp = cand ? cand.expectedInterest : null;
    const diff = exp != null && it.interest >= 0 && Math.abs(exp - it.interest) > 2;
    const [lbl, color] = statusLbl[it.status] || [it.status, '#888'];
    html += `<tr>
      <td><input type='checkbox' data-ar='${i}' ${ok ? 'checked' : 'disabled'}></td>
      <td>${inp(i, 'date', 56)}</td><td style='white-space:nowrap'>${inp(i, 'stockCode', 56)}<div style='font-size:.75rem;color:#888'>${esc(it.stockName)}</div></td><td style='white-space:nowrap'>${esc(it.repayType)}</td>
      <td class='num'>${inp(i, 'principal', 90)}</td><td class='num'>${inp(i, 'interest', 70)}</td>
      <td class='num' style='${diff ? 'color:#c00;font-weight:600' : ''}'>${exp != null ? fmt(exp) : '—'}</td>
      <td>${ok ? `<select onchange='appRepayItems[${i}].pledgeId=this.value;renderAppRepay()' style='font-size:.8rem'>${it.candidates.map(c => opt(c, it.pledgeId)).join('')}</select>${partial ? `<div style='font-size:.75rem;color:#c60'>部分還款，剩 ${fmt(cand.principal - it.principal)} 元</div>` : ''}` : '—'}</td>
      <td>${inp(i, 'returnedShares', 40)}</td><td>${inp(i, 'retainedShares', 40)}</td>
      <td>${ok && it.retainedShares > 0 ? (it.retainTargets.length
          ? `<select onchange='appRepayItems[${i}].retainTargetId=this.value||null' style='font-size:.8rem'><option value=''>不加（只記錄）</option>${it.retainTargets.filter(c => c.id !== it.pledgeId).map(c => opt(c, it.retainTargetId)).join('')}</select>`
          : '<span style="font-size:.8rem;color:#888">沒有其他未結清質借</span>') : '—'}</td>
      <td style='color:${color}'>${lbl}</td></tr>`;
  });
  html += `</tbody></table></div>`;
  if (appRepayImages.length)
    html += `<div style='flex:0 0 260px;max-height:520px;overflow:auto;border:1px solid #ddd'>${appRepayImages.map(u => `<img src='${u}' style='width:100%;display:block'>`).join('')}</div>`;
  html += `</div>
  <p style='font-size:.78rem;color:#999;margin:6px 0'>全額還款以 App 上的償還利息為準結清；部分還款依系統利率結算利息並扣減本金、張數。「系統估算利息」與 App 差超過 2 元時標紅，請確認是否對應錯質借或辨識錯字。保留於證金的張數會加到所選的未結清質借（以整戶維持率計算）。</p>
  <button class='btn btn-sm' onclick='applyAppRepay()'>寫入勾選的還款</button>`;
  document.getElementById('imp-raw').innerHTML = '';
  document.getElementById('imp-result').innerHTML = html;
}

async function applyAppRepay() {
  const picked = [...document.querySelectorAll('input[data-ar]:checked')].map(el => appRepayItems[+el.dataset.ar]);
  if (!picked.length) { showMsg('請勾選要寫入的還款', 'err'); return; }
  const ids = picked.map(it => it.pledgeId);
  if (new Set(ids).size !== ids.length) { showMsg('有兩筆還款對應到同一筆質借，請調整', 'err'); return; }
  const r = await fetch('/api/stocks/pledge/app-repay/apply', {
    method: 'POST', headers: {'Content-Type': 'application/json'},
    body: JSON.stringify({ items: picked.map(it => ({ pledgeId: it.pledgeId, date: it.date, repayType: it.repayType,
      principal: it.principal, interest: it.interest, returnedShares: it.returnedShares, retainedShares: it.retainedShares,
      retainTargetId: it.retainedShares > 0 ? it.retainTargetId : null })) })
  });
  if (r.ok) location.reload(); else showMsg(await r.text() || '寫入失敗', 'err');
}
""";
}
