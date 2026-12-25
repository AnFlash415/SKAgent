using System.Text;
using SKAgent.Plugins;

namespace SKAgent.Core;

/// <summary>轮末改动汇总里的单个文件条目。</summary>
public sealed record WorkspaceChangeFile(string RelPath, string Action, int Added, int Removed, bool Deleted);

/// <summary>轮末改动汇总（只统计本轮新增的改动，构建/临时目录里的文件单独计数）。</summary>
public sealed record WorkspaceChangesSummary(
    int Files,
    int Added,
    int Removed,
    int Ignored,
    IReadOnlyList<WorkspaceChangeFile> Items);

/// <summary>
/// 会话改动审计里的「文件级净变化」：以本次会话**第一次改动前**为基线，对比**当前内容**。
/// 同一个文件改多次也只算一次净结果，正是评审与汇总需要的口径。
/// </summary>
public sealed record FileChangeSnapshot(
    string RelPath,
    string FullPath,
    string FirstAction,
    int ChangeCount,
    bool Deleted,
    string BeforeText,
    string AfterText,
    string? UnavailableReason)
{
    /// <summary>两侧内容都可用（可取新增行、可评审）。</summary>
    public bool Available => UnavailableReason is null;
}

/// <summary>
/// 把 <see cref="FileChangeJournal"/> 的逐条记录归并成会话级净变化，供 <c>/diff</c> 与 <c>/review</c> 共用。
///
/// 为什么不让每个命令各自归并：两处口径一旦不一致（比如基线取错、「删除」判定不同），
/// 用户看到的 diff 与评审结论就会互相矛盾。这里只有一份实现，纯逻辑、可离线测试。
/// </summary>
public static class ChangeSet
{
    /// <summary>单侧文本读取上限：超出的文件不参与评审（避免把大文件读进内存）。</summary>
    public const long MaxReadBytes = 4L * 1024 * 1024;

    /// <summary>
    /// 构建本次会话的净变化。按文件最后改动编号倒序（最近动过的排前面）。
    /// 取不到某一侧内容时不抛异常，而是在 <see cref="FileChangeSnapshot.UnavailableReason"/> 里说明原因。
    /// </summary>
    public static IReadOnlyList<FileChangeSnapshot> Build(FileChangeJournal journal, int limit = FileChangeJournal.MaxEntries)
    {
        ArgumentNullException.ThrowIfNull(journal);
        return Build(journal.ListEntries(limit));
    }

    /// <summary>把一批改动记录归并成净变化（纯函数重载，供 <see cref="BuildSince"/> 与离线测试复用）。</summary>
    public static IReadOnlyList<FileChangeSnapshot> Build(IReadOnlyList<FileChangeEntry> entries)
    {
        ArgumentNullException.ThrowIfNull(entries);
        if (entries.Count == 0)
            return [];

        return entries
            .GroupBy(e => e.FullPath, StringComparer.OrdinalIgnoreCase)
            .Select(g => g.OrderBy(e => e.Id).ToList())
            .OrderByDescending(g => g[^1].Id)
            .Select(BuildOne)
            .ToList();
    }

    /// <summary>
    /// 只归并编号大于 <paramref name="afterId"/> 的改动（轮末汇总用：轮首记下 <see cref="FileChangeJournal.LastId"/>，
    /// 轮末传入即可拿到「本轮新增」的净变化，不受会话早期改动干扰）。
    /// </summary>
    public static IReadOnlyList<FileChangeSnapshot> BuildSince(
        FileChangeJournal journal, int afterId, int limit = FileChangeJournal.MaxEntries)
    {
        ArgumentNullException.ThrowIfNull(journal);
        var entries = journal.ListEntries(limit).Where(e => e.Id > afterId).ToList();
        return Build(entries);
    }

    /// <summary>
    /// 把本轮净变化压成轮末汇总：跳过构建/依赖/临时目录，累计增删行数。
    /// 顺序沿用 <see cref="Build"/>（最近动过的在前）。
    /// </summary>
    public static WorkspaceChangesSummary Summarize(IReadOnlyList<FileChangeSnapshot> changes)
    {
        ArgumentNullException.ThrowIfNull(changes);

        var items = new List<WorkspaceChangeFile>();
        var added = 0;
        var removed = 0;
        var ignored = 0;
        foreach (var change in changes)
        {
            if (IsIgnoredPath(change.RelPath))
            {
                ignored++;
                continue;
            }
            var (a, r) = CountLines(change);
            added += a;
            removed += r;
            items.Add(new WorkspaceChangeFile(
                change.RelPath,
                change.Deleted ? "删除文件" : change.FirstAction,
                a,
                r,
                change.Deleted));
        }
        return new WorkspaceChangesSummary(items.Count, added, removed, ignored, items);
    }

    /// <summary>
    /// 渲染轮末改动汇总（纯文本，无 ANSI）；超过 <paramref name="maxFiles"/> 的行折叠成一行。
    ///
    /// 形如（与「我理解的任务」同一套缩进树，不再画边框）：
    /// <code>
    /// * 本轮改动（3 个文件，+10 -2）
    ///   - 修改 src/a.cs（+5 -1）
    ///   - 新建 src/b.cs（+5 -0）
    ///   - …另有 2 个文件
    /// </code>
    /// 旧版画 <c>┌─ … ┐</c> / <c>│</c> / <c>└─ … ┘</c>：右边框是纯装饰，还占两列；
    /// <c>│</c> 又是 East-Asian Ambiguous，中文终端可能按双列渲染。
    /// 减号同样用 ASCII <c>-</c>：<c>−</c>（U+2212）是 East-Asian Ambiguous，与半角 <c>+</c> 不等宽。
    /// </summary>
    public static string FormatWorkspaceSummary(WorkspaceChangesSummary summary, int maxFiles = 12)
    {
        ArgumentNullException.ThrowIfNull(summary);
        if (summary.Files == 0 && summary.Ignored == 0)
            return "（本轮无文件改动）";

        var take = Math.Clamp(maxFiles <= 0 ? 12 : maxFiles, 1, 100);
        var sb = new StringBuilder();
        sb.Append(CommandOutput.Head($"本轮改动（{summary.Files} 个文件，+{summary.Added} -{summary.Removed}）")).Append('\n');
        foreach (var item in summary.Items.Take(take))
            sb.Append($"  - {item.Action} {item.RelPath}（+{item.Added} -{item.Removed}）\n");
        if (summary.Items.Count > take)
            sb.Append($"  - …另有 {summary.Items.Count - take} 个文件\n");
        if (summary.Ignored > 0)
            sb.Append($"  - （已忽略 {summary.Ignored} 个构建/临时目录文件）\n");
        return sb.ToString().TrimEnd('\n');
    }

    private static FileChangeSnapshot BuildOne(List<FileChangeEntry> group)
    {
        var first = group[0];
        var last = group[^1];
        var deleted = !File.Exists(last.FullPath);

        string? reason = null;

        // 基线：最早一次改动前的快照。新建文件没有快照，基线就是空文本。
        var beforeText = "";
        if (first.ExistedBefore)
        {
            if (first.BeforeBytes is null)
                reason = first.NotUndoableReason ?? "改动前内容未留存";
            else
                beforeText = FileSystemPlugin.DecodeWithEncoding(first.BeforeBytes).Text;
        }

        // 当前：删除就是空文本，否则读磁盘（此刻磁盘内容就是最终结果）。
        var afterText = "";
        if (!deleted)
        {
            var (text, readable, readReason) = TryReadCurrent(last.FullPath);
            if (readable)
                afterText = text ?? "";
            else
                reason ??= readReason;
        }

        return new FileChangeSnapshot(
            last.RelPath,
            last.FullPath,
            first.Action,
            group.Count,
            deleted,
            beforeText,
            afterText,
            reason);
    }

    /// <summary>读取文件当前文本（自动识别 UTF-8/GBK）；不存在视为空文本，过大/读不到返回原因。</summary>
    internal static (string? Text, bool Readable, string? Reason) TryReadCurrent(string fullPath)
    {
        try
        {
            var info = new FileInfo(fullPath);
            if (!info.Exists)
                return ("", true, null);
            if (info.Length > MaxReadBytes)
                return (null, false, $"文件 {info.Length / 1024}KB 超过评审上限 {MaxReadBytes / 1024 / 1024}MB");
            return (FileSystemPlugin.DecodeWithEncoding(File.ReadAllBytes(fullPath)).Text, true, null);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            return (null, false, $"读取失败：{ex.Message}");
        }
    }

    /// <summary>本次会话净变化的新增行（含行号），已按文件跳过不可用项。</summary>
    public static IReadOnlyList<(string RelPath, int Line, string Text)> AddedLines(IReadOnlyList<FileChangeSnapshot> changes)
    {
        var result = new List<(string, int, string)>();
        foreach (var change in changes)
        {
            if (!change.Available || change.Deleted)
                continue;
            foreach (var item in FileSystemPlugin.DiffLines(change.BeforeText, change.AfterText))
            {
                if (item.Kind == '+' && !string.IsNullOrWhiteSpace(item.Text))
                    result.Add((change.RelPath, item.NewLine, item.Text));
            }
        }
        return result;
    }

    /// <summary>按文件统计新增/删除行数（<c>/diff</c> 汇总用）。</summary>
    public static (int Added, int Removed) CountLines(FileChangeSnapshot change)
        => change.Available
            ? FileSystemPlugin.CountDiff(change.BeforeText, change.AfterText)
            : (0, 0);

    /// <summary>
    /// 是否属于不该参与评审的路径（构建产物 / 依赖 / 临时脚本目录）。
    /// 这些目录里的改动就算写了密钥也不是用户代码，扫出来只会制造噪音。
    /// </summary>
    public static bool IsIgnoredPath(string relPath)
    {
        var normalized = relPath.Replace('\\', '/');
        foreach (var segment in normalized.Split('/'))
        {
            if (segment.Equals("bin", StringComparison.OrdinalIgnoreCase)
                || segment.Equals("obj", StringComparison.OrdinalIgnoreCase)
                || segment.Equals("node_modules", StringComparison.OrdinalIgnoreCase)
                || segment.Equals("dist", StringComparison.OrdinalIgnoreCase)
                || segment.Equals("build", StringComparison.OrdinalIgnoreCase)
                || segment.Equals("packages", StringComparison.OrdinalIgnoreCase)
                || segment.Equals(".agent-tmp", StringComparison.OrdinalIgnoreCase)
                || segment.Equals(".git", StringComparison.OrdinalIgnoreCase))
                return true;
        }
        return false;
    }
}
