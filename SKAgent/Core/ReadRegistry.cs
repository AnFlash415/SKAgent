namespace SKAgent.Core;

/// <summary>
/// 读取记账：记录本会话内 <c>read_file</c> 读过的文件及其版本，
/// 供写操作（write_file / edit_file / append_file / delete_file）在动手前核对。
///
/// 解决两类真实事故：
///   ① <b>盲改</b>——模型没读文件就凭印象覆盖，容易把已有内容整段删掉；
///   ② <b>陈旧覆盖</b>——模型读过之后文件被用户/其它工具改过，再按旧内容写回等于回滚别人的改动。
///
/// 版本判定用「长度 + 最后写入时间」：足够便宜，也足够灵敏（NTFS 的时间精度到 100ns，
/// 内容一改长度或时间必然变化）。不在这里存文件内容，避免大文件占用内存。
///
/// 只做记账，不做策略：是否强制、要求读到什么程度由调用方（<see cref="Plugins.FileSystemPlugin"/>）决定。
/// </summary>
public sealed class ReadRegistry
{
    /// <summary>读取覆盖度。</summary>
    public enum ReadState
    {
        /// <summary>本会话没读过（或读过但文件已被删除）。</summary>
        None,

        /// <summary>读过，但只读到一部分（offset/limit 截断）。</summary>
        Partial,

        /// <summary>整篇读过，且文件与读取时一致。</summary>
        Complete,

        /// <summary>读过，但文件在读取之后被外部改动过。</summary>
        Stale,
    }

    private sealed record Snapshot(long Length, DateTime LastWriteUtc);

    private readonly object _gate = new();
    private readonly Dictionary<string, (ReadState Coverage, Snapshot Snap)> _reads =
        new(StringComparer.OrdinalIgnoreCase);

    /// <summary>已登记的文件数（测试与 /status 用）。</summary>
    public int Count
    {
        get { lock (_gate) return _reads.Count; }
    }

    /// <summary>登记一次成功读取。<paramref name="complete"/> 表示整篇都读到了。</summary>
    public void Record(string fullPath, bool complete)
    {
        var path = Normalize(fullPath);
        if (path is null)
            return;
        Snapshot? snap;
        try
        {
            var info = new FileInfo(path);
            if (!info.Exists)
                return;
            snap = new Snapshot(info.Length, info.LastWriteTimeUtc);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or ArgumentException)
        {
            return;
        }

        lock (_gate)
        {
            // 已整篇读过又补读一段，不应把 Complete 降级成 Partial
            var coverage = complete
                ? ReadState.Complete
                : _reads.TryGetValue(path, out var prev) && prev.Coverage == ReadState.Complete
                    ? ReadState.Complete
                    : ReadState.Partial;
            _reads[path] = (coverage, snap);
        }
    }

    /// <summary>查询当前状态：没读过 / 只读了一部分 / 整篇读过 / 读过但已过期。</summary>
    public ReadState Check(string fullPath)
    {
        var path = Normalize(fullPath);
        if (path is null)
            return ReadState.None;

        (ReadState Coverage, Snapshot Snap) entry;
        lock (_gate)
        {
            if (!_reads.TryGetValue(path, out entry))
                return ReadState.None;
        }

        try
        {
            var info = new FileInfo(path);
            if (!info.Exists)
                return ReadState.None;
            if (info.Length != entry.Snap.Length || info.LastWriteTimeUtc != entry.Snap.LastWriteUtc)
                return ReadState.Stale;
            return entry.Coverage;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or ArgumentException)
        {
            return ReadState.None;
        }
    }

    /// <summary>
    /// 写操作之后刷新记账：此刻文件内容由本工具刚刚写入，视为已完整掌握。
    /// 这样同一轮里的后续编辑不会被误判成「没读过」。
    /// </summary>
    public void MarkWritten(string fullPath) => Record(fullPath, complete: true);

    /// <summary>删除文件后清掉登记（之后重新创建会被视为新文件）。</summary>
    public void Forget(string fullPath)
    {
        var path = Normalize(fullPath);
        if (path is null)
            return;
        lock (_gate) _reads.Remove(path);
    }

    /// <summary>清空全部登记（会话结束或测试用）。</summary>
    public void Clear()
    {
        lock (_gate) _reads.Clear();
    }

    private static string? Normalize(string? fullPath)
    {
        if (string.IsNullOrWhiteSpace(fullPath))
            return null;
        try { return Path.GetFullPath(fullPath); }
        catch (Exception ex) when (ex is ArgumentException or NotSupportedException or PathTooLongException)
        {
            return null;
        }
    }
}
