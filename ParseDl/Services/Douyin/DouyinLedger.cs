using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text;
using System.Text.Encodings.Web;
using System.Text.Json;
using System.Text.Json.Nodes;

namespace ParseDl.Services.Douyin;

/// <summary>台账记录状态：pending = 已提交还没全成功；done = 全部任务成功（真正的「已下载」）。</summary>
public enum DouyinLedgerState { Pending, Done }

/// <summary>台账侧看到的工作状态（由调用方从 AriaStatus 映射过来）。</summary>
public enum DouyinTaskState { Complete, Failed, Running, Unknown }

/// <summary>一条下载记录（作品粒度）。</summary>
public sealed class DouyinDownloadRecord
{
    public string AwemeId { get; init; } = "";
    /// <summary>下载时间（epoch millis）。v1 老记录没有这个值。</summary>
    public long? At { get; init; }
    public string? Title { get; init; }
    public string? Author { get; init; }
    public DouyinLedgerState State { get; init; } = DouyinLedgerState.Done;
    /// <summary>这条作品提交过的任务 id（aria2 gid）。只用于推进 Pending → Done。</summary>
    public List<string> TaskIds { get; init; } = new();
    /// <summary>
    /// 这条作品的落盘目录（v3 可选字段，向后兼容）。
    ///
    /// 用途：aria2 的 gid 重启后可能查不到（会话没持久化），那时还能按
    /// 「目录里有文件」判定它确实下完了 —— 比一直卡在 pending 强。
    /// </summary>
    public string? Dir { get; init; }

    public bool IsDone => State == DouyinLedgerState.Done;
    public DateTime? Time => At is null ? null : DateTimeOffset.FromUnixTimeMilliseconds(At.Value).LocalDateTime;
}

/// <summary>
/// 「已下载」台账 —— 对齐 Flutter 版 lib/services/douyin_ledger.dart。
///
/// **粒度是「作品」而不是「文件」**（键 = aweme_id）：一条图文里少下了一张图，
/// 整条作品也算已下载，这样「跳过已下载 N 个」的数字才和作品数对得上。
///
/// ### 为什么从 JSON 对象改成 JSONL（2026-11-29）
///
/// 旧实现把全部记录塞进一个 JSON 对象的 `items` 里，**每次改动都整份序列化 + 覆盖重写**：
/// 改动量 1 条和 20000 条成本一样。实测 20000 条 / 6.2 MB 时，批量抓 300 个作品
/// （每个作品约 3.2 个文件，`Advance` 每个完成事件触发一次）累计落盘 1.9~5.9 GB，
/// 且整个序列化在 `lock(_gate)` 内完成 —— 期间台账对外完全锁死，界面上所有
/// `Contains()` 都得排队。
///
/// 用户裁定「台账不做定期清理、长期累积」（2026-11-29），所以还删掉了原来
/// `MaxRecords = 20000` 的裁剪 —— 一年约 40 万条，按旧写法单次落盘就是 124 MB，
/// 批量一次 2~5 GB。**只压频率（防抖）救不了这个问题，必须换增量格式。**
///
/// 现方案：一行一条 JSON（JSONL），追加写。
///   · **写入 O(1)**：一次 `FileMode.Append` 只写改动的那几条（实测约 184 B/行），
///     与台账总大小完全无关；
///   · **last-write-wins**：同一作品状态变了就再追加一行，读取时后出现的覆盖先出现的；
///   · **删除用 tombstone**：JSONL 没法从中间删行，写 `{"id":…,"_del":true}`，读时跳过；
///   · **压实**：追加必然留下历史行，启动时若「总行数 &gt; 存活记录数 × <see cref="CompactFactor"/>」
///     就整份重写一次（写 `.tmp` → 校验行数 → 才 Move，中途断掉原文件不受影响）。
///
/// 崩溃只会让**最后半行**不完整，解析时跳过坏行即可，不会整份丢。
/// 首次启动自动迁移旧 `.json`，旧文件改名为 `.bak_migrated_时间` 留底。
/// </summary>
public sealed class DouyinLedger
{
    public const string FileName = "douyin_downloaded.jsonl";
    /// <summary>迁移前的旧文件名（JSON 对象形态）。只在首次迁移时读一次。</summary>
    public const string LegacyFileName = "douyin_downloaded.json";
    public const int FormatVersion = 3;

    /// <summary>
    /// 压实阈值：总行数超过「存活记录数 × 该倍数」时，启动时整份重写一遍。
    /// 数字越大 → 读得越慢但压实越少；越低 → 文件更小但压得更勤。
    /// </summary>
    public const int CompactFactor = 3;

    private readonly object _gate = new();
    private Dictionary<string, DouyinDownloadRecord> _records = new();
    private bool _loaded;

    public string FilePath => Path.Combine(AppPaths.DataDir, FileName);
    private static string LegacyPath => Path.Combine(AppPaths.DataDir, LegacyFileName);

    /// <summary>写行用的序列化参数：不缩进（JSONL 一行一条），中文不转义（省 ~40% 体积）。</summary>
    private static readonly JsonSerializerOptions LineOpts = new()
    {
        WriteIndented = false,
        Encoder = JavaScriptEncoder.UnsafeRelaxedJsonEscaping,
    };

    public bool Loaded { get { lock (_gate) return _loaded; } }

    /// <summary>台账里的全部条目数（含还在下的）—— 「跳过已下载」按这个集合判。</summary>
    public int Count { get { lock (_gate) { EnsureLoaded(); return _records.Count; } } }

    /// <summary>已下完的作品数 —— 界面上「已下载 N 个」用它。</summary>
    public int DoneCount { get { lock (_gate) { EnsureLoaded(); return _records.Values.Count(r => r.IsDone); } } }

    public bool Contains(string awemeId)
    {
        lock (_gate)
        {
            EnsureLoaded();
            // **只有「真的下完」才算下载过**（2026-10-30 用户要求）。
            //
            // 原来这里是 `_records.ContainsKey(awemeId)` —— 只要台账里有这条就返回 true，
            // 不管状态是 pending 还是 done。结果：入队时 MarkQueued 记一笔 pending，
            // 一旦下载失败（代理抖动、403 过期直链等），那条记录就**永远停在 pending**，
            // 而「跳过已下载」把它当成已下过 —— 实测台账里 240 条全是 pending、
            // 磁盘上一个文件都没有，用户填什么链接都被跳过。
            //
            // 用户的原话（也说过一次）：「下载先推送，下载结束再写入台账」。
            // 所以 pending 的语义是「已推送、正在下，别重复提交」——
            // 它该拦的是「同一批次里重复提交」，而不是「以后永远不再下」。
            // 这里只认 done。
            return !string.IsNullOrEmpty(awemeId)
                && _records.TryGetValue(awemeId, out var rec)
                && rec.IsDone;
        }
    }

    /// <summary>
    /// 是否**正在下载中**（pending）。用于「同一批次内别重复提交」，
    /// 与「已下载过、以后跳过」是两件事，别混用。
    /// </summary>
    public bool IsPending(string awemeId)
    {
        lock (_gate)
        {
            EnsureLoaded();
            return !string.IsNullOrEmpty(awemeId)
                && _records.TryGetValue(awemeId, out var rec)
                && !rec.IsDone;
        }
    }

    public bool ContainsMedia(string? postId) => !string.IsNullOrEmpty(postId) && Contains(postId!);

    /// <summary>已下完的记录，按下载时间从新到旧；没有时间的（老记录）排最后。</summary>
    public List<DouyinDownloadRecord> Records
    {
        get
        {
            lock (_gate)
            {
                EnsureLoaded();
                var list = _records.Values.Where(r => r.IsDone).ToList();
                list.Sort((a, b) =>
                {
                    if (a.At is null && b.At is null) return string.CompareOrdinal(a.AwemeId, b.AwemeId);
                    if (a.At is null) return 1;
                    if (b.At is null) return -1;
                    return b.At.Value.CompareTo(a.At.Value);
                });
                return list;
            }
        }
    }

    public void Load()
    {
        lock (_gate)
        {
            EnsureLoaded();
        }
    }

    private void EnsureLoaded()
    {
        if (_loaded) return;
        _loaded = true;
        try
        {
            if (File.Exists(FilePath))
            {
                var (map, lines) = ReadJsonLines(FilePath);
                _records = map;
                // 追加写会留下历史行（同一 id 的多条状态 + tombstone）。
                // 行数膨胀到存活记录数的 CompactFactor 倍以上就压一次。
                if (NeedsCompact(lines, _records.Count))
                {
                    Aria2Engine.Log($"[抖音台账] 需要压实：{lines} 行 / 存活 {_records.Count} 条");
                    Compact();
                }
                return;
            }

            // 首次运行新版本：把旧 JSON 对象迁移成 JSONL。
            if (File.Exists(LegacyPath))
            {
                var moved = MigrateLegacy(LegacyPath, FilePath, Decode, out var count, out var bakName);
                if (moved)
                {
                    _records = ReadJsonLines(FilePath).Map;
                    Aria2Engine.Log($"[抖音台账] 已迁移为 JSONL：{count} 条；旧文件留存为 {bakName}");
                }
                else if (File.Exists(LegacyPath))
                {
                    // 迁移失败：仍按旧文件读，至少不丢数据（下次启动再试迁移）
                    _records = Decode(File.ReadAllText(LegacyPath));
                    Aria2Engine.Log("[抖音台账] 迁移未完成，本次仍按旧格式读取：" + (bakName ?? ""));
                }
            }
        }
        catch (Exception ex)
        {
            Aria2Engine.Log("[抖音台账] 读取失败：" + ex.Message);
            _records = new();
        }
    }

    /// <summary>
    /// 把旧 JSON 对象台账迁移成 JSONL。**可独立测试**（不依赖 AppPaths）。
    ///
    /// 顺序：解析旧文件 → 写新 JSONL（写 .tmp → 校验行数 → 才 Move）→ 旧文件改名留底。
    /// 任一步失败都返回 false 且**不动旧文件**，调用方继续按旧格式读，下次启动重试。
    /// </summary>
    internal static bool MigrateLegacy(
        string legacyPath, string jsonlPath,
        Func<string, Dictionary<string, DouyinDownloadRecord>> decoder,
        out int count, out string? backupName)
    {
        count = 0;
        backupName = null;
        try
        {
            var map = decoder(File.ReadAllText(legacyPath));
            count = map.Count;

            var sb = new StringBuilder(map.Count * 200);
            foreach (var e in map.Values)
                sb.Append(LineOf(e)).Append('\n');

            var tmp = jsonlPath + ".tmp";
            File.WriteAllText(tmp, sb.ToString(), new UTF8Encoding(false));

            // 校验：行数必须与条数相等，否则不覆盖
            var wrote = 0;
            using (var fs = new FileStream(tmp, FileMode.Open, FileAccess.Read, FileShare.Read))
            using (var r = new StreamReader(fs, Encoding.UTF8))
            {
                string? l;
                while ((l = r.ReadLine()) is not null)
                    if (l.Length > 0) wrote++;
            }
            if (wrote != count)
            {
                try { File.Delete(tmp); } catch { }
                backupName = $"行数校验失败：内存 {count} 条 / 写入 {wrote} 行";
                return false;
            }

            File.Move(tmp, jsonlPath, overwrite: true);

            // 新文件已就位，旧文件改名留底（改名失败不算迁移失败）
            backupName = legacyPath + ".bak_migrated_" + DateTime.Now.ToString("yyyyMMdd_HHmmss");
            try { File.Move(legacyPath, backupName, overwrite: false); }
            catch (Exception ex)
            {
                Aria2Engine.Log("[抖音台账] 旧文件改名失败（迁移已成功，不影响使用）：" + ex.Message);
            }
            return true;
        }
        catch (Exception ex)
        {
            backupName = ex.Message;
            return false;
        }
    }

    // ── JSONL 读 ─────────────────────────────────────────────

    /// <summary>
    /// 扫一遍 JSONL。**后出现的行覆盖先出现的**（last-write-wins），
    /// `_del` 行把该 id 从结果里去掉。坏行（崩溃留下的半行）跳过，不影响其他行。
    /// 返回（映射表, 实际行数）—— 行数用来判压实。
    /// </summary>
    internal static (Dictionary<string, DouyinDownloadRecord> Map, int Lines) ReadJsonLines(string path)
    {
        var map = new Dictionary<string, DouyinDownloadRecord>();
        var lines = 0;
        using var fs = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite);
        using var reader = new StreamReader(fs, Encoding.UTF8);
        string? line;
        while ((line = reader.ReadLine()) is not null)
        {
            if (line.Length == 0) continue;
            lines++;
            try
            {
                if (JsonNode.Parse(line) is not JsonObject o) continue;
                var id = Str(o["id"]);
                if (string.IsNullOrEmpty(id)) continue;

                // tombstone：这条作品被删了
                if (o["_del"] is JsonValue dv && dv.TryGetValue<bool>(out var del) && del)
                {
                    map.Remove(id);
                    continue;
                }

                var f = o["f"] as JsonArray;
                var t = o["t"];
                map[id] = new DouyinDownloadRecord
                {
                    AwemeId = id,
                    At = t is null ? null : (long.TryParse(t.ToString(), out var at) ? at : null),
                    Title = Str(o["text"]),
                    Author = Str(o["user"]),
                    // Done 是缺省态，不写 s 字段
                    State = (o["s"]?.ToString() == "pending") ? DouyinLedgerState.Pending : DouyinLedgerState.Done,
                    Dir = Str(o["d"]),
                    TaskIds = f is null ? new List<string>()
                        : f.Select(x => x?.ToString() ?? "").Where(x => x.Length > 0).ToList(),
                };
            }
            catch
            {
                // 半行 / 坏行：跳过。崩溃最多毁掉最后一行。
            }
        }
        return (map, lines);
    }

    /// <summary>一条记录序列化成一个 JSONL 行。</summary>
    internal static string LineOf(DouyinDownloadRecord e)
    {
        var o = new JsonObject { ["id"] = e.AwemeId };
        if (e.At is not null) o["t"] = e.At.Value;
        if (e.Title is not null) o["text"] = e.Title;
        if (e.Author is not null) o["user"] = e.Author;
        // Done 是缺省态，不写字段
        if (!e.IsDone) o["s"] = "pending";
        if (!string.IsNullOrEmpty(e.Dir)) o["d"] = e.Dir;
        if (e.TaskIds.Count > 0)
        {
            var arr = new JsonArray();
            foreach (var t in e.TaskIds) arr.Add(t);
            o["f"] = arr;
        }
        return o.ToJsonString(LineOpts);
    }

    internal static string TombstoneLineOf(string id)
        => new JsonObject { ["id"] = id, ["_del"] = true }.ToJsonString(LineOpts);

    /// <summary>是否该压实：总行数超过「存活记录数 × CompactFactor」。自测直接调它。</summary>
    internal static bool NeedsCompact(int lines, int liveCount)
        => lines > liveCount * CompactFactor;

    // ── JSONL 写 ─────────────────────────────────────────────

    /// <summary>追加这些记录（每条一行）。O(改动条数)，与台账总大小无关。</summary>
    private bool Append(IReadOnlyCollection<DouyinDownloadRecord> recs)
    {
        if (recs.Count == 0) return true;
        var sb = new StringBuilder(recs.Count * 200);
        foreach (var e in recs)
        {
            sb.Append(LineOf(e));
            sb.Append('\n');
        }
        return AppendRaw(sb.ToString());
    }

    /// <summary>追加删除标记。</summary>
    private bool AppendTombstones(IReadOnlyCollection<string> ids)
    {
        if (ids.Count == 0) return true;
        var sb = new StringBuilder(ids.Count * 48);
        foreach (var id in ids)
        {
            if (string.IsNullOrEmpty(id)) continue;
            sb.Append(TombstoneLineOf(id));
            sb.Append('\n');
        }
        return sb.Length > 0 && AppendRaw(sb.ToString());
    }

    /// <summary>
    /// 真正落盘：追加一行/几行并**强制刷到磁盘**（`Flush(true)`）。
    /// 崩溃最多让最后一行不完整，读取时那行被跳过；前面的行都完整。
    /// </summary>
    private bool AppendRaw(string text)
    {
        if (string.IsNullOrEmpty(text)) return true;
        try
        {
            var dir = Path.GetDirectoryName(FilePath);
            if (!string.IsNullOrEmpty(dir)) Directory.CreateDirectory(dir);
            var bytes = Encoding.UTF8.GetBytes(text);
            using var fs = new FileStream(FilePath, FileMode.Append, FileAccess.Write, FileShare.Read);
            fs.Write(bytes, 0, bytes.Length);
            fs.Flush(flushToDisk: true);
            return true;
        }
        catch (Exception ex)
        {
            Aria2Engine.Log("[抖音台账] 追加写入失败：" + ex.Message);
            return false;
        }
    }

    /// <summary>
    /// 整份重写（压实 / 清空 / 迁移用）。**先写 .tmp → 校验行数 → 才覆盖**，
    /// 中途失败或断电时原文件原封不动。校验不通过就放弃，宁可文件大也不丢数据。
    /// </summary>
    private bool Rewrite()
    {
        try
        {
            var dir = Path.GetDirectoryName(FilePath);
            if (!string.IsNullOrEmpty(dir)) Directory.CreateDirectory(dir);

            var sb = new StringBuilder(_records.Count * 200);
            foreach (var e in _records.Values)
            {
                sb.Append(LineOf(e));
                sb.Append('\n');
            }

            var tmp = FilePath + ".tmp";
            File.WriteAllText(tmp, sb.ToString(), new UTF8Encoding(false));

            // 校验：非空行数必须与内存记录数完全相等
            var wrote = 0;
            using (var fs = new FileStream(tmp, FileMode.Open, FileAccess.Read, FileShare.Read))
            using (var r = new StreamReader(fs, Encoding.UTF8))
            {
                string? l;
                while ((l = r.ReadLine()) is not null)
                    if (l.Length > 0) wrote++;
            }
            if (wrote != _records.Count)
            {
                Aria2Engine.Log($"[抖音台账] 重写校验失败：内存 {_records.Count} 条 / 写入 {wrote} 行，放弃覆盖");
                try { File.Delete(tmp); } catch { }
                return false;
            }

            File.Move(tmp, FilePath, overwrite: true);
            return true;
        }
        catch (Exception ex)
        {
            Aria2Engine.Log("[抖音台账] 重写失败：" + ex.Message);
            return false;
        }
    }

    /// <summary>压实：把历史行清成「一条记录一行」。先留一份 `.precompact` 备份。</summary>
    private void Compact()
    {
        try
        {
            if (File.Exists(FilePath)) File.Copy(FilePath, FilePath + ".precompact", overwrite: true);
        }
        catch { }

        var before = _records.Count;
        if (Rewrite())
            Aria2Engine.Log($"[抖音台账] 压实完成：存活 {before} 条（旧文件备份为 .precompact）");
        else
            Aria2Engine.Log("[抖音台账] 压实失败，保留原文件");
    }

    /// <summary>
    /// 把待落盘的改动立刻写下去。追加写本身已是即时落盘，这里只是给退出路径
    /// 一个统一的收尾入口（保留方法名是为了调用方语义清楚）。
    /// </summary>
    public bool Flush() => true;

    // ── 解析旧格式（迁移用） ─────────────────────────────────

    /// <summary>解析旧台账：v3 / v2 / v1 都认；形状不对整份丢弃。</summary>
    private static Dictionary<string, DouyinDownloadRecord> Decode(string raw)
    {
        var outMap = new Dictionary<string, DouyinDownloadRecord>();
        try
        {
            var node = JsonNode.Parse(raw) as JsonObject;
            if (node is null) return outMap;

            var items = node["items"] as JsonObject;
            var ver = node["version"];
            var version = ver is null ? -1 : (int.TryParse(ver.ToString(), out var v) ? v : -1);

            if ((version == FormatVersion || version == 2) && items is not null)
            {
                foreach (var kv in items)
                {
                    if (string.IsNullOrEmpty(kv.Key)) continue;
                    if (kv.Value is not JsonObject o) continue;
                    var t = o["t"];
                    var f = o["f"] as JsonArray;
                    outMap[kv.Key] = new DouyinDownloadRecord
                    {
                        AwemeId = kv.Key,
                        At = t is null ? null : (long.TryParse(t.ToString(), out var at) ? at : null),
                        Title = Str(o["text"]),
                        Author = Str(o["user"]),
                        // v2 没有 s，缺省按「已下载」
                        State = (o["s"]?.ToString() == "pending") ? DouyinLedgerState.Pending : DouyinLedgerState.Done,
                        Dir = Str(o["d"]),
                        TaskIds = f is null ? new List<string>()
                            : f.Select(x => x?.ToString() ?? "").Where(x => x.Length > 0).ToList(),
                    };
                }
                return outMap;
            }

            // v1（以及任何 {id: true} 形状）
            foreach (var kv in node)
            {
                if (string.IsNullOrEmpty(kv.Key)) continue;
                if (kv.Value is JsonValue jv && jv.TryGetValue<bool>(out var b) && b)
                    outMap[kv.Key] = new DouyinDownloadRecord { AwemeId = kv.Key };
            }
        }
        catch
        {
            // 整份丢弃
        }
        return outMap;
    }

    private static string? Str(JsonNode? n)
    {
        var s = n?.ToString()?.Trim();
        return string.IsNullOrEmpty(s) ? null : s;
    }

    /// <summary>时间戳保证严格递增：同一毫秒内连续标记多条时顺序才确定。</summary>
    private long NextStamp()
    {
        var now = DateTimeOffset.Now.ToUnixTimeMilliseconds();
        long maxAt = 0;
        foreach (var r in _records.Values)
            if (r.At is not null && r.At.Value > maxAt) maxAt = r.At.Value;
        return now > maxAt ? now : maxAt + 1;
    }

    /// <summary>
    /// 记为「已提交下载」（作品粒度，记成 Pending）。
    /// 入队成功 ≠ 拿到文件，之后由 <see cref="Advance"/> 按任务结局转成已下载或撤销。
    /// </summary>
    public void MarkQueued(IReadOnlyDictionary<string, (List<string> TaskIds, string? Title, string? Author, string? Dir)> byAweme)
    {
        if (byAweme.Count == 0) return;
        lock (_gate)
        {
            EnsureLoaded();
            long? stamp = null;
            long TakeStamp() => stamp ??= NextStamp();
            var touched = new List<DouyinDownloadRecord>();

            foreach (var kv in byAweme)
            {
                var id = kv.Key;
                if (string.IsNullOrEmpty(id)) continue;
                _records.TryGetValue(id, out var old);
                var (taskIds, title, author, dir) = kv.Value;

                if (old is null)
                {
                    var rec = new DouyinDownloadRecord
                    {
                        AwemeId = id,
                        At = TakeStamp(),
                        Title = title,
                        Author = author,
                        State = DouyinLedgerState.Pending,
                        TaskIds = taskIds,
                        Dir = dir ?? old?.Dir,
                    };
                    _records[id] = rec;
                    touched.Add(rec);
                }
                else if (!old.IsDone && !SameTaskIds(old.TaskIds, taskIds))
                {
                    // 同一作品再次提交（失败后重试）—— 换成新任务 id，不并集：
                    // 旧的失败任务留着会让 Advance 把刚下好的作品又撤销
                    var rec = new DouyinDownloadRecord
                    {
                        AwemeId = id,
                        At = old.At,
                        Title = old.Title ?? title,
                        Author = old.Author ?? author,
                        State = DouyinLedgerState.Pending,
                        TaskIds = taskIds,
                        Dir = dir ?? old?.Dir,
                    };
                    _records[id] = rec;
                    touched.Add(rec);
                }
            }

            if (touched.Count == 0) return;
            Append(touched);
        }
    }

    /// <summary>直接记为已下载（不给任务 id 时用）。已算已下载的不覆盖时间。</summary>
    public void MarkDone(IEnumerable<string> awemeIds, string? title = null, string? author = null)
    {
        lock (_gate)
        {
            EnsureLoaded();
            long? stamp = null;
            long TakeStamp() => stamp ??= NextStamp();
            var touched = new List<DouyinDownloadRecord>();
            foreach (var id in awemeIds)
            {
                if (string.IsNullOrEmpty(id)) continue;
                _records.TryGetValue(id, out var old);
                if (old is not null && old.IsDone) continue;
                var rec = new DouyinDownloadRecord
                {
                    AwemeId = id,
                    At = old?.At ?? TakeStamp(),
                    Title = old?.Title ?? title,
                    Author = old?.Author ?? author,
                    // **保留落盘目录**（原来这里漏了，Done 记录丢了 Dir 就没法按
                    // 「目录里有文件」兜底判定，重启后 gid 查不到时会重复下载）
                    Dir = old?.Dir,
                };
                _records[id] = rec;
                touched.Add(rec);
            }
            if (touched.Count == 0) return;
            Append(touched);
        }
    }

    /// <summary>所有「还没下完」的记录里记着的任务 id —— 用来跨重启补查 aria2。</summary>
    public List<string> PendingTaskIds()
    {
        lock (_gate)
        {
            EnsureLoaded();
            var outList = new List<string>();
            foreach (var r in _records.Values)
            {
                if (r.IsDone) continue;
                foreach (var g in r.TaskIds)
                    if (!string.IsNullOrEmpty(g) && !outList.Contains(g)) outList.Add(g);
            }
            return outList;
        }
    }

    /// <summary>
    /// 按任务的实际结局推进台账，返回是否变化。
    ///   · 任一任务 Failed → 撤掉这条记录（下次刷到同一作品能重试）；
    ///   · 查得到的任务全部 Complete → 转成 Done；
    ///   · 还有 Running → 保持在下；
    ///   · 全部 Unknown（任务被重试换掉/被删）→ 保持原状，不猜。
    /// </summary>
    public bool Advance(Func<string, DouyinTaskState> statusOf)
    {
        lock (_gate)
        {
            EnsureLoaded();
            var touched = new List<DouyinDownloadRecord>();
            var removed = new List<string>();
            foreach (var id in _records.Keys.ToList())
            {
                var r = _records[id];
                if (r.IsDone) continue;
                if (r.TaskIds.Count == 0) continue;

                var known = r.TaskIds.Select(statusOf)
                    .Where(s => s != DouyinTaskState.Unknown).ToList();
                if (known.Count == 0)
                {
                    // **gid 查不到时的兜底**（2026-10-30）：aria2 会话没持久化，重启后上一进程的
                    // gid 就永远查不到了 —— 光凭 Unknown 只能一直挂着。改成看落盘目录：
                    // 目录里确实有文件，就认定它下完了。没文件则保持原状（不猜、也不撤）。
                    if (HasAnyFile(r.Dir))
                    {
                        var rec = new DouyinDownloadRecord
                        {
                            AwemeId = id,
                            At = NextStamp(),
                            Title = r.Title,
                            Dir = r.Dir,
                            Author = r.Author,
                        };
                        _records[id] = rec;
                        touched.Add(rec);
                    }
                    continue;
                }

                if (known.Any(s => s == DouyinTaskState.Failed))
                {
                    // **不能整条删**（2026-11-01 修「我明明下载了，台账却显示没下载」）。
                    //
                    // 原来这里 `_records.Remove(id)`：只要这个作品有一条任务失败（BGM 音轨、
                    // 实况配对视频、重复提交的旧 gid 都很容易失败），整条记录就从台账里消失。
                    // 而同一作品的其它任务可能**早就下好了** —— 于是文件在盘上、台账没记录，
                    // 下次抓取又整条重下。
                    //
                    // 现在改成：先看这个作品的目录里有没有落下东西。
                    //   · 有文件 → 认定已下载，转成 Done（宁可多认，不要重复下几千个）；
                    //   · 没文件 → 才删记录，允许下次重试。
                    if (HasAnyFile(r.Dir))
                    {
                        var rec = new DouyinDownloadRecord
                        {
                            AwemeId = id,
                            At = NextStamp(),
                            Title = r.Title,
                            Dir = r.Dir,
                            Author = r.Author,
                        };
                        _records[id] = rec;
                        touched.Add(rec);
                    }
                    else
                    {
                        _records.Remove(id);
                        removed.Add(id);
                    }
                    continue;
                }
                if (known.All(s => s == DouyinTaskState.Complete))
                {
                    var rec = new DouyinDownloadRecord
                    {
                        AwemeId = id,
                        At = NextStamp(),
                        Title = r.Title,
                        Dir = r.Dir,
                        Author = r.Author,
                    };
                    _records[id] = rec;
                    touched.Add(rec);
                }
            }
            if (touched.Count == 0 && removed.Count == 0) return false;
            Append(touched);
            AppendTombstones(removed);
            return true;
        }
    }

    /// <summary>
    /// 这个作品的落地目录里是否已经有文件。
    ///
    /// 用途：aria2 的 gid 查不到（重启后会话没持久化）或某条任务失败时，
    /// **用磁盘事实兜底**，避免「文件在盘上、台账没记录」→ 下次重复下载。
    /// </summary>
    private static bool HasAnyFile(string? dir)
    {
        try
        {
            return !string.IsNullOrEmpty(dir) && Directory.Exists(dir)
                && Directory.EnumerateFiles(dir).Any();
        }
        catch { return false; }
    }

    public void Remove(string awemeId)
    {
        lock (_gate)
        {
            EnsureLoaded();
            if (_records.Remove(awemeId)) AppendTombstones(new[] { awemeId });
        }
    }

    /// <summary>
    /// 撤掉「已提交、还在下」的记录（**只动 pending，已下完的不动**），返回撤掉的条数。
    ///
    /// **为什么需要它**（2026-11-20 用户实测事故）：入队时 <see cref="MarkQueued"/> 就写了
    /// pending 记录；用户随后在下载管理里取消，走的是
    /// <c>DownloadStore.RemoveAsync</c> —— 只从界面列表移除 + 存队列，
    /// **既没回滚抖音台账、也没写下载台账**。结果这批 pending 永久留在
    /// `douyin_downloaded.jsonl` 里，之后「跳过已下载」把它们当成下过，
    /// 真作品反而被挡掉；用户想重试也无从下手（界面上没有这批的记录）。
    ///
    /// 取消 = 明确表达「这条不要了」，所以要把 pending 撤掉让下次能重抓。
    /// 已 Done 的不撤：那是真的下完过，取消一个残留任务不代表要重下。
    /// </summary>
    public int CancelPending(IEnumerable<string> awemeIds)
    {
        var ids = awemeIds.Where(x => !string.IsNullOrEmpty(x)).Distinct().ToList();
        if (ids.Count == 0) return 0;
        lock (_gate)
        {
            EnsureLoaded();
            var removed = new List<string>();
            foreach (var id in ids)
            {
                if (!_records.TryGetValue(id, out var rec)) continue;
                if (rec.IsDone) continue;   // 已下完的不动
                _records.Remove(id);
                removed.Add(id!);
            }
            if (removed.Count > 0) AppendTombstones(removed);
            return removed.Count;
        }
    }

    /// <summary>「清除下载记录」。返回是否真的落盘（写盘失败时不能报「已清除」）。</summary>
    public bool Clear()
    {
        lock (_gate)
        {
            EnsureLoaded();
            if (_records.Count == 0) return true;
            _records.Clear();
            return Rewrite();
        }
    }

    private static bool SameTaskIds(List<string> a, List<string> b)
        => a.Count == b.Count && new HashSet<string>(a).SetEquals(b);
}