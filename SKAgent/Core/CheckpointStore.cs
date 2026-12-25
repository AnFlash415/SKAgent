using System.Security.Cryptography;
using System.Text;
using System.Text.Encodings.Web;
using System.Text.Json;
using System.Text.Json.Nodes;

namespace SKAgent.Core;

/// <summary>一个检查点轮次（用户发一条指令算一轮）。</summary>
public sealed record CheckpointTurn(int Turn, DateTime At, int Changes);

/// <summary>代码回退结果。</summary>
public sealed record CheckpointOutcome(int Restored, int TargetTurn, IReadOnlyList<string> Details);

/// <summary>
/// 代码检查点（落盘的文件改动日志）：让「把代码退回到某一轮之前」在进程重启、会话续聊后仍然可用。
///
/// 目录布局（<c>&lt;SessionsDir&gt;/checkpoints/&lt;会话ID&gt;/</c>）：
/// <code>
///   journal.jsonl   # 追加写：{"type":"turn",…} 轮次标记 + {"type":"change",…} 文件改动
///   blobs/&lt;sha256&gt;.bin  # 按内容寻址保存「改动前」的原始字节（同一内容只存一份）
/// </code>
///
/// 语义：
///  - <see cref="StartTurn"/> 每轮开始时追加一个轮次标记，返回新的轮次号；
///  - <see cref="Record"/> 由 <see cref="FileChangeJournal"/> 在写/改/追加/删成功后调用，
///    把「改动前」字节落盘（内存快照会随进程消失，检查点不会）；
///  - <see cref="RewindCode"/> 把最近 N 轮内的改动整体还原：同一文件多次改动只取**区间内最早一次**
///    的「改动前」内容；还原前比对当前哈希与区间内最后一次改动后的哈希，被外部改过则跳过（除非 force）；
///  - 追加写、不做重写：回退后日志保留原样，重复回退是幂等的；会话目录可随时手动清理。
///
/// 纯逻辑（只读写文件，无 Console 依赖），E2E 直接验证。
/// </summary>
public sealed class CheckpointStore
{
    /// <summary>日志文件名（每行一个 JSON 对象）。</summary>
    public const string JournalFileName = "journal.jsonl";

    /// <summary>快照目录名（内容寻址，文件名即 SHA-256）。</summary>
    public const string BlobsDirName = "blobs";

    private static readonly JsonSerializerOptions JsonOptions = new()
    {
        WriteIndented = false,
        Encoder = JavaScriptEncoder.UnsafeRelaxedJsonEscaping,
    };

    private static readonly UTF8Encoding Utf8NoBom = new(encoderShouldEmitUTF8Identifier: false);

    private readonly object _gate = new();
    /// <summary>磁盘 IO 锁：串行化 journal 追加 / blob 写入 / 读取，避免锁内 IO 阻塞纯内存读取。</summary>
    private readonly object _ioGate = new();
    private int _turn;

    /// <summary>检查点根目录（会话级）。</summary>
    public string Root { get; }

    /// <summary>日志文件路径。</summary>
    public string JournalPath => Path.Combine(Root, JournalFileName);

    /// <summary>快照目录。</summary>
    public string BlobsDir => Path.Combine(Root, BlobsDirName);

    /// <summary>当前轮次（续聊/重启时从日志恢复）。</summary>
    public int CurrentTurn
    {
        get { lock (_gate) return _turn; }
    }

    /// <summary>最近一次持久化失败的原因（成功时为 null）；不影响工具本身的执行结果。</summary>
    public string? LastError { get; private set; }

    /// <param name="root">会话检查点目录（不存在会自动创建；创建失败不抛异常，记入 <see cref="LastError"/>）。</param>
    public CheckpointStore(string root)
    {
        if (string.IsNullOrWhiteSpace(root))
            throw new ArgumentException("检查点目录不能为空", nameof(root));
        Root = Path.GetFullPath(root);
        try
        {
            Directory.CreateDirectory(Root);
            Directory.CreateDirectory(BlobsDir);
        }
        catch (Exception ex)
        {
            LastError = $"创建检查点目录失败: {ex.Message}";
        }

        try
        {
            var turns = LoadTurns();
            _turn = turns.Count == 0 ? 0 : turns[^1].Turn;
        }
        catch (Exception ex)
        {
            LastError = $"读取检查点失败: {ex.Message}";
        }
    }

    /// <summary>开始新的一轮：追加轮次标记并返回轮次号。持久化失败时仍返回递增的内存轮次号。</summary>
    public int StartTurn()
    {
        int turn;
        lock (_ioGate)
        {
            lock (_gate) turn = ++_turn;
            try
            {
                AppendLine(new JsonObject
                {
                    ["type"] = "turn",
                    ["turn"] = turn,
                    ["at"] = DateTime.Now.ToString("O"),
                });
            }
            catch (Exception ex)
            {
                lock (_gate) LastError = $"写入轮次标记失败: {ex.Message}";
            }
        }
        return turn;
    }

    /// <summary>
    /// 记录一次已成功的文件改动（把「改动前」字节写进 blobs/ 并追加一行日志）。
    /// 调用方负责捕获异常；这里也会把失败记进 <see cref="LastError"/> 而不抛出。
    /// </summary>
    public void Record(FileChangeEntry entry, int turn)
    {
        ArgumentNullException.ThrowIfNull(entry);

        // 磁盘 IO 统一走 _ioGate（不与纯内存读取互斥）
        lock (_ioGate)
        {
            try
            {
                string? blobHash = null;
                if (entry.ExistedBefore && entry.BeforeBytes is { } bytes)
                {
                    blobHash = Convert.ToHexString(SHA256.HashData(bytes));
                    var blobPath = Path.Combine(BlobsDir, blobHash + ".bin");
                    if (!File.Exists(blobPath))
                        AtomicFile.WriteAllBytes(blobPath, bytes);
                }

                AppendLine(new JsonObject
                {
                    ["type"] = "change",
                    ["seq"] = entry.Id,
                    ["turn"] = turn,
                    ["action"] = entry.Action,
                    ["path"] = entry.RelPath,
                    ["full"] = entry.FullPath,
                    ["existed"] = entry.ExistedBefore,
                    ["blob"] = blobHash,
                    ["after"] = entry.AfterHash,
                    ["at"] = entry.At.ToString("O"),
                });
            }
            catch (Exception ex)
            {
                lock (_gate) LastError = $"写入检查点失败: {ex.Message}";
            }
        }
    }

    /// <summary>列出轮次（按轮次升序，含该轮的文件改动数）。</summary>
    public IReadOnlyList<CheckpointTurn> ListTurns()
    {
        lock (_ioGate)
        {
            try { return LoadTurns(); }
            catch (Exception ex)
            {
                lock (_gate) LastError = $"读取检查点失败: {ex.Message}";
                return [];
            }
        }
    }

    /// <summary>
    /// 把最近 <paramref name="turns"/> 轮的代码改动整体还原。
    /// <paramref name="force"/> 为 false 时，文件在代理改动后又被修改过则跳过该文件。
    /// </summary>
    public CheckpointOutcome RewindCode(int turns = 1, bool force = false)
    {
        var details = new List<string>();
        var restored = 0;
        var targetTurn = 0;

        // 整个回退过程持有 _ioGate：回退期间不允许并发的 journal 追加/文件改动记录插进来
        lock (_ioGate)
        {
            int currentTurn;
            lock (_gate) currentTurn = _turn;

            List<CheckpointEntry> all;
            try { all = LoadEntries(); }
            catch (Exception ex)
            {
                return new CheckpointOutcome(0, currentTurn, [$"读取检查点失败: {ex.Message}"]);
            }

            var count = Math.Clamp(turns <= 0 ? 1 : turns, 1, 500);
            targetTurn = Math.Max(0, currentTurn - count);
            var range = all.Where(e => e.Turn > targetTurn).ToList();
            if (range.Count == 0)
                return new CheckpointOutcome(0, targetTurn, [$"最近 {count} 轮没有代码改动可回退。"]);

            // 同一文件在区间内可能被改多次：还原用「区间内最早一次」的改动前内容，
            // 外部改动校验用「区间内最后一次」改动后的哈希。
            foreach (var group in range
                         .GroupBy(e => e.FullPath, StringComparer.OrdinalIgnoreCase)
                         .OrderBy(g => g.Min(e => e.Seq)))
            {
                var first = group.OrderBy(e => e.Seq).First();
                var last = group.OrderBy(e => e.Seq).Last();

                if (first.ExistedBefore && first.BeforeBytes is null)
                {
                    details.Add($"跳过 {first.RelPath}：改动前内容未保存（超过快照上限），无法还原");
                    continue;
                }

                if (!force)
                {
                    var current = TryHashFile(first.FullPath);
                    if (!string.Equals(current, last.AfterHash, StringComparison.OrdinalIgnoreCase))
                    {
                        details.Add(current is null
                            ? $"跳过 {first.RelPath}：文件已被删除或移动，无法还原"
                            : $"跳过 {first.RelPath}：文件在代理改动后又被修改过（如需强制覆盖请加 --force）");
                        continue;
                    }
                }

                try
                {
                    Restore(first);
                    details.Add(first.ExistedBefore
                        ? $"已恢复 {first.RelPath}（第 {first.Turn} 轮改动前的内容）"
                        : $"已删除 {first.RelPath}（第 {first.Turn} 轮新建）");
                    restored++;
                }
                catch (Exception ex)
                {
                    details.Add($"恢复 {first.RelPath} 失败：{ex.Message}");
                }
            }
        }

        if (details.Count == 0)
            details.Add("没有可回退的代码改动。");

        return new CheckpointOutcome(restored, targetTurn, details);
    }

    // ---------------------------------------------------------------
    // 内部实现
    // ---------------------------------------------------------------

    private sealed record CheckpointEntry(
        int Seq,
        int Turn,
        string Action,
        string FullPath,
        string RelPath,
        bool ExistedBefore,
        byte[]? BeforeBytes,
        string? AfterHash);

    private void AppendLine(JsonObject payload)
    {
        var line = payload.ToJsonString(JsonOptions);
        File.AppendAllText(JournalPath, line + "\n", Utf8NoBom);
    }

    /// <summary>读取轮次标记并统计每轮的改动数。</summary>
    private List<CheckpointTurn> LoadTurns()
    {
        var turns = new List<CheckpointTurn>();
        var counts = new Dictionary<int, int>();
        if (!File.Exists(JournalPath))
            return turns;

        foreach (var line in ReadLines())
        {
            try
            {
                using var doc = JsonDocument.Parse(line);
                var root = doc.RootElement;
                var type = root.TryGetProperty("type", out var t) ? t.GetString() : null;
                if (type == "turn" && root.TryGetProperty("turn", out var turnEl))
                {
                    turns.Add(new CheckpointTurn(
                        turnEl.GetInt32(),
                        ParseTime(root),
                        0));
                }
                else if (type == "change" && root.TryGetProperty("turn", out var ct))
                {
                    var turn = ct.GetInt32();
                    counts[turn] = counts.GetValueOrDefault(turn) + 1;
                }
            }
            catch (Exception ex) when (ex is JsonException or InvalidOperationException or FormatException)
            {
                // 坏行跳过：检查点是尽力而为的辅助信息，不能因为它让会话不可用
            }
        }

        return turns
            .Select(t2 => t2 with { Changes = counts.GetValueOrDefault(t2.Turn) })
            .OrderBy(t2 => t2.Turn)
            .ToList();
    }

    /// <summary>读取全部改动条目（不含轮次标记），按日志顺序。</summary>
    private List<CheckpointEntry> LoadEntries()
    {
        var entries = new List<CheckpointEntry>();
        if (!File.Exists(JournalPath))
            return entries;

        foreach (var line in ReadLines())
        {
            try
            {
                using var doc = JsonDocument.Parse(line);
                var root = doc.RootElement;
                if (!root.TryGetProperty("type", out var type) || type.GetString() != "change")
                    continue;

                var blob = root.TryGetProperty("blob", out var b) && b.ValueKind == JsonValueKind.String
                    ? b.GetString()
                    : null;
                byte[]? before = null;
                if (!string.IsNullOrEmpty(blob))
                {
                    var blobPath = Path.Combine(BlobsDir, blob + ".bin");
                    if (File.Exists(blobPath))
                        before = File.ReadAllBytes(blobPath);
                }

                entries.Add(new CheckpointEntry(
                    root.TryGetProperty("seq", out var seq) ? seq.GetInt32() : 0,
                    root.TryGetProperty("turn", out var turn) ? turn.GetInt32() : 0,
                    GetString(root, "action"),
                    GetString(root, "full"),
                    GetString(root, "path"),
                    !root.TryGetProperty("existed", out var existed) || existed.GetBoolean(),
                    before,
                    GetString(root, "after")));
            }
            catch (Exception ex) when (ex is JsonException or InvalidOperationException)
            {
                // 坏行跳过
            }
        }

        return entries;
    }

    private IEnumerable<string> ReadLines()
    {
        using var stream = new FileStream(JournalPath, FileMode.Open, FileAccess.Read,
            FileShare.ReadWrite | FileShare.Delete);
        using var reader = new StreamReader(stream, Utf8NoBom);
        string? line;
        while ((line = reader.ReadLine()) is not null)
        {
            if (!string.IsNullOrWhiteSpace(line))
                yield return line;
        }
    }

    private static string GetString(JsonElement root, string name)
        => root.TryGetProperty(name, out var value) && value.ValueKind == JsonValueKind.String
            ? value.GetString() ?? ""
            : "";

    private static DateTime ParseTime(JsonElement root)
        => root.TryGetProperty("at", out var at) && at.ValueKind == JsonValueKind.String
           && DateTime.TryParse(at.GetString(), out var parsed)
            ? parsed
            : DateTime.MinValue;

    private static void Restore(CheckpointEntry entry)
    {
        if (!entry.ExistedBefore)
        {
            if (File.Exists(entry.FullPath))
                File.Delete(entry.FullPath);
            return;
        }

        var dir = Path.GetDirectoryName(entry.FullPath);
        if (!string.IsNullOrEmpty(dir))
            Directory.CreateDirectory(dir);
        AtomicFile.WriteAllBytes(entry.FullPath, entry.BeforeBytes ?? []);
    }

    private static string? TryHashFile(string fullPath)
    {
        try
        {
            if (!File.Exists(fullPath))
                return null;
            using var fs = new FileStream(fullPath, FileMode.Open, FileAccess.Read, FileShare.ReadWrite);
            return Convert.ToHexString(SHA256.HashData(fs));
        }
        catch
        {
            return null;
        }
    }
}
