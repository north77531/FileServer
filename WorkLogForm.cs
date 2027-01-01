using System.Text.Json;

// 工作紀錄的新增／編輯表單：點選工作類型即決定 KPI 歸屬與固定欄位，其餘欄位依主題自動帶入
public static partial class WorkLogModule
{
    const string DefDescription = "[ITCYTER]";

    // ── 工作類型（對應年度績效考核的 IPI 目標）──────────────────────────────
    // Kpi：對應 KpiRows 的 Key；專案與需求同時計入「參與度」與「專案達成率」
    record WorkType(string Key, string Label, string Kpi, string Summary, string EpicCategory,
        string IssueType, string LinkedIssue, string Issue, string DefaultEpic, string Hint);

    static readonly WorkType[] WorkTypes =
    [
        new("project",    "📦 專案",       "project",    "Change Requests",       "Project", DefIssueType, DefLinkedIssue, DefIssue, "", "專案這次做了什麼"),
        new("request",    "🛠 需求",       "project",    "Change Requests",       "Request", DefIssueType, DefLinkedIssue, DefIssue, "", "需求內容"),
        new("assigned",   "📌 主管交辦",   "assigned",   "Change Requests",       "Request", "Other", "", "", "", "主管交辦了什麼事"),
        new("issue",      "🔧 問題處理",   "customer",   "Issue Solving",         "Issue",   "Other", "", "", "問題處理", "處理了什麼問題"),
        new("ticket",     "🎫 作業單",     "customer",   "Operation Tickets",     "Request", "Other", "", "", "AUTH", "例如：開權限"),
        new("doc",        "📄 文件交付",   "customer",   "Change Requests",       "Request", "Other", "", "", "文件交付", "文件名稱，例如：XX 專案 SD 文件"),
        new("compliance", "✅ 法規／稽核", "compliance", "Operation Tickets",     "None",    "Other", "", "", "法規遵從", "例如：TISAX 稽核 SAP 無缺失"),
        new("learning",   "🎓 學習／分享", "learning",   "Training & Enablement", "None",    "Other", "", "", "學習成長", "課程或獎項名稱"),
    ];

    static readonly (string Key, string Label)[] LearnKinds =
        [("course", "線上課程"), ("award", "獲得獎項"), ("develop", "課程研發"), ("teach", "授課／分享")];

    // 舊紀錄沒有工作類型，依原本的 Summary／Epic Category 推定
    static string TypeOf(WorkLog l)
    {
        if (WorkTypes.Any(t => t.Key == l.KpiType)) return l.KpiType!;
        return l.Summary switch
        {
            "Training & Enablement" => "learning",
            "Issue Solving" => "issue",
            "Operation Tickets" => "ticket",
            _ => l.EpicCategory switch { "Project" => "project", "Issue" => "issue", _ => "request" }
        };
    }

    static WorkType TypeDef(string key) => WorkTypes.First(t => t.Key == key);

    // 內容的第一行（去掉固定前綴），作為事項名稱
    static string TitleOf(string? description)
    {
        var s = (description ?? "").Trim();
        if (s.StartsWith(DefDescription)) s = s[DefDescription.Length..].Trim();
        return s.Split('\n')[0].Trim();
    }

    // 主題留空時的自動值
    static string AutoEpic(string? type, string? description)
    {
        var def = WorkTypes.FirstOrDefault(t => t.Key == type);
        if (def == null) return "";
        return def.DefaultEpic != "" ? def.DefaultEpic : type == "assigned" ? TitleOf(description) : "";
    }

    // 檢查並整理送入的資料；回傳錯誤訊息或整理後的內容
    static (string? Error, WorkLogRequest Req) Normalize(WorkLogRequest req)
    {
        var type = WorkTypes.Any(t => t.Key == req.KpiType) ? req.KpiType! : "";
        var epic = string.IsNullOrWhiteSpace(req.EpicName) ? AutoEpic(type, req.Description) : req.EpicName.Trim();
        if (type is "assigned" or "learning" && TitleOf(req.Description) == "")
            return ("請填寫內容", req);
        if (epic == "") return ("請填寫主題（Epic Name）", req);
        if (req.Score is < 0 or > 100) return ("評分需介於 0～100", req);
        if (req.Minutes < 0) return ("耗時不可為負數", req);

        return (null, req with
        {
            EpicName = epic,
            KpiType = type,
            Done = type is "project" or "request" or "assigned" ? req.Done : null,
            DueDate = type is "project" or "request" or "assigned" && IsDate(req.DueDate) ? req.DueDate : "",
            Score = type is "doc" or "issue" or "ticket" ? req.Score : null,
            Violation = type == "compliance" && req.Violation,
            LearnKind = type == "learning" && LearnKinds.Any(k => k.Key == req.LearnKind) ? req.LearnKind : "",
        });
    }

    static bool IsDate(string? s) => DateTime.TryParseExact(s, "yyyy-MM-dd",
        System.Globalization.CultureInfo.InvariantCulture, System.Globalization.DateTimeStyles.None, out _);

    static string FormHtml(WorkLog? log, bool copyMode = false, string? initType = null)
    {
        // edit：真正的編輯既有紀錄；prefill：帶入既有紀錄資料（編輯或複製新增皆是）
        bool edit = log != null && !copyMode;
        bool prefill = log != null;
        string V(string? s) => System.Net.WebUtility.HtmlEncode(s ?? "");
        string Opts(string[] options, string selected) => string.Join("",
            // 既有值不在選項內時也要保留，避免編輯存檔時被默默換掉
            (options.Contains(selected) ? options : [selected, .. options]).Select(o =>
                $"<option value='{V(o)}'{(o == selected ? " selected" : "")}>{V(o)}</option>"));

        var type = prefill ? TypeOf(log!) : WorkTypes.Any(t => t.Key == initType) ? initType! : "request";
        var planStart = edit ? log!.PlanStartDate : "";
        var minutes = edit ? log!.Minutes : 0;
        var done = edit ? log!.Done != false : type != "project";

        // 每個主題最近一次的紀錄：選主題時帶入，不必重填
        var latest = LoadLogs().Where(l => !string.IsNullOrWhiteSpace(l.EpicName))
            .OrderByDescending(l => l.PlanStartDate).ThenByDescending(l => l.CreatedAt)
            .DistinctBy(l => l.EpicName).ToList();
        var topics = latest.ToDictionary(l => l.EpicName, l => new
        {
            type = TypeOf(l), l.Done,
            fields = new Dictionary<string, string>
            {
                ["project"] = l.Project ?? "", ["issueType"] = l.IssueType ?? "", ["summary"] = l.Summary ?? "",
                ["epicCategory"] = l.EpicCategory ?? "", ["itPlatform"] = l.ItPlatform ?? "", ["module"] = l.Module ?? "",
                ["linkedIssue"] = l.LinkedIssue ?? "", ["issue"] = l.Issue ?? "", ["itpm"] = l.Itpm ?? "",
                ["requestIssuer"] = l.RequestIssuer ?? "", ["requirementId"] = l.RequirementId ?? "",
                ["jiraIssue"] = l.JiraIssue ?? "", ["dueDate"] = l.DueDate ?? "",
            }
        });
        var known = LoadFieldOptions()["epicNames"];
        var recent = latest.Select(l => l.EpicName).Where(known.Contains).Take(8);

        var typeChips = string.Join("", WorkTypes.Select(t =>
            $"<button type='button' data-v='{t.Key}'>{t.Label}</button>"));
        var recentChips = string.Join("", recent.Select(e =>
            $"<button type='button' class='topic-chip' data-v='{V(e)}' title='{V(e)}'>{V(e)}</button>"));
        var learnChips = string.Join("", LearnKinds.Select(k =>
            $"<button type='button' data-v='{k.Key}'>{k.Label}</button>"));

        var heading = edit ? "✏️ 編輯工作紀錄" : copyMode ? "📋 複製新增工作紀錄" : "📝 新增工作紀錄";
        var description = prefill ? log!.Description : "";
        var web = new JsonSerializerOptions(JsonSerializerDefaults.Web);

        return $$"""
<style>
.chips{display:flex;flex-wrap:wrap;gap:8px}
.chips button{padding:8px 14px;border:1.5px solid #ccd5e2;border-radius:20px;background:#fff;color:#444;font:inherit;font-size:.9rem;cursor:pointer}
.chips button:hover{border-color:#0055cc;color:#0055cc}
.chips button.on{background:#0055cc;border-color:#0055cc;color:#fff}
.chips.small{margin-top:6px;gap:6px}
.chips.small button{padding:4px 11px;font-size:.8rem}
.topic-chip{max-width:230px;overflow:hidden;text-overflow:ellipsis;white-space:nowrap}
.inline{display:flex;gap:8px;align-items:center;flex-wrap:wrap}
.hint{color:#888;font-size:.78rem;margin-top:4px}
.more{border:1px solid #e3e8f0;border-radius:8px;margin-bottom:12px}
.more summary{padding:10px 14px;cursor:pointer;font-size:.88rem;color:#555}
.more summary span{color:#888;font-size:.8rem}
.more .inner{padding:6px 14px 0}
[data-for][hidden]{display:none!important}
@media(max-width:560px){
  .form-card{padding:16px}
  .form-card .row3{grid-template-columns:1fr 1fr}
}
</style>
<div>
  <a href='/work/log' style='color:#888;font-size:.88rem;text-decoration:none'>← 返回工作紀錄</a>
  <h1 style='margin:4px 0 16px'>{{heading}}</h1>
</div>
<div class='form-card' style='max-width:760px'>

<div class='field'><label>類型</label>
  <div class='chips' id='typeChips'>{{typeChips}}</div>
  <div class='hint' id='typeHint'></div>
</div>

<div class='field' data-for='project request assigned issue ticket doc'><label for='epicName'>主題（Epic Name）</label>
  <div class='combo' id='epicNameCombo'>
    <input id='epicName' autocomplete='off' value='{{V(log?.EpicName)}}'>
    <div class='combo-panel' id='epicNamePanel'></div>
  </div>
  <div class='chips small' id='topicChips'>{{recentChips}}</div>
</div>

<div class='field'><label for='description'>內容</label>
  <textarea id='description' rows='3'>{{V(description)}}</textarea>
</div>

<div class='field' data-for='learning'><label>項目</label>
  <div class='chips' id='learnChips'>{{learnChips}}</div>
</div>
<div class='field' data-for='compliance'>
  <label class='inline' style='cursor:pointer'><input type='checkbox' id='violation' style='width:auto'{{(log?.Violation == true ? " checked" : "")}}> 這是一次違規（KPI 扣 20 分）</label>
</div>

<div class='row2' data-for='project request assigned issue ticket doc'>
  <div class='field'><label for='requestIssuer'>需求提出者</label>
    <div class='combo' id='requestIssuerCombo'>
      <input id='requestIssuer' autocomplete='off' value='{{V(log?.RequestIssuer)}}'>
      <div class='combo-panel' id='requestIssuerPanel'></div>
    </div>
  </div>
  <div class='field'><label for='labels'>Labels（SAP TCODE）</label>
    <div class='combo' id='labelsCombo'>
      <input id='labels' autocomplete='off' value='{{V(log?.Labels)}}' placeholder='如：ME21N、VA01'>
      <div class='combo-panel' id='labelsPanel'></div>
    </div>
  </div>
</div>

<div class='row2' data-for='project request assigned'>
  <div class='field'><label>狀態</label>
    <div class='chips' id='doneChips'><button type='button' data-v='1'>已完成</button><button type='button' data-v='0'>進行中</button></div>
  </div>
  <div class='field'><label for='dueDate'>期限（選填，用來算準時率）</label><input type='date' id='dueDate' value='{{V(edit ? log!.DueDate : "")}}'></div>
</div>

<div class='field' data-for='doc issue ticket'><label for='score' id='scoreLabel'>評分</label>
  <input type='number' id='score' min='0' max='100' value='{{(edit ? log!.Score?.ToString() : "")}}' placeholder='0～100，可之後再補' style='width:200px'>
</div>

<div class='field'><label for='minutes'>耗時（分鐘）</label>
  <div class='inline'>
    <input type='number' id='minutes' value='{{minutes}}' min='0' style='width:100px'>
    <button type='button' class='btn btn-sm' id='timerBtn' onclick='toggleTimer()'>▶ 開始計時</button>
    <span id='timerDisplay' style='font-family:monospace;font-size:1.05rem;color:#0055cc;font-weight:600'>00:00:00</span>
    <button type='button' class='btn btn-sm btn-outline' onclick='setMinutes(0)'>歸零</button>
  </div>
  <div class='chips small' id='minuteChips'><button type='button' data-v='15'>15 分</button><button type='button' data-v='30'>30 分</button><button type='button' data-v='60'>1 小時</button><button type='button' data-v='120'>2 小時</button><button type='button' data-v='240'>半天</button><button type='button' data-v='480'>一天</button></div>
  <div class='hint'>{{(edit ? "" : "開啟頁面就自動計時；")}}點時間或直接輸入會停止計時。</div>
</div>

<div class='field'><label for='planStartDate'>日期</label>
  <div class='inline'>
    <input type='date' id='planStartDate' value='{{V(planStart)}}' style='width:170px'>
    <div class='chips small' style='margin:0' id='dateChips'><button type='button' data-v='0'>今天</button><button type='button' data-v='1'>昨天</button></div>
  </div>
</div>

<details class='more'{{(edit ? " open" : "")}}>
  <summary>更多欄位（已自動帶入）　<span id='moreInfo'></span></summary>
  <div class='inner'>
    <div class='field'><label for='benefitDescription'>Benefit Description</label><input id='benefitDescription' value='{{V(log?.BenefitDescription)}}' placeholder='效益說明，會出現在 Dashboard 的效益亮點'></div>
    <div class='row3'>
      <div class='field'><label for='module'>Module</label><select id='module'>{{Opts(ModuleOptions, log?.Module ?? DefModule)}}</select></div>
      <div class='field'><label for='requirementId'>Requirement ID</label><input id='requirementId' value='{{V(log?.RequirementId)}}'></div>
      <div class='field'><label for='jiraIssue'>Jira Issue 單號</label><input id='jiraIssue' value='{{V(log?.JiraIssue)}}' placeholder='例如 CIPR-1234'></div>
      <div class='field'><label for='summary'>Summary</label><select id='summary'>{{Opts(SummaryOptions, log?.Summary ?? SummaryOptions[0])}}</select></div>
      <div class='field'><label for='epicCategory'>Epic Category</label><select id='epicCategory'>{{Opts(EpicCategoryOptions, log?.EpicCategory ?? DefEpicCategory)}}</select></div>
      <div class='field'><label for='issueType'>Issue Type</label><input id='issueType' value='{{V(log?.IssueType ?? DefIssueType)}}'></div>
      <div class='field'><label for='linkedIssue'>Linked Issue</label><input id='linkedIssue' value='{{V(log?.LinkedIssue ?? DefLinkedIssue)}}'></div>
      <div class='field'><label for='issue'>Issue</label><input id='issue' value='{{V(log?.Issue ?? DefIssue)}}'></div>
      <div class='field'><label for='itpm'>ITPM</label><input id='itpm' value='{{V(log?.Itpm ?? DefItpm)}}'></div>
      <div class='field'><label for='project'>Project</label><input id='project' value='{{V(log?.Project ?? DefProject)}}'></div>
      <div class='field'><label for='itPlatform'>IT Platform</label><input id='itPlatform' value='{{V(log?.ItPlatform ?? DefItPlatform)}}'></div>
    </div>
  </div>
</details>

<details class='more'>
  <summary>📁 建立資料夾</summary>
  <div class='inner'>
    <div class='inline'>
      <input id='folderBasePath' placeholder='指定路徑，例如 D:\WorkDocs 或 \\server\share' style='flex:1;min-width:220px;width:auto'>
      <button type='button' class='btn btn-sm btn-outline' id='createFolderBtn' onclick='createFolder()'>建立資料夾</button>
    </div>
    <div class='hint'>會在上方路徑下建立「Requirement ID Request Issuer Description」子資料夾（瀏覽器會記住此路徑）。</div>
    <div id='folderMsg' style='font-size:.85rem;margin:6px 0 12px'></div>
  </div>
</details>

<div id='msg'></div>
<div class='actions'>
  <button type='button' class='btn' id='saveBtn' onclick='save(false)'>{{(edit ? "儲存變更" : "儲存")}}</button>
  {{(edit ? "" : "<button type='button' class='btn btn-outline' id='saveMoreBtn' onclick='save(true)'>儲存並再記一筆</button>")}}
  <a href='/work/log' class='btn btn-outline'>取消</a>
  <span class='hint' style='margin:0'>Ctrl＋Enter 也可儲存</span>
</div>
</div>
<script>
const EDIT = {{(edit ? "true" : "false")}};
const PREFIX = {{JsonSerializer.Serialize(DefDescription)}};
const TYPES = {{JsonSerializer.Serialize(WorkTypes.ToDictionary(t => t.Key, t => t), web)}};
const TOPICS = {{JsonSerializer.Serialize(topics, web)}};
const KPI_NAMES = {{JsonSerializer.Serialize(KpiRows.ToDictionary(k => k.Key, k => k.Target))}};
const $ = id => document.getElementById(id);
const has = (o, k) => Object.prototype.hasOwnProperty.call(o, k);

// ── 單選按鈕組 ──
function chipGroup(id, onPick) {
  const box = $(id);
  const api = {
    value: '',
    set(v) {
      api.value = v;
      for (const b of box.querySelectorAll('button')) {
        b.classList.toggle('on', b.dataset.v === v);
        b.setAttribute('aria-pressed', b.dataset.v === v);
      }
    }
  };
  box.addEventListener('click', e => {
    const b = e.target.closest('button');
    if (!b) return;
    api.set(b.dataset.v);
    if (onPick) onPick(b.dataset.v);
  });
  return api;
}

let typeTouched = {{(prefill || initType != null ? "true" : "false")}}, doneTouched = false;
const typeGroup = chipGroup('typeChips', v => { typeTouched = true; setType(v, true); });
const doneGroup = chipGroup('doneChips', () => { doneTouched = true; });
const learnGroup = chipGroup('learnChips');

function setType(key, fill) {
  const t = TYPES[key];
  typeGroup.set(key);
  for (const el of document.querySelectorAll('[data-for]'))
    el.hidden = !el.dataset.for.split(' ').includes(key);
  const names = t.kpi === 'project' ? KPI_NAMES.project + '、' + KPI_NAMES.delivery : KPI_NAMES[t.kpi];
  $('typeHint').textContent = '計入 KPI：' + names;
  $('description').placeholder = t.hint;
  $('epicName').placeholder = t.defaultEpic ? '可留空，自動填「' + t.defaultEpic + '」'
    : key === 'assigned' ? '可留空，自動用內容當主題' : '可選也可自行輸入';
  $('scoreLabel').textContent = key === 'doc' ? '需求單位給的文件評分（選填）' : '維運自評分數（選填）';
  if (fill) {
    for (const f of ['summary', 'epicCategory', 'issueType', 'linkedIssue', 'issue']) $(f).value = t[f];
    const d = $('description');
    if (!d.value.trim() || d.value.trim() === PREFIX)
      d.value = key === 'learning' || key === 'compliance' ? '' : PREFIX + ' ';
    if (!doneTouched) doneGroup.set(key === 'project' ? '0' : '1');
  }
  updateMore();
}

// ── 選主題：帶入該主題上次的欄位 ──
const autoFilled = {};
function setAuto(id, v) { // 使用者自己填過的內容不覆蓋
  const el = $(id);
  if (el.value && el.value !== autoFilled[id]) return;
  el.value = v; autoFilled[id] = v;
}
function applyTopic(name) {
  if (!EDIT && has(TOPICS, name)) {
    const m = TOPICS[name], f = m.fields;
    if (!typeTouched) setType(m.type, true);
    const same = typeGroup.value === m.type;
    const copy = ['project', 'itPlatform', 'module', 'itpm'];
    if (same) copy.push('summary', 'epicCategory', 'issueType', 'linkedIssue', 'issue');
    for (const k of copy) if (f[k]) $(k).value = f[k];
    setAuto('requestIssuer', f.requestIssuer);
    // 還在進行中的工作才沿用單號與期限，已完成的視為新的一件
    const open = same && m.done === false;
    for (const k of ['requirementId', 'jiraIssue', 'dueDate']) setAuto(k, open ? f[k] : '');
    if (open && !doneTouched) doneGroup.set('0');
  }
  if (name === {{JsonSerializer.Serialize(Ds4xEpicName)}}) {
    $('linkedIssue').value = {{JsonSerializer.Serialize(Ds4xLinkedIssue)}};
    $('issue').value = {{JsonSerializer.Serialize(Ds4xIssue)}};
    $('requestIssuer').value = {{JsonSerializer.Serialize(Ds4xRequestIssuer)}};
  } else if (name === {{JsonSerializer.Serialize(CustomerTagEpicName)}}) {
    $('module').value = {{JsonSerializer.Serialize(CustomerTagModule)}};
  }
  for (const b of $('topicChips').children) b.classList.toggle('on', b.dataset.v === name);
  updateMore();
}
$('topicChips').addEventListener('click', e => {
  const b = e.target.closest('button');
  if (!b) return;
  $('epicName').value = b.dataset.v;
  $('epicName').dispatchEvent(new Event('change', { bubbles: true }));
  const d = $('description'); d.focus(); d.setSelectionRange(d.value.length, d.value.length);
});
function updateMore() {
  $('moreInfo').textContent = [$('module').value, $('summary').value, $('requirementId').value, $('jiraIssue').value, $('issue').value].filter(Boolean).join(' · ');
}
for (const el of document.querySelectorAll('.more input, .more select')) el.addEventListener('change', updateMore);

// ── 自由輸入下拉選單：可輸入新值，也可從選單挑選或刪除既有選項 ──
function initCombo(inputId, panelId, deleteField) {
  const inp = $(inputId), panel = $(panelId);
  let options = [];
  const closePanel = () => panel.classList.remove('open');
  function render(filterText) {
    const q = (filterText || '').trim().toLowerCase();
    const filtered = options.filter(o => !q || o.toLowerCase().includes(q));
    panel.innerHTML = '';
    if (filtered.length === 0) { closePanel(); return; }
    for (const o of filtered) {
      const row = document.createElement('div');
      row.className = 'combo-option';
      const txt = document.createElement('span');
      txt.className = 'combo-option-text';
      txt.textContent = o;
      txt.addEventListener('mousedown', e => {
        e.preventDefault();
        inp.value = o;
        inp.dispatchEvent(new Event('change', { bubbles: true }));
        closePanel();
      });
      const del = document.createElement('span');
      del.className = 'combo-option-del';
      del.textContent = '✕';
      del.title = '刪除此選項';
      del.addEventListener('mousedown', async e => {
        e.preventDefault();
        e.stopPropagation();
        if (!confirm('確定刪除下拉選項「' + o + '」？（不會刪除已使用此值的既有紀錄）')) return;
        try {
          const r = await fetch('/api/worklog/options?field=' + encodeURIComponent(deleteField) + '&value=' + encodeURIComponent(o), { method: 'DELETE' });
          if (r.ok) { options = options.filter(x => x !== o); render(inp.value); }
          else alert('刪除失敗');
        } catch (err) { alert('刪除失敗：' + err.message); }
      });
      row.append(txt, del);
      panel.appendChild(row);
    }
    panel.classList.add('open');
  }
  inp.addEventListener('focus', () => render(inp.value));
  inp.addEventListener('input', () => render(inp.value));
  inp.addEventListener('blur', () => setTimeout(closePanel, 150));
  return { setOptions(list) { options = list.slice(); } };
}
const comboEpicName = initCombo('epicName', 'epicNamePanel', 'epicNames');
const comboLabels = initCombo('labels', 'labelsPanel', 'labels');
const comboRequestIssuer = initCombo('requestIssuer', 'requestIssuerPanel', 'issuers');
fetch('/api/worklog/options').then(r => r.json()).then(opts => {
  comboEpicName.setOptions(opts.epicNames);
  comboLabels.setOptions(opts.labels);
  comboRequestIssuer.setOptions(opts.issuers);
});
$('epicName').addEventListener('change', function() { applyTopic(this.value.trim()); });

// ── 耗時與計時器 ──
let timerStart = null, accumulatedMs = (parseInt($('minutes').value) || 0) * 60000, tick = null;
function fmt(ms) {
  const s = Math.floor(ms / 1000);
  return [Math.floor(s / 3600), Math.floor(s % 3600 / 60), s % 60].map(n => String(n).padStart(2, '0')).join(':');
}
function refresh() {
  const cur = accumulatedMs + (timerStart !== null ? Date.now() - timerStart : 0);
  $('timerDisplay').textContent = fmt(cur);
  $('minutes').value = Math.round(cur / 60000);
}
function timerLabel() {
  const on = timerStart !== null;
  $('timerBtn').textContent = on ? '⏹ 停止計時' : accumulatedMs > 0 ? '▶ 繼續計時' : '▶ 開始計時';
  $('timerBtn').classList.toggle('btn-danger', on);
}
function stopTimer() {
  if (timerStart === null) return;
  accumulatedMs += Date.now() - timerStart;
  timerStart = null;
  clearInterval(tick);
}
function toggleTimer() {
  if (timerStart === null) { timerStart = Date.now(); tick = setInterval(refresh, 1000); }
  else stopTimer();
  refresh(); timerLabel();
}
function setMinutes(m) { // 手動指定耗時：停止計時，以指定值為準
  stopTimer();
  accumulatedMs = m * 60000;
  refresh(); timerLabel();
}
$('minuteChips').addEventListener('click', e => {
  const b = e.target.closest('button');
  if (b) setMinutes(Number(b.dataset.v));
});
$('minutes').addEventListener('input', function() {
  stopTimer();
  accumulatedMs = (parseInt(this.value) || 0) * 60000;
  $('timerDisplay').textContent = fmt(accumulatedMs);
  timerLabel();
});

// ── 日期 ──
function dayStr(ago) { const d = new Date(); d.setDate(d.getDate() - ago); return d.toLocaleDateString('sv-SE'); }
$('dateChips').addEventListener('click', e => {
  const b = e.target.closest('button');
  if (b) $('planStartDate').value = dayStr(Number(b.dataset.v));
});

// ── 初始狀態 ──
doneGroup.set('{{(done ? "1" : "0")}}');
learnGroup.set({{JsonSerializer.Serialize(!string.IsNullOrEmpty(log?.LearnKind) ? log!.LearnKind : edit ? "" : "course")}});
setType({{JsonSerializer.Serialize(type)}}, {{(prefill ? "false" : "true")}});
if (!EDIT) {
  if (!$('planStartDate').value) $('planStartDate').value = dayStr(0);
  toggleTimer(); // 新增紀錄時自動開始計時
}
refresh(); timerLabel();

// ── 儲存 ──
let saving = false;
async function save(again) {
  if (saving) return;
  const val = id => $(id).value.trim();
  // 目前類型用不到的欄位不送出；編輯時則保留原值
  const shown = id => EDIT || !$(id).closest('[data-for]')?.hidden ? val(id) : '';
  const desc = val('description');
  const req = {
    kpiType: typeGroup.value, epicName: shown('epicName'), description: desc,
    requestIssuer: shown('requestIssuer'), labels: shown('labels'),
    done: doneGroup.value === '1', dueDate: val('dueDate'),
    score: val('score') === '' ? null : Math.round(Number(val('score'))),
    violation: $('violation').checked, learnKind: learnGroup.value,
    planStartDate: val('planStartDate'), minutes: parseInt($('minutes').value) || 0
  };
  for (const k of ['project', 'issueType', 'summary', 'epicCategory', 'itPlatform', 'module', 'requirementId',
    'jiraIssue', 'benefitDescription', 'linkedIssue', 'issue', 'itpm']) req[k] = val(k);
  if (!req.planStartDate) { showMsg('請選擇日期', 'err'); return; }

  saving = true;
  try {
    const r = await fetch({{JsonSerializer.Serialize(edit ? $"/api/worklog/{log!.Id}" : "/api/worklog")}}, {
      method: EDIT ? 'PUT' : 'POST', headers: { 'Content-Type': 'application/json' }, body: JSON.stringify(req)
    });
    if (r.ok) {
      stopTimer();
      showMsg('✓ 已儲存', 'ok');
      setTimeout(() => location.href = again ? '/work/log/add' : '/work/log', 500);
      return;
    }
    let t = await r.text();
    try { const j = JSON.parse(t); if (typeof j === 'string') t = j; } catch { }
    showMsg(t || '儲存失敗', 'err');
  } catch (err) { showMsg('儲存失敗：' + err.message, 'err'); }
  saving = false;
}
document.addEventListener('keydown', e => {
  if (e.key === 'Enter' && (e.ctrlKey || e.metaKey)) { e.preventDefault(); save(false); }
});
function showMsg(m, t) {
  const d = document.createElement('div');
  d.className = 'alert ' + t; d.textContent = m;
  $('msg').replaceChildren(d);
}

// ── 建立資料夾（路徑由瀏覽器記住）──
$('folderBasePath').value = localStorage.getItem('workLogFolderBasePath') || '';
function showFolderMsg(m, ok) {
  $('folderMsg').textContent = m;
  $('folderMsg').style.color = ok ? '#1e7e34' : '#c0392b';
}
async function createFolder() {
  const basePath = $('folderBasePath').value.trim();
  if (!basePath) { showFolderMsg('請先輸入資料夾建立路徑', false); return; }
  localStorage.setItem('workLogFolderBasePath', basePath);
  const folderName = ['requirementId', 'requestIssuer', 'description'].map(id => $(id).value.trim()).filter(Boolean).join(' ');
  if (!folderName) { showFolderMsg('請至少填寫 Requirement ID、需求提出者或內容其中一項', false); return; }
  const btn = $('createFolderBtn'), oldText = btn.textContent;
  btn.disabled = true; btn.textContent = '建立中...';
  showFolderMsg('', true);
  try {
    const r = await fetch('/api/worklog/create-folder', {
      method: 'POST', headers: { 'Content-Type': 'application/json' }, body: JSON.stringify({ basePath, folderName })
    });
    if (r.ok) showFolderMsg('✓ 已建立資料夾：' + (await r.json()).path, true);
    else showFolderMsg((await r.text()) || ('建立資料夾失敗（HTTP ' + r.status + '）'), false);
  } catch (err) {
    showFolderMsg('建立資料夾失敗：無法連線到伺服器（' + err.message + '）', false);
  } finally { btn.disabled = false; btn.textContent = oldText; }
}
</script>
""";
    }
}
