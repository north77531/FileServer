using System.Text.Json;
using Anthropic;
using Anthropic.Models.Beta.Messages;

// 證金 App「申請紀錄」還款截圖匯入：
// 卡片式中文版面（日期、股號、現金還款、還款本金、償還利息、預計退還／保留於證金張數），
// tesseract 英文模型讀不準，改由伺服器呼叫 Claude 讀圖輸出 JSON，再與現有質借比對產生預覽，
// 使用者勾選確認後才寫入。API 金鑰來自環境變數 ANTHROPIC_API_KEY（同 WhyKidsModule）。
public static class PledgeAppRepayImport
{
    const string ModelId = "claude-opus-5-5";
    const int MaxImages = 10;
    static readonly JsonSerializerOptions WebJson = new(JsonSerializerDefaults.Web);
    static AnthropicClient? _client;

    public static void MapRoutes(WebApplication app)
    {
        app.MapPost("/api/stocks/pledge/app-repay/parse", Parse);
        app.MapPost("/api/stocks/pledge/app-repay/apply", Apply);
    }

    // ── 1. 截圖 → 還款紀錄（Claude 讀圖）→ 比對預覽 ─────────────────────────

    const string Prompt = """
        這些是台灣證券金融公司 App「申請紀錄」頁面的截圖，可能有多張、內容可能重疊。
        每張卡片是一筆還款申請，內容包含：左側日期（月/日，例如 12/17）、股號與股名（例如 0050 元大台灣50）、
        還款類型（例如 現金還款、賣出還款）、右上「擔保N張」、金額，以及展開後的明細：
        借款利率、還款本金、償還利息、交割銀行、預計退還總張數、保留於證金張數。

        請逐張卡片抽出資料：
        - date：卡片上的「月/日」，格式 MM/DD
        - stockCode：股號（例如 0050、00878、2892），stockName：股名，去掉字間空白
        - repayType：卡片上的還款類型原文
        - rate：借款利率（百分比數字，例如 3.92）
        - principal：還款本金（整數元）；沒展開明細時用卡片上的金額
        - interest：償還利息（整數元）；看不到時填 -1
        - returnedShares：預計退還總張數；看不到時填 -1
        - retainedShares：保留於證金張數；看不到時填 -1
        卡片被截斷、看不到股號或金額的不要列。同一張卡片出現在多張截圖只列一次。
        如果截圖根本不是這種還款申請紀錄（例如月對帳單表格），kind 填 other、items 留空。
        """;

    static readonly Dictionary<string, JsonElement> Schema = new()
    {
        ["type"] = JsonSerializer.SerializeToElement("object"),
        ["additionalProperties"] = JsonSerializer.SerializeToElement(false),
        ["required"] = JsonSerializer.SerializeToElement(new[] { "kind", "items" }),
        ["properties"] = JsonSerializer.SerializeToElement(new Dictionary<string, object>
        {
            ["kind"] = new { type = "string", @enum = new[] { "repayment_records", "other" } },
            ["items"] = new
            {
                type = "array",
                items = new Dictionary<string, object>
                {
                    ["type"] = "object",
                    ["additionalProperties"] = false,
                    ["required"] = new[] { "date", "stockCode", "stockName", "repayType", "rate", "principal", "interest", "returnedShares", "retainedShares" },
                    ["properties"] = new Dictionary<string, object>
                    {
                        ["date"] = new { type = "string" },
                        ["stockCode"] = new { type = "string" },
                        ["stockName"] = new { type = "string" },
                        ["repayType"] = new { type = "string" },
                        ["rate"] = new { type = "number" },
                        ["principal"] = new { type = "integer" },
                        ["interest"] = new { type = "integer" },
                        ["returnedShares"] = new { type = "integer" },
                        ["retainedShares"] = new { type = "integer" },
                    },
                },
            },
        }),
    };

    record ParseRequest(List<string> Images);
    record Extracted(string Kind, List<ExtractedItem> Items);
    record ExtractedItem(string Date, string StockCode, string StockName, string RepayType, decimal Rate,
        decimal Principal, decimal Interest, int ReturnedShares, int RetainedShares);

    static async Task<IResult> Parse(ParseRequest req, CancellationToken ct)
    {
        var images = (req.Images ?? []).Take(MaxImages).Select(DecodeDataUrl).Where(x => x != null).ToList();
        if (images.Count == 0) return Results.BadRequest("沒有可辨識的圖片");
        var apiKey = Environment.GetEnvironmentVariable("ANTHROPIC_API_KEY");
        if (string.IsNullOrEmpty(apiKey)) return Results.Problem("伺服器尚未設定 ANTHROPIC_API_KEY", statusCode: 503);
        _client ??= new AnthropicClient { ApiKey = apiKey };

        var content = new List<BetaContentBlockParam>();
        foreach (var (mediaType, data) in images.Select(x => x!.Value))
            content.Add(new BetaImageBlockParam { Source = new BetaBase64ImageSource { Data = data, MediaType = mediaType } });
        content.Add(new BetaTextBlockParam { Text = Prompt });

        Extracted? extracted;
        try
        {
            var resp = await _client.Beta.Messages.Create(new MessageCreateParams
            {
                Model = ModelId,
                MaxTokens = 8000,
                Messages = [new BetaUserMessageParam { Content = content }],
                // 單純抽欄位，用低 effort 回得快
                OutputConfig = new BetaOutputConfig { Effort = Effort.Low, Format = new BetaJsonOutputFormat { Schema = Schema } },
                // 被安全分類器擋下時，由伺服器自動改用合適的備援模型
                Betas = ["server-side-fallback-2026-07-01"],
                Fallbacks = new Default(),
            }, ct);
            if (resp.StopReason == "refusal") return Results.Problem("AI 拒絕辨識這張圖片", statusCode: 502);
            var json = string.Concat(resp.Content.Select(b => b.TryPickText(out var t) ? t.Text : ""));
            extracted = JsonSerializer.Deserialize<Extracted>(json, WebJson);
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            Console.Error.WriteLine($"[app-repay] Claude error: {ex.GetType().Name}: {ex.Message}");
            return Results.Problem("AI 辨識失敗：" + ex.Message, statusCode: 502);
        }
        if (extracted == null || extracted.Kind != "repayment_records" || extracted.Items.Count == 0)
            return Results.Json(new { kind = "other", items = Array.Empty<object>() }, WebJson);

        return Results.Json(new { kind = "repayment_records", items = BuildPreview(extracted.Items, PledgeModule.LoadPledges()) }, WebJson);
    }

    static (string MediaType, string Data)? DecodeDataUrl(string s)
    {
        var m = System.Text.RegularExpressions.Regex.Match(s ?? "", @"^data:(image/(?:png|jpeg|gif|webp));base64,(.+)$");
        return m.Success ? (m.Groups[1].Value, m.Groups[2].Value) : null;
    }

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
            .DistinctBy(x => (x.Date, x.StockCode, x.Principal, x.Interest))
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
// 證金 App「申請紀錄」還款截圖：tesseract 讀不到對帳單表格時改送伺服器由 AI 辨識
async function tryAppRepay(canvases) {
  impStatus('看起來不是月對帳單，改用 AI 辨識 App 還款截圖…');
  const images = canvases.map(c => {
    const k = Math.min(1, 2000 / Math.max(c.width, c.height));
    const s = document.createElement('canvas');
    s.width = Math.round(c.width * k); s.height = Math.round(c.height * k);
    s.getContext('2d').drawImage(c, 0, 0, s.width, s.height);
    return s.toDataURL('image/jpeg', 0.88);
  });
  const r = await fetch('/api/stocks/pledge/app-repay/parse', {
    method: 'POST', headers: {'Content-Type': 'application/json'}, body: JSON.stringify({ images })
  });
  impStatus('');
  if (!r.ok) {
    let msg = '';
    try { const j = await r.json(); msg = j.detail || j.title || ''; } catch { msg = await r.text().catch(() => ''); }
    document.getElementById('imp-result').innerHTML = `<div class='alert err'>AI 辨識失敗：${esc(msg)}</div>`;
    return true;
  }
  const res = await r.json();
  if (res.kind !== 'repayment_records' || !res.items.length) return false;
  appRepayItems = res.items;
  renderAppRepay();
  return true;
}

let appRepayItems = [];
function renderAppRepay() {
  const statusLbl = { match: ['還款結清', '#c60'], already: ['已登錄過', '#aaa'], nomatch: ['找不到對應質借', '#c00'] };
  const opt = (c, sel) => `<option value='${c.id}' ${c.id === sel ? 'selected' : ''}>${esc(c.loanDate)} 借款｜${fmt(c.principal)} 元｜${c.shares} 張</option>`;
  let html = `<div style='margin:12px 0 6px'>辨識到 <strong>${appRepayItems.length}</strong> 筆 App 還款申請紀錄。請確認對應的質借後勾選寫入。</div>
  <div class='table-wrap'><table class='hist-table'><thead><tr><th></th><th>還款日</th><th>股票</th><th>類型</th>
  <th class='num'>還款本金</th><th class='num'>償還利息</th><th class='num'>系統估算利息</th><th>對應質借</th><th>退還／保留於證金</th><th>保留張數加到</th><th>狀態</th></tr></thead><tbody>`;
  appRepayItems.forEach((it, i) => {
    const ok = it.status === 'match';
    const cand = it.candidates.find(c => c.id === it.pledgeId);
    const partial = cand && it.principal < cand.principal;
    const exp = cand ? cand.expectedInterest : null;
    const diff = exp != null && it.interest >= 0 && Math.abs(exp - it.interest) > 2;
    const [lbl, color] = statusLbl[it.status] || [it.status, '#888'];
    html += `<tr style='${ok ? '' : 'color:#999'}'>
      <td><input type='checkbox' data-ar='${i}' ${ok ? 'checked' : 'disabled'}></td>
      <td>${esc(it.date)}</td><td>${esc(it.stockCode)} ${esc(it.stockName)}</td><td>${esc(it.repayType)}</td>
      <td class='num'>${fmt(it.principal)}</td><td class='num'>${it.interest >= 0 ? fmt(it.interest) : '—'}</td>
      <td class='num' style='${diff ? 'color:#c00;font-weight:600' : ''}'>${exp != null ? fmt(exp) : '—'}</td>
      <td>${ok ? `<select onchange='appRepayItems[${i}].pledgeId=this.value;renderAppRepay()' style='font-size:.8rem'>${it.candidates.map(c => opt(c, it.pledgeId)).join('')}</select>${partial ? `<div style='font-size:.75rem;color:#c60'>部分還款，剩 ${fmt(cand.principal - it.principal)} 元</div>` : ''}` : '—'}</td>
      <td>${it.returnedShares >= 0 ? it.returnedShares : '—'}／${it.retainedShares >= 0 ? it.retainedShares : '—'} 張</td>
      <td>${ok && it.retainedShares > 0 ? (it.retainTargets.length
          ? `<select onchange='appRepayItems[${i}].retainTargetId=this.value||null' style='font-size:.8rem'><option value=''>不加（只記錄）</option>${it.retainTargets.filter(c => c.id !== it.pledgeId).map(c => opt(c, it.retainTargetId)).join('')}</select>`
          : '<span style="font-size:.8rem;color:#888">沒有其他未結清質借</span>') : '—'}</td>
      <td style='color:${color}'>${lbl}</td></tr>`;
  });
  html += `</tbody></table></div>
  <p style='font-size:.78rem;color:#999;margin:6px 0'>全額還款以 App 上的償還利息為準結清；部分還款依系統利率結算利息並扣減本金、張數。「系統估算利息」與 App 差超過 2 元時標紅，請確認是否對應錯質借。保留於證金的張數會加到所選的未結清質借（以整戶維持率計算）。</p>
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
