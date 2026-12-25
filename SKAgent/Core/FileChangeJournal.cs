using System.Security.Cryptography;

namespace SKAgent.Core;

/// <summary>一次文件改动的回溯记录（只保留「改动前」的快照，足够还原）。</summary>
public sealed class FileChangeEntry
{
    public required int Id { get; init; }
    /// <summary>动作名（写入文件 / 编辑文件 / 追加内容 / 删除文件）。</summary>
    public required string Action { get; init; }
    public required string FullPath { get; init; }
    public required string RelPath { get; init; }
    public required DateTime At { get; init; }
    /// <summary>改动前文件是否存在（false 表示这次是新建，撤销即删除）。</summary>
    public required bool ExistedBefore { get; init; }
    /// <summary>改动前的内容字节（按原编码原样保存，撤销时原样写回）。</summary>
    public byte[]? BeforeBytes { get; init; }
    /// <summary>改动后内容的 SHA-256（撤销前用来确认文件没被别人再改过）。</summary>
    public required string? AfterHash { get; init; }
    /// <summary>无法撤销时为 false（如原内容超出快照上限）。</summary>
    public required bool Undoable { get; init; }
    public string? NotUndoableReason { get; init; }
}

/// <summary>给用户看的改动摘要（/undo list）。</summary>
public sealed record FileChangeInfo(int Id, string Action, string RelPath, DateTime At, bool Undoable, string? NotUndoableReason);

/// <summary>一次撤销的结果。</summary>
public sealed record UndoOutcome(int Undone, IReadOnlyList<string> Details);

/// <summary>
/// 文件改动日志（编辑撤销）：每个写/改/追加/删除动作在执行成功后记一条，
/// 保存「改动前」的字节快照，<see cref="Undo"/> 按后进先出的顺序原样还原。
///
/// 设计取舍：
///   - **只留前一份快照**：还原只需要它；同时用它省内存，不保存每次的完整新内容，只存改动后的哈希。
///   - **还原是字节级的**：写回原始字节而不是「按当前编码重新编码文本」，GBK 文件撤销后仍是 GBK，
///     换行符、BOM 与二进制内容都不会被悄悄改动。
///   - **防止覆盖别人的改动**：撤销前比对文件当前哈希与本次改动后的哈希，
///     不一致说明文件在 Agent 改完之后又被改过（用户手动编辑或另一个进程），默认跳过并提示；
///     确认要覆盖时用 <c>force: true</c>。
///   - **进程内会话级**：撤销用于「刚改坏了马上撤回」，不跨进程持久化；
///     会话重启后旧改动不再可撤销（避免拿过期快照覆盖新状态）。
/// 纯逻辑（只读写文件，无 Console 依赖），主 Agent 与子代理共用同一实例，E2ETest 直接验证。
/// </summary>
public sealed class FileChangeJournal
{
    /// <summary>保留的最大改动条数（超出丢最旧的）。</summary>
    public const int MaxEntries = 100;

    /// <summary>单文件快照上限：原内容超过此大小的改动不可撤销（避免把大文件读进内存）。</summary>
    public const long MaxSnapshotBytes = 4L * 1024 * 1024;

    /// <summary>全部快照的总内存上限，超出从最旧的条目开始释放快照（条目标记为不可撤销）。</summary>
    public const long MaxTotalSnapshotBytes = 64L * 1024 * 1024;

    private readonly object _gate = new();
    /// <summary>磁盘 IO 锁：串行化 Record 的哈希计算/落盘与 Undo 的校验/还原，不与纯内存读取互斥。</summary>
    private readonly object _ioGate = new();
    private readonly List<FileChangeEntry> _entries = [];
    private int _nextId = 1;
    private CheckpointStore? _checkpoints;
    private int _turn;
    private int _turnStartId;

    /// <summary>当前轮次（由 <see cref="StartTurn"/> 递增；未接入检查点时为 0）。</summary>
    public int CurrentTurn
    {
        get { lock (_gate) return _turn; }
    }

    /// <summary>落盘检查点（未接入时为 null）。</summary>
    public CheckpointStore? Checkpoints
    {
        get { lock (_gate) return _checkpoints; }
    }

    /// <summary>
    /// 接入代码检查点（<c>Sessions/checkpoints/&lt;会话ID&gt;</c>）。
    /// 必须在 AgentService 确定 SessionId 之后调用；主 Agent 与子代理共用同一实例，接一次即全部生效。
    /// </summary>
    public void AttachCheckpoints(CheckpointStore? store)
    {
        lock (_gate)
        {
            _checkpoints = store;
            _turn = store?.CurrentTurn ?? 0;
        }
    }

    /// <summary>
    /// 本轮起点之前的最大改动编号（<see cref="StartTurn"/> 时记下）。配合
    /// <see cref="ChangeSet.BuildSince"/> 取「本轮改动」，供 <c>present()</c> 自动生成交付清单。
    /// </summary>
    public int TurnStartId
    {
        get { lock (_gate) return _turnStartId; }
    }

    /// <summary>开始新的一轮：通知检查点落一个轮次标记，后续改动都归到该轮。</summary>
    public int StartTurn()
    {
        CheckpointStore? store;
        lock (_gate)
        {
            // 先记轮首编号再落检查点：没有检查点存储时也要能区分本轮改动。
            _turnStartId = _nextId - 1;
            store = _checkpoints;
        }
        if (store is null)
            return CurrentTurn;

        lock (_ioGate)
        {
            var turn = store.StartTurn();
            lock (_gate) _turn = turn;
            return turn;
        }
    }

    /// <summary>记录条数（含不可撤销的）。</summary>
    public int Count
    {
        get { lock (_gate) return _entries.Count; }
    }

    /// <summary>最近一次分配的改动编号（尚无改动时为 0）。轮末汇总用它取「本轮新增的改动」。</summary>
    public int LastId
    {
        get { lock (_gate) return _nextId - 1; }
    }

    /// <summary>
    /// 记录一次已成功的文件改动。调用方需在写入前取好 <paramref name="beforeBytes"/>
    /// （文件原本不存在时传 null）。本方法会读回当前文件计算改动后哈希。
    /// </summary>
    public FileChangeEntry Record(string action, string fullPath, string relPath, bool existedBefore, byte[]? beforeBytes)
    {
        var undoable = true;
        string? reason = null;
        if (existedBefore)
        {
            if (beforeBytes is null)
            {
                undoable = false;
                reason = "未能读取改动前的内容";
            }
            else if (beforeBytes.LongLength > MaxSnapshotBytes)
            {
                undoable = false;
                reason = $"原内容 {FormatSize(beforeBytes.LongLength)} 超过撤销上限 {FormatSize(MaxSnapshotBytes)}";
            }
        }

        // 磁盘 IO（改后哈希、检查点落盘）在 _ioGate 上串行，_gate 只保护内存列表
        lock (_ioGate)
        {
            var afterHash = TryHashFile(fullPath);

            FileChangeEntry entry;
            CheckpointStore? checkpoints;
            int turn;
            lock (_gate)
            {
                entry = new FileChangeEntry
                {
                    Id = _nextId++,
                    Action = action,
                    FullPath = fullPath,
                    RelPath = relPath,
                    At = DateTime.Now,
                    ExistedBefore = existedBefore,
                    BeforeBytes = undoable ? beforeBytes : null,
                    AfterHash = afterHash,
                    Undoable = undoable,
                    NotUndoableReason = reason,
                };
                _entries.Add(entry);

                while (_entries.Count > MaxEntries)
                    _entries.RemoveAt(0);
                TrimSnapshots();
                checkpoints = _checkpoints;
                turn = _turn;
            }

            // 落盘检查点：尽力而为，失败不影响工具执行结果（原因见 CheckpointStore.LastError）
            checkpoints?.Record(entry, turn);
            return entry;
        }
    }

    /// <summary>最近的改动（默认 20 条，按时间正序，编号越大越新）。</summary>
    public IReadOnlyList<FileChangeInfo> List(int limit = 20)
    {
        lock (_gate)
        {
            var take = Math.Clamp(limit <= 0 ? 20 : limit, 1, MaxEntries);
            return _entries
                .TakeLast(take)
                .Select(e => new FileChangeInfo(e.Id, e.Action, e.RelPath, e.At, e.Undoable, e.NotUndoableReason))
                .ToList();
        }
    }

    /// <summary>
    /// 最近的改动明细（含改动前快照，按时间正序），供 <c>/diff</c> 渲染。
    /// 与 <see cref="List"/> 的区别：这里返回完整条目（能拿到 <see cref="FileChangeEntry.BeforeBytes"/>）。
    /// </summary>
    public IReadOnlyList<FileChangeEntry> ListEntries(int limit = 20)
    {
        lock (_gate)
        {
            var take = Math.Clamp(limit <= 0 ? 20 : limit, 1, MaxEntries);
            return _entries.TakeLast(take).ToList();
        }
    }

    /// <summary>按编号查找一条改动（<c>/diff &lt;编号&gt;</c>）；已撤销或超出上限时返回 null。</summary>
    public FileChangeEntry? Find(int id)
    {
        lock (_gate) return _entries.FirstOrDefault(e => e.Id == id);
    }

    /// <summary>
    /// 撤销最近 <paramref name="count"/> 次改动（后进先出）。
    /// <paramref name="force"/> 为 false 时，若文件在本次改动后又被修改过则跳过；
    /// 为 true 时无条件用快照覆盖。不可撤销的条目会被跳过并计入说明。
    /// </summary>
    public UndoOutcome Undo(int count = 1, bool force = false)
    {
        var target = Math.Clamp(count <= 0 ? 1 : count, 1, MaxEntries);
        var details = new List<string>();
        var undone = 0;

        // 校验与还原都是磁盘 IO：走 _ioGate，条目快照在 _gate 内拷贝，修改列表时再短暂加 _gate
        lock (_ioGate)
        {
            List<FileChangeEntry> snapshot;
            lock (_gate) snapshot = _entries.ToList();

            for (var i = snapshot.Count - 1; i >= 0 && undone < target; i--)
            {
                var entry = snapshot[i];

                if (!entry.Undoable)
                {
                    details.Add($"跳过 #{entry.Id} {entry.Action} {entry.RelPath}：{entry.NotUndoableReason ?? "不可撤销"}");
                    RemoveEntry(entry.Id);
                    continue;
                }

                if (!force)
                {
                    var current = TryHashFile(entry.FullPath);
                    if (current != entry.AfterHash)
                    {
                        details.Add(current is null
                            ? $"跳过 #{entry.Id} {entry.Action} {entry.RelPath}：文件已被删除或移动，无法还原"
                            : $"跳过 #{entry.Id} {entry.Action} {entry.RelPath}：文件在代理改动后又被修改过（如需强制覆盖请加 --force）");
                        continue;
                    }
                }

                try
                {
                    Restore(entry);
                    details.Add($"已撤销 #{entry.Id} {entry.Action} {entry.RelPath}（{(entry.ExistedBefore ? "恢复为改动前内容" : "删除新建的文件")}）");
                    RemoveEntry(entry.Id);
                    undone++;
                }
                catch (Exception ex)
                {
                    details.Add($"撤销 #{entry.Id} {entry.Action} {entry.RelPath} 失败：{ex.Message}");
                }
            }
        }

        if (details.Count == 0)
            details.Add("没有可撤销的文件改动。");

        return new UndoOutcome(undone, details);
    }

    private void RemoveEntry(int id)
    {
        lock (_gate)
        {
            var idx = _entries.FindIndex(e => e.Id == id);
            if (idx >= 0) _entries.RemoveAt(idx);
        }
    }

    /// <summary>清空日志（/reset 等场景）。</summary>
    public void Clear()
    {
        lock (_gate) _entries.Clear();
    }

    private static void Restore(FileChangeEntry entry)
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
        // 撤销是往用户文件写回旧内容：同样不能写一半（否则撤销本身把文件毁了）
        AtomicFile.WriteAllBytes(entry.FullPath, entry.BeforeBytes ?? []);
    }

    /// <summary>总快照超限时，从最旧的可撤销条目开始释放快照（标记为不可撤销）。</summary>
    private void TrimSnapshots()
    {
        var total = _entries.Sum(e => e.BeforeBytes?.LongLength ?? 0);
        for (var i = 0; i < _entries.Count && total > MaxTotalSnapshotBytes; i++)
        {
            var e = _entries[i];
            if (e.BeforeBytes is null) continue;
            total -= e.BeforeBytes.LongLength;
            _entries[i] = new FileChangeEntry
            {
                Id = e.Id,
                Action = e.Action,
                FullPath = e.FullPath,
                RelPath = e.RelPath,
                At = e.At,
                ExistedBefore = e.ExistedBefore,
                BeforeBytes = null,
                AfterHash = e.AfterHash,
                Undoable = false,
                NotUndoableReason = "快照内存配额已满（新改动挤掉旧快照）",
            };
        }
    }

    /// <summary>读取文件并计算 SHA-256；文件不存在或读不到返回 null。</summary>
    private static string? TryHashFile(string fullPath)
    {
        try
        {
            if (!File.Exists(fullPath))
                return null;
            using var fs = new FileStream(fullPath, FileMode.Open, FileAccess.Read, FileShare.ReadWrite);
            using var sha = SHA256.Create();
            return Convert.ToHexString(sha.ComputeHash(fs));
        }
        catch
        {
            return null;
        }
    }

    private static string FormatSize(long bytes)
        => bytes >= 1024 * 1024
            ? $"{bytes / 1024.0 / 1024.0:F1} MB"
            : $"{Math.Max(1, bytes / 1024.0):F0} KB";
}
