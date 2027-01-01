using System.Text.Json;

// 半年度 KPI：把工作紀錄彙整成績效考核表的「實際執行」與建議分數
public static partial class WorkLogModule
{
    static string KpiFile => Path.Combine(DataDir, "worklog_kpi.json");
    static readonly object KpiLock = new();

    record KpiRow(string Key, string Aspect, string Indicator, string Target, int Weight, string Rule);

    static readonly KpiRow[] KpiRows =
    [
        new("project",    "財務面",     "業務目標對齊（與區域業務目標保持一致）", "年度專案/需求參與度", 30, "依具體工作內容評分，總分100分"),
        new("delivery",   "流程面",     "任務完成情況（完成分配的任務）",         "專案達成率",         20, "依具體工作內容評分，總分100分"),
        new("assigned",   "流程面",     "任務完成情況（完成分配的任務）",         "主管交辦事項",       15, "依具體工作內容評分，總分100分"),
        new("compliance", "流程面",     "政策合規性（目標應無任何違規）",         "法規遵從",           10, "總分100分，違反一項/次扣20分"),
        new("customer",   "客戶面",     "跨團隊協作（幫助他人）",                 "客戶滿意度/維運服務", 15, "文件評分與維運各占一半，總分100分"),
        new("learning",   "學習成長面", "崗位專業技能及影響力（專業能力展示）",   "專業技能創新與分享", 10, "取得其中一項則100分（線上課程每半年三門）"),
    ];
    const int CoursesPerHalf = 3;

    public record KpiEntry(int? Score, string? Note);
    public record KpiSaveRequest(string? Half, string? Key, int? Score, string? Note);

    static Dictionary<string, Dictionary<string, KpiEntry>> LoadKpi() => File.Exists(KpiFile)
        ? JsonSerializer.Deserialize<Dictionary<string, Dictionary<string, KpiEntry>>>(File.ReadAllText(KpiFile), JsonOpts) ?? []
        : [];

    static bool IsHalf(string? h) => h is { Length: 6 } && h[..4].All(char.IsAsciiDigit) && h[4..] is "H1" or "H2";

    static string HalfOf(string date) => IsDate(date) ? date[..4] + (string.CompareOrdinal(date[5..7], "06") <= 0 ? "H1" : "H2") : "";
    static string HalfLabel(string h) => $"{h[..4]}年{(h[5] == '1' ? "上" : "下")}半";

    static IResult SaveKpi(KpiSaveRequest req)
    {
        if (!IsHalf(req.Half) || !KpiRows.Any(k => k.Key == req.Key)) return Results.BadRequest("參數不正確");
        if (req.Score is < 0 or > 100) return Results.BadRequest("分數需介於 0～100");
        lock (KpiLock)
        {
            var all = LoadKpi();
            if (!all.TryGetValue(req.Half!, out var half)) all[req.Half!] = half = [];
            if (req.Score == null && req.Note == null) half.Remove(req.Key!);
            else half[req.Key!] = new KpiEntry(req.Score, req.Note);
            Directory.CreateDirectory(DataDir);
            var tmp = KpiFile + ".tmp";
            File.WriteAllText(tmp, JsonSerializer.Serialize(all, JsonOpts));
            File.Move(tmp, KpiFile, overwrite: true);
        }
        return Results.Ok();
    }

    // 一個事項（同主題的紀錄合併）的完成狀況
    record WorkItem(string Title, string Id, int Minutes, string Status, string Date, bool? OnTime);

    static List<WorkItem> Items(IEnumerable<WorkLog> logs, string asOf) => logs.GroupBy(l => l.EpicName).Select(g =>
    {
        var list = g.OrderBy(l => l.PlanStartDate, StringComparer.Ordinal).ThenBy(l => l.CreatedAt, StringComparer.Ordinal).ToList();
        var last = list[^1];
        var due = list.LastOrDefault(l => !string.IsNullOrEmpty(l.DueDate))?.DueDate ?? "";
        var min = list.Sum(l => l.Minutes);
        if (last.Done == false)
        {
            var late = due != "" && string.CompareOrdinal(due, asOf) < 0;
            return new WorkItem(g.Key, last.Id, min, late ? $"逾期未完成，期限 {due}" : "進行中", "", late ? false : null);
        }
        // 完成日：最後一次「進行中」之後，第一筆標為已完成的紀錄（後續補充不算延後）
        var doneDate = list[list.FindLastIndex(l => l.Done == false) + 1].PlanStartDate;
        var ok = due == "" || string.CompareOrdinal(doneDate, due) <= 0;
        return new WorkItem(g.Key, last.Id, min, ok ? "已完成" : $"逾期完成，期限 {due}", doneDate, ok);
    }).OrderByDescending(i => i.Minutes).ToList();

    record KpiResult(int? Score, string Text, string Basis, List<(string Text, string Id)> Evidence);

    static Dictionary<string, KpiResult> ComputeKpi(List<WorkLog> logs, string asOf)
    {
        var byType = logs.ToLookup(TypeOf);
        string Md(string d) => IsDate(d) ? d[5..].Replace('-', '/') : d;
        string Lines(IEnumerable<string> s) => string.Join("\n", s);
        string Numbered(IEnumerable<string> s) => Lines(s.Select((x, i) => $"{i + 1}. {x}"));
        string Name(WorkLog l) => TitleOf(l.Description) is { Length: > 0 } t ? t : l.EpicName;
        List<(string, string)> Ev(IEnumerable<WorkItem> items) =>
            items.Select(i => ($"{i.Title}（{i.Status}{(i.Date == "" ? "" : " " + Md(i.Date))}，{i.Minutes / 60.0:0.#} 小時）", i.Id)).ToList();
        List<(string, string)> EvLogs(IEnumerable<WorkLog> ls) =>
            ls.OrderBy(l => l.PlanStartDate).Select(l => ($"{Md(l.PlanStartDate)} {Name(l)}{(l.Score is int s ? $"（{s} 分）" : "")}", l.Id)).ToList();
        int? Rate(List<WorkItem> items)
        {
            var judged = items.Where(i => i.OnTime != null).ToList();
            return judged.Count == 0 ? null : (int)Math.Round(100.0 * judged.Count(i => i.OnTime == true) / judged.Count);
        }
        string RateBasis(List<WorkItem> items) => items.Any(i => i.OnTime != null)
            ? "建議分數＝準時完成率；沒填期限的完成事項視為準時，未到期的不計" : "還沒有可計算的事項";

        var res = new Dictionary<string, KpiResult>();

        var projects = Items(byType["project"], asOf);
        var requests = Items(byType["request"], asOf);
        var issuers = byType["project"].Concat(byType["request"]).Select(l => l.RequestIssuer?.Trim() ?? "")
            .Where(s => s != "").Distinct().ToList();
        var part = new List<string>();
        if (projects.Count > 0) part.Add($"專案 {projects.Count} 項：{string.Join("、", projects.Select(i => i.Title))}");
        if (requests.Count > 0) part.Add($"需求 {requests.Count} 項：{string.Join("、", requests.Select(i => i.Title))}");
        if (issuers.Count > 0) part.Add($"跨團隊合作 {issuers.Count} 位需求方：{string.Join("、", issuers)}");
        var work = projects.Concat(requests).ToList();
        res["project"] = new(null, Lines(part), "這項沒有固定算法，請自行評分", Ev(work));

        // 同一主題可能同時有專案與需求紀錄，達成率以主題為單位計一次
        var delivery = Items(byType["project"].Concat(byType["request"]), asOf);
        var dl = new List<string>();
        if (delivery.Count > 0)
        {
            dl.Add($"共 {delivery.Count} 項，已完成 {delivery.Count(i => i.Date != "")} 項，其中準時 {delivery.Count(i => i.OnTime == true)} 項");
            var open = delivery.Where(i => i.Date == "").Select(i => i.Title).ToList();
            if (open.Count > 0) dl.Add($"進行中：{string.Join("、", open)}");
            dl.AddRange(delivery.Where(i => i.OnTime == false).Select(i => $"{i.Title}（{i.Status}）"));
        }
        res["delivery"] = new(Rate(delivery), Lines(dl), RateBasis(delivery), Ev(delivery));

        var assigned = Items(byType["assigned"], asOf);
        res["assigned"] = new(Rate(assigned),
            Numbered(assigned.Select(i => $"{i.Title}（{i.Status}{(i.Date == "" ? "" : " " + Md(i.Date))}）")), RateBasis(assigned), Ev(assigned));

        var comp = byType["compliance"].OrderBy(l => l.PlanStartDate).ToList();
        var bad = comp.Count(l => l.Violation);
        res["compliance"] = new(Math.Max(0, 100 - 20 * bad),
            Lines(comp.Select(l => (l.Violation ? "違規：" : "") + Name(l)).Distinct().Append(bad == 0 ? "無違規紀錄" : $"違規 {bad} 次")),
            bad == 0 ? "沒有記錄違規，100 分" : $"違規 {bad} 次，扣 {20 * bad} 分", EvLogs(comp));

        var docs = byType["doc"].ToList();
        var ops = byType["issue"].Concat(byType["ticket"]).ToList();
        double? Avg(List<WorkLog> ls) => ls.Any(l => l.Score != null) ? ls.Where(l => l.Score != null).Average(l => l.Score!.Value) : null;
        double? da = Avg(docs), oa = Avg(ops);
        var cs = new List<string>();
        if (docs.Count > 0) cs.Add($"文件交付 {docs.Count} 份{(da is double d ? $"，平均 {d:0.#} 分" : "")}：{string.Join("、", docs.Select(Name).Distinct())}");
        if (ops.Count > 0) cs.Add($"系統維運 {ops.Count} 件，共 {ops.Sum(l => l.Minutes) / 60.0:0.#} 小時{(oa is double o ? $"，平均 {o:0.#} 分" : "")}");
        res["customer"] = new(da != null && oa != null ? (int)Math.Round((da.Value + oa.Value) / 2) : null, Lines(cs),
            da != null && oa != null ? $"文件 {da:0.#} 分、維運 {oa:0.#} 分，各占一半"
                : $"缺{(da == null && oa == null ? "文件與維運" : da == null ? "文件" : "維運")}評分，補上任一筆後自動計算",
            EvLogs(docs.Concat(ops)));

        var learn = byType["learning"].OrderBy(l => l.PlanStartDate).ToList();
        var courses = learn.Where(l => l.LearnKind == "course").Select(Name).Distinct().Count();
        var other = learn.Any(l => l.LearnKind is "award" or "develop" or "teach");
        var unset = learn.Count(l => string.IsNullOrEmpty(l.LearnKind));
        string Kind(WorkLog l) => LearnKinds.FirstOrDefault(k => k.Key == l.LearnKind && k.Key != "course").Label is string s ? $"（{s}）" : "";
        res["learning"] = new(other || courses >= CoursesPerHalf ? 100 : 0, Numbered(learn.Select(l => Name(l) + Kind(l)).Distinct()),
            (other ? "已有獎項、課程研發或授課，100 分" : courses >= CoursesPerHalf ? $"已上 {courses} 門課，100 分" : $"已上 {courses} 門課，還差 {CoursesPerHalf - courses} 門")
                + (unset > 0 ? $"；另有 {unset} 筆舊紀錄未選項目，未計入" : ""), EvLogs(learn));
        return res;
    }

    static async Task KpiPage(HttpContext ctx)
    {
        string E(string? s) => System.Net.WebUtility.HtmlEncode(s ?? "");
        var all = LoadLogs();
        var today = DateTime.UtcNow.AddHours(8).ToString("yyyy-MM-dd");
        var current = HalfOf(today);
        var halves = all.Select(l => HalfOf(l.PlanStartDate)).Where(h => h != "").Append(current).Distinct()
            .OrderByDescending(h => h, StringComparer.Ordinal).ToList();
        var half = ctx.Request.Query["half"].ToString();
        if (!IsHalf(half))
        {
            // 1、7 月通常正在打上一個半年的考績，預設看上一個；本半年還沒有紀錄時也往前找
            var skip = today[5..7] is "01" or "07" ? current : "";
            half = halves.FirstOrDefault(h => h != skip && string.CompareOrdinal(h, current) <= 0 && all.Any(l => HalfOf(l.PlanStartDate) == h)) ?? current;
        }
        if (!halves.Contains(half)) halves.Add(half);

        var halfEnd = half[..4] + (half[5] == '1' ? "-06-30" : "-12-31");
        // 期限等於半年最後一天、到期後仍未完成才算逾期，所以用今天與半年結束隔日取較早者
        var afterEnd = DateTime.Parse(halfEnd).AddDays(1).ToString("yyyy-MM-dd");
        var asOf = string.CompareOrdinal(today, afterEnd) < 0 ? today : afterEnd;
        var result = ComputeKpi(all.Where(l => HalfOf(l.PlanStartDate) == half).ToList(), asOf);
        Dictionary<string, KpiEntry> saved;
        lock (KpiLock) saved = LoadKpi().GetValueOrDefault(half) ?? [];

        var rows = string.Join("", KpiRows.Select(k =>
        {
            var r = result[k.Key];
            var s = saved.GetValueOrDefault(k.Key);
            var addType = k.Key switch { "delivery" => "project", "customer" => "doc", _ => k.Key };
            var ev = r.Evidence.Count == 0 ? "" :
                $"<details><summary>依據 {r.Evidence.Count} 筆</summary><ul>{string.Join("", r.Evidence.Select(x => $"<li><a href='/work/log/{E(x.Id)}/edit'>{E(x.Text)}</a></li>"))}</ul></details>";
            return $"""
<tr data-key='{k.Key}'>
  <td><b>{E(k.Target)}</b><div class='sub'>{E(k.Aspect)}｜{E(k.Indicator)}</div><div class='sub'>{E(k.Rule)}</div>
    <a class='sub' href='/work/log/add?type={addType}'>＋ 記一筆</a></td>
  <td class='num'>{k.Weight}</td>
  <td><textarea class='note' rows='3' aria-label='{E(k.Target)} 實際執行'>{"\n"}{E(s?.Note ?? r.Text)}</textarea>
    <button type='button' class='relink' hidden>重新帶入紀錄內容</button>{ev}</td>
  <td><input class='score' type='number' min='0' max='100' value='{s?.Score?.ToString() ?? r.Score?.ToString()}' aria-label='{E(k.Target)} 分數'>
    <div class='sub'>{E(r.Basis)}</div><button type='button' class='rescore' hidden></button></td>
  <td class='num weighted'></td>
</tr>
""";
        }));

        var meta = KpiRows.ToDictionary(k => k.Key, k => new
        { k.Aspect, k.Indicator, k.Target, k.Weight, k.Rule, autoText = result[k.Key].Text, autoScore = result[k.Key].Score });

        var body = $$"""
<style>
#kpi td{vertical-align:top}
#kpi .sub{color:#777;font-size:.78rem;margin-top:3px}
#kpi a.sub{display:inline-block;color:#0055cc;text-decoration:none;margin-top:6px}
#kpi .num{text-align:right;font-weight:600}
#kpi .note{min-width:300px;font-size:.88rem;line-height:1.5;resize:vertical}
#kpi .score{width:84px}
#kpi details{font-size:.8rem;color:#666;margin-top:4px}
#kpi summary{cursor:pointer}
#kpi ul{margin:6px 0;padding-left:20px}
#kpi li a{color:#0055cc;text-decoration:none}
#kpi .relink,#kpi .rescore{background:none;border:none;padding:2px 0;color:#0055cc;font:inherit;font-size:.78rem;cursor:pointer}
</style>
<div class='actions' style='margin-bottom:16px'>
  <h1 style='margin:0;flex:1'>🎯 半年度 KPI</h1>
  <select id='half' style='width:auto' aria-label='半年度'>{{string.Join("", halves.OrderByDescending(h => h, StringComparer.Ordinal).Select(h => $"<option value='{h}'{(h == half ? " selected" : "")}>{HalfLabel(h)}</option>"))}}</select>
  <button type='button' class='btn btn-sm btn-outline' id='copyBtn'>📋 複製表格</button>
  <button type='button' class='btn btn-sm btn-outline' id='xlsBtn'>⬇ 下載Excel</button>
</div>
<p style='color:#666;font-size:.85rem;margin:-4px 0 12px'>「實際執行」由工作紀錄自動整理，分數也會先算好建議值，兩者都能直接改，改完自動儲存。</p>
<div class='table-wrap' style='max-height:none'>
<table id='kpi'>
<thead><tr><th>IPI 目標</th><th style='text-align:right'>比重</th><th>實際執行</th><th>分數</th><th style='text-align:right'>加權</th></tr></thead>
<tbody>{{rows}}</tbody>
<tfoot><tr><td>合計</td><td class='num'>100</td><td id='missing' style='font-weight:400;color:#777'></td><td></td><td class='num' id='total'></td></tr></tfoot>
</table>
</div>
<div id='msg' role='status' style='margin-top:12px;color:#666;font-size:.85rem'></div>
<script>
const HALF = {{JsonSerializer.Serialize(half)}}, HALF_LABEL = {{JsonSerializer.Serialize(HalfLabel(half))}};
const META = {{JsonSerializer.Serialize(meta, new JsonSerializerOptions(JsonSerializerDefaults.Web))}};
const trs = [...document.querySelectorAll('#kpi tbody tr')];
const msg = t => document.getElementById('msg').textContent = t;
document.getElementById('half').addEventListener('change', e => location.href = '/work/kpi?half=' + e.target.value);

function fit(el) { el.style.height = 'auto'; el.style.height = Math.min(el.scrollHeight + 6, 320) + 'px'; }
function readRow(tr) {
  const raw = tr.querySelector('.score').value;
  return { m: META[tr.dataset.key], note: tr.querySelector('.note').value, score: raw === '' ? null : Math.round(Number(raw)) };
}
function update() {
  let total = 0; const missing = [];
  for (const tr of trs) {
    const { m, note, score } = readRow(tr);
    const w = score === null ? null : m.weight * score / 100;
    tr.querySelector('.weighted').textContent = w === null ? '－' : w.toFixed(1);
    if (w === null) missing.push(m.target); else total += w;
    tr.querySelector('.relink').hidden = note === m.autoText;
    const rs = tr.querySelector('.rescore');
    rs.hidden = m.autoScore === null || score === m.autoScore;
    rs.textContent = '改回建議 ' + m.autoScore + ' 分';
  }
  document.getElementById('total').textContent = total.toFixed(1);
  document.getElementById('missing').textContent = missing.length ? '尚未評分：' + missing.join('、') : '';
}
async function saveRow(tr) {
  const { m, note, score } = readRow(tr);
  update();
  if (score !== null && !(score >= 0 && score <= 100)) { msg('分數需介於 0～100，未儲存'); return; }
  // 與自動值相同就不存，之後新增紀錄才會繼續更新
  const body = { half: HALF, key: tr.dataset.key, score: score === m.autoScore ? null : score, note: note === m.autoText ? null : note };
  try {
    const r = await fetch('/api/worklog/kpi', { method: 'PUT', headers: { 'Content-Type': 'application/json' }, body: JSON.stringify(body) });
    msg(r.ok ? '✓ 已儲存「' + m.target + '」' : '儲存失敗（HTTP ' + r.status + '）');
  } catch (err) { msg('儲存失敗：' + err.message); }
}
for (const tr of trs) {
  const note = tr.querySelector('.note'), score = tr.querySelector('.score'), m = META[tr.dataset.key];
  fit(note);
  note.addEventListener('input', () => fit(note));
  note.addEventListener('change', () => saveRow(tr));
  score.addEventListener('change', () => saveRow(tr));
  tr.querySelector('.relink').addEventListener('click', () => { note.value = m.autoText; fit(note); saveRow(tr); });
  tr.querySelector('.rescore').addEventListener('click', () => { score.value = m.autoScore; saveRow(tr); });
}
update();

// ── 匯出：欄位順序與考核表一致 ──
const HEADERS = ['構面', '指標', 'IPI目標', '比重', '評分規則', '實際執行', '分數', '加權'];
function tableRows() {
  const out = trs.map(tr => {
    const { m, note, score } = readRow(tr);
    return [m.aspect, m.indicator, m.target, String(m.weight), m.rule, note, score === null ? '' : String(score), score === null ? '' : (m.weight * score / 100).toFixed(1)];
  });
  out.push(['合計', '', '', '100', '', '', '', document.getElementById('total').textContent]);
  return out;
}
document.getElementById('copyBtn').addEventListener('click', async () => {
  const esc = s => s.replace(/&/g, '&amp;').replace(/</g, '&lt;').replace(/\n/g, '<br>');
  const rows = tableRows();
  const html = '<table border="1"><tr>' + HEADERS.map(h => '<th>' + h + '</th>').join('') + '</tr>'
    + rows.map(r => '<tr>' + r.map(c => '<td>' + esc(c) + '</td>').join('') + '</tr>').join('') + '</table>';
  const text = [HEADERS, ...rows].map(r => r.map(c => c.replace(/\n/g, ' ')).join('\t')).join('\n');
  try {
    await navigator.clipboard.write([new ClipboardItem({
      'text/html': new Blob([html], { type: 'text/html' }), 'text/plain': new Blob([text], { type: 'text/plain' })
    })]);
    msg('✓ 已複製，可直接貼到 OneNote');
  } catch (err) { msg('複製失敗：' + err.message + '，可改用下載 Excel'); }
});
document.getElementById('xlsBtn').addEventListener('click', async () => {
  const fileName = 'KPI_' + HALF_LABEL;
  try {
    const r = await fetch('/api/export/excel', { method: 'POST', headers: { 'Content-Type': 'application/json' },
      body: JSON.stringify({ fileName, sheetName: HALF_LABEL, headers: HEADERS, rows: tableRows() }) });
    if (!r.ok) { msg('匯出失敗（HTTP ' + r.status + '）'); return; }
    const a = document.createElement('a'), url = URL.createObjectURL(await r.blob());
    a.href = url; a.download = fileName + '.xlsx';
    document.body.appendChild(a); a.click(); a.remove();
    URL.revokeObjectURL(url);
  } catch (err) { msg('匯出失敗：' + err.message); }
});
</script>
""";
        ctx.Response.ContentType = "text/html; charset=utf-8";
        await ctx.Response.WriteAsync(SharedLayout.Page("半年度 KPI", "work", "kpi", body));
    }
}
