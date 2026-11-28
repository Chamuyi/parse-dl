using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Security.Cryptography;
using System.Text;
using System.Text.Encodings.Web;
using System.Text.Json;
using System.Text.Json.Serialization;

namespace ParseDl.Services.Bili;

/// <summary>台账里一条记录的状态。</summary>
public enum BiliLedgerState
{
    /// <summary>已提交但还没下完（防重复提交）。</summary>
    Pending,
    /// <summary>已下完。</summary>
    Done,
}

/// <summary>一条下载记录（分 P 粒度）。</summary>
public sealed class BiliDownloadRecord
{
    /// <summary>台账内部唯一主键（bvid+cid 的哈希）。</summary>
    public string HashId { get; set; } = "";
    /// <summary>可读键组，只用于展示与排查，判重不看它。</summary>
    public string Bvid { get; set; } = "";
    public long Cid { get; set; }
    /// <summary>下载时间（epoch ms）。</summary>
    public long At { get; set; }
    /// <summary>稿件标题。</summary>
    public string? Title { get; set; }
    /// <summary>UP 主。</summary>
    public string? Author { get; set; }
    public BiliLedgerState State { get; set; } = BiliLedgerState.Done;

    [JsonIgnore]
    public bool IsDone => State == BiliLedgerState.Done;

    /// <summary>历史列表里给人看的一行：BV1xx411c7mD · cid 123。</summary>
    [JsonIgnore]
    public string Label => string.IsNullOrEmpty(Bvid)
        ? HashId
        : (Cid > 0 ? Bvid + " · cid " + Cid : Bvid);
}

/// <summary>
/// B 站下载台账（移植自原项目 lib/services/bili_ledger.dart，28450 字节）。
///
/// ### 为什么必须有它
/// 设置里有「跳过已下载的分 P」这个开关，但 WinUI3 版**从来没有台账**，
/// 所以那个开关一直是个死开关（设置页的说明文字自己写着「台账未接时此项无实际效果」）。
/// 用户重复点下载会一遍遍重下同样的分 P。
///
/// ### 判重口径（与原项目一致）
/// 主键是 `bvid + cid` 的哈希，**pending 与 done 都算「已处理过」**：
/// 还在下的也算，否则用户手快再点一次就会重复提交同一个分 P。
/// 只想看「真的下完了」的调用方用 <see cref="IsDone"/> / <see cref="DoneCount"/>。
///
/// ### 存储格式：JSONL 追加写（2026-11-29 与抖音台账一并改造）
///
/// 原来是把全部记录塞进一个 JSON 对象、**每次改动整份重写**，并且有
/// `MaxRecords = 20000` 的裁剪。用户裁定台账不做定期清理、长期累积，
/// 所以：① 删掉上限；② 改成一行一条 JSON 的追加写（O(1)，与台账大小无关）；
/// ③ 同一主键状态变化就再追加一行，读取时后出现的覆盖先出现的；
/// ④ 启动时若「总行数 &gt; 存活记录数 × <see cref="CompactFactor"/>」就压实一次。
///
/// B 站条数远少于抖音（按分 P 记，但一个账号的量级远小于抖音日更），
/// 所以压实阈值取得比抖音宽，减少无谓的整份重写。
/// </summary>
public sealed class BiliLedger
{
    public static BiliLedger Instance { get; } = new();

    /// <summary>台账文件名（与抖音那份各自独立，格式互不相干）。</summary>
    public const string FileName = "bili_downloaded.jsonl";

    /// <summary>迁移前的旧文件名（JSON 对象形态）。只在首次迁移时读一次。</summary>
    public const string LegacyFileName = "bili_downloaded.json";

    /// <summary>落盘格式版本。</summary>
    public const int FormatVersion = 1;

    /// <summary>
    /// 压实阈值：总行数超过「存活记录数 × 该倍数」时整份重写一遍。
    /// B 站量小，取 4 比抖音更宽，避免频繁整份重写。
    /// </summary>
    public const int CompactFactor = 4;

    private readonly Dictionary<string, BiliDownloadRecord> _records = new();
    private bool _loaded;

    public event Action? Changed;

    private string FilePath => Path.Combine(AppPaths.DataDir, FileName);
    private static string LegacyPath => Path.Combine(AppPaths.DataDir, LegacyFileName);

    /// <summary>写行参数：不缩进（一行一条）、中文不转义。</summary>
    private static readonly JsonSerializerOptions LineOpts = new()
    {
        WriteIndented = false,
        Encoder = JavaScriptEncoder.UnsafeRelaxedJsonEscaping,
    };

    /// <summary>台账条目总数（含还在下载的）。</summary>
    public int Count { get { lock (_records) return _records.Count; } }

    /// <summary>**已下完**的分 P 数（界面「已下载 N 个」用它）。</summary>
    public int DoneCount { get { lock (_records) return _records.Values.Count(r => r.IsDone); } }

    public bool Loaded => _loaded;

    /// <summary>算主键。bvid 与 cid 任一为空时退回可用部分，保证稳定。</summary>
    public static string HashOf(string bvid, long cid)
    {
        var raw = (bvid ?? "").Trim().ToLowerInvariant() + "|" + cid;
        var bytes = SHA256.HashData(Encoding.UTF8.GetBytes(raw));
        return Convert.ToHexString(bytes).ToLowerInvariant()[..32];
    }

    /// <summary>这条键组在不在台账里（pending 与 done 都算）。</summary>
    public bool Contains(string bvid, long cid)
    {
        var h = HashOf(bvid, cid);
        lock (_records) return _records.ContainsKey(h);
    }

    /// <summary>这条键组是不是已经下完了。</summary>
    public bool IsDone(string bvid, long cid)
    {
        var h = HashOf(bvid, cid);
        lock (_records) return _records.TryGetValue(h, out var r) && r.IsDone;
    }

    /// <summary>全部记录（按时间倒序，给历史列表用）。</summary>
    public List<BiliDownloadRecord> All()
    {
        lock (_records) return _records.Values.OrderByDescending(r => r.At).ToList();
    }

    // ── 读写 ────────────────────────────────────────────────

    public void Load()
    {
        if (_loaded) return;
        _loaded = true;
        try
        {
            if (File.Exists(FilePath))
            {
                var (map, lines) = ReadJsonLines(FilePath);
                lock (_records)
                {
                    _records.Clear();
                    foreach (var kv in map) _records[kv.Key] = kv.Value;
                    if (NeedsCompact(lines, _records.Count))
                    {
                        Aria2Engine.Log($"[BiliLedger] 需要压实：{lines} 行 / 存活 {_records.Count} 条");
                        RewriteLocked();
                    }
                }
                return;
            }

            // 首次运行新版本：把旧 JSON 对象迁移成 JSONL
            if (File.Exists(LegacyPath))
            {
                var json = File.ReadAllText(LegacyPath);
                var doc = JsonSerializer.Deserialize<LedgerFile>(json);
                lock (_records)
                {
                    if (doc?.Records is not null)
                        foreach (var r in doc.Records)
                        {
                            if (string.IsNullOrEmpty(r.HashId)) continue;
                            _records[r.HashId] = r;
                        }
                    if (RewriteLocked())
                    {
                        try
                        {
                            var bak = LegacyPath + ".bak_migrated_" + DateTime.Now.ToString("yyyyMMdd_HHmmss");
                            File.Move(LegacyPath, bak, overwrite: false);
                            Aria2Engine.Log($"[BiliLedger] 已迁移为 JSONL：{_records.Count} 条；旧文件留存为 {Path.GetFileName(bak)}");
                        }
                        catch (Exception ex)
                        {
                            Aria2Engine.Log("[BiliLedger] 旧文件改名失败（迁移已成功，不影响使用）：" + ex.Message);
                        }
                    }
                }
            }
        }
        catch (Exception ex)
        {
            // 台账坏了不能让程序起不来：记一行日志，从空台账继续
            Aria2Engine.Log("[BiliLedger] 读取失败，从空台账继续：" + ex.Message);
        }
    }

    /// <summary>标记一条为「已提交」（防重复提交）。</summary>
    public void MarkPending(string bvid, long cid, string? title, string? author)
        => Upsert(bvid, cid, title, author, BiliLedgerState.Pending);

    /// <summary>标记一条为「已下完」。</summary>
    public void MarkDone(string bvid, long cid, string? title, string? author)
        => Upsert(bvid, cid, title, author, BiliLedgerState.Done);

    private void Upsert(string bvid, long cid, string? title, string? author, BiliLedgerState state)
    {
        var h = HashOf(bvid, cid);
        BiliDownloadRecord? toWrite = null;
        lock (_records)
        {
            if (_records.TryGetValue(h, out var exist))
            {
                // 已经是 done 的不要退回 pending（重下同一分 P 不该让状态倒退）
                if (exist.IsDone && state == BiliLedgerState.Pending) return;
                exist.State = state;
                exist.At = DateTimeOffset.Now.ToUnixTimeMilliseconds();
                if (!string.IsNullOrEmpty(title)) exist.Title = title;
                if (!string.IsNullOrEmpty(author)) exist.Author = author;
                toWrite = exist;
            }
            else
            {
                var rec = new BiliDownloadRecord
                {
                    HashId = h,
                    Bvid = (bvid ?? "").Trim(),
                    Cid = cid,
                    At = DateTimeOffset.Now.ToUnixTimeMilliseconds(),
                    Title = title,
                    Author = author,
                    State = state,
                };
                _records[h] = rec;
                toWrite = rec;
            }
        }
        // 追加一行即可（last-write-wins），不整份重写
        if (toWrite is not null) AppendLine(toWrite);
        try { Changed?.Invoke(); } catch { }
    }

    /// <summary>清空台账（设置页「清空下载历史」用）。</summary>
    public void Clear()
    {
        lock (_records)
        {
            _records.Clear();
            RewriteLocked();
        }
        try { Changed?.Invoke(); } catch { }
    }

    /// <summary>
    /// 保留此方法名供既有调用方使用。追加写已是即时落盘，
    /// 这里等价于「把内存全量重写一遍」（压实语义）。
    /// </summary>
    public void Save()
    {
        lock (_records) RewriteLocked();
    }

    /// <summary>是否该压实：总行数超过「存活记录数 × CompactFactor」。</summary>
    internal static bool NeedsCompact(int lines, int liveCount)
        => lines > liveCount * CompactFactor;

    // ── JSONL 读 ─────────────────────────────────────────────

    /// <summary>
    /// 扫一遍 JSONL。后出现的行覆盖先出现的（last-write-wins），
    /// 坏行（崩溃留下的半行）跳过。返回（映射表, 实际行数）。
    /// </summary>
    internal static (Dictionary<string, BiliDownloadRecord> Map, int Lines) ReadJsonLines(string path)
    {
        var map = new Dictionary<string, BiliDownloadRecord>();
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
                var rec = JsonSerializer.Deserialize<BiliDownloadRecord>(line);
                if (rec is null || string.IsNullOrEmpty(rec.HashId)) continue;
                map[rec.HashId] = rec;
            }
            catch
            {
                // 半行 / 坏行：跳过。崩溃最多毁掉最后一行。
            }
        }
        return (map, lines);
    }

    // ── JSONL 写 ─────────────────────────────────────────────

    /// <summary>追加一条记录（一行）。O(1)，与台账总大小无关。</summary>
    private bool AppendLine(BiliDownloadRecord rec)
    {
        try
        {
            Directory.CreateDirectory(AppPaths.DataDir);
            var text = JsonSerializer.Serialize(rec, LineOpts) + "\n";
            var bytes = Encoding.UTF8.GetBytes(text);
            using var fs = new FileStream(FilePath, FileMode.Append, FileAccess.Write, FileShare.Read);
            fs.Write(bytes, 0, bytes.Length);
            fs.Flush(flushToDisk: true);
            return true;
        }
        catch (Exception ex)
        {
            Aria2Engine.Log("[BiliLedger] 追加写入失败：" + ex.Message);
            return false;
        }
    }

    /// <summary>
    /// 整份重写（压实 / 清空 / 迁移用）。**先写 .tmp → 校验行数 → 才覆盖**，
    /// 中途失败或断电时原文件原封不动。校验不通过就放弃。
    /// 调用方必须已持有 <c>lock (_records)</c>。
    /// </summary>
    private bool RewriteLocked()
    {
        try
        {
            Directory.CreateDirectory(AppPaths.DataDir);
            var sb = new StringBuilder(_records.Count * 220);
            foreach (var r in _records.Values.OrderBy(r => r.At))
            {
                sb.Append(JsonSerializer.Serialize(r, LineOpts));
                sb.Append('\n');
            }

            var tmp = FilePath + ".tmp";
            File.WriteAllText(tmp, sb.ToString(), new UTF8Encoding(false));

            // 校验：非空行数必须与内存记录数完全相等
            var wrote = 0;
            using (var fs = new FileStream(tmp, FileMode.Open, FileAccess.Read, FileShare.Read))
            using (var rd = new StreamReader(fs, Encoding.UTF8))
            {
                string? l;
                while ((l = rd.ReadLine()) is not null)
                    if (l.Length > 0) wrote++;
            }
            if (wrote != _records.Count)
            {
                Aria2Engine.Log($"[BiliLedger] 重写校验失败：内存 {_records.Count} 条 / 写入 {wrote} 行，放弃覆盖");
                try { File.Delete(tmp); } catch { }
                return false;
            }

            File.Move(tmp, FilePath, overwrite: true);
            return true;
        }
        catch (Exception ex)
        {
            Aria2Engine.Log("[BiliLedger] 保存失败：" + ex.Message);
            return false;
        }
    }

    private sealed class LedgerFile
    {
        public int Version { get; set; } = FormatVersion;
        public List<BiliDownloadRecord> Records { get; set; } = new();
    }
}