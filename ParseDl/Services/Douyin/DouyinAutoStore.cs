using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text.Json;
using System.Text.Json.Nodes;

namespace ParseDl.Services.Douyin;

/// <summary>一个目标的状态机（顺序即推进顺序）。</summary>
public enum DouyinAutoStatus { Waiting, Opening, Collecting, Downloading, Done, Empty, Failed }

/// <summary>状态 ↔ 中文标签。</summary>
public static class DouyinAutoStatusText
{
    public static string Label(this DouyinAutoStatus s) => s switch
    {
        DouyinAutoStatus.Waiting => "等待",
        DouyinAutoStatus.Opening => "打开页面",
        DouyinAutoStatus.Collecting => "收集作品",
        DouyinAutoStatus.Downloading => "提交下载",
        DouyinAutoStatus.Done => "完成",
        DouyinAutoStatus.Empty => "没收集到",
        _ => "失败",
    };

    /// <summary>已经跑完了（不管成没成）—— 用于「已完成 N/M」的统计。</summary>
    public static bool IsSettled(this DouyinAutoStatus s)
        => s is DouyinAutoStatus.Done or DouyinAutoStatus.Empty or DouyinAutoStatus.Failed;

    /// <summary>只有真正抓到作品的 Done 才算成功；Empty 是零产出，单独统计。</summary>
    public static bool IsOk(this DouyinAutoStatus s) => s == DouyinAutoStatus.Done;
}

/// <summary>一个待处理的目标（字段可变：跑批过程中原地更新）。</summary>
public sealed class DouyinAutoTask
{
    public DouyinAutoTask(string input, string url)
    {
        Input = input;
        Url = url;
    }

    /// <summary>用户写的原始那一行（可能夹着分享口令、表情、前后缀）。</summary>
    public string Input { get; }
    /// <summary>归一化后的地址（真正拿去打开的）。</summary>
    public string Url { get; }
    /// <summary>
    /// 列表里显示的短标签。
    ///
    /// **优先用作者名**（2026-10-31）。原来是构造时算好的只读属性，
    /// 而 TargetLabel 只能从 URL 路径抠段 → 用户看到的是「作者 · MS4wLjABAAAA…」（抖音用户 ID），
    /// 完全认不出是谁。而名单导入时其实已经读到了作者名（Author）。
    ///
    /// 必须是**计算属性**：Author 是构造之后才赋值的，写在构造器里会拿到空串。
    /// </summary>
    public string Label => string.IsNullOrWhiteSpace(Author)
        ? DouyinUrl.TargetLabel(Url)
        : "作者 · " + Author;

    /// <summary>
    /// 作者名（从「插眼导出器」的 Markdown 名单里读出来的）。
    /// 只用于**按模板建文件夹**时的替换；手动一行一个链接粘进来时是空串。
    /// </summary>
    public string Author { get; set; } = "";

    /// <summary>
    /// **这个目标属于哪个名单文件**（已净化成单级目录名的文件名，不含扩展名）。
    ///
    /// 多文件导入时（2026-12-10 用户要求「同时导入多个文件，顺序执行」），
    /// 每个文件的目标各自落到自己那个同名文件夹里：
    ///   downloads\&lt;名单A&gt;\…、downloads\&lt;名单B&gt;\…
    /// 所以归属必须记在**任务级**，不能再用全局的 ImportFolderName
    /// （那会让后导入的文件混进第一个文件的目录）。
    ///
    /// 空串 = 手贴名单/单个文件走老路径，由 <see cref="DouyinAutoStore.RootFolderFor"/> 兜底。
    /// </summary>
    public string RootFolder { get; set; } = "";

    /// <summary>
    /// 作者的**数字 UID**（名单里的「作者UID」列，形如 `71287470390`）。
    /// 手动粘链接时是空串 —— 那时只能靠 <see cref="SecUid"/> 校验。
    /// </summary>
    public string AuthorUid { get; set; } = "";

    /// <summary>
    /// 目标作者的 sec_uid —— 直接从 <see cref="Url"/> 的 `/user/` 段抠（`MS4wLjABAAAA…`）。
    ///
    /// **作者归属校验的主依据**（2026-11-20）：主页滚动会混入推荐流，
    /// 别人的作品会被当成这个号的作品提交下载。sec_uid 是主页 URL 里唯一稳定的身份，
    /// 每条作品上报时也带同一个值，两边一比就能滤掉。
    /// </summary>
    public string SecUid => DouyinUrl.SecUidOf(Url);

    public DouyinAutoStatus Status { get; set; } = DouyinAutoStatus.Waiting;
    /// <summary>收集到的作品数（一个图集算一条）。</summary>
    public int AwemeCount { get; set; }
    /// <summary>收集到的媒体条数（图集展开后，一个图集可能是好几张图）。</summary>
    public int MediaCount { get; set; }
    /// <summary>确认提交给 aria2 的媒体条数。</summary>
    public int Queued { get; set; }
    /// <summary>被「已下载」台账跳过的作品数。</summary>
    public int SkippedDownloaded { get; set; }
    /// <summary>轮数用尽了还没判定到底 —— 这个号的作品可能没翻完。必须让界面说出来。</summary>
    public bool Incomplete { get; set; }
    public string? Error { get; set; }

    public void Reset()
    {
        Status = DouyinAutoStatus.Waiting;
        AwemeCount = 0;
        MediaCount = 0;
        Queued = 0;
        SkippedDownloaded = 0;
        Incomplete = false;
        Error = null;
    }

    public void Fail(string message)
    {
        Status = DouyinAutoStatus.Failed;
        Error = message;
    }

    /// <summary>一行摘要，列表右侧显示。</summary>
    public string Summary => Status switch
    {
        DouyinAutoStatus.Waiting => "排队中",
        DouyinAutoStatus.Opening => "打开中…",
        DouyinAutoStatus.Collecting => "已抓到 " + AwemeCount + " 个作品",
        DouyinAutoStatus.Downloading => "提交 " + Queued + " / " + (MediaCount - SkippedDownloaded),
        DouyinAutoStatus.Done => BuildDoneSummary(),
        DouyinAutoStatus.Empty => SkippedDownloaded > 0
            ? "都是已下载的（跳过 " + SkippedDownloaded + " 个）"
            : "这个页面上没抓到作品",
        _ => Error ?? "失败",
    };

    private string BuildDoneSummary()
    {
        var parts = new List<string> { "下载 " + Queued + " 个" };
        if (SkippedDownloaded > 0) parts.Add("跳过 " + SkippedDownloaded + " 个已下载");
        if (Incomplete) parts.Add("轮数用尽，可能没翻完");
        return string.Join("，", parts);
    }
}

/// <summary>目标解析结果。</summary>
public sealed class DouyinTargetParse
{
    public List<DouyinAutoTask> Tasks { get; init; } = new();
    /// <summary>认不出来的原始行 —— 回显给用户，免得他以为写的东西生效了。</summary>
    public List<string> Rejected { get; init; } = new();
    public int Truncated { get; init; }
}

/// <summary>「自动下载」的状态（纯数据；执行循环在页面里，因为它要用 WebView）。</summary>
public sealed class DouyinAutoStore
{
    public static DouyinAutoStore Instance { get; } = new();

    /// <summary>
    /// **名单数量不再限制**（2026-10-30 用户要求：「名单数量限制取消了，不要限制」）。
    ///
    /// 原来这里是 200，超出部分会被静默丢弃（界面提示「超出上限丢弃 N 个」）。
    /// 保留这个常量只是为了不改方法签名，值取 int.MaxValue —— 实际等于不限制。
    /// </summary>
    public const int MaxTargets = int.MaxValue;
    /// <summary>「每个目标最多滚几轮」的档位（一轮 ≈ 700ms，一页约 17~20 条）。</summary>
    public static readonly int[] RoundChoices = { 5, 10, 15, 25, 40, 60, 100 };

    private string _rawText = "";

    /// <summary>
    /// 导入名单时的**文件名（不含扩展名）**，用作下载的顶层文件夹名。
    ///
    /// 用户 2026-10-29：「我导入文件下载的话，加一个功能，创建与文件名同名文件夹，
    /// 先那里面按照文件夹变量和文件名变量保存文件」——
    /// 即 downloads\&lt;名单文件名&gt;\&lt;文件夹模板&gt;\&lt;文件名模板&gt;。
    /// 空 = 不建这层（手贴名单、或用户关掉了这个开关）。
    /// </summary>
    public string ImportFolderName { get; private set; } = "";

    /// <summary>
    /// **本次导入的名单文件名列表（按导入顺序）** —— 2026-12-10 多文件导入配套。
    ///
    /// 单文件时只有一个元素，且与 <see cref="ImportFolderName"/> 一致；
    /// 多文件时每个任务各带自己的 <see cref="DouyinAutoTask.RootFolder"/>，
    /// 全局的 ImportFolderName 会被清空（避免误导），所以界面判断「有没有导入过」
    /// 与「导入了哪些文件」都要改看这个列表。
    /// </summary>
    public List<string> ImportedFileNames { get; private set; } = new();

    /// <summary>有没有通过「导入名单」进来（多文件时为 true，即使 ImportFolderName 是空的）。</summary>
    public bool HasImported => ImportedFileNames.Count > 0;
    private DouyinTargetParse _parsed = new();

    public event Action? Changed;
    private void Notify() => Changed?.Invoke();

    public string RawText => _rawText;
    public List<DouyinAutoTask> Tasks => _parsed.Tasks;
    public List<string> Rejected => _parsed.Rejected;
    public int Truncated => _parsed.Truncated;
    public int Total => _parsed.Tasks.Count;
    public bool HasTargets => _parsed.Tasks.Count > 0;

    public bool Running { get; private set; }
    /// <summary>正在跑第几个（-1 = 还没开始）。</summary>
    public int CurrentIndex { get; private set; } = -1;
    public bool AutoDownload { get; private set; } = true;

    /// <summary>
    /// 是否在保存目录下**按导入的名单文件名建一层文件夹**（用户 2026-10-29 要求加开关）。
    ///
    /// 开（默认）：downloads\&lt;名单文件名&gt;\&lt;文件夹模板&gt;\&lt;文件名模板&gt;
    /// 关：downloads\&lt;文件夹模板&gt;\&lt;文件名模板&gt;（退回到没有这层时的行为）
    /// </summary>
    public bool FolderByName { get; private set; } = true;

    public DouyinAutoTask? Current =>
        CurrentIndex >= 0 && CurrentIndex < _parsed.Tasks.Count ? _parsed.Tasks[CurrentIndex] : null;

    public int SettledCount => _parsed.Tasks.Count(t => t.Status.IsSettled());
    public int SuccessCount => _parsed.Tasks.Count(t => t.Status.IsOk());
    public int ZeroOutputCount => _parsed.Tasks.Count(t => t.Status == DouyinAutoStatus.Empty);
    public int FailedCount => _parsed.Tasks.Count(t => t.Status == DouyinAutoStatus.Failed);
    public int TotalAweme => _parsed.Tasks.Sum(t => t.AwemeCount);
    public int TotalQueued => _parsed.Tasks.Sum(t => t.Queued);
    public int TotalSkipped => _parsed.Tasks.Sum(t => t.SkippedDownloaded);
    public bool AllSettled => HasTargets && SettledCount == Total;

    // ── 持久化（任务队列）────────────────────────────────────

    public string FilePath => Path.Combine(AppPaths.DataDir, "douyin_auto_tasks.json");

    /// <summary>载入上次的名单与选项（切页面/重启都不丢）。</summary>
    public void Load()
    {
        try
        {
            if (!File.Exists(FilePath)) return;
            var node = JsonNode.Parse(File.ReadAllText(FilePath)) as JsonObject;
            if (node is null) return;
            var text = node["rawText"]?.ToString() ?? "";
            if (node["autoDownload"] is JsonNode ad && bool.TryParse(ad.ToString(), out var b)) AutoDownload = b;
            if (node["importFolderName"] is JsonNode fn) ImportFolderName = SanitizeFolderName(fn.ToString());
            if (node["folderByName"] is JsonNode fb && bool.TryParse(fb.ToString(), out var fb2)) FolderByName = fb2;
            if (node["importedFileNames"] is JsonArray ifn)
            {
                ImportedFileNames = ifn
                    .Select(x => SanitizeFolderName(x?.ToString() ?? ""))
                    .Where(n => n.Length > 0)
                    .ToList();
            }
            if (text.Length > 0) SetRawText(text, persist: false);

            // **回填多文件导入的归属**（2026-12-10）：rawText 重新解析后，按 Input 把
            // RootFolder 还回去。解析器对同一份文本产出的 Input 是稳定的，所以能对上。
            if (node["rootFolders"] is JsonObject roots)
            {
                foreach (var t in _parsed.Tasks)
                {
                    var own = roots[t.Input]?.ToString();
                    if (!string.IsNullOrEmpty(own)) t.RootFolder = SanitizeFolderName(own);
                }
            }
        }
        catch (Exception ex)
        {
            Aria2Engine.Log("[抖音自动] 读取名单失败：" + ex.Message);
        }
    }

    public void Save()
    {
        try
        {
            var dir = Path.GetDirectoryName(FilePath);
            if (!string.IsNullOrEmpty(dir)) Directory.CreateDirectory(dir);
            var node = new JsonObject
            {
                ["rawText"] = _rawText,
                ["autoDownload"] = AutoDownload,
                ["importFolderName"] = ImportFolderName,
                ["folderByName"] = FolderByName,
            };

            // **多文件导入时，每个目标的归属也要落盘**（2026-12-10）。
            // 只存 rawText 是不够的：重启后重新解析时拿不到「哪一行来自哪个文件」，
            // 所有目标会退回全局 ImportFolderName，全塞进同一个文件夹。
            // 这里额外存一份 [{id, rootFolder}] 映射，Load 时按 id 回填。
            var roots = new JsonObject();
            foreach (var t in _parsed.Tasks)
            {
                if (t.RootFolder.Length == 0) continue;
                roots[t.Input] = t.RootFolder;
            }
            if (roots.Count > 0) node["rootFolders"] = roots;
            if (ImportedFileNames.Count > 0)
            {
                var arr = new JsonArray();
                foreach (var n in ImportedFileNames) arr.Add(n);
                node["importedFileNames"] = arr;
            }

            var tmp = FilePath + ".tmp";
            File.WriteAllText(tmp, node.ToJsonString(new JsonSerializerOptions { WriteIndented = true }));
            File.Move(tmp, FilePath, overwrite: true);
        }
        catch (Exception ex)
        {
            Aria2Engine.Log("[抖音自动] 保存名单失败：" + ex.Message);
        }
    }

    // ── 写 ──────────────────────────────────────────────────

    /// <summary>更新目标文本并重新解析。运行中不接受修改 —— 换掉列表会让下标错位。</summary>
    public void SetRawText(string v, bool persist = true)
    {
        if (Running || _rawText == v) return;
        _rawText = v;
        // **用户手贴名单（没有经过「导入名单」）→ 清掉上一次导入留下的文件夹名**（2026-10-30）
        // 实测：只粘一个链接，却沿用了上次导入的名单名，文件落进 downloads\收藏\ 里。
        // 「导入名单」那条路径会在 SetRawText 之后紧接着 SetImportFolderName(file.Name)，不受影响。
        if (persist && v.Trim().Length > 0) ImportFolderName = "";
        // 手贴名单 = 没有导入来源，文件列表也要清（否则界面会一直显示「已导入：…」）
        if (persist && v.Trim().Length > 0) ImportedFileNames = new();
        // **先认表格**（用户 2026-10-27：要能直接粘「插眼导出器」导出的 Markdown 名单）。
        // 名单里每行是 | 1 | 作者 | UID | ... | 主页链接 | ... |，整行不是链接，
        // 旧的「一行一个链接」解析会全部判非法。表格能认出来就走表格解析，
        // 认不出来再退回逐行链接解析（两种用法都保留）。
        _parsed = DouyinRoster.LooksLikeRoster(v)
            ? DouyinRoster.Parse(v, MaxTargets)
            : ParseTargets(v, MaxTargets);
        CurrentIndex = -1;
        if (persist) Save();
        Notify();
    }

    public void ClearText() => SetRawText("");

    /// <summary>
    /// 退出程序时清空目标名单与「按文件名建文件夹」那层名字（用户 2026-10-30 要求）。
    ///
    /// 不走 SetRawText / SetImportFolderName：它们都带 `if (Running) return` 或
    /// 变更判重，退出时正跑着就清不掉。这里直接改字段再落盘。
    /// </summary>
    public void ClearOnExit()
    {
        try
        {
            _rawText = "";
            _parsed = new DouyinTargetParse();
            ImportFolderName = "";
            ImportedFileNames = new();
            CurrentIndex = -1;
            Save();
        }
        catch { }
    }

    /// <summary>开关「按文件名建文件夹」。</summary>
    public void SetFolderByName(bool v, bool persist = true)
    {
        if (FolderByName == v) return;
        FolderByName = v;
        if (persist) Save();
        Notify();
    }

    /// <summary>实际要用的顶层文件夹名（开关关掉时返回空 = 不建这层）。</summary>
    public string EffectiveRootFolder => FolderByName ? ImportFolderName : "";

    /// <summary>
    /// **某个任务该用的顶层文件夹名**（2026-12-10 多文件导入）。
    ///
    /// 优先用任务自己的 <see cref="DouyinAutoTask.RootFolder"/>（多文件导入时按各自文件名），
    /// 为空则退回全局 <see cref="ImportFolderName"/>（单文件/手贴名单的老行为）。
    /// 开关关掉时一律返回空 = 不建这层。
    /// </summary>
    public string RootFolderFor(DouyinAutoTask? task)
    {
        if (!FolderByName) return "";
        var own = task?.RootFolder ?? "";
        return own.Length > 0 ? own : ImportFolderName;
    }

    /// <summary>
    /// **同时导入多个名单文件**（2026-12-10 用户要求：「支持同时导入多个文件，顺序执行」）。
    ///
    /// 语义：
    ///   · 按传入顺序（即用户在选择器里的选择顺序）依次解析，任务**首尾相接**排进同一个列表；
    ///   · 每个任务记下自己来自哪个文件（<see cref="DouyinAutoTask.RootFolder"/>），
    ///     下载时各回各的同名文件夹 —— 后导入的不会混进第一个文件的目录；
    ///   · 跑批本来就是 `CurrentIndex` 递增的线性推进，所以「文件A 全跑完 → 文件B」
    ///     自然成立，不需要额外的调度逻辑；
    ///   · **去重是跨文件生效的**：同一个 URL 只保留**第一次出现**的那份（也就归到第一个
    ///     列出它的文件下）。实测确认（2026-12-11 用真实名单跑过）：A 有 ccc333、C 也有
    ///     ccc333 时，C 的那条会被跳过，最终只在 A 的文件夹里下一次。
    ///     这样做的理由：同一作者抓两遍纯属浪费（每抓一遍要开页面、滚动、解析），
    ///     而「跳过几条」的条数会通过 <c>duplicate</c> 返回给界面显示，不是静默丢弃。
    ///
    /// 运行中拒绝导入（换掉列表会让 CurrentIndex 错位）。
    ///
    /// 返回（识别到的目标总数, 被拒行数, 是否因运行中而跳过, 被去重跳过的条数）。
    /// </summary>
    public (int Total, int Rejected, bool Running, int Duplicate) ImportFiles(
        IReadOnlyList<(string FileName, string Text)> files, bool persist = true)
    {
        if (Running) return (0, 0, true, 0);
        if (files is null || files.Count == 0) return (0, 0, false, 0);

        var merged = new DouyinTargetParse();
        // **跨文件共享**的 seen（不是每个文件一份）：同一个 URL 只保留第一次出现的那条。
        var seen = new HashSet<string>(StringComparer.Ordinal);
        var duplicate = 0;
        var truncated = 0;

        foreach (var (fileName, text) in files)
        {
            var folder = SanitizeFolderName(fileName ?? "");
            // 逐文件解析（表格名单 / 一行一链接 两种都认，与单文件路径完全一致）
            var one = DouyinRoster.LooksLikeRoster(text ?? "")
                ? DouyinRoster.Parse(text ?? "", MaxTargets)
                : ParseTargets(text ?? "", MaxTargets);

            truncated += one.Truncated;
            merged.Rejected.AddRange(one.Rejected);

            foreach (var t in one.Tasks)
            {
                if (!seen.Add(t.Url))
                {
                    duplicate++;      // 已经在更早的文件里出现过 → 跳过，但要计数
                    continue;
                }
                t.RootFolder = folder;
                merged.Tasks.Add(t);
            }
        }

        _rawText = "";                      // 导入后大输入框留空（沿用 2026-10-31 的行为）
        _parsed = merged;
        // 单文件时保留「最近导入的文件名」给界面显示与旧逻辑兜底；多文件时清空，
        // 因为归属已经记在任务级了，全局值再留着会误导。
        ImportFolderName = files.Count == 1 ? SanitizeFolderName(files[0].FileName ?? "") : "";
        // 无论单文件还是多文件，都记下「导入了哪些文件」——界面判断有没有导入过看它。
        ImportedFileNames = files
            .Select(f => SanitizeFolderName(f.FileName ?? ""))
            .Where(n => n.Length > 0)
            .ToList();
        CurrentIndex = -1;
        if (persist) Save();
        Notify();
        return (merged.Tasks.Count, merged.Rejected.Count, false, duplicate);
    }

    public void SetImportFolderName(string v, bool persist = true)
    {
        var name = SanitizeFolderName(v ?? "");
        if (ImportFolderName == name) return;
        ImportFolderName = name;
        if (persist) Save();
        Notify();
    }

    /// <summary>把文件名变成合法的单级目录名（去掉扩展名与非法字符）。</summary>
    public static string SanitizeFolderName(string fileName)
    {
        var s = (fileName ?? "").Trim();
        if (s.Length == 0) return "";
        // 去掉扩展名（.md / .txt / .markdown）
        var dot = s.LastIndexOf('.');
        if (dot > 0) s = s[..dot];
        foreach (var c in Path.GetInvalidFileNameChars()) s = s.Replace(c, '_');
        s = s.Trim().TrimEnd('.');
        return s.Length > 80 ? s[..80] : s;
    }

    public void SetAutoDownload(bool v, bool persist = true)
    {
        if (AutoDownload == v) return;
        AutoDownload = v;
        if (persist) Save();
        Notify();
    }

    /// <summary>开始跑批（列表为空时什么都不做）。</summary>
    public void Start()
    {
        if (Running || _parsed.Tasks.Count == 0) return;
        foreach (var t in _parsed.Tasks) t.Reset();
        CurrentIndex = 0;
        Running = true;
        Notify();
    }

    /// <summary>请求停止。当前这一轮会跑完（循环里会看到 Running == false 提前退出）。</summary>
    public void Stop()
    {
        if (!Running) return;
        Running = false;
        Notify();
    }

    public void Advance()
    {
        CurrentIndex++;
        Notify();
    }

    /// <summary>界面需要重画时调（跑批过程中每滚一轮都会调）。</summary>
    public void Refresh() => Notify();

    /// <summary>
    /// 从一段文本里解析出待处理的目标。**一行一个**。
    /// 支持的写法：作者主页 / 作品 / 短链 / 纯作品 ID / 分享口令（整段粘进来也能认）。
    /// 空行忽略；同一个地址只保留第一次出现的那个。
    /// </summary>
    public static DouyinTargetParse ParseTargets(string text, int maxTargets = MaxTargets)
    {
        var tasks = new List<DouyinAutoTask>();
        var rejected = new List<string>();
        var seen = new HashSet<string>();
        var truncated = 0;

        foreach (var line in (text ?? "").Split('\n'))
        {
            var raw = line.Trim().TrimEnd('\r');
            if (raw.Length == 0) continue;

            var url = DouyinUrl.Normalize(raw);
            if (url is null) { rejected.Add(raw); continue; }
            if (!seen.Add(url)) continue;
            // **不再限制名单数量**（2026-10-30 用户要求）
            tasks.Add(new DouyinAutoTask(raw, url));
        }

        return new DouyinTargetParse { Tasks = tasks, Rejected = rejected, Truncated = truncated };
    }
}

/// <summary>单个目标的收集器（跑批时每个目标一份干净的收集结果）。</summary>
public sealed class DouyinAutoCollector
{
    private readonly List<DouyinItem> _items = new();
    private readonly HashSet<string> _ids = new();
    private int _aweme;

    /// <summary>
    /// 目标作者的 sec_uid（构造时传入）。空串 = 不做作者校验（单条作品页、手动粘的短链等
    /// 拿不到 sec_uid 的场景，保持旧行为，不能因为校验不出而全丢）。
    ///
    /// **为什么必须有这道校验**（2026-11-20 用户实测事故）：抖音作者主页往下滚时会
    /// 混入推荐流作品，接口上报的 `author.uid/sec_uid` 与目标作者不同。
    /// 原来收集器只按媒体 id 去重、组装时只按台账判重，全链路没有一处看作者，
    /// 于是「作者 · 睡睡泽」这一轮把 15 个别人的作品当成他的提交下载，
    /// 台账也被写成已下载，用户取消下载后台账还留着 —— 真作品反而被「跳过已下载」挡掉。
    /// </summary>
    public string ExpectedSecUid { get; init; } = "";

    /// <summary>原始 aweme 条数（图集只算一条）。</summary>
    public int AwemeCount => _aweme;
    public int Count => _items.Count;
    public List<DouyinItem> Items => _items;

    /// <summary>因作者不匹配被丢弃的媒体条数（诊断用）。</summary>
    public int RejectedByAuthor { get; private set; }
    /// <summary>因作者不匹配被丢弃的**作品** id（图集的多张图只算一次）。</summary>
    private readonly HashSet<string> _rejectedPosts = new(StringComparer.Ordinal);
    public int RejectedPostCount => _rejectedPosts.Count;
    /// <summary>被丢弃的作品里出现过的作者名（只留前 3 个，用于日志说明「混进来了谁」）。</summary>
    private readonly List<string> _rejectedAuthors = new();
    public IReadOnlyList<string> RejectedAuthors => _rejectedAuthors;

    public void NoteAweme(int n)
    {
        if (n > 0) _aweme += n;
    }

    /// <summary>并入一批媒体，返回真正新增的条数。</summary>
    public int Ingest(IEnumerable<DouyinItem> incoming)
    {
        var added = 0;
        foreach (var m in incoming)
        {
            if (!IsFromTargetAuthor(m))
            {
                RejectedByAuthor++;
                if (!string.IsNullOrEmpty(m.PostId)) _rejectedPosts.Add(m.PostId);
                var who = m.UserName ?? "";
                if (who.Length > 0 && _rejectedAuthors.Count < 3 && !_rejectedAuthors.Contains(who))
                    _rejectedAuthors.Add(who);
                continue;
            }
            if (_ids.Add(m.Id)) { _items.Add(m); added++; }
        }
        return added;
    }

    /// <summary>
    /// 这条媒体是不是目标作者的。
    ///
    /// 判据顺序（**宁可放过也不能误杀**）：
    ///   1. 没设 <see cref="ExpectedSecUid"/> → 一律通过（无法校验的入口保持旧行为）；
    ///   2. 条目没上报 sec_uid → 通过（老版本拦截脚本 / 某些端点不带 author）；
    ///   3. 两者相等 → 通过；
    ///   4. 其余 → 判为别人的作品，丢弃。
    ///
    /// 只比 sec_uid 不比数字 uid：主页 URL 里只有 sec_uid，数字 uid 拿不到，
    /// 单边有值的比较只会误杀。
    /// </summary>
    private bool IsFromTargetAuthor(DouyinItem m)
    {
        if (string.IsNullOrEmpty(ExpectedSecUid)) return true;
        var got = m.UserSecUid ?? "";
        if (got.Length == 0) return true;
        return string.Equals(got, ExpectedSecUid, StringComparison.Ordinal);
    }
}
