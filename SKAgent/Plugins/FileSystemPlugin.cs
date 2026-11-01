using System.ComponentModel;
using System.Text;
using System.Text.Encodings.Web;
using System.Text.Json;
using System.Text.Json.Nodes;
using System.Text.RegularExpressions;
using Microsoft.SemanticKernel;
using SKAgent.Core;

namespace SKAgent.Plugins;

/// <summary>
/// 文件系统插件：让 Agent 具备读写本地文件、列出目录、删除文件的能力。
/// 这样处理文件时无需依赖外部工具。
/// </summary>
public sealed class FileSystemPlugin
{
    private readonly string _basePath;
    private readonly bool _approveChanges;
    private readonly string? _tempRoot;
    private readonly FileChangeJournal? _journal;
    private readonly FileApprovalPolicy? _approval;

    /// <summary>读取记账（写前核对）；null 表示不做「先读后写」校验（独立使用/E2E 未显式传入时）。</summary>
    private readonly ReadRegistry? _reads;

    /// <summary>
    /// 可访问目录（第一个恒为基础目录；`/add-dir` 追加）。读写边界取这些目录的**并集**。
    /// 数组本身不可变，增删时整体替换引用，读取方无需加锁即可拿到一致快照。
    /// </summary>
    private volatile string[] _roots;
    private readonly object _rootsLock = new();

    /// <summary>越界访问的处理模式（ask/auto/deny，见 <see cref="PathAccessPolicy"/>）。</summary>
    /// <remarks>
    /// 运行时可变：<c>/bypass on</c> 切成 Auto、<c>off</c> 时恢复原值。
    /// 用 int 承载 + Volatile，原因与 <see cref="FileApprovalPolicy.Mode"/> 一致——
    /// 读取类工具会并行调用本插件，不能读到撕裂值。
    /// </remarks>
    private int _pathAccess;

    /// <summary>越界访问的处理模式（会话级可切换，供 /bypass 使用）。</summary>
    public PathAccessMode PathAccess
    {
        get => (PathAccessMode)Volatile.Read(ref _pathAccess);
        set => Volatile.Write(ref _pathAccess, (int)value);
    }

    /// <summary>本次会话已被拒绝的越界目录：同一目录不再重复弹窗（实测同一文件被连试 3 次）。</summary>
    private readonly HashSet<string> _declinedRoots = new(StringComparer.OrdinalIgnoreCase);

    /// <summary>越界授权的提问锁：读取类工具可并行执行，多个线程不能同时抢同一个终端选择器。</summary>
    private readonly object _grantLock = new();

    /// <summary>
    /// 越界目录被授权后触发（参数是新增的目录）。宿主订阅它重建系统提示，
    /// 让【额外可访问目录】分节立刻反映新的边界。
    /// </summary>
    public event Action<string>? RootGranted;

    /// <summary>文本编码（GBK 等）。注册 CodePages provider 后可用 Encoding.GetEncoding("GBK")。</summary>
    private static readonly Encoding GbkEncoding;

    static FileSystemPlugin()
    {
        Encoding.RegisterProvider(CodePagesEncodingProvider.Instance);
        GbkEncoding = Encoding.GetEncoding("GBK");
    }

    /// <summary>读取旧内容用于 diff 的文件大小上限（超过则只给统计，不展示逐行）。</summary>
    private const long DiffMaxBytes = 512 * 1024;

    /// <param name="journal">文件改动日志（编辑器撤销）；null 表示不记录。</param>
    /// <param name="approval">
    /// 会话级审批策略（/approve 可切换）。为 null 时按 <paramref name="approveChanges"/> 固定为
    /// Ask/Auto，不支持运行时切换（E2E 与独立使用场景）。
    /// </param>
    /// <param name="reads">
    /// 读取记账：传入后启用「先读后写」校验（未读/只读了一部分/读过之后文件又被改过都会拒绝），
    /// 防止盲改与用过期内容覆盖别人的改动。null 表示不校验。
    /// </param>
    /// <param name="pathAccess">
    /// 越界路径的会话级授权模式（配置项 <c>PathAccessMode</c>，默认 ask）：
    /// ask = 交互终端里就地问一次、同意后该目录本次会话可读写；非交互环境直接拒绝。
    /// auto = 直接授权；deny = 从不授权（只认 /add-dir）。
    /// </param>
    public FileSystemPlugin(string basePath, bool approveChanges = true, string? tempRoot = null,
        FileChangeJournal? journal = null, FileApprovalPolicy? approval = null, ReadRegistry? reads = null,
        PathAccessMode pathAccess = PathAccessMode.Ask)
    {
        // 限定读写范围，防止越权访问任意路径
        _basePath = Path.GetFullPath(basePath ?? ".");
        Directory.CreateDirectory(_basePath);
        _roots = [_basePath];
        _approveChanges = approveChanges;
        _journal = journal;
        _approval = approval;
        _reads = reads;
        _pathAccess = (int)pathAccess;
        // 临时脚本目录：其内的写入/追加/删除自动放行（不弹确认），且不受 ApproveFileChanges 开关影响
        if (!string.IsNullOrWhiteSpace(tempRoot))
        {
            var t = Path.GetFullPath(tempRoot);
            if (t.StartsWith(_basePath.EndsWith(Path.DirectorySeparatorChar) ? _basePath : _basePath + Path.DirectorySeparatorChar,
                    StringComparison.OrdinalIgnoreCase))
                _tempRoot = t;
        }
    }

    /// <summary>判断某路径是否位于临时脚本目录内（其内文件写入/追加/删除不弹确认）。</summary>
    private bool IsInTempDir(string fullPath)
    {
        if (_tempRoot is null) return false;
        var prefix = _tempRoot.EndsWith(Path.DirectorySeparatorChar)
            ? _tempRoot
            : _tempRoot + Path.DirectorySeparatorChar;
        return fullPath.StartsWith(prefix, StringComparison.OrdinalIgnoreCase);
    }

    /// <summary>基础目录（启动时的 WorkingRoot）。</summary>
    public string BasePath => _basePath;

    /// <summary>全部可访问目录（含基础目录）。</summary>
    public IReadOnlyList<string> Roots => _roots;

    /// <summary>`/add-dir` 追加的额外目录（不含基础目录）。</summary>
    public IReadOnlyList<string> ExtraRoots => _roots.Length > 1 ? _roots[1..] : [];

    /// <summary>
    /// 新增一个可访问目录（`/add-dir`）。目录必须存在；已被现有根目录覆盖时视为无需添加。
    /// 返回 (是否成功, 说明)；任何情况下都不抛异常。
    /// </summary>
    public (bool Success, string Message) AddRoot(string path)
    {
        if (string.IsNullOrWhiteSpace(path))
            return (false, "路径为空。");

        string full;
        try
        {
            full = Path.GetFullPath(path.Trim());
        }
        catch (Exception ex)
        {
            return (false, $"路径无效: {ex.Message}");
        }
        if (!Directory.Exists(full))
            return (false, $"目录不存在: {full}");

        lock (_rootsLock)
        {
            if (_roots.Any(r => IsUnderOrEqual(full, r)))
                return (false, $"{full} 已在可访问范围内。");
            _roots = [.. _roots, full];
        }
        return (true, full);
    }

    /// <summary>移除一个额外目录（基础目录不可移除）。返回 (是否移除, 说明)。</summary>
    public (bool Success, string Message) RemoveRoot(string path)
    {
        if (string.IsNullOrWhiteSpace(path))
            return (false, "路径为空。");

        string full;
        try
        {
            full = Path.GetFullPath(path.Trim());
        }
        catch (Exception ex)
        {
            return (false, $"路径无效: {ex.Message}");
        }

        if (string.Equals(full, _basePath, StringComparison.OrdinalIgnoreCase))
            return (false, "基础目录不能移除。");

        lock (_rootsLock)
        {
            var next = _roots.Where(r => !string.Equals(r, full, StringComparison.OrdinalIgnoreCase)).ToArray();
            if (next.Length == _roots.Length)
                return (false, $"{full} 不在额外目录清单里。");
            _roots = next;
        }
        return (true, full);
    }

    /// <summary>清空 `/add-dir` 追加的目录（保留基础目录）。返回被移除的数量。</summary>
    public int ClearExtraRoots()
    {
        lock (_rootsLock)
        {
            var removed = _roots.Length - 1;
            _roots = [_basePath];
            return removed;
        }
    }

    /// <summary>将相对/绝对路径解析到可访问目录（并集）内，返回完整路径。</summary>
    private string ResolvePath(string path)
    {
        var full = Path.GetFullPath(Path.IsPathRooted(path) ? path : Path.Combine(_basePath, path));

        // 安全校验：解析后的路径必须位于某个可访问目录内（默认只有基础目录，/add-dir 会扩展）
        if (_roots.Any(r => IsUnderOrEqual(full, r)))
            return full;

        // 越界：会话级授权（用户就地问一次，同意后原调用直接继续，不浪费一步）
        if (TryGrantOutOfRoot(full))
            return full;

        var note = _declinedRoots.Any(d => IsUnderOrEqual(full, d))
            ? "用户已拒绝授权该目录，本次会话不再询问。"
            : null;
        throw new UnauthorizedAccessException(
            BuildBoundaryMessage(full, _roots, _tempRoot, FindSameNameUnderRoot(full), note));
    }

    /// <summary>
    /// 越界路径的会话级授权：按 <see cref="PathAccessPolicy"/> 决定「直接授权 / 问一次 / 拒绝」，
    /// 同意则把**最近的已存在目录**加入可访问范围并返回 true（调用方重新按新边界继续原操作）。
    ///
    /// 为什么不是直接放开：<c>run_command</c> 本来就能读任意路径，但那条路没有编码识别、
    /// 行号、diff 与审批。与其让模型绕道 shell，不如在第一次撞墙时把边界问清楚。
    /// </summary>
    private bool TryGrantOutOfRoot(string full)
    {
        var candidate = CandidateRoot(full);
        // 盘符根（C:\、D:\）不授权：那等于关掉边界
        if (candidate is null || IsFileSystemRoot(candidate)) return false;

        lock (_grantLock)
        {
            // 并行批次里另一个线程可能刚授权完，先复查
            if (_roots.Any(r => IsUnderOrEqual(full, r))) return true;
            if (_declinedRoots.Contains(candidate)) return false;

            var decision = PathAccessPolicy.Decide(PathAccess, Prompt.IsInteractive);
            if (decision == PathAccessDecision.Refuse) return false;

            if (decision == PathAccessDecision.Ask)
            {
                Console.WriteLine();
                Console.WriteLine("  ┌─ 越界访问请求 ──────────────────────────────");
                Console.WriteLine($"  │ 路径: {full}");
                Console.WriteLine($"  │ 目录: {candidate}");
                Console.WriteLine("  └─────────────────────────────────────────────");
                var choice = Prompt.AskChoice(
                    "  是否允许本次会话读写该目录？（写文件仍会逐个确认）",
                    ["允许访问该目录（本次会话）", "不允许"], defaultIndex: 1);
                if (choice.IsCancel || choice.SingleIndex != 0)
                {
                    _declinedRoots.Add(candidate);
                    Console.WriteLine("  [目录] 已拒绝；本次会话不再询问该目录。");
                    return false;
                }
            }

            var (ok, message) = AddRoot(candidate);
            if (!ok && !_roots.Any(r => IsUnderOrEqual(full, r)))
            {
                Console.WriteLine($"  [目录] 授权失败: {message}");
                return false;
            }

            Console.WriteLine($"  [目录] 已授权本次会话访问: {candidate}");
            RootGranted?.Invoke(candidate);
            return _roots.Any(r => IsUnderOrEqual(full, r));
        }
    }

    /// <summary>
    /// 越界路径对应的「可以授权的最小目录」：文件 → 它所在目录；目录 → 它自己；
    /// 尚不存在的目标 → 最近一级存在的上级目录。找不到（路径全不存在）返回 null。
    /// 纯函数（只做 <c>Exists</c> 探测），供离线 E2E 直接验证。
    /// </summary>
    internal static string? CandidateRoot(string fullPath)
    {
        try
        {
            if (File.Exists(fullPath))
                return Path.GetDirectoryName(fullPath);
            if (Directory.Exists(fullPath))
                return fullPath;

            var dir = Path.GetDirectoryName(fullPath);
            while (!string.IsNullOrEmpty(dir))
            {
                if (Directory.Exists(dir)) return dir;
                var parent = Path.GetDirectoryName(dir);
                if (string.Equals(parent, dir, StringComparison.OrdinalIgnoreCase)) break;
                dir = parent;
            }
            return null;
        }
        catch
        {
            return null;
        }
    }

    /// <summary>是否盘符根/卷根（如 <c>C:\</c>、<c>/</c>）——这类目录永远不自动授权。</summary>
    internal static bool IsFileSystemRoot(string path)
    {
        try
        {
            var root = Path.GetPathRoot(path);
            return !string.IsNullOrEmpty(root) &&
                   string.Equals(
                       path.TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar),
                       root.TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar),
                       StringComparison.OrdinalIgnoreCase);
        }
        catch
        {
            return true;
        }
    }

    /// <summary>
    /// 在同一批可访问目录里找一个与被拒路径**同名的**文件/目录（只查一层，不做递归搜索），
    /// 命中时返回它的相对路径（相对基础目录），供拒绝文案给出「你可能想用的是 …」。
    /// 找不到返回 null。轻量 IO，仅在越界时调用。
    /// </summary>
    private string? FindSameNameUnderRoot(string full)
    {
        var name = Path.GetFileName(full);
        if (string.IsNullOrEmpty(name)) return null;
        foreach (var root in _roots)
        {
            if (File.Exists(Path.Combine(root, name)) || Directory.Exists(Path.Combine(root, name)))
                return name;
        }
        return null;
    }

    /// <summary>
    /// 路径越界时的可读拒绝文案：**直接告诉模型可访问目录是什么**，而不是只给一句「禁止访问」。
    ///
    /// 以前只回「禁止访问可访问目录之外的路径: X（可用 /add-dir 添加目录）」，模型不知道边界在哪，
    /// 只好再调一次 <c>get_base_path</c> 探路（实测一次会话为此多花 2~3 步才摸到正确的 `.agent-tmp/` 写法）。
    /// 现在把基础目录、`/add-dir` 追加目录、临时脚本目录一次列全，并给出「改用相对路径」的写法提示。
    /// 纯函数（不碰磁盘），便于离线测试；<paramref name="suggestion"/> 由调用方算好传入（相对路径）。
    /// </summary>
    /// <param name="note">
    /// 本次越界授权的结论（如「用户已拒绝授权该目录」）；null 表示没有授权动作。
    /// </param>
    internal static string BuildBoundaryMessage(string requestedFull, IReadOnlyList<string> roots,
        string? tempRoot, string? suggestion = null, string? note = null)
    {
        var sb = new StringBuilder();
        sb.Append("禁止访问可访问目录之外的路径: ").Append(requestedFull);
        sb.Append("\n可访问目录:");
        if (roots.Count == 0)
            sb.Append("\n  - （无）");
        for (var i = 0; i < roots.Count; i++)
            sb.Append("\n  - ").Append(roots[i]).Append(i == 0 ? "（基础目录）" : "（/add-dir 添加）");
        if (!string.IsNullOrWhiteSpace(tempRoot))
            sb.Append("\n临时脚本目录: ").Append(tempRoot).Append("（临时脚本/中间产物写这里）");
        if (!string.IsNullOrWhiteSpace(suggestion))
            sb.Append("\n你可能想用的是基础目录下的同名目标，请改用相对路径: ").Append(suggestion);
        sb.Append("\n路径请写成相对基础目录的形式（如 SKAgent/appsettings.json）；确需访问其它目录时，请用户执行 /add-dir 添加。");
        if (!string.IsNullOrWhiteSpace(note))
            sb.Append('\n').Append(note);
        sb.Append('\n').Append(PathAccessPolicy.NoShellWorkaroundNote);
        return sb.ToString();
    }

    /// <summary>path 是否等于 root 或位于其下（大小写不敏感，含分隔符判定，防 /a/bc 冒充 /a/b）。</summary>
    private static bool IsUnderOrEqual(string path, string root)
    {
        if (string.Equals(path, root, StringComparison.OrdinalIgnoreCase)) return true;
        var prefix = root.EndsWith(Path.DirectorySeparatorChar) ? root : root + Path.DirectorySeparatorChar;
        return path.StartsWith(prefix, StringComparison.OrdinalIgnoreCase);
    }

    // ------------------------------------------------------------------
    // 变更展示（diff 风格，stdout，让用户看到 Agent 改了什么）
    // ------------------------------------------------------------------

    /// <summary>读取旧内容用于 diff；文件过大或读取失败时返回 null。</summary>
    private string? TryReadTextForDiff(string full)
    {
        try
        {
            if (!File.Exists(full))
                return null;
            if (new FileInfo(full).Length > DiffMaxBytes)
                return null;
            // 与 read_file 用同一套编码识别：GBK 文件在 diff 里也要正常显示，而不是一串替换符
            return DecodeWithEncoding(File.ReadAllBytes(full)).Text;
        }
        catch
        {
            return null;
        }
    }

    /// <summary>二进制或超过 diff 展示上限的文件（不逐行展示，只给大小统计）。</summary>
    private static bool IsBinaryOrBig(string full)
    {
        try
        {
            var info = new FileInfo(full);
            if (!info.Exists || info.Length > DiffMaxBytes)
                return true;
            var bytes = File.ReadAllBytes(full);
            return LooksBinary(bytes);
        }
        catch
        {
            return true;
        }
    }

    /// <summary>
    /// 读取整份原始字节用于撤销快照。与 <see cref="TryReadTextForDiff"/> 不同：
    /// 这里**不做编码识别**、也不受 diff 展示上限限制（上限由 FileChangeJournal 判定），
    /// 撤销要的是「原封不动的字节」，否则 GBK 文件、BOM、特殊换行都会被悄悄改掉。
    /// 超过撤销上限的文件直接不读（省内存），journal 会把它标记为不可撤销。
    /// </summary>
    private static byte[]? TryReadBytesForUndo(string full)
    {
        try
        {
            if (!File.Exists(full))
                return null;
            if (new FileInfo(full).Length > FileChangeJournal.MaxSnapshotBytes)
                return null;
            return File.ReadAllBytes(full);
        }
        catch
        {
            return null;
        }
    }

    private static List<string> SplitLines(string? text)
    {
        if (string.IsNullOrEmpty(text))
            return [];
        return [.. text.Replace("\r\n", "\n").Replace('\r', '\n').Split('\n')];
    }

    /// <summary>行级 diff 条目：kind=' ' 相同 / '+' 新增 / '-' 删除；OldLine/NewLine 分别为旧、新文件中的 1 基行号（不存在时为 0）。</summary>
    private readonly record struct DiffItem(char Kind, string Line, int OldLine, int NewLine);

    /// <summary>
    /// 行级 LCS 简单 diff，返回双行号（旧/新各一行号）的条目列表。
    /// 上下文行 OldLine==NewLine；删除行 NewLine==0；新增行 OldLine==0。
    /// </summary>
    private static List<DiffItem> LineDiff(string? oldText, string? newText)
    {
        var a = SplitLines(oldText);
        var b = SplitLines(newText ?? string.Empty);
        int m = a.Count, n = b.Count;

        // 规模过大时回退：整块“删除旧 + 新增新”（不做精确对齐，避免 O(mn) 内存爆炸）
        const long maxWork = 8_000_000;
        if ((long)m * n > maxWork)
        {
            var coarse = new List<DiffItem>(m + n);
            for (var i = 0; i < m; i++) coarse.Add(new DiffItem('-', a[i], i + 1, 0));
            for (var j = 0; j < n; j++) coarse.Add(new DiffItem('+', b[j], 0, j + 1));
            return coarse;
        }

        // LCS DP + 回溯
        var dp = new int[m + 1, n + 1];
        for (int i = m - 1; i >= 0; i--)
            for (int j = n - 1; j >= 0; j--)
                dp[i, j] = a[i] == b[j] ? dp[i + 1, j + 1] + 1 : Math.Max(dp[i + 1, j], dp[i, j + 1]);

        var res = new List<DiffItem>(m + n);
        int x = 0, y = 0;
        while (x < m && y < n)
        {
            if (a[x] == b[y]) { res.Add(new DiffItem(' ', a[x], x + 1, y + 1)); x++; y++; }
            else if (dp[x + 1, y] >= dp[x, y + 1]) { res.Add(new DiffItem('-', a[x], x + 1, 0)); x++; }
            else { res.Add(new DiffItem('+', b[y], 0, y + 1)); y++; }
        }
        while (x < m) { res.Add(new DiffItem('-', a[x], x + 1, 0)); x++; }
        while (y < n) { res.Add(new DiffItem('+', b[y], 0, y + 1)); y++; }
        return res;
    }

    /// <summary>
    /// 构建「追加」的 diff 条目：旧行全部保留(context，带旧/新行号=行号一致) + 新追加行(+)。
    /// oldText 为 null 时视为在空文件上追加（全是新增行）。
    /// </summary>
    private static List<DiffItem> BuildAppendDiff(string? oldText, string content)
    {
        var oldLines = SplitLines(oldText);
        var newLines = SplitLines(content);
        var items = new List<DiffItem>(oldLines.Count + newLines.Count);
        for (var i = 0; i < oldLines.Count; i++)
            items.Add(new DiffItem(' ', oldLines[i], i + 1, i + 1));
        for (var j = 0; j < newLines.Count; j++)
            items.Add(new DiffItem('+', newLines[j], 0, oldLines.Count + j + 1));
        return items;
    }

    /// <summary>行号显示宽度（随最大行号自适应，保证对齐）。</summary>
    private static int LineNumberWidth(IReadOnlyList<DiffItem> items)
    {
        var max = 0;
        foreach (var it in items)
        {
            if (it.OldLine > max) max = it.OldLine;
            if (it.NewLine > max) max = it.NewLine;
        }
        if (max <= 0) return 2;
        return (int)Math.Floor(Math.Log10(max)) + 1;
    }

    /// <summary>单条 diff 行号的展示文本：双行号（旧 新）。上下文两列相同；删除只给旧号（右侧留白），新增只给新号（左侧留白）。</summary>
    private static string FormatLineNumbers(DiffItem it, int width)
    {
        if (it.Kind == '-') return it.OldLine.ToString().PadLeft(width) + new string(' ', width + 1);
        if (it.Kind == '+') return new string(' ', width + 1) + it.NewLine.ToString().PadLeft(width);
        return it.OldLine.ToString().PadLeft(width) + " " + it.NewLine.ToString().PadLeft(width);
    }

    /// <summary>新建/删除文件折叠后首尾各保留的行数。</summary>
    private const int CollapseEdgeLines = 5;

    /// <summary>少于这个行数不值得折叠（省不下什么，反而多一行提示）。</summary>
    private const int CollapseMinLines = 12;

    /// <summary>diff 展示计划的一行；<see cref="GapText"/> 非空表示「已省略 N 行」之类的提示行。</summary>
    private readonly record struct DiffRow(DiffItem Item, string? GapText);

    /// <summary>
    /// 计算 diff 要显示哪些行。
    ///
    /// <paramref name="collapseWholeFile"/> 为 true 且 action 是「新建文件 / 删除文件」时，
    /// 整篇内容超过 <see cref="CollapseMinLines"/> 行只保留首尾各 <see cref="CollapseEdgeLines"/> 行——
    /// 用户刚要求生成的文件不需要逐行过目（实测一次任务里 452/605 行输出全是这种 diff）；
    /// **覆盖已有文件**才是真正要核对的风险点，那种情况仍按「变更行 ± 2 行上下文、最多 120 行」展示。
    /// </summary>
    private static List<DiffRow> BuildDiffRows(
        string action, IReadOnlyList<DiffItem> items, bool collapseWholeFile)
    {
        var rows = new List<DiffRow>();
        var n = items.Count;

        if (collapseWholeFile && action is "新建文件" or "删除文件" && n > CollapseMinLines)
        {
            for (var k = 0; k < CollapseEdgeLines; k++)
                rows.Add(new DiffRow(items[k], null));
            rows.Add(new DiffRow(default,
                $"    …（已省略中间的 {n - CollapseEdgeLines * 2} 行，共 {n} 行；用 /diff 查看完整内容）"));
            for (var k = n - CollapseEdgeLines; k < n; k++)
                rows.Add(new DiffRow(items[k], null));
            return rows;
        }

        const int context = 2;      // 变更前后的上下文行数
        const int maxLines = 120;   // 最多显示行数（含上下文）

        var isChange = new bool[n];
        var isShow = new bool[n];
        for (var k = 0; k < n; k++)
            isChange[k] = items[k].Kind != ' ';
        for (var k = 0; k < n; k++)
        {
            if (!isChange[k]) continue;
            for (var d = -context; d <= context; d++)
            {
                var t = k + d;
                if (t >= 0 && t < n) isShow[t] = true;
            }
        }

        var shown = 0;
        var truncated = false;
        for (var k = 0; k < n; k++)
        {
            if (!isShow[k]) continue;
            if (shown >= maxLines)
            {
                truncated = true;
                break;
            }
            shown++;
            rows.Add(new DiffRow(items[k], null));
        }

        if (shown == 0)
            rows.Add(new DiffRow(default, "     （无文本差异——新旧内容相同）"));
        else if (truncated)
            rows.Add(new DiffRow(default, $"    …（变更较多，仅显示前 {maxLines} 行）"));

        return rows;
    }

    /// <summary>
    /// 格式化 diff 为终端文本（纯文本、无颜色）：统计 + 双行号 + 变更前后若干上下文行。
    /// 供非交互输出 / 日志（不污染 ANSI）。
    /// <paramref name="collapseWholeFile"/> 默认 false：<c>/diff</c> 与 <c>/review</c> 的模型提示需要完整内容，
    /// 只有终端上的工具输出才折叠整篇新建/删除的文件。
    /// </summary>
    private static string FormatDiff(
        string relPath, string action, IReadOnlyList<DiffItem> items, bool collapseWholeFile = false)
    {
        int added = 0, removed = 0;
        foreach (var it in items)
        {
            if (it.Kind == '+') added++;
            else if (it.Kind == '-') removed++;
        }

        var w = LineNumberWidth(items);
        var sb = new StringBuilder();
        sb.AppendLine($"  [{action}] {relPath}  (+{added} −{removed})");

        foreach (var row in BuildDiffRows(action, items, collapseWholeFile))
        {
            if (row.GapText is not null)
            {
                sb.AppendLine(row.GapText);
                continue;
            }
            var it = row.Item;
            var mark = it.Kind switch { '+' => "+", '-' => "-", _ => " " };
            var clipped = it.Line.Length > 160 ? it.Line[..160] + "…" : it.Line;
            sb.AppendLine($"    {mark} {FormatLineNumbers(it, w)}  {clipped}");
        }

        return sb.ToString();
    }

    /// <summary>
    /// 把「旧文本 → 新文本」渲染成纯文本 diff（<c>/diff</c> 命令复用同一套格式与截断规则）。
    /// </summary>
    internal static string FormatTextDiff(string relPath, string action, string? oldText, string? newText)
        => FormatDiff(relPath, action, LineDiff(oldText, newText));

    /// <summary>
    /// 行级 diff 的只读投影（供 <c>/diff</c>、<c>/review</c> 复用同一套比对规则）。
    /// <c>Kind</c>：'+' 新增 / '-' 删除 / ' ' 相同；<c>OldLine</c> / <c>NewLine</c> 为对应文件中的 1 基行号（不适用为 0）。
    /// </summary>
    internal static IReadOnlyList<(char Kind, int OldLine, int NewLine, string Text)> DiffLines(
        string? oldText, string? newText)
    {
        var items = LineDiff(oldText, newText);
        var list = new List<(char Kind, int OldLine, int NewLine, string Text)>(items.Count);
        foreach (var it in items)
            list.Add((it.Kind, it.OldLine, it.NewLine, it.Line));
        return list;
    }

    /// <summary>统计两段文本的行级增删数（用于 <c>/diff</c> 汇总，不渲染正文）。</summary>
    internal static (int Added, int Removed) CountDiff(string? oldText, string? newText)
    {
        int added = 0, removed = 0;
        foreach (var it in LineDiff(oldText, newText))
        {
            if (it.Kind == '+') added++;
            else if (it.Kind == '-') removed++;
        }
        return (added, removed);
    }

    /// <summary>
    /// 把 diff 打到 stdout（与主 Agent 的工具进度混排展示）。
    /// 全屏终端输出带 ANSI 颜色：新增=绿底黑字、删除=红底白字、上下文=灰字、标题=黄字。
    /// **必须写 ANSI 转义串而不是 Console.ForegroundColor/BackgroundColor**——后者是控制台属性，
    /// 不进入 BarTextWriter 转发的字符串，应用内滚动历史重绘时颜色会全部丢失（用户滚动查看时看不到颜色）。
    /// 非交互（stdout 重定向/管道）或非全屏时退化为纯文本 <see cref="FormatDiff"/>，避免 ANSI 污染日志。
    /// </summary>
    private static void PrintDiff(string relPath, string action, IReadOnlyList<DiffItem> items)
    {
        // 非交互/非全屏 → 纯文本输出，不染色；折叠规则与全屏终端一致
        if (Console.IsOutputRedirected || !TerminalUi.IsFullscreenActive)
        {
            Console.Write(FormatDiff(relPath, action, items, collapseWholeFile: true));
            return;
        }

        int added = 0, removed = 0;
        foreach (var it in items)
        {
            if (it.Kind == '+') added++;
            else if (it.Kind == '-') removed++;
        }

        var w = LineNumberWidth(items);
        var sb = new StringBuilder();
        sb.Append("\x1b[33m").Append($"  [{action}] {relPath}  (+{added} −{removed})").Append("\x1b[0m").Append('\n');

        foreach (var row in BuildDiffRows(action, items, collapseWholeFile: true))
        {
            if (row.GapText is not null)
            {
                sb.Append("\x1b[90m").Append(row.GapText).Append("\x1b[0m").Append('\n');
                continue;
            }

            var it = row.Item;
            var mark = it.Kind switch { '+' => "+", '-' => "-", _ => " " };
            var clipped = it.Line.Length > 160 ? it.Line[..160] + "…" : it.Line;
            var nums = FormatLineNumbers(it, w);
            var line = $"  {mark} {nums}  {clipped}";

            // 内容行颜色：新增=绿底黑字 / 删除=红底白字 / 上下文=灰字
            sb.Append(it.Kind switch
            {
                '+' => "\x1b[30;42m",
                '-' => "\x1b[37;41m",
                _ => "\x1b[90m",
            }).Append(line).Append("\x1b[0m").Append('\n');
        }
        Console.Write(sb.ToString());
    }

    private static int LineCount(string? s) => string.IsNullOrEmpty(s) ? 0 : SplitLines(s).Count;

    /// <summary>当前生效的审批模式（没有共享策略时按构造参数推断）。</summary>
    private FileApprovalMode EffectiveApproval
        => _approval?.EffectiveMode ?? (_approveChanges ? FileApprovalMode.Ask : FileApprovalMode.Auto);

    /// <summary>
    /// 审批模式为 deny 时返回给模型的拒绝说明；否则 null。
    /// 四个写操作在动手前先查它——deny 要连「新建文件」一起挡住，不能只靠 ConfirmOrAbort（新建不弹确认）。
    /// </summary>
    private string? DeniedByPolicy(string relPath)
        => EffectiveApproval == FileApprovalMode.Deny
            ? $"审批模式为 deny，已拒绝修改 {relPath}（未改动任何文件）；如需修改请让用户执行 /approve ask 或 /approve auto。"
            : null;

    /// <summary>
    /// 写前「先读后写」校验：未读过 / 只读了一部分（整篇覆盖时）/ 读过之后文件又被改过，一律拒绝并说明原因。
    /// 返回 null 表示放行。新建文件、临时脚本目录、未启用记账时直接放行。
    /// </summary>
    /// <param name="requireComplete">true 表示必须整篇读过（整篇覆盖场景，如 <c>write_file</c>）。</param>
    private string? CheckReadBeforeWrite(string fullPath, string relPath, bool requireComplete)
    {
        if (_reads is null || IsInTempDir(fullPath))
            return null;

        return _reads.Check(fullPath) switch
        {
            ReadRegistry.ReadState.None =>
                $"未读取 {relPath} 就尝试修改，已拒绝（文件未改动）。请先 read_file 读一遍确认现有内容，再决定怎么改——盲改最容易整段删掉已有内容。",
            ReadRegistry.ReadState.Partial when requireComplete =>
                $"只读过 {relPath} 的一部分，整篇覆盖前需要完整读完，已拒绝（文件未改动）。请用 read_file 按提示的 offset 读完全文，或改用 edit_file 局部替换。",
            ReadRegistry.ReadState.Stale =>
                $"{relPath} 在你上次读取之后被改动过（可能是用户或其它工具），已拒绝写入（文件未改动）。请重新 read_file 确认最新内容后再改，避免用过期内容回滚别人的修改。",
            _ => null,
        };
    }

    /// <summary>
    /// 写前「编码保真」校验：GBK 等旧编码遇到 emoji、部分符号会**静默替换**成 <c>?</c>，
    /// 写进文件就再也找不回来。这里先往返编解码比对，发现无法表示的字符就拒绝写入。
    /// 返回 null 表示可无损写入。
    /// </summary>
    internal static string? CheckLossyEncoding(string? text, Encoding encoding)
    {
        if (string.IsNullOrEmpty(text))
            return null;

        string roundTrip;
        try
        {
            roundTrip = encoding.GetString(encoding.GetBytes(text));
        }
        catch (Exception ex) when (ex is EncoderFallbackException or ArgumentException)
        {
            return $"写入被拒绝：内容无法按当前文件编码（{encoding.WebName}）编码（{ex.Message}）。请去掉这些字符，或改为写入新的 UTF-8 文件。";
        }

        if (string.Equals(roundTrip, text, StringComparison.Ordinal))
            return null;

        var i = 0;
        var min = Math.Min(roundTrip.Length, text.Length);
        while (i < min && roundTrip[i] == text[i])
            i++;
        var snippet = i < text.Length ? text.Substring(i, Math.Min(20, text.Length - i)) : "";
        return $"写入被拒绝：内容含当前文件编码（{encoding.WebName}）无法表示的字符「{snippet}」，继续写入会被替换成 \"?\" 造成不可恢复的数据损坏。请去掉这些字符，或改为写入新的 UTF-8 文件。";
    }

    /// <summary>
    /// 写入后回读校验：读回内容与预期一致才说明编码/落盘没问题。
    /// 返回空串表示一致；否则是给模型的告警（接在结果后面）。
    /// </summary>
    private static string VerifyWriteBack(string fullPath, string expected, Encoding encoding)
    {
        try
        {
            var actual = File.ReadAllText(fullPath, encoding);
            return string.Equals(actual, expected, StringComparison.Ordinal)
                ? ""
                : "\n⚠ 写入后回读与预期不一致（可能有字符被编码替换或外部进程同时写入），请用 read_file 复核。";
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            return $"\n⚠ 写入后回读失败：{ex.Message}（请用 read_file 复核）。";
        }
    }

    /// <summary>
    /// 文件改动的确认门：展示 diff 预览并按当前审批模式决定是否询问。
    /// 返回 true=放行执行；false=用户取消/被策略拒绝（调用方应中止并返回提示）。
    ///
    /// 模式语义：
    ///  - Ask：展示 diff + 询问「确认 / 本会话全部确认 / 取消 / 沟通讨论」；
    ///  - Auto：展示 diff 后直接执行（本会话自动接受编辑）；
    ///  - Deny：不执行（通常在调用方已用 <see cref="DeniedByPolicy"/> 提前拦下）。
    /// 临时脚本目录内始终自动放行；非交互环境（管道/CI）不阻塞。
    /// </summary>
    private bool ConfirmOrAbort(string fullPath, string relPath, string action, IReadOnlyList<DiffItem> items)
    {
        // 临时脚本目录内自动放行（不弹确认）：Agent 生成/修改/删除临时脚本属于常规操作，无需打断
        if (IsInTempDir(fullPath))
            return true;

        var mode = EffectiveApproval;
        if (mode == FileApprovalMode.Deny)
            return false;
        if (!Prompt.IsInteractive)
            return true;

        PrintDiff(relPath, action, items);
        if (mode == FileApprovalMode.Auto)
            return true;   // 自动接受：diff 照常展示，供事后核对

        var choice = Prompt.AskChoice($"  ⚠ 是否{action} {relPath}？",
            ["确认", "本会话全部确认", "取消"], defaultIndex: 0, addDiscuss: true);
        if (choice.IsDiscuss || choice.IsCancel)
            return false;

        var index = choice.SingleIndex;
        if (index == 1 && _approval is not null)
        {
            // 「本会话全部确认」= 切到 auto：后续改动只展示 diff 不再询问
            _approval.Mode = FileApprovalMode.Auto;
            Console.WriteLine("  [审批] 已切换为 auto：本会话内后续文件改动将自动执行（可用 /approve ask 恢复询问）");
        }
        return index is 0 or 1;
    }

    // ------------------------------------------------------------------
    // 文件操作函数（模型可调用）
    // ------------------------------------------------------------------

    /// <summary>单次 read_file 返回的最大行数（超出需用 offset/limit 分段读）。</summary>
    private const int DefaultReadMaxLines = 2000;

    /// <summary>单次 read_file 返回的最大字节数（超出先按行截，再提示续读位置）。</summary>
    private const int DefaultReadMaxBytes = 50 * 1024;

    /// <summary>
    /// 读取文本文件内容，自动识别 UTF-8 / GBK 等文本编码。
    /// 大文件按行/字节双重上限截断，并给出总行数与下一段的 offset——避免整个大文件一次性塞进上下文。
    /// </summary>
    [KernelFunction("read_file")]
    [ToolContract("读取文本文件（自动 UTF-8/GBK）",
        "单次只返回 2000 行 / 50KB；被截断时末尾会给出总行数与下一条 offset，按提示分段读，不要反复读同一段。",
        Quiet = true,
        Parallel = true)]
    [Description("读取指定文本文件的内容，自动识别 UTF-8 / GBK 编码。单次最多返回 2000 行或 50KB（先到先切）；文件更大时返回内容末尾会提示总行数与继续读取的 offset，需要后续内容就用 offset/limit 分段读取，不要试图一次读完。")]
    public string ReadFile(
        [Description("文件路径（相对基础目录，如 docs/example.txt）")] string path,
        [Description("可选：指定编码，如 utf-8 / gbk / gb2312 / unicode / utf-16。留空则自动识别（UTF-8 优先，失败回退 GBK）")] string? encoding = null,
        [Description("可选：起始行号（1 基），默认 1。读取大文件的后半段时使用")] int offset = 1,
        [Description("可选：最多读取的行数，默认 2000；0 表示用默认值")] int limit = 0)
    {
        var full = ResolveExistingFile(path, out var pathError);
        if (full is null)
            return pathError;
        try
        {
            var text = ReadTextAutoDetect(full, encoding);
            // 记下「读过」以及读到的覆盖度：write_file 覆盖要求整篇读过，edit/append/delete 只要读过即可
            _reads?.Record(full, IsCompleteRead(text, offset, limit));
            return SliceForRead(text, offset, limit);
        }
        catch (Exception ex)
        {
            return $"读取失败: {ex.Message}";
        }
    }

    /// <summary>
    /// 这次 read_file 是否拿到了整篇内容（与 <see cref="SliceForRead"/> 的截断口径一致）。
    /// 只有整篇读过，才允许 <c>write_file</c> 整篇覆盖——部分读之后覆盖最容易丢内容。
    /// </summary>
    internal static bool IsCompleteRead(string? text, int offset, int limit)
    {
        if (string.IsNullOrEmpty(text))
            return true;

        var normalized = text.Replace("\r\n", "\n").Replace('\r', '\n');
        var lines = normalized.Split('\n');
        if (lines.Length > 1 && lines[^1].Length == 0)
            lines = lines[..^1];

        var maxLines = limit > 0 ? limit : DefaultReadMaxLines;
        return Math.Max(1, offset) == 1
            && lines.Length <= maxLines
            && Encoding.UTF8.GetByteCount(text) <= DefaultReadMaxBytes;
    }

    /// <summary>
    /// 按 offset/limit 切出读取结果；整文件都在预算内时原样返回。
    /// 截断时追加续读提示（总行数 + 下一段 offset），使模型能继续分段读而不是一次吞掉全文。
    /// </summary>
    internal static string SliceForRead(string text, int offset, int limit)
    {
        if (string.IsNullOrEmpty(text))
            return "";

        var normalized = text.Replace("\r\n", "\n").Replace('\r', '\n');
        var lines = normalized.Split('\n');
        // 以换行结尾的文件不把末尾空串算成一行
        if (lines.Length > 1 && lines[^1].Length == 0)
            lines = lines[..^1];

        var total = lines.Length;
        var start = Math.Max(1, offset);
        if (start > total)
            return $"[... 起始行号 {start} 超出文件总行数 {total}。]";

        var maxLines = limit > 0 ? limit : DefaultReadMaxLines;

        // 快路径：全部在预算内 → 原样返回，不做任何重排/重新拼接
        if (start == 1
            && total <= maxLines
            && Encoding.UTF8.GetByteCount(text) <= DefaultReadMaxBytes)
            return text;

        var end = Math.Min(total, start + maxLines - 1);
        var sb = new StringBuilder();
        var bytes = 0;
        var taken = 0;
        for (var i = start - 1; i < end; i++)
        {
            var line = lines[i];
            var lineBytes = Encoding.UTF8.GetByteCount(line) + 1;

            // 单行就超字节预算：只给该行的前一部分，并明确告知如何继续取
            if (taken == 0 && lineBytes > DefaultReadMaxBytes)
            {
                var raw = Encoding.UTF8.GetBytes(line);
                var clipped = Encoding.UTF8.GetString(raw, 0, DefaultReadMaxBytes);
                sb.Append(clipped);
                taken = 1;
                return sb.ToString() +
                       $"\n\n[... 第 {start} 行单行超过 {DefaultReadMaxBytes / 1024}KB，已截断显示前 {DefaultReadMaxBytes} 字节（该行共 {line.Length} 字符）。" +
                       $"需要该行其余内容时改用 run_command：PowerShell `(Get-Content -Path <文件> -TotalCount {start} | Select-Object -Last 1).Substring({clipped.Length})` 或 bash `sed -n '{start}p' <文件> | cut -c{clipped.Length + 1}-`]";
            }

            if (taken > 0 && bytes + lineBytes > DefaultReadMaxBytes)
                break;

            if (taken > 0)
                sb.Append('\n');
            sb.Append(line);
            bytes += lineBytes;
            taken++;
        }

        if (taken == 0)
            return $"[... 第 {start} 行起没有可返回的内容。]";

        var lastLine = start + taken - 1;
        var result = sb.ToString();
        if (lastLine < total)
        {
            var next = lastLine + 1;
            result += $"\n\n[... 已截断：显示第 {start}-{lastLine} 行，共 {total} 行。继续读取请用 offset={next}&limit={Math.Min(maxLines, total - lastLine)}。]";
        }
        else if (start > 1)
        {
            result += $"\n\n[... 显示第 {start}-{lastLine} 行，共 {total} 行。]";
        }

        return result;
    }

    /// <summary>
    /// 解码字节并返回所用编码（用于「读取—修改—写回」保持原编码，避免把 GBK 源码改成 UTF-8）。
    /// 规则：UTF-8 BOM → 严格 UTF-8 → 失败回退 GBK。
    /// </summary>
    internal static (string Text, Encoding Encoding) DecodeWithEncoding(byte[] bytes)
    {
        // BOM 优先：返回带 BOM 的编码，保证「读出→修改→写回」后字节特征不变。
        // 特别是 UTF-16：其 ASCII 文本的字节（61 00 62 00）恰好是合法 UTF-8（含 NUL），
        // 不做 BOM 判定会被误判成 UTF-8，写回时把整个文件毁掉。
        if (bytes.Length >= 4 && bytes[0] == 0xFF && bytes[1] == 0xFE && bytes[2] == 0x00 && bytes[3] == 0x00)
        {
            var utf32Le = new UTF32Encoding(bigEndian: false, byteOrderMark: true);
            return (utf32Le.GetString(bytes, 4, bytes.Length - 4), utf32Le);
        }
        if (bytes.Length >= 4 && bytes[0] == 0x00 && bytes[1] == 0x00 && bytes[2] == 0xFE && bytes[3] == 0xFF)
        {
            var utf32Be = new UTF32Encoding(bigEndian: true, byteOrderMark: true);
            return (utf32Be.GetString(bytes, 4, bytes.Length - 4), utf32Be);
        }
        if (bytes.Length >= 2 && bytes[0] == 0xFF && bytes[1] == 0xFE)
        {
            var utf16Le = new UnicodeEncoding(bigEndian: false, byteOrderMark: true);
            return (utf16Le.GetString(bytes, 2, bytes.Length - 2), utf16Le);
        }
        if (bytes.Length >= 2 && bytes[0] == 0xFE && bytes[1] == 0xFF)
        {
            var utf16Be = new UnicodeEncoding(bigEndian: true, byteOrderMark: true);
            return (utf16Be.GetString(bytes, 2, bytes.Length - 2), utf16Be);
        }
        if (bytes.Length >= 3 && bytes[0] == 0xEF && bytes[1] == 0xBB && bytes[2] == 0xBF)
        {
            var utf8Bom = new UTF8Encoding(encoderShouldEmitUTF8Identifier: true);
            return (utf8Bom.GetString(bytes, 3, bytes.Length - 3), utf8Bom);
        }

        // 无 BOM 的 UTF-16：Windows 程序把宽字符直接写进重定向管道时就是这种字节
        // （onnxruntime 的 C++ 日志是典型）。ASCII 文本的 61 00 62 00 恰好是合法 UTF-8（含 NUL），
        // 不先拦下来会被静默解成 "[ 1 ; 3 1 m ..." 这样夹杂 NUL 的乱码——
        // 实测真实会话里 3 条命令结果的 2200~3400 字符中有 500+ 个 NUL，模型完全读不到错误信息。
        if (TryDetectUtf16NoBom(bytes, out var bigEndian))
        {
            var utf16NoBom = new UnicodeEncoding(bigEndian, byteOrderMark: false);
            return (utf16NoBom.GetString(bytes), utf16NoBom);
        }

        var utf8 = new UTF8Encoding(false);
        try
        {
            var strictUtf8 = new UTF8Encoding(false, throwOnInvalidBytes: true);
            return (strictUtf8.GetString(bytes), utf8);
        }
        catch (DecoderFallbackException)
        {
            return (GbkEncoding.GetString(bytes), GbkEncoding);
        }
    }

    /// <summary>
    /// 无 BOM 的 UTF-16 嗅探。判据（纯函数，供 E2E 直接验证）：
    /// ① 长度至少 4 且为偶数（UTF-16 是双字节码元）；
    /// ② 前 8KB 样本里的 NUL **只出现在同一奇偶位**（LE 文本的 ASCII/换行高位是 00，BE 反之）；
    /// ③ NUL 至少 2 个且占样本 ≥3%（纯中文的 UTF-16 没有 NUL，这种情况无从区分，按原逻辑走）；
    /// ④ 按该字节序解码后不存在 U+0000 / 孤立代理项、控制字符占比 ≤5%（防二进制误判）。
    /// </summary>
    internal static bool TryDetectUtf16NoBom(ReadOnlySpan<byte> bytes, out bool bigEndian)
    {
        bigEndian = false;

        var even = bytes.Length & ~1;
        if (even < 4)
            return false;

        var sample = bytes[..Math.Min(even, 8192)];
        int nullEven = 0, nullOdd = 0;
        for (int i = 0; i < sample.Length; i++)
        {
            if (sample[i] != 0) continue;
            if ((i & 1) == 0) nullEven++; else nullOdd++;
        }

        int nulls = nullEven + nullOdd;
        if (nulls < 2 || nulls * 32 < sample.Length)
            return false;
        if (nullEven > 0 && nullOdd > 0)
            return false;

        var isLittleEndian = nullOdd > 0;
        var text = new UnicodeEncoding(bigEndian: !isLittleEndian, byteOrderMark: false)
            .GetString(bytes[..even]);
        if (!IsPlausibleUtf16Text(text))
            return false;

        bigEndian = !isLittleEndian;
        return true;
    }

    /// <summary>解码结果是否像正常文本（防把二进制/GBK 误判成 UTF-16）。</summary>
    private static bool IsPlausibleUtf16Text(string text)
    {
        if (text.Length == 0)
            return false;

        int control = 0;
        for (int i = 0; i < text.Length; i++)
        {
            var ch = text[i];
            if (ch == '\0')
                return false;
            if (char.IsHighSurrogate(ch))
            {
                if (i + 1 >= text.Length || !char.IsLowSurrogate(text[i + 1]))
                    return false;
                i++;
                continue;
            }
            if (char.IsLowSurrogate(ch))
                return false;
            if (char.IsControl(ch) && ch != '\r' && ch != '\n' && ch != '\t')
                control++;
        }

        return control * 20 <= text.Length;
    }

    /// <summary>探测已有文件的编码；读不到时回退 UTF-8（无 BOM）。用于覆盖/追加写保持原编码。</summary>
    private static Encoding DetectEncodingOrDefault(string full)
    {
        try
        {
            if (File.Exists(full))
                return DecodeWithEncoding(File.ReadAllBytes(full)).Encoding;
        }
        catch { }
        return new UTF8Encoding(false);
    }

    /// <summary>
    /// 读取文本：显式指定编码则用指定编码；否则自动识别（先 UTF-8 严格解码，失败/含替换符回退 GBK）。
    /// </summary>
    private static string ReadTextAutoDetect(string full, string? encoding)
    {
        var bytes = File.ReadAllBytes(full);

        // 显式编码：大小写归一化，支持常见别名
        if (!string.IsNullOrWhiteSpace(encoding))
        {
            var enc = encoding.Trim().ToLowerInvariant() switch
            {
                "utf-8" or "utf8" or "utf_8" => new UTF8Encoding(false),
                "gbk" or "gb2312" or "cp936" or "936" => GbkEncoding,
                "utf-16" or "utf16" or "unicode" or "utf-16le" => Encoding.Unicode,
                "utf-16be" => new UnicodeEncoding(true, false),
                "shift-jis" or "shift_jis" or "sjis" or "cp932" or "932" => Encoding.GetEncoding("shift_jis"),
                "big5" or "cp950" or "950" => Encoding.GetEncoding("big5"),
                "ascii" or "us-ascii" => Encoding.ASCII,
                "latin1" or "iso-8859-1" => Encoding.Latin1,
                "utf-32" or "utf32" => Encoding.UTF32,
                _ => Encoding.GetEncoding(encoding)
            };
            return enc.GetString(bytes);
        }

        // 自动识别：UTF-8（严格）优先，失败回退 GBK
        return DecodeWithEncoding(bytes).Text;
    }

    /// <summary>写入文本文件（覆盖写），并在终端展示改动差异。</summary>
    [KernelFunction("write_file")]
    [ToolContract("整篇写入/新建文件",
        "一次只写一个文件，写完确认成功再写下一个，不要在一条回复里生成多个大文件。")]
    [Description("将文本内容写入指定文件（覆盖已存在的内容）。")]
    public string WriteFile(
        [Description("文件路径（相对基础目录）")] string path,
        [Description("要写入的文件内容")] string content)
    {
        var full = ResolvePath(path);
        var rel = Path.GetRelativePath(_basePath, full);
        if (DeniedByPolicy(rel) is { } denied) return denied;

        var oldText = File.Exists(full) ? TryReadTextForDiff(full) : null;
        var isNew = !File.Exists(full);
        // 整篇覆盖要求先完整读过（新建文件不需要）
        if (!isNew && CheckReadBeforeWrite(full, rel, requireComplete: true) is { } readDenied)
            return readDenied;
        // 撤销快照：按原始字节保存（不动编码/换行/BOM），撤销时原样写回
        var beforeBytes = isNew ? null : TryReadBytesForUndo(full);
        // 覆盖已有文件时沿用原编码：项目里有 GBK 业务文件，默认 UTF-8 写入会把它悄悄转码，
        // 下游按 GBK 读取就会乱码（edit_file 已经保持原编码，write_file 也要一致）。
        var enc = isNew ? new UTF8Encoding(false) : DetectEncodingOrDefault(full);
        // GBK 等旧编码写 emoji/特殊符号会被静默替换成 '?'，写前先拦下（新建的 UTF-8 文件不会有这问题）
        if (CheckLossyEncoding(content, enc) is { } lossy) return lossy;
        // 新内容本身过大时，逐行 diff 展示也无意义（会截断），回退到统计
        var contentBig = Encoding.UTF8.GetByteCount(content ?? string.Empty) > DiffMaxBytes;

        // 覆盖已有文件前：展示变更并请用户确认
        if (!isNew && oldText is not null && !contentBig)
        {
            var items = LineDiff(oldText, content);
            if (!ConfirmOrAbort(full, rel, "写入文件", items))
                return $"用户取消了写入 {rel}（未修改）";
        }
        else if (!isNew && (oldText is null || contentBig))
        {
            // 旧内容过大/不可读：只给统计确认，仍要用户点头（破坏性覆盖）
            Console.WriteLine($"  [写入文件] {rel}（旧内容过大/不可读，覆盖前请确认）");
            if (!ConfirmOrAbort(full, rel, "写入文件", []))
                return $"用户取消了写入 {rel}（未修改）";
        }

        var dir = Path.GetDirectoryName(full);
        if (!string.IsNullOrEmpty(dir))
            Directory.CreateDirectory(dir);
        File.WriteAllText(full, content, enc);
        _journal?.Record("写入文件", full, rel, !isNew, beforeBytes);
        _reads?.MarkWritten(full);

        if (contentBig)
        {
            Console.WriteLine($"  [写入文件] {rel}（内容较大，未展示逐行差异，写入 {LineCount(content)} 行）");
        }
        else if (oldText is null && !isNew)
        {
            // 旧内容过大/不可读，只给统计
            Console.WriteLine($"  [写入文件] {rel}（旧内容过大，未展示逐行差异）");
        }
        else
        {
            PrintDiff(rel, isNew ? "新建文件" : "写入文件", LineDiff(isNew ? "" : oldText!, content));
        }

        return $"已写入 {rel}（{(isNew ? "新建" : "覆盖")}，{LineCount(content)} 行）"
               + VerifyWriteBack(full, content ?? "", enc);
    }

    /// <summary>edit_file 的一个编辑项：把 oldText 精确替换为 newText。</summary>
    public sealed class EditOperation
    {
        [Description("要在原文件中被替换的原文片段，必须与当前文件内容完全一致，且在整个文件中只出现一次")]
        public string OldText { get; set; } = "";

        [Description("替换后的新文本；空字符串表示删除该片段")]
        public string NewText { get; set; } = "";
    }

    /// <summary>
    /// 对已有文件做局部精确替换：所有 oldText 都针对**原始内容**匹配，全部匹配成功才一次性写入。
    /// 这是修改文件的推荐方式——整篇重写容易悄悄丢内容（占位符/字段/格式），局部替换不会。
    /// 写回时保持文件原编码（GBK 文件不会被改成 UTF-8）。
    /// </summary>
    [KernelFunction("edit_file")]
    [ToolContract("局部精确替换（修改已有文件的首选）",
        "修改已有文件优先用 edit_file 局部替换，不要 write_file 整篇重写——整篇重写最容易悄悄丢掉占位符、字段或格式。",
        "oldText 要带足够上下文使其在文件中唯一；多个改动放进一次 edits，全部基于原文匹配，任一处失败整批不写。")]
    [Description("对已有文件做局部精确替换（修改文件优先用这个，不要整篇重写，整篇重写容易悄悄丢占位符/字段）。edits 里每个 oldText 必须与当前文件原文完全一致且在文件中唯一；多个编辑互不重叠，全部基于原始内容匹配后一次性写入。任一片段找不到或不唯一则整批拒绝、文件不动。写回保持原文件编码。")]
    public string EditFile(
        [Description("文件路径（相对基础目录）")] string path,
        [Description("要应用的编辑列表（每个元素包含 oldText 与 newText）")] List<EditOperation> edits)
    {
        var full = ResolveExistingFile(path, out var pathError);
        if (full is null)
            return pathError;
        if (edits is null || edits.Count == 0)
            return "编辑未应用：edits 为空";

        var rel = Path.GetRelativePath(_basePath, full);
        if (DeniedByPolicy(rel) is { } denied) return denied;
        // 局部替换也要求先读过（哪怕只读到相关片段）；读完又被外部改过同样拒绝
        if (CheckReadBeforeWrite(full, rel, requireComplete: false) is { } readDenied)
            return readDenied;
        var beforeBytes = File.ReadAllBytes(full);
        var (oldText, enc) = DecodeWithEncoding(beforeBytes);

        // 1) 逐条在**原始内容**上定位：必须唯一命中（不唯一说明上下文给得太短，容易改错地方）
        //    换行风格差异：read_file 截断大文件时会归一化成 \n，而 Windows 文件是 \r\n，
        //    所以精确匹配失败时按文件风格再试一次——否则大文件的跨行编辑永远「未找到原文片段」。
        var fileUsesCrlf = oldText.Contains("\r\n", StringComparison.Ordinal);
        var errors = new List<string>();
        var ranges = new List<(int Start, int Length, string New)>();
        foreach (var edit in edits)
        {
            if (edit is null || string.IsNullOrEmpty(edit.OldText))
            {
                errors.Add("存在空的 oldText");
                continue;
            }

            var matched = oldText.IndexOf(edit.OldText, StringComparison.Ordinal) >= 0 ? edit.OldText : null;
            if (matched is null)
            {
                var alt = fileUsesCrlf
                    ? edit.OldText.Replace("\r\n", "\n").Replace("\n", "\r\n")
                    : edit.OldText.Replace("\r\n", "\n");
                if (alt != edit.OldText && oldText.Contains(alt, StringComparison.Ordinal))
                    matched = alt;
            }

            if (matched is null)
            {
                errors.Add($"未找到原文片段: {PreviewFragment(edit.OldText)}");
                continue;
            }

            var first = oldText.IndexOf(matched, StringComparison.Ordinal);
            if (oldText.IndexOf(matched, first + 1, StringComparison.Ordinal) >= 0)
            {
                errors.Add($"原文片段不唯一（出现多次），请带上更多上下文使其唯一: {PreviewFragment(matched)}");
                continue;
            }

            // 插入内容跟随文件换行风格：模型给多行 newText 时常只写 \n，直接插入会得到混合换行
            var replacement = edit.NewText ?? "";
            if (fileUsesCrlf && replacement.Contains('\n') && !replacement.Contains('\r'))
                replacement = replacement.Replace("\n", "\r\n");

            ranges.Add((first, matched.Length, replacement));
        }

        if (errors.Count > 0)
            return "编辑未应用（整批拒绝，文件未修改）:\n- " + string.Join("\n- ", errors);

        // 2) 重叠检查：同一批编辑不能互相覆盖
        ranges.Sort((a, b) => a.Start.CompareTo(b.Start));
        for (var i = 1; i < ranges.Count; i++)
        {
            if (ranges[i - 1].Start + ranges[i - 1].Length > ranges[i].Start)
                return "编辑未应用：edits 之间存在重叠范围，请拆开或合并为一条。";
        }

        // 3) 从后往前替换（下标都基于原始内容，倒序应用不会互相影响）
        var sb = new StringBuilder(oldText);
        for (var i = ranges.Count - 1; i >= 0; i--)
            sb.Remove(ranges[i].Start, ranges[i].Length).Insert(ranges[i].Start, ranges[i].New);
        var newText = sb.ToString();

        if (newText == oldText)
            return $"未产生变化: {rel}（新内容与原文相同）";

        // 局部替换也要过编码保真：往 GBK 文件里写 emoji 同样会被替换成 '?'
        if (CheckLossyEncoding(newText, enc) is { } lossy) return lossy;

        // 4) 展示 diff + 用户确认（临时目录内自动放行）
        var items = LineDiff(oldText, newText);
        if (!ConfirmOrAbort(full, rel, "编辑文件", items))
            return $"用户取消了编辑 {rel}（未修改）";

        File.WriteAllText(full, newText, enc);
        _journal?.Record("编辑文件", full, rel, existedBefore: true, beforeBytes);
        _reads?.MarkWritten(full);
        PrintDiff(rel, "编辑文件", items);
        return $"已编辑 {rel}（{edits.Count} 处替换，{LineCount(newText)} 行）"
               + VerifyWriteBack(full, newText, enc);
    }

    /// <summary>把用于报错的原文片段截短成一行，避免错误信息本身很长。</summary>
    private static string PreviewFragment(string text)
    {
        var oneLine = text.ReplaceLineEndings(" ").Trim();
        return oneLine.Length <= 60 ? oneLine : oneLine[..60] + "…";
    }

    /// <summary>追加文本到文件（不存在则创建），并在终端展示新增内容。</summary>
    [KernelFunction("append_file")]
    [ToolContract("向已有文件追加内容",
        "原文件末尾没有换行时会自动补一个，不会和上一行挤在一起；改写中间内容请用 edit_file。")]
    [Description("向指定文件追加文本内容（文件不存在时创建）。")]
    public string AppendFile(
        [Description("文件路径（相对基础目录）")] string path,
        [Description("要追加的文本内容")] string content)
    {
        var full = ResolvePath(path);
        var rel = Path.GetRelativePath(_basePath, full);

        var existed = File.Exists(full);
        if (DeniedByPolicy(rel) is { } denied) return denied;
        if (existed && CheckReadBeforeWrite(full, rel, requireComplete: false) is { } readDenied)
            return readDenied;
        var oldText = existed ? TryReadTextForDiff(full) : null;
        var beforeBytes = existed ? TryReadBytesForUndo(full) : null;
        // 追加也沿用原编码：否则往 GBK 文件里追加 UTF-8 字节，前后半段编码不一致
        var enc = existed ? DetectEncodingOrDefault(full) : new UTF8Encoding(false);
        if (CheckLossyEncoding(content, enc) is { } lossy) return lossy;

        // 追加到已有文件前：展示变更并请用户确认（新建文件不确认）
        if (existed)
        {
            var items = BuildAppendDiff(oldText, content);
            if (!ConfirmOrAbort(full, rel, "追加内容", items))
                return $"用户取消了追加 {rel}（未修改）";
        }

        var dir = Path.GetDirectoryName(full);
        if (!string.IsNullOrEmpty(dir))
            Directory.CreateDirectory(dir);

        // 追加的语义是"追加一行"：已有内容若不以换行结尾，先补一个换行再追加，
        // 避免"第1行内容新内容"挤成一行（如"今年3岁它最喜欢吃小鱼干"）。
        if (existed)
        {
            var raw = File.ReadAllText(full, enc);
            if (raw.Length > 0 && raw[^1] is not '\n' and not '\r')
                File.AppendAllText(full, Environment.NewLine, enc);
        }
        File.AppendAllText(full, content, enc);
        _journal?.Record("追加内容", full, rel, existed, beforeBytes);
        _reads?.MarkWritten(full);

        if (oldText is null)
        {
            Console.WriteLine($"  [追加内容] {rel}（原内容不可展示，+{LineCount(content)} 行）");
        }
        else
        {
            PrintDiff(rel, existed ? "追加内容" : "新建文件", BuildAppendDiff(oldText, content));
        }

        return $"已追加到 {rel}（{(existed ? "追加" : "新建")}，+{LineCount(content)} 行）"
               + VerifyAppendTail(full, content, enc);
    }

    /// <summary>追加后回读：确认新内容确实落在文件末尾（而不是被编码替换/被并发写入截断）。</summary>
    private static string VerifyAppendTail(string fullPath, string appended, Encoding encoding)
    {
        if (string.IsNullOrEmpty(appended))
            return "";
        try
        {
            var actual = File.ReadAllText(fullPath, encoding);
            return actual.EndsWith(appended, StringComparison.Ordinal)
                ? ""
                : "\n⚠ 追加后回读：文件末尾与追加内容不一致（可能有字符被编码替换或并发写入），请用 read_file 复核。";
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            return $"\n⚠ 追加后回读失败：{ex.Message}（请用 read_file 复核）。";
        }
    }

    /// <summary>列出目录下的文件与子目录。</summary>
    [KernelFunction("list_files")]
    [ToolContract("列出目录内容", Quiet = true, Parallel = true)]
    [Description("列出指定目录下的文件与子目录名称。")]
    public string ListFiles(
        [Description("目录路径（相对基础目录，空为根目录）")] string dir = "")
    {
        var full = string.IsNullOrWhiteSpace(dir) ? _basePath : ResolvePath(dir);
        if (!Directory.Exists(full))
            return File.Exists(full) ? FileNotDirectoryMessage(dir) : $"目录不存在: {dir}";
        var files = Directory.GetFiles(full).Select(Path.GetFileName);
        var dirs = Directory.GetDirectories(full).Select(Path.GetFileName);
        return JsonSerializer.Serialize(
            new { 文件夹 = dirs, 文件 = files },
            new JsonSerializerOptions { WriteIndented = true });
    }

    /// <summary>删除文件，并在终端展示被删除的内容。</summary>
    [KernelFunction("delete_file")]
    [ToolContract("删除文件（不可逆）",
        "删除前会展示内容并请用户确认；确认要删才调用，不要为了换名字先删再建。")]
    [Description("删除指定文件。")]
    public string DeleteFile([Description("文件路径（相对基础目录）")] string path)
    {
        var full = ResolveExistingFile(path, out var pathError);
        if (full is null)
            return pathError;

        var rel = Path.GetRelativePath(_basePath, full);
        if (DeniedByPolicy(rel) is { } denied) return denied;
        // 删除同样先读过：删错文件代价最高，至少要让模型看过它是什么
        if (CheckReadBeforeWrite(full, rel, requireComplete: false) is { } readDenied)
            return readDenied;
        var text = TryReadTextForDiff(full);
        var beforeBytes = TryReadBytesForUndo(full);
        var lineCount = LineCount(text);

        // 删除是不可逆操作，始终要求用户确认（可读时展示内容）；临时脚本目录内自动放行
        var confirmItems = text is null
            ? [new DiffItem('-', $"(内容过大/二进制不可读，共 {lineCount} 行)", 1, 0)]
            : LineDiff(text, "");
        if (!ConfirmOrAbort(full, rel, "删除文件", confirmItems))
            return $"用户取消了删除 {rel}（未删除）";

        File.Delete(full);
        _journal?.Record("删除文件", full, rel, existedBefore: true, beforeBytes);
        _reads?.Forget(full);

        if (text is null)
            Console.WriteLine($"  [删除文件] {rel}（内容过大/二进制不可读，已删除，未展示逐行差异）");
        else
            PrintDiff(rel, "删除文件", LineDiff(text, ""));

        return $"已删除 {rel}（{lineCount} 行）";
    }

    /// <summary>复制文件（二进制安全），目标已存在时展示变化并请用户确认。</summary>
    [KernelFunction("copy_file")]
    [ToolContract("复制文件（二进制安全）",
        "复制二进制/大文件（模型、图片、压缩包等）用它，不要用 run_command 的 copy——这里二进制安全、自动建父目录，并走审批与 /undo 快照。",
        "目标已存在时默认覆盖（覆盖前会展示变化并请用户确认）；明确不想覆盖时传 overwrite=false。")]
    [Description("复制文件（按字节复制，二进制安全，不会重新编码）。自动创建目标父目录；目标已存在时默认覆盖（overwrite=false 则拒绝）。用于复制模型、图片、压缩包等二进制文件。")]
    public string CopyFile(
        [Description("源文件路径（相对基础目录）")] string source,
        [Description("目标文件路径（相对基础目录）")] string destination,
        [Description("目标已存在时是否覆盖（默认 true）")] bool overwrite = true)
    {
        var srcFull = ResolveExistingFile(source, out var srcError);
        if (srcFull is null)
            return srcError;

        var dstFull = ResolvePath(destination);
        if (Directory.Exists(dstFull))
            return DirectoryNotFileMessage(destination);

        var srcRel = Path.GetRelativePath(_basePath, srcFull);
        var dstRel = Path.GetRelativePath(_basePath, dstFull);
        if (string.Equals(srcFull, dstFull, StringComparison.OrdinalIgnoreCase))
            return $"复制未执行：源与目标是同一个文件（{srcRel}）";

        if (DeniedByPolicy(dstRel) is { } denied) return denied;

        var exists = File.Exists(dstFull);
        if (exists && !overwrite)
            return $"复制未执行：目标已存在 {dstRel}（overwrite=false）。如需覆盖请传 overwrite=true。";
        // 覆盖已有文件前同样要求先读过（与 write_file/edit_file 一致，防盲改）
        if (exists && CheckReadBeforeWrite(dstFull, dstRel, requireComplete: false) is { } readDenied)
            return readDenied;

        var srcLength = new FileInfo(srcFull).Length;
        var dstOldLength = exists ? new FileInfo(dstFull).Length : 0;
        var beforeBytes = exists ? TryReadBytesForUndo(dstFull) : null;
        var srcIsBinary = IsBinaryOrBig(srcFull);

        // 覆盖前展示变化：文本文件给逐行 diff；二进制/过大文件给大小统计
        if (exists)
        {
            var oldText = IsBinaryOrBig(dstFull) ? null : TryReadTextForDiff(dstFull);
            var newText = srcIsBinary ? null : TryReadTextForDiff(srcFull);
            var items = oldText is not null && newText is not null
                ? LineDiff(oldText, newText)
                : new List<DiffItem>
                {
                    new('+', $"(二进制/过大文件，{FormatSize(dstOldLength)} → {FormatSize(srcLength)}，不展示逐行差异)", 1, 0)
                };
            if (!ConfirmOrAbort(dstFull, dstRel, "复制文件", items))
                return $"用户取消了复制到 {dstRel}（未修改）";
        }

        var dir = Path.GetDirectoryName(dstFull);
        if (!string.IsNullOrEmpty(dir))
            Directory.CreateDirectory(dir);

        File.Copy(srcFull, dstFull, overwrite: true);
        _journal?.Record("复制文件", dstFull, dstRel, existedBefore: exists, beforeBytes);
        _reads?.MarkWritten(dstFull);

        if (!exists)
        {
            // 新目标：文本文件展示首尾片段（超过 12 行自动折叠，避免整篇刷屏）；二进制只给大小
            var newText = srcIsBinary ? null : TryReadTextForDiff(srcFull);
            if (newText is not null)
                PrintDiff(dstRel, "新建文件", LineDiff("", newText));
            else
                Console.WriteLine($"  [复制文件] {dstRel}（二进制/过大文件，{FormatSize(srcLength)}）");
        }

        return exists
            ? $"已覆盖复制 {srcRel} → {dstRel}（{FormatSize(srcLength)}）"
            : $"已复制 {srcRel} → {dstRel}（{FormatSize(srcLength)}）";
    }

    /// <summary>查看基础目录（Agent 可访问范围）。</summary>
    [KernelFunction("get_base_path")]
    [ToolContract("查看可操作的基础目录", Quiet = true, Parallel = true)]
    [Description("返回当前 Agent 可访问的文件基础目录绝对路径。")]
    public string GetBasePath() => _basePath;

    // ------------------------------------------------------------------
    // 自检工具：用于客观验证（交付前自查），避免凭感觉
    // ------------------------------------------------------------------

    /// <summary>从任一 JSON 节点沿点号+下标路径导航（如 a.b 、items[0].name）。找不到返回 null。</summary>
    private static JsonNode? NavigateJsonPath(JsonNode root, string jsonPath)
    {
        if (string.IsNullOrWhiteSpace(jsonPath))
            return root;
        var node = root;
        foreach (var part in jsonPath.Split('.', StringSplitOptions.RemoveEmptyEntries))
        {
            if (node is null) break;
            // key[n]：先取键名，再逐一下标（支持 items[0][1] 与 items[0].name 混用）
            var bracket = part.IndexOf('[');
            var key = bracket >= 0 ? part[..bracket] : part;
            if (key.Length > 0)
            {
                if (node is JsonObject obj && obj[key] is { } child)
                    node = child;
                else
                    return null;
            }
            // 处理下标链
            if (bracket >= 0)
            {
                var idxText = part[bracket..];
                foreach (Match m in Regex.Matches(idxText, @"\[(\d+)\]"))
                {
                    if (node is JsonArray arr && int.TryParse(m.Groups[1].Value, out var idx) && idx >= 0 && idx < arr.Count)
                        node = arr[idx] ?? null;
                    else
                        return null;
                }
            }
        }
        return node;
    }

    /// <summary>
    /// 读取 JSON 文件的指定字段并返回其 JSON 片段，避免把整个大 JSON 塞进上下文。
    /// 路径支持点号与下标（JSONPath 子集），如 ContractInfo.LegalRep 或 items[0].name。
    /// 自动识别 UTF-8 / GBK 编码（源数据可能是 GBK 接口返回）。
    /// </summary>
    [KernelFunction("read_json_path")]
    [ToolContract("只取大 JSON 的指定字段",
        "核对接口返回/配置时先 read_json_path 取需要的字段，不要 read_file 读整个大 JSON 全文。",
        Quiet = true,
        Parallel = true)]
    [Description("读取 JSON 文件的指定字段并返回其 JSON 片段（JSONPath 子集：点号导航字段、[编号] 下标导航数组，如 ContractInfo.LegalRep 或 items[0].name），避免把整个大 JSON 全文塞进上下文。用于快速核对接口返回/配置中的具体字段。")]
    public string ReadJsonPath(
        [Description("JSON 文件路径（相对基础目录）")] string path,
        [Description("字段路径，支持点号与下标，如 ContractInfo.LegalRep 或 items[0].name")] string jsonPath)
    {
        var full = ResolveExistingFile(path, out var pathError);
        if (full is null)
            return pathError;
        try
        {
            var text = ReadTextAutoDetect(full, null);
            var root = JsonNode.Parse(text);
            if (root is null)
                return $"无法解析 JSON: {path}";
            var node = NavigateJsonPath(root, jsonPath);
            if (node is null)
                return $"未找到字段: {jsonPath}";

            // 标量/字符串直接给原文；对象/数组给紧凑 JSON 片段（中文不转义便于阅读）
            if (node is JsonValue v)
            {
                if (v.TryGetValue<string>(out var s))
                    return s;
                return v.ToJsonString(new JsonSerializerOptions
                {
                    Encoder = JavaScriptEncoder.UnsafeRelaxedJsonEscaping,
                });
            }
            return node.ToJsonString(new JsonSerializerOptions
            {
                Encoder = JavaScriptEncoder.UnsafeRelaxedJsonEscaping,
            });
        }
        catch (Exception ex)
        {
            return $"读取失败: {ex.Message}";
        }
    }

    /// <summary>提取文本中按 pattern 匹配的占位符（默认 {{...}}），去重并保持首次出现顺序。</summary>
    private static List<string> ExtractPlaceholders(string text, string pattern)
    {
        var result = new List<string>();
        if (string.IsNullOrEmpty(text) || string.IsNullOrWhiteSpace(pattern))
            return result;
        try
        {
            var seen = new HashSet<string>(StringComparer.Ordinal);
            var rx = new Regex(pattern, RegexOptions.Compiled);
            foreach (Match m in rx.Matches(text))
            {
                var ph = m.Value.Trim();
                if (ph.Length > 0 && seen.Add(ph))
                    result.Add(ph);
            }
        }
        catch (ArgumentException)
        {
            // 非法正则：按字面匹配
            if (!string.IsNullOrEmpty(pattern) && text.Contains(pattern, StringComparison.Ordinal))
                result.Add(pattern);
        }
        return result;
    }

    /// <summary>
    /// 对比源模板与产物文件的占位符（默认 {{...}}）是否完整保留。
    /// 返回 JSON：sourceCount / outputCount / missing / extra / passedBool / sourceJsonPath
    /// （源是含多段模板的 JSON 且未指定片段时另附 candidates / hint）。
    /// 用于生成模板/代码后的客观自检——占位符是模板的「参数契约」，丢了渲染就会出错。
    /// </summary>
    [KernelFunction("check_placeholder_diff")]
    [ToolContract("占位符自检（源模板 vs 产物）",
        "生成/改写模板、代码后必须用它做客观自检：missing 与 extra 都为空才算通过，不能凭感觉说没丢。",
        "源是含多份模板的大 JSON 时，用 sourceJsonPath 指定要比较的片段（如 EmployeeFiles.RichText）；" +
        "不指定就按整份文件比较，会把其它文档的占位符算成 missing，掩盖真实丢失。",
        "返回首行是「自检未通过：…」就是**没通过**：必须修到通过再交付；" +
        "不要把 missing 解释成「其实是别的文档的占位符」——那说明你漏了 sourceJsonPath，应按 candidates 指定片段重新自检。",
        Quiet = true,
        Parallel = true)]
    [Description("对比源模板与产物文件的占位符（默认 {{...}}）是否完整保留，返回缺失/多出的清单，供生成模板后客观自检。源是含多份模板的大 JSON 时，必须用 sourceJsonPath 指定对应片段（如 EmployeeFiles.RichText）；不指定则按整份文件比较，会把其它片段的占位符算成 missing，看不出本模板真实丢了什么。")]
    public string CheckPlaceholderDiff(
        [Description("源模板文件路径（相对基础目录）")] string sourcePath,
        [Description("产物文件路径（相对基础目录）")] string outputPath,
        [Description("可选：占位符正则（默认匹配 {{...}}），亦可自定义如 \\d+ 风格")] string pattern = @"\{\{[^}]+\}\}",
        [Description("可选：源是 JSON 时只取该路径的片段再比较（点号+下标，如 EmployeeFiles.RichText）。多文档源必须指定，否则整份比较会把别的文档的占位符算成 missing。")] string sourceJsonPath = "")
    {
        string srcFull, outFull;
        try
        {
            srcFull = ResolvePath(sourcePath);
            outFull = ResolvePath(outputPath);
        }
        catch (UnauthorizedAccessException ex)
        {
            return ErrJson(ex.Message);
        }

        if (!File.Exists(srcFull))
            return ErrJson($"源文件不存在: {sourcePath}");
        if (!File.Exists(outFull))
            return ErrJson($"产物文件不存在: {outputPath}");

        var srcText = ReadTextAutoDetect(srcFull, null);
        var outText = ReadTextAutoDetect(outFull, null);

        // 源是 JSON：按路径只取一段。真实事故——4 份模板在同一份接口 JSON 里，
        // 不指定片段就把整份文件的 97 个占位符当基准，missing 里全是别的文档的占位符，
        // 结果「丢了 10 个」被判成「没有丢」，模型还据此向用户保证完整。
        var effectiveJsonPath = (sourceJsonPath ?? "").Trim();
        JsonArray? candidateSections = null;
        string? hint = null;

        if (effectiveJsonPath.Length > 0)
        {
            JsonNode? root;
            try
            {
                root = JsonNode.Parse(srcText);
            }
            catch (JsonException ex)
            {
                return ErrJson($"源文件不是有效 JSON，无法按 sourceJsonPath 取片段: {ex.Message}");
            }

            var node = root is null ? null : NavigateJsonPath(root, effectiveJsonPath);
            if (node is null)
                return ErrJson($"未找到字段: {effectiveJsonPath}");

            srcText = node is JsonValue value && value.TryGetValue<string>(out var s)
                ? s
                : node.ToJsonString(new JsonSerializerOptions { Encoder = JavaScriptEncoder.UnsafeRelaxedJsonEscaping });
        }
        else
        {
            // 没指定片段：若源本身是多段模板的 JSON，明确提示该用 sourceJsonPath，而不是让模型自己猜
            var sections = FindPlaceholderSections(srcText, pattern);
            if (sections.Count > 1)
            {
                candidateSections = new JsonArray(sections
                    .Select(x => (JsonNode)new JsonObject
                    {
                        ["path"] = x.Path,
                        ["placeholders"] = x.Count,
                    })
                    .ToArray());
                hint = $"源文件是含 {sections.Count} 段模板的 JSON。本次按整份文件比较，missing 里可能混有其它片段的占位符；" +
                       "请用 sourceJsonPath 指定对应片段（见 candidates）后重新自检。";
            }
        }

        var srcPlaces = ExtractPlaceholders(srcText, pattern);
        var outPlaces = ExtractPlaceholders(outText, pattern);
        var srcSet = new HashSet<string>(srcPlaces, StringComparer.Ordinal);
        var outSet = new HashSet<string>(outPlaces, StringComparer.Ordinal);

        var missing = srcPlaces.Where(p => !outSet.Contains(p)).ToList();
        var extra = outPlaces.Where(p => !srcSet.Contains(p)).ToList();

        var obj = new JsonObject
        {
            ["sourceCount"] = srcPlaces.Count,
            ["outputCount"] = outPlaces.Count,
            ["missing"] = new JsonArray(missing.Select(m => JsonValue.Create(m)!).ToArray()),
            ["extra"] = new JsonArray(extra.Select(m => JsonValue.Create(m)!).ToArray()),
            ["passedBool"] = missing.Count == 0 && extra.Count == 0,
            ["sourceJsonPath"] = effectiveJsonPath,
        };
        if (candidateSections is not null)
        {
            obj["candidates"] = candidateSections;
            obj["hint"] = hint;
        }

        var json = obj.ToJsonString(new JsonSerializerOptions
        {
            Encoder = JavaScriptEncoder.UnsafeRelaxedJsonEscaping,
            WriteIndented = true,
        });

        // 未通过时把结论放在**首行**：终端的 ✘ 摘要、会话 jsonl 的 isError、
        // stream-json 的 tool_result 都看首行，只把 passedBool 埋在 JSON 里会被忽略。
        // 真实事故：模型看到 missing 后解释成「其实是别的文档的占位符」，据此告诉用户没丢。
        if (missing.Count == 0 && extra.Count == 0) return json;

        var verdict = BuildPlaceholderVerdict(missing, extra);
        if (candidateSections is not null) verdict += $"\n{hint}";
        return $"{verdict}\n\n{json}";
    }

    /// <summary>
    /// 自检未通过的首行结论（纯函数）。首行固定以 <c>自检未通过：</c> 开头，供
    /// <see cref="Core.ToolFailure"/> 判定失败、终端 ✘ 摘要与模型直接阅读；
    /// 清单最多列 8 个，其余折成「等 N 个」。
    /// </summary>
    internal static string BuildPlaceholderVerdict(
        IReadOnlyList<string> missing, IReadOnlyList<string> extra)
    {
        static string List(IReadOnlyList<string> items) => items.Count <= 8
            ? string.Join("、", items)
            : string.Join("、", items.Take(8)) + $" 等 {items.Count} 个";

        if (missing.Count > 0 && extra.Count > 0)
            return $"自检未通过：缺失 {missing.Count} 个占位符（{List(missing)}），" +
                   $"多出 {extra.Count} 个（{List(extra)}）。修好后再重新自检，不能交付。";
        if (missing.Count > 0)
            return $"自检未通过：缺失 {missing.Count} 个占位符（{List(missing)}），" +
                   "产物没有完整保留源模板的占位符。修好后再重新自检，不能交付。";
        return $"自检未通过：多出 {extra.Count} 个占位符（{List(extra)}），" +
               "产物出现了源模板里没有的占位符。确认不是写错再交付。";
    }

    /// <summary>
    /// 找出 JSON 里所有「含占位符的字符串叶子」的路径与占位符个数，按个数降序、最多 10 条。
    /// 用于提示多段模板源该用哪个 sourceJsonPath；不是 JSON 或没有占位符返回空表。
    /// </summary>
    private static List<(string Path, int Count)> FindPlaceholderSections(string jsonText, string pattern)
    {
        var result = new List<(string Path, int Count)>();
        if (string.IsNullOrWhiteSpace(jsonText)) return result;

        JsonNode? root;
        try
        {
            root = JsonNode.Parse(jsonText);
        }
        catch (JsonException)
        {
            return result;
        }
        if (root is null) return result;

        var budget = 20000; // 节点访问预算：病态 JSON 不能把自检卡住
        Walk(root, "");

        result.Sort((a, b) => a.Count != b.Count
            ? b.Count.CompareTo(a.Count)
            : string.CompareOrdinal(a.Path, b.Path));
        if (result.Count > 10) result = result.GetRange(0, 10);
        return result;

        void Walk(JsonNode? node, string path)
        {
            if (node is null || budget-- <= 0) return;
            switch (node)
            {
                case JsonObject obj:
                    foreach (var kv in obj)
                        Walk(kv.Value, path.Length == 0 ? kv.Key : $"{path}.{kv.Key}");
                    break;
                case JsonArray arr:
                    for (var i = 0; i < arr.Count; i++)
                        Walk(arr[i], $"{path}[{i}]");
                    break;
                case JsonValue val when val.TryGetValue<string>(out var s):
                    var count = ExtractPlaceholders(s, pattern).Count;
                    if (count > 0) result.Add((path.Length == 0 ? "(根)" : path, count));
                    break;
            }
        }
    }

    /// <summary>构造 {"error": "..."} 形式的 JSON 结果（中文不转义）。</summary>
    private static string ErrJson(string message)
        => new JsonObject { ["error"] = message }.ToJsonString(new JsonSerializerOptions
        {
            Encoder = JavaScriptEncoder.UnsafeRelaxedJsonEscaping,
        });

    // ------------------------------------------------------------------
    // Jupyter 笔记本：notebook_read / notebook_edit / notebook_insert / notebook_delete
    // 纯逻辑在 Core/NotebookEditor.cs；这里只做路径校验、确认门、diff 与改动日记。
    // ------------------------------------------------------------------

    /// <summary>读取并解析笔记本；失败时 <paramref name="error"/> 是可直接返回给模型的文本。</summary>
    private JsonObject? ReadNotebook(
        string path, out string json, out Encoding encoding,
        out string full, out string rel, out string? error)
    {
        json = "";
        encoding = new UTF8Encoding(false);
        error = null;
        full = ResolvePath(path);
        rel = Path.GetRelativePath(_basePath, full);

        if (!File.Exists(full))
        {
            error = $"文件不存在: {path}";
            return null;
        }

        var bytes = File.ReadAllBytes(full);
        var decoded = DecodeWithEncoding(bytes);
        json = decoded.Text;
        encoding = decoded.Encoding;

        var notebook = NotebookEditor.TryLoad(json, out error);
        if (notebook is null)
        {
            error = $"不是有效的 Jupyter 笔记本（{rel}）: {error}";
            return null;
        }
        // 笔记本读与写共用这条路径：读过即登记，供三个写操作做「先读后写」校验
        _reads?.Record(full, complete: true);
        return notebook;
    }

    /// <summary>
    /// 笔记本改动落盘：与 edit_file 走同一道确认门 / diff / 改动日记。
    /// 返回 null 表示已写入；否则是给模型的说明（未产生变化 / 用户取消）。
    /// </summary>
    private string? SaveNotebook(
        string full, string rel, string oldJson, string newJson,
        Encoding encoding, byte[] beforeBytes, string action)
    {
        if (newJson == oldJson)
            return $"未产生变化: {rel}";

        var items = LineDiff(oldJson, newJson);
        if (!ConfirmOrAbort(full, rel, action, items))
            return $"用户取消了{action} {rel}（未修改）";

        File.WriteAllText(full, newJson, encoding);
        _journal?.Record(action, full, rel, existedBefore: true, beforeBytes);
        _reads?.MarkWritten(full);
        PrintDiff(rel, action, items);
        return null;
    }

    /// <summary>按原文缩进 / 换行风格 / 结尾换行序列化笔记本，保证 diff 只落在改动处。</summary>
    private static string SerializeNotebook(JsonObject notebook, string originalJson)
        => NotebookEditor.Serialize(
            notebook,
            NotebookEditor.DetectIndent(originalJson),
            originalJson.EndsWith('\n'),
            NotebookEditor.DetectNewLine(originalJson));

    /// <summary>
    /// 读取 Jupyter 笔记本：不传 cellIndex 时列清单（下标 / 类型 / 行数 / 首行摘要），
    /// 传 cellIndex 时返回该单元格完整源码。
    /// </summary>
    [KernelFunction("notebook_read")]
    [ToolContract("读取 Jupyter 笔记本单元格",
        "改 .ipynb 前先读：不传 cellIndex 看清单，传下标取单个单元格源码；不要用 read_file 读整个笔记本 JSON。",
        Quiet = true,
        Parallel = true)]
    [Description("读取 Jupyter 笔记本（.ipynb）：不传 cellIndex 时列出全部单元格（下标/类型/行数/首行摘要）；传 cellIndex 时返回该单元格的完整源码。")]
    public string NotebookRead(
        [Description("笔记本路径（相对基础目录，.ipynb）")] string path,
        [Description("可选：单元格下标（从 0 开始）；不传或 -1 表示只列清单")] int cellIndex = -1)
    {
        var notebook = ReadNotebook(path, out _, out _, out _, out var rel, out var error);
        if (notebook is null)
            return error!;
        return cellIndex < 0
            ? NotebookEditor.FormatOverview(notebook, rel)
            : NotebookEditor.FormatCell(notebook, cellIndex);
    }

    /// <summary>
    /// 修改单元格源码（可选同时改类型）。只改目标单元格，其它内容原样保留；
    /// 修改 code 单元格源码会清空该单元格失效的 outputs 与 execution_count。
    /// </summary>
    [KernelFunction("notebook_edit")]
    [ToolContract("修改 Jupyter 笔记本单元格",
        "改已有单元格用 notebook_edit（不要 write_file 整篇重写笔记本）；改 code 源码会自动清空该单元格的旧输出。")]
    [Description("替换 Jupyter 笔记本中某个单元格的源码（可选同时改单元格类型 code/markdown/raw）。只改目标单元格，其它单元格与元数据原样保留；修改 code 单元格源码会清空该单元格的 outputs 与 execution_count。")]
    public string NotebookEdit(
        [Description("笔记本路径（相对基础目录，.ipynb）")] string path,
        [Description("单元格下标（从 0 开始）")] int cellIndex,
        [Description("新的源码；只改类型时留空")] string? source = null,
        [Description("可选：新类型 code / markdown / raw；不改类型时留空")] string? cellType = null)
    {
        var notebook = ReadNotebook(path, out var json, out var enc, out var full, out var rel, out var error);
        if (notebook is null)
            return error!;
        if (DeniedByPolicy(rel) is { } denied) return denied;
        if (CheckReadBeforeWrite(full, rel, requireComplete: false) is { } readDenied)
            return readDenied;

        var beforeBytes = File.ReadAllBytes(full);
        if (!NotebookEditor.TryReplace(notebook, cellIndex, source, cellType, out error))
            return $"编辑未应用：{error}";

        var newJson = SerializeNotebook(notebook, json);
        return SaveNotebook(full, rel, json, newJson, enc, beforeBytes, "编辑笔记本")
            ?? $"已更新 {rel} 第 {cellIndex} 个单元格（共 {NotebookEditor.Cells(notebook).Count} 个）";
    }

    /// <summary>在指定位置插入新单元格（index 等于单元格数表示追加到末尾）。</summary>
    [KernelFunction("notebook_insert")]
    [ToolContract("插入 Jupyter 笔记本单元格",
        "给已有 .ipynb 加内容用 notebook_insert，不要整篇重写；index 等于单元格数即追加到末尾。")]
    [Description("在 Jupyter 笔记本的指定位置插入新单元格（index 等于单元格数表示追加到末尾）。cellType 默认 code，可选 markdown / raw。")]
    public string NotebookInsert(
        [Description("笔记本路径（相对基础目录，.ipynb）")] string path,
        [Description("插入位置（从 0 开始；等于单元格数表示追加到末尾）")] int index,
        [Description("新单元格源码")] string source,
        [Description("单元格类型：code（默认）/ markdown / raw")] string cellType = NotebookEditor.CodeType)
    {
        var notebook = ReadNotebook(path, out var json, out var enc, out var full, out var rel, out var error);
        if (notebook is null)
            return error!;
        if (DeniedByPolicy(rel) is { } denied) return denied;
        if (CheckReadBeforeWrite(full, rel, requireComplete: false) is { } readDenied)
            return readDenied;

        var beforeBytes = File.ReadAllBytes(full);
        if (!NotebookEditor.TryInsert(notebook, index, source, cellType, out error))
            return $"插入未应用：{error}";

        var newJson = SerializeNotebook(notebook, json);
        return SaveNotebook(full, rel, json, newJson, enc, beforeBytes, "插入笔记本单元格")
            ?? $"已在 {rel} 的第 {index} 个位置插入单元格（共 {NotebookEditor.Cells(notebook).Count} 个）";
    }

    /// <summary>删除指定单元格（其它单元格原样保留）。</summary>
    [KernelFunction("notebook_delete")]
    [ToolContract("删除 Jupyter 笔记本单元格",
        "只删除指定下标的一个单元格，其它单元格与元数据原样保留；删前先用 notebook_read 确认下标。")]
    [Description("删除 Jupyter 笔记本中的一个单元格（下标从 0 开始）。其它单元格与元数据原样保留。")]
    public string NotebookDelete(
        [Description("笔记本路径（相对基础目录，.ipynb）")] string path,
        [Description("要删除的单元格下标（从 0 开始）")] int cellIndex)
    {
        var notebook = ReadNotebook(path, out var json, out var enc, out var full, out var rel, out var error);
        if (notebook is null)
            return error!;
        if (DeniedByPolicy(rel) is { } denied) return denied;
        if (CheckReadBeforeWrite(full, rel, requireComplete: false) is { } readDenied)
            return readDenied;

        var beforeBytes = File.ReadAllBytes(full);
        if (!NotebookEditor.TryDelete(notebook, cellIndex, out error))
            return $"删除未应用：{error}";

        var newJson = SerializeNotebook(notebook, json);
        return SaveNotebook(full, rel, json, newJson, enc, beforeBytes, "删除笔记本单元格")
            ?? $"已删除 {rel} 的第 {cellIndex} 个单元格（剩余 {NotebookEditor.Cells(notebook).Count} 个）";
    }

    // ------------------------------------------------------------------
    // 检索：grep / glob（代替逐个 read_file 翻文件）
    // ------------------------------------------------------------------

    /// <summary>遍历时跳过的目录名：构建产物、依赖、版本库与临时目录，避免把上下文浪费在无关文件上。</summary>
    private static readonly HashSet<string> IgnoredDirNames = new(StringComparer.OrdinalIgnoreCase)
    {
        "bin", "obj", ".git", ".svn", ".vs", ".idea", "node_modules",
        ".agent-tmp", "dist", "build", "packages", "TestResults",
    };

    /// <summary>grep 单文件大小上限：更大的文件通常是数据/日志，不是要搜的源码。</summary>
    private const long GrepMaxFileBytes = 2 * 1024 * 1024;

    /// <summary>递归遍历文件，跳过 <see cref="IgnoredDirNames"/> 与符号链接（防目录环）。</summary>
    private static IEnumerable<string> EnumerateFilesPruned(string root)
    {
        var stack = new Stack<string>();
        stack.Push(root);
        while (stack.Count > 0)
        {
            var dir = stack.Pop();

            IEnumerable<string> files;
            try { files = Directory.EnumerateFiles(dir); }
            catch { continue; }
            foreach (var f in files)
                yield return f;

            IEnumerable<string> subs;
            try { subs = Directory.EnumerateDirectories(dir); }
            catch { continue; }
            foreach (var sub in subs)
            {
                if (IgnoredDirNames.Contains(Path.GetFileName(sub)))
                    continue;
                FileAttributes attrs;
                try { attrs = File.GetAttributes(sub); }
                catch { continue; }
                if ((attrs & FileAttributes.ReparsePoint) != 0)
                    continue;
                stack.Push(sub);
            }
        }
    }

    /// <summary>
    /// 通配符匹配：`**` 匹配任意层目录、`*` 匹配单个路径段内任意字符、`?` 匹配单个字符。
    /// 模式不含 `/` 时只匹配文件名（`*.cs` 即任意目录下的 .cs 文件）。纯函数，供测试。
    /// </summary>
    internal static bool GlobMatch(string pattern, string relativePath)
    {
        if (string.IsNullOrWhiteSpace(pattern))
            return false;
        var p = pattern.Replace('\\', '/').TrimStart('/');
        var path = relativePath.Replace('\\', '/');
        var target = p.Contains('/') ? path : Path.GetFileName(path);
        if (string.IsNullOrEmpty(target))
            return false;
        try
        {
            return Regex.IsMatch(target, GlobToRegex(p),
                RegexOptions.IgnoreCase | RegexOptions.CultureInvariant);
        }
        catch (ArgumentException)
        {
            return string.Equals(target, p, StringComparison.OrdinalIgnoreCase);
        }
    }

    /// <summary>把通配符翻译成正则（纯函数，供测试）。</summary>
    internal static string GlobToRegex(string glob)
    {
        var sb = new StringBuilder("^");
        for (var i = 0; i < glob.Length; i++)
        {
            var c = glob[i];
            if (c == '*')
            {
                if (i + 1 < glob.Length && glob[i + 1] == '*')
                {
                    i++; // 吃掉第二个 *
                    if (i + 1 < glob.Length && glob[i + 1] == '/')
                    {
                        i++; // **/ → 零层或多层目录
                        sb.Append("(?:.*/)?");
                    }
                    else
                    {
                        sb.Append(".*");
                    }
                }
                else
                {
                    sb.Append("[^/]*");
                }
                continue;
            }
            if (c == '?')
            {
                sb.Append("[^/]");
                continue;
            }
            if ("\\^$+.()|{}[]".Contains(c))
                sb.Append('\\');
            sb.Append(c);
        }
        sb.Append('$');
        return sb.ToString();
    }

    /// <summary>二进制探测：前 8KB 出现 NUL 即视为二进制，grep 时跳过。</summary>
    private static bool LooksBinary(byte[] bytes)
    {
        var n = Math.Min(bytes.Length, 8000);
        for (var i = 0; i < n; i++)
            if (bytes[i] == 0)
                return true;
        return false;
    }

    /// <summary>
    /// 要文件、实际是目录（纯函数）。此前一律报「文件不存在」，可路径明明存在——
    /// 模型会相信自己路径写错了，反复换路径重试。这里如实说明并指向正确的工具。
    /// </summary>
    internal static string DirectoryNotFileMessage(string path) =>
        $"路径是目录，不能当文件用: {path}（本工具只处理单个文件）。查看目录内容请用 list_files，"
        + "查看项目结构请用 repo_overview，按内容检索请用 grep。";

    /// <summary>要目录、实际是文件（纯函数）：同样说明真实原因并指向可用的工具。</summary>
    internal static string FileNotDirectoryMessage(string path) =>
        $"路径是文件，不能当目录用: {path}。读取内容请用 read_file；按内容检索请用 grep 或 glob"
        + "（它们的 path 可以直接指向单个文件）。";

    /// <summary>路径确实不存在（纯函数）：带上解析后的绝对路径，便于核对相对路径基准。</summary>
    internal static string PathMissingMessage(string path, string full) =>
        $"路径不存在: {path}（解析为 {full}）。相对路径以基础目录为基准。";

    /// <summary>
    /// 解析「应当是一个文件」的路径：成功返回全路径；失败返回 null，并由 <paramref name="error"/>
    /// 给出可读原因（路径是目录 / 路径不存在）。
    /// </summary>
    private string? ResolveExistingFile(string path, out string error)
    {
        var full = ResolvePath(path);
        if (File.Exists(full))
        {
            error = "";
            return full;
        }
        error = Directory.Exists(full)
            ? DirectoryNotFileMessage(path)
            : PathMissingMessage(path, full);
        return null;
    }

    /// <summary>
    /// 解析检索起点（grep / glob / replace_in_files 共用）：path 省略 = 基础目录；
    /// 指向目录 = 递归搜索；指向单个文件 = 只搜这一个文件。
    /// 返回 (是否单文件, 根目录, 单文件全路径, 错误文案)。
    /// </summary>
    private (bool IsFile, string Root, string? File, string? Error) ResolveSearchTarget(string? path)
    {
        if (string.IsNullOrWhiteSpace(path))
            return (false, _basePath, null, null);

        string full;
        try { full = ResolvePath(path); }
        catch (UnauthorizedAccessException ex) { return (false, "", null, ex.Message); }

        if (File.Exists(full))
            return (true, Path.GetDirectoryName(full) ?? _basePath, full, null);
        if (Directory.Exists(full))
            return (false, full, null, null);
        return (false, "", null, PathMissingMessage(path, full));
    }

    /// <summary>
    /// 在文件中按正则搜索内容，返回「文件:行号: 内容」。
    /// 这是定位代码/配置的第一手段——比逐个 read_file 翻看快得多，也不浪费上下文。
    /// 默认递归、跳过构建产物与依赖目录、忽略大小写、跳过二进制与超大文件。
    /// </summary>
    [KernelFunction("grep")]
    [ToolContract("按正则搜索文件内容",
        "定位某个标识符/字段/字符串在哪些文件里出现时，先用 grep（可加 glob 限定类型），不要逐个 read_file 翻；只想看哪些文件命中就设 outputMode=files。",
        "path 也可以直接指向单个文件——只想在某个文件里找内容时传它，不要再为此改用 read_file 逐行翻。",
        "需要看上下文时设 context=2~3，不要为了一处匹配去 read_file 整篇。",
        "结果已达上限时缩小 path 或加 glob 过滤，不要重复执行同一模式。",
        Quiet = true,
        Parallel = true)]
    [Description("在文件中按正则搜索文本内容。outputMode=content（默认）返回「文件:行号: 内容」；files 只返回命中的文件路径；count 返回每个文件的命中处数。递归搜索并自动跳过 bin/obj/.git/node_modules 等目录与二进制文件。path 可以指向目录（递归）或单个文件（只搜该文件，此时忽略 glob）。定位某个标识符/字符串/字段在哪些文件里出现时优先用它，不要逐个 read_file 翻；context 可带出上下各 N 行。")]
    public string Grep(
        [Description("正则表达式（.NET 语法）")] string pattern,
        [Description("可选：搜索起始目录或单个文件（相对基础目录），默认整个基础目录")] string? path = null,
        [Description("可选：只搜匹配该通配符的文件，如 *.cs 或 src/**/*.ts，默认 *")] string glob = "*",
        [Description("可选：最多返回多少条匹配（files 模式为文件数上限），默认 200")] int maxResults = 200,
        [Description("可选：是否忽略大小写，默认 true")] bool ignoreCase = true,
        [Description("可选：输出模式 content（内容+行号）/ files（仅文件路径）/ count（每文件命中数），默认 content")] string outputMode = "content",
        [Description("可选：内容模式下每处匹配前后各带的上下文行数，默认 0（最多 5）")] int context = 0)
    {
        var mode = (outputMode ?? "content").Trim().ToLowerInvariant();
        if (mode is not ("content" or "files" or "count"))
            return $"outputMode 无效: {outputMode}（可选 content / files / count）";
        var ctx = Math.Clamp(context, 0, 5);

        var target = ResolveSearchTarget(path);
        if (target.Error is not null)
            return target.Error;

        // 单文件模式：已经明确指定唯一目标，glob 不再参与过滤（与 replace_in_files 的单文件语义一致）
        var singleFile = target.File;

        Regex rx;
        try
        {
            rx = new Regex(pattern,
                (ignoreCase ? RegexOptions.IgnoreCase : RegexOptions.None) | RegexOptions.CultureInvariant,
                TimeSpan.FromSeconds(2));
        }
        catch (ArgumentException ex)
        {
            return $"正则无效: {ex.Message}";
        }

        var limit = Math.Clamp(maxResults, 1, 2000);
        var searched = 0;
        var truncated = false;
        var matchedFiles = new List<(string Rel, int Count)>();
        var content = new StringBuilder();
        var matchCount = 0;

        IEnumerable<string> candidates = singleFile is not null
            ? [singleFile]
            : EnumerateFilesPruned(target.Root);
        foreach (var file in candidates)
        {
            // 统一用 / 作为分隔符（与模型给出的模式一致，也不受 Windows \ 转义困扰）
            var rel = Path.GetRelativePath(_basePath, file).Replace('\\', '/');
            if (singleFile is null && !GlobMatch(glob, rel))
                continue;

            string text;
            try
            {
                var size = new FileInfo(file).Length;
                if (size > GrepMaxFileBytes)
                {
                    // 单文件是用户/模型明确点名的目标：跳过只会得到「未找到匹配」这种误导性结论
                    if (singleFile is not null)
                        return $"{rel} 过大（{FormatSize(size)}），超过 grep 单文件上限 2MB；请用 read_file 分段读取。";
                    continue;
                }
                var bytes = File.ReadAllBytes(file);
                if (LooksBinary(bytes))
                {
                    if (singleFile is not null)
                        return $"{rel} 是二进制文件，无法用 grep 搜索。";
                    continue;
                }
                text = DecodeWithEncoding(bytes).Text;
            }
            catch
            {
                continue; // 无权限/被占用：跳过该文件，不影响整体搜索
            }

            searched++;
            var lines = text.Replace("\r\n", "\n").Replace('\r', '\n').Split('\n');
            var lineMatches = new List<int>();
            for (var i = 0; i < lines.Length; i++)
            {
                bool matched;
                try { matched = rx.IsMatch(lines[i]); }
                catch (RegexMatchTimeoutException)
                {
                    return "正则匹配超时，请缩小 path 范围或换用更具体的模式。";
                }
                if (matched)
                    lineMatches.Add(i);
            }
            if (lineMatches.Count == 0)
                continue;

            // files / count：按文件聚合，只看「哪些文件/几处」，不展开内容
            if (mode is "files" or "count")
            {
                if (mode == "files" ? matchedFiles.Count >= limit : matchCount >= limit)
                {
                    truncated = true;
                    break;
                }
                matchedFiles.Add((rel, lineMatches.Count));
                matchCount += lineMatches.Count;
                continue;
            }

            // content：逐条匹配输出，带可选上下文；重叠的上下文行不重复打印
            var lastEmitted = -1;
            foreach (var ln in lineMatches)
            {
                if (matchCount >= limit)
                {
                    truncated = true;
                    break;
                }
                var from = Math.Max(0, ln - ctx);
                var to = Math.Min(lines.Length - 1, ln + ctx);
                if (lastEmitted >= 0 && from > lastEmitted + 1)
                    content.AppendLine("--");   // 与上一组不连续（grep -C 风格）
                for (var j = from; j <= to; j++)
                {
                    if (j <= lastEmitted)
                        continue;
                    var line = lines[j].Trim();
                    if (line.Length > 240)
                        line = line[..240] + "…";
                    if (j == ln)
                    {
                        content.AppendLine($"{rel}:{j + 1}: {line}");
                        matchCount++;
                    }
                    else
                    {
                        content.AppendLine($"{rel}-{j + 1}- {line}");
                    }
                    lastEmitted = j;
                }
            }
            if (truncated)
                break;
        }

        if (mode == "files")
        {
            if (matchedFiles.Count == 0)
                return $"未找到匹配: {pattern}（已搜索 {searched} 个文件）";
            var head = truncated
                ? $"共 {matchedFiles.Count} 个文件命中（已达上限 {limit}，结果被截断；搜索 {searched} 个文件）："
                : $"共 {matchedFiles.Count} 个文件命中（搜索 {searched} 个文件）：";
            return head + "\n" + string.Join("\n", matchedFiles.Select(f => f.Rel));
        }

        if (mode == "count")
        {
            if (matchedFiles.Count == 0)
                return $"未找到匹配: {pattern}（已搜索 {searched} 个文件）";
            var head = truncated
                ? $"共 {matchCount} 处匹配，涉及 {matchedFiles.Count} 个文件（已达上限 {limit}，结果被截断；搜索 {searched} 个文件）："
                : $"共 {matchCount} 处匹配，涉及 {matchedFiles.Count} 个文件（搜索 {searched} 个文件）：";
            return head + "\n" + string.Join("\n", matchedFiles.Select(f => $"{f.Rel}: {f.Count} 处"));
        }

        if (matchCount == 0)
            return $"未找到匹配: {pattern}（已搜索 {searched} 个文件）";

        var contentHead = truncated
            ? $"共 {matchCount} 条匹配（已达上限 {limit}，结果被截断；搜索 {searched} 个文件）："
            : $"共 {matchCount} 条匹配（搜索 {searched} 个文件）：";
        return contentHead + "\n" + content.ToString().TrimEnd();
    }

    /// <summary>
    /// 按通配符查找文件路径。按名字找文件时用它，而不是用 list_files 逐层翻目录。
    /// </summary>
    [KernelFunction("glob")]
    [ToolContract("按通配符查找文件",
        "按名字找文件用 glob（如 **/*.csproj），不要用 list_files 逐层翻目录。",
        "只需确认某个已知文件是否符合命名时，path 可以直接传那个文件，不必扫描整个目录。",
        Quiet = true,
        Parallel = true)]
    [Description("按通配符查找文件路径，返回相对路径列表。支持 **（任意层目录）、*（文件名片段）、?（单个字符），如 **/*.csproj、src/**/*.ts。path 可以指向目录（递归查找）或单个文件（只判断它是否匹配）。按名字找文件时用它，不要用 list_files 逐层翻目录。")]
    public string Glob(
        [Description("通配符模式，如 **/*.cs 或 docs/*.md；不含 / 时只匹配文件名（如 *.json）")] string pattern,
        [Description("可选：搜索起始目录或单个文件（相对基础目录），默认整个基础目录")] string? path = null,
        [Description("可选：最多返回多少个路径，默认 500")] int maxResults = 500)
    {
        var target = ResolveSearchTarget(path);
        if (target.Error is not null)
            return ErrJson(target.Error);

        var limit = Math.Clamp(maxResults, 1, 5000);
        var files = new List<string>();
        IEnumerable<string> candidates = target.File is not null
            ? [target.File]
            : EnumerateFilesPruned(target.Root);
        foreach (var file in candidates)
        {
            var rel = Path.GetRelativePath(_basePath, file).Replace('\\', '/');
            if (GlobMatch(pattern, rel))
                files.Add(rel);
        }

        files.Sort(StringComparer.Ordinal);
        var truncated = files.Count > limit;
        if (truncated)
            files = files.GetRange(0, limit);

        var obj = new JsonObject
        {
            ["count"] = files.Count,
            ["truncated"] = truncated,
            ["files"] = new JsonArray(files.Select(f => JsonValue.Create(f)!).ToArray()),
        };
        return obj.ToJsonString(new JsonSerializerOptions
        {
            Encoder = JavaScriptEncoder.UnsafeRelaxedJsonEscaping,
            WriteIndented = true,
        });
    }

    /// <summary>repo_overview 的扫描文件数上限：防止在超大目录上耗时失控。</summary>
    private const int RepoOverviewMaxScanFiles = 20000;

    /// <summary>目录树节点：子目录 + 直接文件（文件名 → 字节数）。</summary>
    private sealed class DirNode
    {
        public SortedDictionary<string, DirNode> Dirs { get; } = new(StringComparer.OrdinalIgnoreCase);
        public SortedDictionary<string, long> Files { get; } = new(StringComparer.OrdinalIgnoreCase);
        public int TotalFiles;
    }

    /// <summary>疑似入口 / 关键文件：按文件名或扩展名识别，便于模型先看这几处。</summary>
    private static readonly HashSet<string> EntryFileNames = new(StringComparer.OrdinalIgnoreCase)
    {
        "Program.cs", "Main.cs", "index.html", "index.js", "index.ts", "main.py", "main.go",
        "main.rs", "Main.java", "README.md", "readme.md", "package.json", "go.mod",
        "Cargo.toml", "pyproject.toml", "Dockerfile", "docker-compose.yml",
    };

    private static readonly HashSet<string> EntryFileExtensions = new(StringComparer.OrdinalIgnoreCase)
    {
        ".sln", ".slnx", ".csproj", ".fsproj", ".vbproj",
    };

    /// <summary>
    /// 项目结构概览：目录树 + 文件/大小统计 + 扩展名分布 + 疑似入口文件。
    /// 一次遍历拿到全景，避免模型用多次 glob / list_files 拼结构（既慢又费上下文）。
    /// </summary>
    [KernelFunction("repo_overview")]
    [ToolContract("项目结构概览",
        "刚进入一个项目、或需要判断代码分布时先用它，不要用多次 list_files / glob 拼全景。",
        "目录树被 depth/maxEntries 截断时调大参数或缩小 path，不要重复调用同一组参数。",
        Quiet = true,
        Parallel = true)]
    [Description("生成项目结构概览：目录树（默认 3 层）、文件总数与总大小、按扩展名的分布、疑似入口/关键文件。自动跳过 bin/obj/.git/node_modules/.agent-tmp 等目录。了解代码库结构时优先用它，不要逐个目录 list_files。")]
    public string RepoOverview(
        [Description("可选：起始目录（相对基础目录），默认整个基础目录")] string? path = null,
        [Description("可选：目录树展开层级，默认 3（1-8）；只影响展示，不影响统计")] int depth = 3,
        [Description("可选：目录树最多显示多少条目，默认 200（1-2000）")] int maxEntries = 200,
        [Description("可选：是否输出扩展名分布与关键文件，默认 true")] bool stats = true)
    {
        string root;
        try { root = string.IsNullOrWhiteSpace(path) ? _basePath : ResolvePath(path); }
        catch (UnauthorizedAccessException ex) { return ex.Message; }
        if (!Directory.Exists(root))
            return File.Exists(root) ? FileNotDirectoryMessage(path ?? "") : $"目录不存在: {path}";

        var depthClamped = Math.Clamp(depth, 1, 8);
        var entryLimit = Math.Clamp(maxEntries, 1, 2000);

        var node = new DirNode();
        var totalFiles = 0;
        long totalBytes = 0;
        var extCounts = new Dictionary<string, int>(StringComparer.OrdinalIgnoreCase);
        var keyFiles = new List<string>();
        var scanTruncated = false;

        foreach (var file in EnumerateFilesPruned(root))
        {
            if (totalFiles >= RepoOverviewMaxScanFiles)
            {
                scanTruncated = true;
                break;
            }

            var rel = Path.GetRelativePath(root, file).Replace('\\', '/');
            long size = 0;
            try { size = new FileInfo(file).Length; }
            catch { /* 读不到大小的文件仍计入数量 */ }

            totalFiles++;
            totalBytes += size;

            var ext = Path.GetExtension(file);
            var extKey = string.IsNullOrEmpty(ext) ? "（无扩展名）" : ext.ToLowerInvariant();
            extCounts[extKey] = extCounts.TryGetValue(extKey, out var c) ? c + 1 : 1;

            var name = Path.GetFileName(file);
            if (EntryFileNames.Contains(name) || EntryFileExtensions.Contains(ext))
                keyFiles.Add(rel);

            InsertIntoTree(node, rel, size);
        }

        var sb = new StringBuilder();
        var rootLabel = Path.GetRelativePath(_basePath, root).Replace('\\', '/');
        if (rootLabel is "." or "")
            rootLabel = "（基础目录）";
        sb.AppendLine($"项目概览: {rootLabel}");
        sb.AppendLine($"文件: {totalFiles}（总大小 {FormatSize(totalBytes)}）");
        if (scanTruncated)
            sb.AppendLine($"⚠ 已扫描 {RepoOverviewMaxScanFiles} 个文件后停止（目录过大，统计不完整）");

        if (stats)
        {
            var extSummary = extCounts
                .OrderByDescending(kv => kv.Value)
                .ThenBy(kv => kv.Key, StringComparer.Ordinal)
                .Take(12)
                .Select(kv => $"{kv.Key} {kv.Value}");
            if (extSummary.Any())
                sb.AppendLine("扩展名: " + string.Join(" | ", extSummary));

            keyFiles.Sort(StringComparer.Ordinal);
            if (keyFiles.Count > 0)
            {
                var shown = keyFiles.Take(12).ToList();
                var more = keyFiles.Count - shown.Count;
                sb.AppendLine("关键文件: " + string.Join("、", shown) + (more > 0 ? $" …（还有 {more} 个）" : ""));
            }
        }

        sb.AppendLine();
        sb.AppendLine($"目录树（深度 {depthClamped}，最多 {entryLimit} 条目）:");
        var rendered = 0;
        RenderTree(node, "", 0, depthClamped, entryLimit, ref rendered, sb);
        if (rendered >= entryLimit)
            sb.AppendLine($"…（已达条目上限 {entryLimit}，其余未显示；可调大 maxEntries 或缩小 path）");

        return sb.ToString().TrimEnd();
    }

    /// <summary>把相对路径插入目录树（按 / 分段）。</summary>
    private static void InsertIntoTree(DirNode root, string relativePath, long size)
    {
        var current = root;
        var parts = relativePath.Split('/', StringSplitOptions.RemoveEmptyEntries);
        for (var i = 0; i < parts.Length; i++)
        {
            if (i == parts.Length - 1)
                current.Files[parts[i]] = size;
            else
            {
                if (!current.Dirs.TryGetValue(parts[i], out var child))
                {
                    child = new DirNode();
                    current.Dirs[parts[i]] = child;
                }
                current = child;
            }
        }
        root.TotalFiles++;
    }

    /// <summary>渲染目录树；<paramref name="level"/> 是当前目录层级（根为 0）。</summary>
    private static void RenderTree(DirNode node, string prefix, int level, int maxDepth,
        int entryLimit, ref int rendered, StringBuilder sb)
    {
        // 目录在前、文件在后，各自按名字排序（与资源管理器习惯一致）
        var dirs = node.Dirs.ToList();
        var files = node.Files.ToList();
        var total = dirs.Count + files.Count;

        for (var i = 0; i < dirs.Count; i++)
        {
            if (rendered >= entryLimit)
                return;
            var (name, child) = dirs[i];
            var last = i == total - 1;
            var count = CountFiles(child);
            var hasDeeper = child.Dirs.Count > 0 || child.Files.Count > 0;

            sb.AppendLine($"{prefix}{(last ? "└──" : "├──")} {name}/  ({count} 文件)");
            rendered++;

            // 未到深度上限才展开；到上限时只留目录名与文件数（避免树无限长）
            if (level < maxDepth && hasDeeper)
                RenderTree(child, prefix + (last ? "    " : "│   "), level + 1, maxDepth, entryLimit, ref rendered, sb);
        }

        for (var i = 0; i < files.Count; i++)
        {
            if (rendered >= entryLimit)
                return;
            var (name, size) = files[i];
            var last = dirs.Count + i == total - 1;
            sb.AppendLine($"{prefix}{(last ? "└──" : "├──")} {name}  ({FormatSize(size)})");
            rendered++;
        }
    }

    /// <summary>递归统计目录下的文件数。</summary>
    private static int CountFiles(DirNode node)
    {
        var count = node.Files.Count;
        foreach (var child in node.Dirs.Values)
            count += CountFiles(child);
        return count;
    }

    /// <summary>人类可读的文件大小。</summary>
    private static string FormatSize(long bytes)
    {
        if (bytes < 1024) return $"{bytes} B";
        if (bytes < 1024 * 1024) return $"{bytes / 1024.0:0.#} KB";
        if (bytes < 1024L * 1024 * 1024) return $"{bytes / (1024.0 * 1024):0.#} MB";
        return $"{bytes / (1024.0 * 1024 * 1024):0.##} GB";
    }

    /// <summary>file_outline 支持的代码扩展名（其余按 Markdown / JSON / 纯文本处理）。</summary>
    private static readonly HashSet<string> OutlineCodeExtensions = new(StringComparer.OrdinalIgnoreCase)
    {
        ".cs", ".java", ".kt", ".kts", ".ts", ".tsx", ".js", ".jsx", ".mjs", ".cjs",
        ".py", ".go", ".rs", ".rb", ".php", ".swift", ".c", ".h", ".cc", ".cpp", ".cxx",
        ".hpp", ".m", ".mm", ".scala", ".fs", ".vb", ".lua", ".dart",
    };

    /// <summary>类型/模块声明（多语言通用：class/interface/struct/enum/record/trait/impl）。</summary>
    private static readonly Regex OutlineTypeDecl = new(
        @"^\s*(?:(?:public|private|protected|internal|static|abstract|sealed|partial|final|export|default|declare|open|pub|unsafe|readonly|data|new)\s+)*(?:class|interface|struct|enum|record|trait|impl)\s+[A-Za-z_]",
        RegexOptions.Compiled);

    /// <summary>带修饰符的方法/构造函数（C# / Java / Kotlin 等）。</summary>
    private static readonly Regex OutlineModifierMethod = new(
        @"^\s*(?:(?:public|private|protected|internal|static|virtual|override|abstract|sealed|async|extern|unsafe|partial|synchronized|native|final|new)\s+)+[^;={}]*\b[A-Za-z_]\w*\s*\(",
        RegexOptions.Compiled);

    /// <summary>JS/TS 的 function 声明与箭头函数赋值。</summary>
    private static readonly Regex OutlineJsFunction = new(
        @"^\s*(?:export\s+(?:default\s+)?)?(?:async\s+)?function\s*\*?\s*[A-Za-z_$]|^\s*(?:export\s+)?(?:const|let|var)\s+[A-Za-z_$][\w$]*\s*=\s*(?:async\s*)?(?:\([^)]*\)\s*=>|function)",
        RegexOptions.Compiled);

    /// <summary>JS/TS 类方法（缩进后「名字(...) {」）。</summary>
    private static readonly Regex OutlineJsMethod = new(
        @"^\s{2,}(?:(?:public|private|protected|static|async|readonly|get|set)\s+)*[A-Za-z_$][\w$]*\([^)]*\)\s*(?::\s*[^={]+)?\{",
        RegexOptions.Compiled);

    private static readonly Regex OutlinePyDef = new(@"^\s*(?:async\s+)?def\s+[A-Za-z_]", RegexOptions.Compiled);
    private static readonly Regex OutlineGoFunc = new(@"^\s*func\s+(?:\([^)]*\)\s*)?[A-Za-z_]", RegexOptions.Compiled);
    private static readonly Regex OutlineRustFn = new(@"^\s*(?:pub(?:\([^)]*\))?\s+)?(?:async\s+)?fn\s+[A-Za-z_]", RegexOptions.Compiled);
    private static readonly Regex OutlineMarkdownHeading = new(@"^(#{1,6})\s+\S", RegexOptions.Compiled);

    /// <summary>
    /// 文件大纲：只列结构（类型/方法/标题/顶层键），不把全文塞进上下文。
    /// 先看大纲定位，再用 read_file 按 offset 精确读目标段。
    /// </summary>
    [KernelFunction("file_outline")]
    [ToolContract("文件大纲（类型/方法/标题/JSON 键）",
        "文件很长、只想了解结构时先用它；确定要改哪一处再 read_file 分段读，不要一上来整篇读完。",
        "大纲只是索引，改文件前仍需 read_file 确认上下文，不要凭大纲直接 edit_file。",
        Quiet = true,
        Parallel = true)]
    [Description("生成单个文件的结构大纲：代码文件列出类型与成员定义（带行号），Markdown 列出标题层级，JSON 列出顶层键，其它文本回退为前若干行预览 + 总行数。用于在不读全文的情况下了解文件结构，之后再用 read_file 精确读取需要的片段。")]
    public string FileOutline(
        [Description("文件路径（相对基础目录）")] string path,
        [Description("可选：最多列出多少个条目，默认 200（1-500）")] int maxItems = 200)
    {
        var full = ResolveExistingFile(path, out var pathError);
        if (full is null)
            return pathError;

        try
        {
            var info = new FileInfo(full);
            if (info.Length > GrepMaxFileBytes)
                return $"{path} 过大（{FormatSize(info.Length)}），不适合生成大纲；请用 read_file 分段读取。";

            var bytes = File.ReadAllBytes(full);
            if (LooksBinary(bytes))
                return $"{path} 是二进制文件，无法生成大纲。";

            var (text, _) = DecodeWithEncoding(bytes);
            if (string.IsNullOrWhiteSpace(text))
                return $"{path} 为空文件。";

            var lines = text.Replace("\r\n", "\n").Replace('\r', '\n').Split('\n');
            var lineCount = lines.Length;
            if (lineCount > 1 && lines[^1].Length == 0)
                lineCount--;

            var limit = Math.Clamp(maxItems, 1, 500);
            var ext = Path.GetExtension(full).ToLowerInvariant();

            if (ext is ".md" or ".markdown" or ".mdx")
                return OutlineMarkdown(path, lines, lineCount, limit);

            if (ext is ".json")
            {
                return OutlineJson(path, text, lineCount, limit)
                    ?? OutlineFallback(path, lines, lineCount, limit, "JSON 解析失败");
            }

            if (OutlineCodeExtensions.Contains(ext))
                return OutlineCode(path, lines, lineCount, limit, ext);

            return OutlineFallback(path, lines, lineCount, limit, null);
        }
        catch (Exception ex)
        {
            return $"读取失败: {ex.Message}";
        }
    }

    /// <summary>代码文件大纲：按语言套用声明正则，命中行去重后按行号顺序输出。</summary>
    private static string OutlineCode(string path, string[] lines, int lineCount, int limit, string ext)
    {
        var lang = ext switch
        {
            ".cs" => "C#", ".java" => "Java", ".kt" or ".kts" => "Kotlin",
            ".ts" or ".tsx" => "TypeScript", ".js" or ".jsx" or ".mjs" or ".cjs" => "JavaScript",
            ".py" => "Python", ".go" => "Go", ".rs" => "Rust", ".rb" => "Ruby", ".php" => "PHP",
            ".swift" => "Swift", ".c" or ".h" => "C", ".cc" or ".cpp" or ".cxx" or ".hpp" => "C++",
            ".fs" => "F#", ".vb" => "VB.NET", ".lua" => "Lua", ".dart" => "Dart",
            _ => "代码",
        };

        var matched = new SortedSet<int>();
        var truncated = false;
        for (var i = 0; i < lineCount; i++)
        {
            var line = lines[i];
            if (line.Length == 0)
                continue;

            var hit = OutlineTypeDecl.IsMatch(line) || OutlineModifierMethod.IsMatch(line);
            if (!hit && lang is "JavaScript" or "TypeScript")
                hit = OutlineJsFunction.IsMatch(line) || OutlineJsMethod.IsMatch(line);
            if (!hit && lang == "Python")
                hit = OutlinePyDef.IsMatch(line);
            if (!hit && lang == "Go")
                hit = OutlineGoFunc.IsMatch(line);
            if (!hit && lang == "Rust")
                hit = OutlineRustFn.IsMatch(line);
            if (!hit)
                continue;

            if (matched.Count >= limit)
            {
                truncated = true;
                break;
            }
            matched.Add(i + 1);
        }

        var sb = new StringBuilder();
        sb.AppendLine($"文件: {path}（{lineCount} 行，{lang}）");
        if (matched.Count == 0)
        {
            sb.AppendLine("未识别到类型/方法定义（可能是脚本、模板或非常规写法）。");
            sb.AppendLine("建议用 read_file 分段读取（offset/limit），或先用 grep 定位关键字。");
            return sb.ToString().TrimEnd();
        }

        sb.AppendLine($"结构（{matched.Count}{(truncated ? "+" : "")} 条，行号从 1 开始）:");
        foreach (var n in matched)
        {
            var text = lines[n - 1].Trim();
            if (text.Length > 160)
                text = text[..160] + "…";
            sb.AppendLine($"L{n}: {text}");
        }
        if (truncated)
            sb.AppendLine($"…（已达条目上限 {limit}，其余未显示；可调大 maxItems）");
        return sb.ToString().TrimEnd();
    }

    /// <summary>Markdown 大纲：按标题层级列出目录。</summary>
    private static string OutlineMarkdown(string path, string[] lines, int lineCount, int limit)
    {
        var entries = new List<string>();
        var truncated = false;
        for (var i = 0; i < lineCount; i++)
        {
            var m = OutlineMarkdownHeading.Match(lines[i]);
            if (!m.Success)
                continue;
            if (entries.Count >= limit)
            {
                truncated = true;
                break;
            }
            var title = lines[i].Trim();
            if (title.Length > 160)
                title = title[..160] + "…";
            entries.Add($"L{i + 1}: {title}");
        }

        if (entries.Count == 0)
            return OutlineFallback(path, lines, lineCount, limit, "没有 Markdown 标题");

        var sb = new StringBuilder($"文件: {path}（{lineCount} 行，Markdown）\n标题（{entries.Count}{(truncated ? "+" : "")} 条）:\n");
        foreach (var e in entries)
            sb.AppendLine(e);
        if (truncated)
            sb.AppendLine($"…（已达条目上限 {limit}，其余未显示）");
        return sb.ToString().TrimEnd();
    }

    /// <summary>JSON 大纲：顶层键 + 值类型；解析失败返回 null 交给回退预览。</summary>
    private static string? OutlineJson(string path, string text, int lineCount, int limit)
    {
        JsonNode? node;
        try { node = JsonNode.Parse(text); }
        catch (JsonException) { return null; }
        if (node is null) return null;

        var sb = new StringBuilder($"文件: {path}（{lineCount} 行，JSON）\n");
        if (node is JsonObject obj)
        {
            sb.AppendLine($"顶层: 对象（{obj.Count} 个键）");
            var shown = 0;
            foreach (var (key, value) in obj)
            {
                if (shown >= limit)
                {
                    sb.AppendLine($"…（已达条目上限 {limit}，其余未显示）");
                    break;
                }
                sb.AppendLine($"\"{key}\": {DescribeJsonKind(value)}");
                shown++;
            }
            if (obj.Count == 0) sb.AppendLine("（空对象）");
        }
        else if (node is JsonArray arr)
        {
            sb.AppendLine($"顶层: 数组（{arr.Count} 个元素）");
            if (arr.Count > 0)
            {
                sb.AppendLine($"首元素: {DescribeJsonKind(arr[0])}");
                if (arr[0] is JsonObject first)
                {
                    var shown = 0;
                    foreach (var (key, value) in first)
                    {
                        if (shown >= limit) { sb.AppendLine($"…（已达条目上限 {limit}）"); break; }
                        sb.AppendLine($"  \"{key}\": {DescribeJsonKind(value)}");
                        shown++;
                    }
                }
            }
        }
        else
        {
            sb.AppendLine($"顶层: {DescribeJsonKind(node)}");
        }
        return sb.ToString().TrimEnd();
    }

    private static string DescribeJsonKind(JsonNode? node) => node switch
    {
        null => "null",
        JsonObject o => $"对象（{o.Count} 个键）",
        JsonArray a => $"数组（{a.Count} 个元素）",
        JsonValue => node.GetValueKind() switch
        {
            JsonValueKind.String => "字符串",
            JsonValueKind.Number => "数字",
            JsonValueKind.True or JsonValueKind.False => "布尔",
            _ => "值",
        },
        _ => "值",
    };

    /// <summary>replace_in_files 的扫描文件数上限（防止在超大目录上耗时失控）。</summary>
    private const int ReplaceMaxScanFiles = 20000;

    /// <summary>
    /// 跨文件批量替换。**默认 dryRun=true 只预览不写盘**——批量改文件代价高，
    /// 先让模型/用户看清命中范围，确认后再传 dryRun=false。
    /// </summary>
    [KernelFunction("replace_in_files")]
    [ToolContract("跨文件批量替换（默认只预览）",
        "重命名字段、统一改一段文案时才用；默认 dryRun=true 只返回预览，确认无误后再传 dryRun=false 落盘。",
        "单文件精确改动仍用 edit_file；不要用它改二进制、配置密钥或做大范围重构。",
        Parallel = false)]
    [Description("在多个文件中批量替换文本。默认 dryRun=true 只预览（列出命中文件与处数、前几处上下文），不会修改任何文件；确认范围正确后再调用并传 dryRun=false 写入。默认按字面量匹配（regex=true 才按正则），保持每个文件的原编码，写入前按审批模式确认，写入后可用 /undo 撤销。")]
    public string ReplaceInFiles(
        [Description("要查找的文本；regex=true 时按正则（.NET 语法）")] string find,
        [Description("替换成的文本；regex=true 时可用 $1 等分组引用")] string replace,
        [Description("可选：搜索起始目录或单个文件（相对基础目录），默认整个基础目录")] string? path = null,
        [Description("可选：只处理匹配该通配符的文件，如 *.cs 或 src/**/*.ts，默认 *")] string glob = "*",
        [Description("可选：是否区分大小写，默认 false")] bool caseSensitive = false,
        [Description("可选：是否把 find 当正则，默认 false（字面量更安全）")] bool regex = false,
        [Description("可选：true（默认）只预览不写盘；确认范围后再传 false")] bool dryRun = true,
        [Description("可选：最多处理多少个文件，默认 50（1-500）")] int maxFiles = 50)
    {
        if (string.IsNullOrEmpty(find))
            return "批量替换未执行：find 不能为空。";

        // path 也可以直接指向单个文件：等价于「只处理这个文件」（glob 收窄成它的文件名）
        var target = ResolveSearchTarget(path);
        if (target.Error is not null)
            return target.Error;
        var root = target.Root;
        if (target.File is not null)
            glob = Path.GetFileName(target.File);

        var options = (caseSensitive ? RegexOptions.None : RegexOptions.IgnoreCase) | RegexOptions.CultureInvariant;
        Regex matcher;
        try
        {
            matcher = regex
                ? new Regex(find, options, TimeSpan.FromSeconds(2))
                : new Regex(Regex.Escape(find), options, TimeSpan.FromSeconds(2));
        }
        catch (ArgumentException ex)
        {
            return $"正则无效: {ex.Message}";
        }

        var fileLimit = Math.Clamp(maxFiles, 1, 500);
        var replacement = replace ?? "";

        // 1) 先扫描（读文件、统计命中），只处理前 fileLimit 个文件
        var hits = new List<(string Full, string Rel, int Count, string OldText, string NewText, byte[] Before, Encoding Enc)>();
        var scanTruncated = false;
        var scanned = 0;
        var pendingFiles = 0;   // 超出 maxFiles 后仍含匹配的文件数

        foreach (var file in EnumerateFilesPruned(root))
        {
            if (++scanned > ReplaceMaxScanFiles)
            {
                scanTruncated = true;
                break;
            }

            var rel = Path.GetRelativePath(_basePath, file).Replace('\\', '/');
            if (!GlobMatch(glob, rel))
                continue;

            try
            {
                var info = new FileInfo(file);
                if (info.Length > GrepMaxFileBytes)
                    continue;
                var bytes = File.ReadAllBytes(file);
                if (LooksBinary(bytes))
                    continue;

                var (oldText, enc) = DecodeWithEncoding(bytes);
                var effective = SelectMatcher(matcher, find, regex, oldText);
                var count = effective.Matches(oldText).Count;
                if (count == 0)
                    continue;

                if (hits.Count >= fileLimit)
                {
                    pendingFiles++;
                    continue;
                }

                var newText = effective.Replace(oldText, NormalizeReplacement(replacement, regex, oldText));
                if (newText == oldText)
                    continue;   // find 与 replace 等价（例如正则命中但替换结果相同）

                hits.Add((file, rel, count, oldText, newText, bytes, enc));
            }
            catch (RegexMatchTimeoutException)
            {
                return "批量替换已中止：正则匹配超时，请缩小 path/glob 范围或换用更具体的模式（未修改任何文件）。";
            }
            catch
            {
                continue;   // 无权限/被占用：跳过该文件
            }
        }

        if (hits.Count == 0)
            return $"未找到匹配: {find}（已扫描 {Math.Min(scanned, ReplaceMaxScanFiles)} 个文件"
                + (scanTruncated ? "，已达扫描上限，可缩小 path/glob 范围" : "") + "）";

        var totalMatches = hits.Sum(h => h.Count);
        var sb = new StringBuilder();
        sb.AppendLine($"{(dryRun ? "[预览] " : "")}批量替换 “{find}” → “{replacement}”");
        sb.AppendLine($"命中 {totalMatches} 处，涉及 {hits.Count} 个文件"
            + (pendingFiles > 0 ? $"（另有 {pendingFiles} 个文件未处理，可调大 maxFiles）" : "")
            + (scanTruncated ? $"（扫描已达 {ReplaceMaxScanFiles} 个文件上限，可缩小范围）" : "")
            + "：");
        foreach (var h in hits)
            sb.AppendLine($"- {h.Rel}: {h.Count} 处");

        // 2) 预览前几处（让模型/用户核对替换位置是否合理）
        sb.AppendLine("预览（前 5 处替换后的行）:");
        var shown = 0;
        foreach (var h in hits)
        {
            var effective = SelectMatcher(matcher, find, regex, h.OldText);
            var lines = effective.Replace(h.OldText, NormalizeReplacement(replacement, regex, h.OldText))
                .Replace("\r\n", "\n").Replace('\r', '\n').Split('\n');
            var origLines = h.OldText.Replace("\r\n", "\n").Replace('\r', '\n').Split('\n');
            for (var i = 0; i < lines.Length && shown < 5; i++)
            {
                if (i < origLines.Length && lines[i] == origLines[i])
                    continue;
                var line = lines[i].Trim();
                if (line.Length > 160) line = line[..160] + "…";
                sb.AppendLine($"  {h.Rel}:{i + 1}: {line}");
                shown++;
            }
            if (shown >= 5) break;
        }
        if (shown == 0)
            sb.AppendLine("  （替换结果与原文相同或差异跨多行，省略预览）");

        if (dryRun)
        {
            sb.Append("未写入任何文件（dryRun=true）。确认无误后再次调用并传 dryRun=false。");
            Console.WriteLine($"  [批量替换·预览] {hits.Count} 个文件 / {totalMatches} 处（未写入）");
            return sb.ToString().TrimEnd();
        }

        // 3) 写入前确认：deny 直接拒绝；Ask 模式在交互终端问一次（批量不逐文件打扰）
        var mode = EffectiveApproval;
        if (mode == FileApprovalMode.Deny)
            return $"审批模式为 deny，已拒绝批量替换（未修改任何文件）；如需修改请让用户执行 /approve ask 或 /approve auto。";

        // 临时脚本目录内的文件与单文件写一样自动放行，不打断
        if (mode == FileApprovalMode.Ask && Prompt.IsInteractive && !hits.All(h => IsInTempDir(h.Full)))
        {
            Console.WriteLine($"  [批量替换] 将修改 {hits.Count} 个文件，共 {totalMatches} 处：");
            foreach (var h in hits.Take(8))
                Console.WriteLine($"    - {h.Rel}: {h.Count} 处");
            if (hits.Count > 8)
                Console.WriteLine($"    …（还有 {hits.Count - 8} 个）");
            var choice = Prompt.AskChoice("  ⚠ 是否执行批量替换？", ["确认", "取消"], defaultIndex: 0, addDiscuss: true);
            if (choice.IsCancel || choice.IsDiscuss)
                return $"用户取消了批量替换（未修改任何文件）。";
        }

        // 4) 逐文件写入（保持原编码，记录撤销快照）
        var written = 0;
        foreach (var h in hits)
        {
            try
            {
                File.WriteAllText(h.Full, h.NewText, h.Enc);
                _journal?.Record("批量替换", h.Full, h.Rel, existedBefore: true, h.Before);
                written++;
            }
            catch (Exception ex)
            {
                sb.AppendLine($"[失败] {h.Rel}: {ex.Message}");
            }
        }

        Console.WriteLine($"  [批量替换] 已修改 {written} 个文件，共 {totalMatches} 处（可用 /undo 撤销）");
        sb.AppendLine($"已修改 {written} 个文件，共 {totalMatches} 处（可用 /undo 撤销本次改动）。");
        return sb.ToString().TrimEnd();
    }

    /// <summary>
    /// 选择有效的匹配器：字面量模式遇到 CRLF 文件的多行 find 时，额外尝试把 find 的 \n 转成 \r\n，
    /// 否则模型用 \n 写的多行片段在 Windows 文件里永远匹配不到。
    /// </summary>
    private static Regex SelectMatcher(Regex matcher, string find, bool regex, string text)
    {
        if (regex || !text.Contains("\r\n", StringComparison.Ordinal)
            || !find.Contains('\n') || find.Contains('\r'))
            return matcher;

        var crlfFind = find.Replace("\r\n", "\n").Replace("\n", "\r\n");
        if (crlfFind == find)
            return matcher;
        try
        {
            var alt = new Regex(Regex.Escape(crlfFind),
                RegexOptions.CultureInvariant | (matcher.Options & RegexOptions.IgnoreCase),
                TimeSpan.FromSeconds(2));
            return alt.IsMatch(text) ? alt : matcher;
        }
        catch (ArgumentException)
        {
            return matcher;
        }
    }

    /// <summary>
    /// 规整替换文本（仅字面量模式；正则模式由用户自己控制）：
    /// ① 跟随文件换行风格（CRLF 文件里写的 \n 替换成 \r\n）；
    /// ② 把 `$` 转义成 `$$`——字面量模式下用户写的是纯文本，
    ///    而 Regex.Replace 的替换串里 `$&`/`$1` 有特殊含义，不转义会悄悄改错内容。
    /// </summary>
    private static string NormalizeReplacement(string replacement, bool regex, string oldText)
    {
        var text = replacement;
        if (!regex && oldText.Contains("\r\n", StringComparison.Ordinal)
            && text.Contains('\n') && !text.Contains('\r'))
        {
            text = text.Replace("\r\n", "\n").Replace("\n", "\r\n");
        }
        return regex ? text : text.Replace("$", "$$");
    }

    /// <summary>非代码/非结构化文本的回退预览：前若干非空行 + 总行数。</summary>
    private static string OutlineFallback(string path, string[] lines, int lineCount, int limit, string? reason)
    {
        var previewLines = Math.Clamp(limit, 1, 20);
        var sb = new StringBuilder();
        sb.AppendLine($"文件: {path}（{lineCount} 行，纯文本）");
        if (!string.IsNullOrEmpty(reason))
            sb.AppendLine($"说明: {reason}，以下为前 {previewLines} 行非空预览。");
        else
            sb.AppendLine($"说明: 无法识别结构化格式，以下为前 {previewLines} 行非空预览。");

        var shown = 0;
        for (var i = 0; i < lineCount && shown < previewLines; i++)
        {
            if (string.IsNullOrWhiteSpace(lines[i]))
                continue;
            var text = lines[i].Trim();
            if (text.Length > 160) text = text[..160] + "…";
            sb.AppendLine($"L{i + 1}: {text}");
            shown++;
        }
        sb.AppendLine($"…（共 {lineCount} 行，需要更多内容请用 read_file + offset/limit 分段读）");
        return sb.ToString().TrimEnd();
    }
}
