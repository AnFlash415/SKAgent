using System.Buffers;
using System.Collections.Concurrent;
using System.ComponentModel;
using System.Text;
using System.Text.Encodings.Web;
using System.Text.Json;
using System.Text.Json.Nodes;
using System.Text.Json.Serialization;
using System.Text.RegularExpressions;
using SKAgent.Llm;
using SKAgent.Core;

namespace SKAgent.Plugins;

/// <summary>
/// 文件系统插件：让 Agent 具备读写本地文件、列出目录、删除文件的能力。
/// 这样处理文件时无需依赖外部工具。
/// </summary>
public sealed partial class FileSystemPlugin
{
    private readonly string _basePath;
    private readonly bool _approveChanges;
    private readonly string? _tempRoot;
    private readonly FileChangeJournal? _journal;
    private readonly FileApprovalPolicy? _approval;

    /// <summary>读取记账（写前核对）；null 表示不做「先读后写」校验（独立使用/E2E 未显式传入时）。</summary>
    private readonly ReadRegistry? _reads;

    /// <summary>
    /// 已返回过的读取结果（文件 + 区间 + 编码 → 版本与摘要），用于抑制**逐字重复**的 read_file。
    ///
    /// 实测一处真实会话：84 次 read_file、43.8 万字符，其中 23 次是完全相同的重复读取，
    /// 白烧 12.4 万字符——内容明明就在上文，模型只是「再确认一眼」。重复成功提示
    /// （<see cref="ToolRepeatGuard"/>）能提醒但拦不住，因为读的结果照样塞进上下文。
    /// 这里在源头省掉正文：文件版本没变就直接回一句「内容未变」，并指出上一份仍在上文。
    /// </summary>
    private readonly Dictionary<string, ReadCacheEntry> _readCache = new(StringComparer.OrdinalIgnoreCase);

    /// <summary>
    /// 「这份文件的全文已经返回过」的痕迹（文件 → 版本 + 规模），用于抑制**碎片化重读**。
    ///
    /// <see cref="_readCache"/> 只按「文件 + 区间 + 编码」逐字比对：模型整篇读过之后再要
    /// 150-270 行这种子区间，键不同就命中不了，于是整篇正文又被塞进上下文。实测一处真实会话
    /// 280 次 read_file 分布在 22 个文件上，同一文件被反复整篇重读，白烧掉的正文直接反映成
    /// 频繁压缩。这里记住「全文仍在上文」，子区间请求只回一句提示，把正文省下来。
    /// </summary>
    private readonly Dictionary<string, FullReadEntry> _fullReadCache = new(StringComparer.OrdinalIgnoreCase);
    private readonly object _readCacheLock = new();

    /// <summary>缓存条目上限：只用于去重提示，条目太多没有意义（超出按最旧淘汰）。</summary>
    private const int ReadCacheMaxEntries = 128;

    /// <summary>
    /// 本会话每个「文件 + 区间 + 编码」被**实际返回正文**过几次（仅主 Agent 期间计数）。
    ///
    /// <see cref="_readCache"/> 在文件未变时能整段抑制重复，但上下文一旦压缩，宿主会调
    /// <see cref="InvalidateReadCache"/> 清空它——压缩后模型看不到上文，只能重读，同一段又被
    /// 完整塞回来。实测一处真实会话 59 次 read_file 里 44 次（74.6%）是超出首次的重复读取。
    /// 这份计数**不随压缩清空**，用于在重复发生时把省流量的做法直接告诉模型（换 offset/limit，
    /// 或先用 grep 精确定位），而不是默默把同样的内容再烧一遍。
    /// </summary>
    private readonly Dictionary<string, int> _readCounts = new(StringComparer.OrdinalIgnoreCase);

    /// <summary>本会话每个文件被实际返回正文过几次（跨区间累计，仅用于提示里的规模描述）。</summary>
    private readonly Dictionary<string, int> _fileReadCounts = new(StringComparer.OrdinalIgnoreCase);

    /// <summary>计数表上限：只为提示服务，超出就整体清空重新计（不值得做精细淘汰）。</summary>
    private const int ReadCountMaxEntries = 512;

    /// <summary>重复读提醒：第 2 次必提示，之后每 5 次一次（首次重复最该提示，之后不刷屏）。</summary>
    private const int ReadCountWarnEvery = 5;

    /// <summary>
    /// 本会话每个文件被「整篇请求」（offset=1 且未限定行数）实际返回过几次。
    ///
    /// 与 <see cref="_fileReadCounts"/> 的区别：那份按「任意区间」累计，用来在提示里描述规模；
    /// 这份只数整篇请求。上下文压缩会清空 <see cref="_readCache"/> / <see cref="_fullReadCache"/>，
    /// 于是「全文在上文」的抑制全部失效，模型又整篇拉一遍——实测同一份 976 行的服务文件
    /// 被 `offset=1` 整篇拉了 5 次。**这份计数不随压缩清空**，到阈值后直接拒绝整篇重读，
    /// 逼模型改用 grep 定位 + offset/limit 精准读。
    /// </summary>
    /// <remarks>
    /// 记版本是必须的：文件被脚本**重新生成**后内容会变，此时说「再整篇读一遍不会带来新信息」
    /// 前提就不成立。实测会话 20261130-143547 第 807 步：`density.log` 每次读之前都被重算
    /// （第 725/744/769 步接连读到不同结果），第 4 次却被拒绝。版本一变计数就重来；
    /// 「同一份没变的文件压缩后反复整篇拉」仍然照拦，护栏本意不减。
    /// </remarks>
    private readonly Dictionary<string, FullReadReturnCounter> _fullReadReturns = new(StringComparer.OrdinalIgnoreCase);

    /// <summary>整篇返回计数：绑定到记录时的文件版本，版本变化即视为新文件重新计数。</summary>
    private sealed record FullReadReturnCounter(long Length, DateTime WriteTimeUtc, int Count);

    /// <summary>同一文件整篇请求被返回达到该次数后，后续整篇重读直接拒绝（定向读不受影响）。</summary>
    private const int FullReadRefuseAt = 3;

    /// <summary>
    /// 正在执行的委派层数（子代理 / 工作流节点）。
    ///
    /// 子代理有自己的独立上下文，**看不到**主对话上文里已经出现过的正文。若主 Agent 读过文件、
    /// 子代理再读同一段，去重会把正文换成「内容未变」——子代理等于什么都没读到，这是正确性问题。
    /// 因此委派期间彻底**不进也不查**这份缓存；委派结束后主 Agent 的旧条目仍然有效
    /// （子代理的输出不会顶替它）。
    /// </summary>
    private static int _delegationDepth;

    /// <summary>当前是否处于委派（子代理 / 工作流节点）执行期。</summary>
    internal static bool InDelegation => Volatile.Read(ref _delegationDepth) > 0;

    /// <summary>
    /// 进入委派作用域：读取去重在此期间失效（见 <see cref="InDelegation"/>）。
    /// 用法：<c>using var _ = FileSystemPlugin.EnterDelegation();</c>
    /// </summary>
    internal static DelegationScope EnterDelegation()
    {
        Interlocked.Increment(ref _delegationDepth);
        return default;
    }

    /// <summary><see cref="EnterDelegation"/> 的返回值，Dispose 时退出作用域。</summary>
    internal readonly struct DelegationScope : IDisposable
    {
        public void Dispose() => Interlocked.Decrement(ref _delegationDepth);
    }

    /// <summary>一次读取的指纹：版本（长度 + 修改时间）、区间、结果规模与首行。</summary>
    private sealed record ReadCacheEntry(
        long Length, DateTime WriteTimeUtc, int Offset, int Limit, int TotalLines, int CharCount, string FirstLine);

    /// <summary>
    /// 一次「整篇内容已返回给模型」的记录：版本（长度 + 修改时间）+ 总行数 + 返回的字符数。
    /// <see cref="CharCount"/> 必然 ≤ <see cref="ToolResultBudget.DefaultMaxChars"/>——超过那个值说明
    /// 结果被宿主的工具结果预算截断过，模型并没有看到全文，不能拿来抑制后续读取。
    /// </summary>
    private sealed record FullReadEntry(long Length, DateTime WriteTimeUtc, int TotalLines, int CharCount);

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

    /// <summary>
    /// 本轮叫停信号（与主循环共用同一实例）。用户在写/删/改的确认框里选「沟通讨论」或取消时置位，
    /// 工具循环在本批之后结束整轮——此前这类选择只被折成一句「用户取消了写入 x（未修改）」，
    /// 模型下一步照旧可以换个文件继续写。无参构造（E2E）时为 null。
    /// </summary>
    private readonly TurnStopSignal? _stop;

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
        EnsureCodePagesRegistered();
        GbkEncoding = Encoding.GetEncoding("GBK");
    }

    /// <summary>注册 GBK/GB2312 等代码页（进程级幂等）。编码注册的唯一出处，WebPlugin 也调这里。</summary>
    internal static void EnsureCodePagesRegistered()
        => Encoding.RegisterProvider(CodePagesEncodingProvider.Instance);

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
        PathAccessMode pathAccess = PathAccessMode.Ask, TurnStopSignal? stop = null)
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
        _stop = stop;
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

    /// <summary>
    /// 把路径解析到可访问目录（并集）内，返回完整路径；越界时按 <see cref="PathAccess"/> 就地问一次。
    /// 供**同类只读工具**复用同一套边界（如 <see cref="ImagePlugin"/> 的 view_image）——
    /// 各写一份边界判定迟早会分叉，而这条路的分叉意味着某个工具成了绕过访问控制的缺口。
    /// 越界且未获授权时抛 <see cref="UnauthorizedAccessException"/>（文案已是给模型看的）。
    /// </summary>
    public string ResolveAccessiblePath(string path) => ResolvePath(path);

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
                Console.WriteLine(CommandOutput.Warning("越界访问请求（不在本次会话可访问的目录内）"));
                Console.WriteLine(CommandOutput.Detail($"- 路径：{full}"));
                Console.WriteLine(CommandOutput.Detail($"- 目录：{candidate}"));
                var choice = Prompt.AskChoice(
                    "  是否允许本次会话读写该目录？（写文件仍会逐个确认）",
                    ["允许访问该目录（本次会话）", "不允许"], defaultIndex: 1);
                if (choice.IsCancel || choice.SingleIndex != 0)
                {
                    _declinedRoots.Add(candidate);
                    Console.WriteLine(CommandOutput.Hint("[目录] 已拒绝；本次会话不再询问该目录。"));
                    return false;
                }
            }

            var (ok, message) = AddRoot(candidate);
            if (!ok && !_roots.Any(r => IsUnderOrEqual(full, r)))
            {
                Console.WriteLine(CommandOutput.Failure($"[目录] 授权失败: {message}"));
                return false;
            }

            Console.WriteLine(CommandOutput.Hint($"[目录] 已授权本次会话访问: {candidate}"));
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

    /// <summary>
    /// 共享读整份字节：<c>FileShare.ReadWrite | FileShare.Delete</c>。
    ///
    /// 不能用 <see cref="File.ReadAllBytes(string)"/>（默认只共享 Read）：后台命令的日志
    /// （见 BackgroundCommandRegistry.Start）在进程存活期间一直被 <c>FileAccess.Write</c> 的流持有，
    /// 且它自己只声明了 <c>FileShare.ReadWrite</c>——ReadAllBytes 打开时却要求「不许别人写」，
    /// 两边共享位对不上就是 IOException「文件正由另一进程使用」（实测会话 20261215-173934）。
    /// 只读共享（ReadWrite + Delete）也顺带让读文件不会挡住别的进程删除/替换它。
    /// </summary>
    private static byte[] ReadAllBytesShared(string full)
    {
        using var fs = new FileStream(full, FileMode.Open, FileAccess.Read,
            FileShare.ReadWrite | FileShare.Delete);
        using var ms = new MemoryStream(fs.CanSeek ? (int)Math.Min(fs.Length, int.MaxValue) : 0);
        fs.CopyTo(ms);
        return ms.ToArray();
    }

    /// <summary>
    /// 共享读整份文本（与 <see cref="File.ReadAllText(string, Encoding)"/> 同语义：
    /// <paramref name="encoding"/> 决定解码，BOM 优先）。共享方式同 <see cref="ReadAllBytesShared"/>。
    /// </summary>
    private static string ReadAllTextShared(string full, Encoding encoding)
    {
        using var fs = new FileStream(full, FileMode.Open, FileAccess.Read,
            FileShare.ReadWrite | FileShare.Delete);
        using var sr = new StreamReader(fs, encoding, detectEncodingFromByteOrderMarks: true);
        return sr.ReadToEnd();
    }

    /// <summary>
    /// 写文件失败时给模型指路：锁冲突（文件被占用/拒绝访问）最常见的原因之一是本会话
    /// 启动的后台命令/服务还开着它（实测会话 20261215-173934：dotnet run 后台进程占着 bin 下的 dll，
    /// edit_file 只返回「无法删除要被替换的文件」）。仅锁类异常追加提示；其它异常原样不补。
    /// </summary>
    internal static string WriteFailureHint(Exception ex)
    {
        if (ex is not (IOException or UnauthorizedAccessException))
            return "";
        return "\n提示: 文件可能正被其它进程占用（编辑器，或本会话启动的后台命令/服务仍持有它，导致删除/替换失败）。"
             + "若是后台命令占着：先用 list_commands 查 PID，再用 stop_command(pid=…) 停止后重试；"
             + "否则关闭占用它的程序再试。本次写入未修改文件。";
    }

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
            return DecodeWithEncoding(ReadAllBytesShared(full)).Text;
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
            var bytes = ReadAllBytesShared(full);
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
            return ReadAllBytesShared(full);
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

        // 先剥掉公共前后缀，只对中间真正的差异段做 LCS。
        // 真实编辑通常只改大文件中间的一小段：不剥的话 16000 行里改 3 行就撞上规模上限，
        // 退化成「整篇删除 + 整篇新增」，报出 +16105 −16057 这种把用户吓一跳的假计数
        // （实测 WagesItemLibraryService.cs 只有 16057 行、实际改动 3 行）。
        var prefix = 0;
        while (prefix < m && prefix < n && a[prefix] == b[prefix]) prefix++;

        var suffix = 0;
        while (suffix < m - prefix && suffix < n - prefix &&
               a[m - 1 - suffix] == b[n - 1 - suffix]) suffix++;

        int midM = m - prefix - suffix;
        int midN = n - prefix - suffix;

        var res = new List<DiffItem>(Math.Max(m, n) + 4);
        for (var i = 0; i < prefix; i++)
            res.Add(new DiffItem(' ', a[i], i + 1, i + 1));

        // 中间段仍过大（例如整篇重写）：整块删除 + 整块新增，不做精确对齐，避免 O(mn) 内存爆炸。
        // 此时计数确实等于中间段行数，是「真的变了这么多」，不再是假计数。
        const long maxWork = 8_000_000;
        if ((long)midM * midN > maxWork)
        {
            for (var i = 0; i < midM; i++)
                res.Add(new DiffItem('-', a[prefix + i], prefix + i + 1, 0));
            for (var j = 0; j < midN; j++)
                res.Add(new DiffItem('+', b[prefix + j], 0, prefix + j + 1));
        }
        else if (midM > 0 || midN > 0)
        {
            // LCS DP + 回溯（下标相对中间段，落到 DiffItem 时加回 prefix 偏移）
            var dp = new int[midM + 1, midN + 1];
            for (int i = midM - 1; i >= 0; i--)
                for (int j = midN - 1; j >= 0; j--)
                    dp[i, j] = a[prefix + i] == b[prefix + j]
                        ? dp[i + 1, j + 1] + 1
                        : Math.Max(dp[i + 1, j], dp[i, j + 1]);

            int x = 0, y = 0;
            while (x < midM && y < midN)
            {
                if (a[prefix + x] == b[prefix + y])
                {
                    res.Add(new DiffItem(' ', a[prefix + x], prefix + x + 1, prefix + y + 1));
                    x++; y++;
                }
                else if (dp[x + 1, y] >= dp[x, y + 1])
                {
                    res.Add(new DiffItem('-', a[prefix + x], prefix + x + 1, 0));
                    x++;
                }
                else
                {
                    res.Add(new DiffItem('+', b[prefix + y], 0, prefix + y + 1));
                    y++;
                }
            }
            while (x < midM) { res.Add(new DiffItem('-', a[prefix + x], prefix + x + 1, 0)); x++; }
            while (y < midN) { res.Add(new DiffItem('+', b[prefix + y], 0, prefix + y + 1)); y++; }
        }

        for (var i = 0; i < suffix; i++)
            res.Add(new DiffItem(' ', a[m - suffix + i], m - suffix + i + 1, n - suffix + i + 1));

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
        // 标题落 `  - ` 明细槽（与 /diff 汇总、提交计划同一套缩进树），正文续行再缩进两列。
        sb.AppendLine($"  - [{action}] {relPath}  (+{added} -{removed})");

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
        sb.Append("\x1b[33m").Append($"  - [{action}] {relPath}  (+{added} -{removed})").Append("\x1b[0m").Append('\n');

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

        var state = _reads.Check(fullPath);
        // 放行的两种：整篇读过；只读过一部分但这次不是整篇覆盖（edit/append/delete/copy 覆盖）。
        if (state == ReadRegistry.ReadState.Complete
            || (state == ReadRegistry.ReadState.Partial && !requireComplete))
            return null;

        // 二进制的提示必须指向 strings：跟它说「read_file 读完全文」做不到也没意义。
        // 会话 20261127-141257：模型连着两次被拒后只能写 python shutil 脚本绕过。
        var binary = IsBinaryTarget(fullPath);
        return state switch
        {
            ReadRegistry.ReadState.None when binary =>
                $"未读取 {relPath} 就尝试修改，已拒绝（文件未改动）。它是二进制文件，read_file 看不到正文："
                + "请先用 strings(path=…) 提取明文确认它确实是要改的那个文件——看过一次之后 copy_file 覆盖 / delete_file 就会放行"
                + "（文本工具 write_file / edit_file / append_file 对二进制始终不适用）。",
            ReadRegistry.ReadState.None =>
                $"未读取 {relPath} 就尝试修改，已拒绝（文件未改动）。请先 read_file 读一遍确认现有内容，再决定怎么改——盲改最容易整段删掉已有内容。",
            ReadRegistry.ReadState.Partial when binary =>
                $"{relPath} 是二进制文件，write_file 只能写文本内容，已拒绝（文件未改动）。要替换它请用 copy_file 覆盖，或 delete_file 后重新创建。",
            ReadRegistry.ReadState.Partial =>
                $"只读过 {relPath} 的一部分，整篇覆盖前需要完整读完，已拒绝（文件未改动）。请用 read_file 按提示的 offset 读完全文，或改用 edit_file 局部替换。",
            ReadRegistry.ReadState.Stale when binary =>
                $"{relPath} 在你上次读取之后被改动过（可能是用户或其它工具），已拒绝写入（文件未改动）。请重新用 strings 确认最新内容后再改。",
            ReadRegistry.ReadState.Stale =>
                $"{relPath} 在你上次读取之后被改动过（可能是用户或其它工具），已拒绝写入（文件未改动）。请重新 read_file 确认最新内容后再改，避免用过期内容回滚别人的修改。",
            _ => null,
        };
    }

    /// <summary>
    /// 目标是否二进制：只读文件头 8KB，口径与 read_file 的判定对齐——
    /// 有 NUL 且不是「无 BOM 的 UTF-16 文本」（后者解码后 NUL 会消失，read_file 能正常读）。
    /// 只在「先读后写」挑拒绝文案时调用，所以**便宜**比精确重要：不能为了选一句话把大文件整份读进来。
    /// </summary>
    private static bool IsBinaryTarget(string fullPath)
    {
        try
        {
            using var stream = new FileStream(fullPath, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete);
            var head = new byte[8000];
            var read = stream.Read(head, 0, head.Length);
            var sample = read == head.Length ? head : head[..read];
            return IsBinaryBytes(sample);
        }
        catch
        {
            // 探测失败按文本处理：这里只是挑一句提示，不该因为探测出错而改变放行/拒绝的结果。
            return false;
        }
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
            var actual = ReadAllTextShared(fullPath, encoding);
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
    /// 返回 null=放行执行；否则返回写给模型的说明（<paramref name="abortedText"/>，用户在确认框里
    /// 选「沟通讨论 / 取消」时已补上「本轮已停止」——见 <see cref="WithStopped"/>）。
    ///
    /// 模式语义：
    ///  - Ask：展示 diff + 询问「确认 / 本会话全部确认 / 取消 / 沟通讨论」；
    ///  - Auto：展示 diff 后直接执行（本会话自动接受编辑）；
    ///  - Deny：不执行（通常在调用方已用 <see cref="DeniedByPolicy"/> 提前拦下）。
    /// 临时脚本目录内始终自动放行；非交互环境（管道/CI）不阻塞。
    /// </summary>
    private string? ConfirmOrAbort(string fullPath, string relPath, string action,
        IReadOnlyList<DiffItem> items, string abortedText)
    {
        // 临时脚本目录内自动放行（不弹确认）：Agent 生成/修改/删除临时脚本属于常规操作，无需打断
        if (IsInTempDir(fullPath))
            return null;

        var mode = EffectiveApproval;
        if (mode == FileApprovalMode.Deny)
            return abortedText;
        if (!Prompt.IsInteractive)
            return null;

        PrintDiff(relPath, action, items);
        if (mode == FileApprovalMode.Auto)
            return null;   // 自动接受：diff 照常展示，供事后核对

        // 提示行不写 `⚠`：U+26A0 是 East-Asian Ambiguous，中文终端按双列渲染会让选项框错列；
        // 前面已经打印了 diff 与审批上下文，风险不需要靠字形表达。
        var choice = Prompt.AskChoice($"是否{action} {relPath}？",
            ["确认", "本会话全部确认", "取消"], defaultIndex: 0, addDiscuss: true);

        var outcome = ApplyConfirmChoice(choice, _stop, $"{action} {relPath}", abortedText, out var acceptedAll);
        if (outcome is not null)
            return outcome;

        if (acceptedAll && _approval is not null)
        {
            // 「本会话全部确认」= 切到 auto：后续改动只展示 diff 不再询问
            _approval.Mode = FileApprovalMode.Auto;
            Console.WriteLine(CommandOutput.Hint("[审批] 已切换为 auto：本会话内后续文件改动将自动执行（可用 /approve ask 恢复询问）"));
        }
        return null;
    }

    /// <summary>
    /// 确认框选择 → 结果（纯逻辑，供确认门与 E2E 共用）：null = 放行执行，否则是写给模型的结果。
    /// 「沟通讨论 / 取消」都在此处叫停整轮（<see cref="TurnStopSignal"/>）——它们不是「换个文件再试」。
    /// <paramref name="acceptedAll"/> 表示用户选了「本会话全部确认」，切 auto 的副作用留给调用方。
    /// </summary>
    internal static string? ApplyConfirmChoice(ChoiceResult choice, TurnStopSignal? stop, string where,
        string abortedText, out bool acceptedAll)
    {
        acceptedAll = false;
        if (choice.IsDiscuss)
        {
            stop?.Discuss(where);
            return WithStopped(abortedText, $"用户选择了「{ChoiceResult.DiscussLabel}」");
        }
        if (choice.IsCancel)
        {
            stop?.Cancel(where);
            return WithStopped(abortedText, "用户取消了确认");
        }
        var index = choice.SingleIndex;
        acceptedAll = index == 1;
        return index is 0 or 1 ? null : abortedText;
    }

    /// <summary>
    /// 确认框里选「沟通讨论 / 取消」时补在结果末尾的一句：这两者都是在**叫停整轮**，
    /// 不是「这次没做、换个文件再试」。只回一句「用户取消了写入 x（未修改）」时模型下一轮会接着改，
    /// 实测会话 20261115-175629 正是如此（clarify 选了讨论、用户又补了一句要求，模型照样改了两个文件）。
    /// 固定带「本轮已停止」，复盘时间线（<see cref="SessionTimeline.StopMarkers"/>）据此认出被叫停。
    /// </summary>
    internal static string WithStopped(string abortedText, string why)
        => abortedText + "\n" + why + "：本轮已停止，不要再调用任何工具，直接与用户对话。";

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
    [Tool("read_file")]
    [ToolContract("读取文本文件（自动 UTF-8/GBK）",
        "单次只返回 2000 行 / 约 1.1 万字符（按整行切）；被截断时末尾会给出总行数与「从第 N 行继续」的 offset，按提示分段读，不要反复读同一段。",
        "先定位再读：知道要找的符号/字符串名时先用 grep 拿到行号，只想看文件有哪些方法/字段时先用 file_outline"
        + "（两者都不消耗正文内容）；拿到行号后再用 offset+limit 只读需要的那一段。"
        + "不要一上来就整篇读大文件——整篇读会占掉大量上下文，而且大概率随后还要再读别的文件。",
        Quiet = true,
        Parallel = true)]
    [Description("读取指定文本文件的内容，自动识别 UTF-8 / GBK 编码。单次最多返回 2000 行或约 1.1 万字符（按整行切，先到先切）；文件更大时返回内容末尾会提示总行数与继续读取的 offset，需要后续内容就用 offset/limit 分段读取，不要试图一次读完。开始读之前先判断是否该定位：按名字找内容用 grep，只看结构用 file_outline，再用 offset+limit 只读命中的那几行。")]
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
            // 委派期间（子代理 / 工作流节点）既不查也不记：它看不到主对话上文，
            // 抑制重复会让它以为「内容未变」而其实从未读到过。
            var cacheable = !InDelegation;
            var version = cacheable ? ReadFileVersion(full) : null;

            // 完全相同的区间 + 文件没变过：正文已经在上下文里，不再重复塞一份。
            if (TryGetUnchangedReadNotice(full, encoding, offset, limit, version) is { } unchanged)
                return unchanged;

            // 整篇已经返回过并仍在上下文里：再要它的某个子区间也不再重复返回正文。
            // （典型浪费：整篇读完，紧接着又读 150-270 行——区间不同、上面的逐字比对命中不了。）
            if (cacheable && TryGetFullReadNotice(full, version, offset) is { } fullRead)
            {
                // 全文确实在上文，写前校验照旧算「整篇读过」。
                _reads?.Record(full, complete: true);
                return fullRead;
            }

            // 整篇被反复返回（压缩清掉正文缓存后尤其常见）→ 不再返回正文，直接引导精准读。
            if (cacheable && TryGetFullReadRefusal(full, version, offset, limit) is { } refusal)
            {
                // 拒绝返回正文不等于「没读过」：write_file 覆盖仍要求整篇读过，这里据实记账。
                _reads?.Record(full, complete: true);
                return refusal;
            }

            var text = ReadTextAutoDetect(full, encoding);
            // 二进制（前 8000 字符里控制字符成片）按文本读只会得到一片乱码：既不能用来改文件，又把上下文烧光。
            // 以前它静默返回乱码，模型只能另找外部 strings/rizin（多半没装）。现在直接指路内置 strings。
            if (LooksBinaryText(text))
            {
                // 读不出正文，但「看过这个文件」要记账：否则 copy_file 覆盖 / delete_file 一律被
                // 「未读取就修改」挡回，模型只能绕成 shutil 脚本（会话 20261127-141257 的实况）。
                // 记 Partial 而不是 Complete —— write_file 的整篇覆盖仍要求文本全文，二进制永远不满足。
                _reads?.Record(full, complete: false);
                // 图片另走多模态：叫它 strings 只会让模型看着乱码去猜画面（20261204-151645 的实况）。
                if (ImageInput.IsSupportedImage(full))
                    return $"{path} 是图片，按文本读取只会得到乱码。"
                         + $"要看画面请用 view_image(path=\"{path}\")：模型能直接看到像素，不要写 OCR / ASCII 网格脚本；"
                         + "要用它当素材修改时，也用 view_image 先看清内容再动手。";
                return $"{path} 是二进制文件，按文本读取只会得到乱码。"
                     + "要看里面的明文（产品名、路径、DLL 名、错误文案）请用 strings(path=…)："
                     + "先用 offset/length 扫文件头，再扫其它窗口；要定位内容用 grep 也不适用（同样跳过二进制）。"
                     + "如果这份文件是你自己用脚本写出来的（比如从 EXE 抽字符串的中间产物），"
                     + "那多半是脚本把不可打印字符一起写了进来——让脚本先滤掉它们（只保留可打印字符）再写一次，"
                     + "不要用 strings 去读文本文件。";
            }
            // 记下「读过」以及读到的覆盖度：write_file 覆盖要求整篇读过，edit/append/delete 只要读过即可
            _reads?.Record(full, IsCompleteRead(text, offset, limit));
            var result = SliceForRead(text, offset, limit, out var firstLine, out var lastLine, out var totalLines);
            // 分段读：各段并起来覆盖全文，同样算整篇读过（截断提示让模型按 offset 读完，读完就该能整篇覆盖）
            if (lastLine >= firstLine)
                _reads?.RecordRange(full, firstLine, lastLine, totalLines);
            // 先计数、后记账：提示文本不能算进 RememberFullRead 的 CharCount（否则会把
            // 一份恰好接近预算的整篇读误判成「被预算截断过」，进而放弃后续的碎片化抑制）。
            var repeatNotice = cacheable ? RepeatReadNotice(full, encoding, offset, limit, text) : null;
            // 整篇请求的返回次数在这里累计（只统计真正返回了正文的整篇请求）；
            // 计数表不随压缩清空，所以压缩之后再整篇拉一遍同样会被计数。
            if (cacheable && offset <= 1 && limit <= 0) RememberFullReadReturn(full, version);

            // 读取前后版本一致才记账：中途被别的进程改过，就不能宣称「上次看到的就是现在这份」。
            if (cacheable && version is not null && version == ReadFileVersion(full))
            {
                RememberRead(full, encoding, offset, limit, text, version.Value);
                RememberFullRead(full, offset, limit, text, result, version.Value);
            }
            return repeatNotice is null ? result : result + repeatNotice;
        }
        catch (Exception ex)
        {
            return $"读取失败: {ex.Message}";
        }
    }

    /// <summary>文件版本指纹（长度 + 修改时间）；取不到（不存在/无权限）返回 null，此时不做去重。</summary>
    private static (long Length, DateTime WriteTimeUtc)? ReadFileVersion(string fullPath)
    {
        try
        {
            var info = new FileInfo(fullPath);
            return info.Exists ? (info.Length, info.LastWriteTimeUtc) : null;
        }
        catch (Exception)
        {
            return null;
        }
    }

    private static string ReadCacheKey(string fullPath, string? encoding, int offset, int limit)
        => $"{fullPath}\u0001{(encoding ?? "").Trim().ToLowerInvariant()}\u0001{Math.Max(1, offset)}\u0001{EffectiveReadLimit(limit)}";

    /// <summary>read_file 的实际行数上限（与 <see cref="SliceForRead"/> 同一口径）。</summary>
    private static int EffectiveReadLimit(int limit) => limit > 0 ? limit : DefaultReadMaxLines;

    /// <summary>
    /// 同一区间被反复读取时返回要追加到结果尾部的提示（第 2 次起，之后每 5 次一次）；首次读取返回 null。
    ///
    /// 另有一条**以文件为单位**的预算（<see cref="ReadBudget"/>）：换 offset/limit 的分段扫描
    /// 不会累积同一区间的计数（键里带 offset/limit），但会累积本文件的次数，跨过窗口时同样在这里出声。
    ///
    /// 只在主 Agent 期间调用（调用方用 <c>cacheable</c> 把关）：委派出去的上下文是独立的，
    /// 子代理重复读同一段对它自己来说是正常行为，不该被主 Agent 的计数干扰。
    /// </summary>
    private string? RepeatReadNotice(string fullPath, string? encoding, int offset, int limit, string text)
    {
        int sliceCount, fileCount;
        lock (_readCacheLock)
        {
            if (_readCounts.Count > ReadCountMaxEntries)
            {
                _readCounts.Clear();
                _fileReadCounts.Clear();
            }

            var key = ReadCacheKey(fullPath, encoding, offset, limit);
            sliceCount = _readCounts.TryGetValue(key, out var n) ? n + 1 : 1;
            _readCounts[key] = sliceCount;
            fileCount = _fileReadCounts.TryGetValue(fullPath, out var f) ? f + 1 : 1;
            _fileReadCounts[fullPath] = fileCount;
        }

        var rel = Path.GetRelativePath(_basePath, fullPath).Replace('\\', '/');
        var sb = new StringBuilder();

        // 第 2 次一定提示（这时最可能只是「再确认一眼」）；之后每 5 次提醒一次，避免长任务里刷屏。
        if (sliceCount >= 2 && (sliceCount - 2) % ReadCountWarnEvery == 0)
        {
            var start = Math.Max(1, offset);
            sb.Append($"\n\n[... 重复读取：{rel} 第 {start} 行起的同一区间本会话已读 {sliceCount} 次"
                + $"（本文件累计 {fileCount} 次，共 {LineCount(text)} 行）。同一份内容反复整读不会带来新信息——"
                + "找具体内容请先用 grep 精确定位行号，想了解结构请用 file_outline，"
                + "需要别的片段请改 offset/limit 只读那一段。]");
        }

        // 换区间的分段扫描：同一区间的计数永远到不了阈值，只能按文件粒度提醒（跨窗口时各提醒一次）。
        // 计数由 ReadBudget 自己按窗口判定，`fileCount - 1` 是「上次读到几次」——这里只管开关。
        if (ReadBudget.HintFor(fileCount, fileCount - 1) is { } fileHint
            && NudgeGate.Fire("read_budget", true))
            sb.Append($"\n\n[... {rel}：{fileHint}]");

        return sb.Length == 0 ? null : sb.ToString();
    }

    /// <summary>
    /// 累计一次「整篇请求返回了正文」；文件版本变了就重新计数（重新生成的文件是新内容）。
    /// 计数表过大时整体清空重计（兜底防无界增长）。
    /// </summary>
    private void RememberFullReadReturn(string fullPath, (long Length, DateTime WriteTimeUtc)? version)
    {
        // 取不到版本（文件刚被删/无权限）时不做版本判定，按旧口径累加。
        lock (_readCacheLock)
        {
            if (_fullReadReturns.Count > ReadCountMaxEntries)
                _fullReadReturns.Clear();

            if (_fullReadReturns.TryGetValue(fullPath, out var prev)
                && version is { } v
                && prev.Length == v.Length && prev.WriteTimeUtc == v.WriteTimeUtc)
                _fullReadReturns[fullPath] = prev with { Count = prev.Count + 1 };
            else
                _fullReadReturns[fullPath] = new FullReadReturnCounter(
                    version?.Length ?? 0, version?.WriteTimeUtc ?? default, 1);
        }
    }

    /// <summary>
    /// 同一文件、**同一版本**的整篇请求已返回过 ≥ <see cref="FullReadRefuseAt"/> 次 → 返回拒绝文案；否则 null。
    ///
    /// 只拦「整篇」（offset=1 且未限定行数）：模型真需要某几行时用 offset/limit 仍然读得到，
    /// 所以拒绝不会把任务堵死，只是把「整篇重读」这条最贵的路封掉。
    /// 版本不同（文件被重新生成）时放行——那确实是新内容，「再读不会带来新信息」并不成立。
    /// </summary>
    private string? TryGetFullReadRefusal(
        string fullPath, (long Length, DateTime WriteTimeUtc)? version, int offset, int limit)
    {
        if (offset > 1 || limit > 0) return null;

        int count;
        lock (_readCacheLock)
        {
            if (!_fullReadReturns.TryGetValue(fullPath, out var counter) || counter.Count < FullReadRefuseAt)
                return null;
            // 版本对不上 = 文件已被重写，旧计数不作数（下一个版本重新累计）。
            if (version is { } v && (counter.Length != v.Length || counter.WriteTimeUtc != v.WriteTimeUtc))
                return null;
            count = counter.Count;
        }

        var rel = Path.GetRelativePath(_basePath, fullPath).Replace('\\', '/');
        return $"[... 拒绝重复整篇读取：{rel} 的整篇内容本会话已返回过 {count} 次，本次未读取正文。"
            + "再整篇读一遍不会带来新信息，只会再次撑满上下文。]"
            + "\n要确认某处内容：先用 grep 定位行号，再 read_file(offset=行号, limit=几十) 只读那几行；"
            + "要看结构用 file_outline；需要改动直接用 edit_file 局部替换（不要求整篇读完）。";
    }

    /// <summary>
    /// 同一文件、同一区间、同一编码、且文件版本没变 → 返回替代文案（正文不再重复返回）；否则 null。
    /// </summary>
    private string? TryGetUnchangedReadNotice(
        string fullPath, string? encoding, int offset, int limit, (long Length, DateTime WriteTimeUtc)? version)
    {
        if (version is null) return null;

        ReadCacheEntry? entry;
        lock (_readCacheLock)
            _readCache.TryGetValue(ReadCacheKey(fullPath, encoding, offset, limit), out entry);
        if (entry is null) return null;
        if (entry.Length != version.Value.Length || entry.WriteTimeUtc != version.Value.WriteTimeUtc) return null;

        var rel = Path.GetRelativePath(_basePath, fullPath).Replace('\\', '/');
        var sb = new StringBuilder();
        sb.Append($"[... 内容未变，本次不重复返回：{rel} 第 {entry.Offset} 行起（limit={entry.Limit}），")
          .Append($"共 {entry.TotalLines} 行 / {entry.CharCount} 字符，与上一次读取逐字一致。]");
        if (entry.FirstLine.Length > 0)
            sb.Append($"\n首行: {entry.FirstLine}");
        sb.Append("\n上一次返回的正文仍在本会话上文里；确实要重看请指明要看哪一段（换 offset/limit），或先用 grep 精确定位。");
        return sb.ToString();
    }

    /// <summary>
    /// 整篇内容已经返回过、文件版本也没变 → 返回替代文案（正文不再重复返回）；否则 null。
    /// <para>
    /// 与 <see cref="TryGetUnchangedReadNotice"/> 的分工：那条只管「文件 + 区间 + 编码完全一致」，
    /// 这条管「整篇在上文、现在只要其中一段」——模型整篇读完后紧接着读 150-270 行，
    /// 区间不同、上面的逐字比对命中不了，正文就会再塞一份。
    /// </para>
    /// </summary>
    private string? TryGetFullReadNotice(
        string fullPath, (long Length, DateTime WriteTimeUtc)? version, int offset)
    {
        if (version is null) return null;

        FullReadEntry? entry;
        lock (_readCacheLock)
            _fullReadCache.TryGetValue(fullPath, out entry);
        if (entry is null) return null;
        if (entry.Length != version.Value.Length || entry.WriteTimeUtc != version.Value.WriteTimeUtc) return null;

        var rel = Path.GetRelativePath(_basePath, fullPath).Replace('\\', '/');
        var sb = new StringBuilder();
        var start = Math.Max(1, offset);
        sb.Append($"[... 全文已返回过，本次不重复返回：{rel} 共 {entry.TotalLines} 行 / {entry.CharCount} 字符，")
          .Append("内容与上一次读取一致。]");

        // 请求的行号超出文件范围时点明，省得模型以为是去重把内容藏了。
        if (start > entry.TotalLines)
            return sb.Append($"\n（注意：该文件只有 {entry.TotalLines} 行，第 {start} 行起没有内容。）").ToString();

        if (start > 1)
            sb.Append($"\n你要的第 {start} 行起也在那份全文里。");
        sb.Append("\n上一次返回的全文仍在本会话上文里；需要精确定位某一段请改用 grep，")
          .Append("确实要重看某几行就换一个 offset/limit。");
        return sb.ToString();
    }

    /// <summary>记下这次读取的指纹，供后续相同请求去重。</summary>
    private void RememberRead(
        string fullPath, string? encoding, int offset, int limit, string text,
        (long Length, DateTime WriteTimeUtc) version)
    {
        var normalized = text.Replace("\r\n", "\n").Replace('\r', '\n');
        var lines = normalized.Split('\n');
        if (lines.Length > 1 && lines[^1].Length == 0)
            lines = lines[..^1];

        var firstLine = lines.Length > 0 ? lines[0].Trim() : "";
        if (firstLine.Length > 120)
            firstLine = firstLine[..120] + "…";

        var entry = new ReadCacheEntry(
            version.Length, version.WriteTimeUtc,
            Math.Max(1, offset), EffectiveReadLimit(limit),
            lines.Length, text.Length, firstLine);

        lock (_readCacheLock)
        {
            // 超上限只停止记录新键（已有键继续用于去重），避免无界增长。
            if (!_readCache.ContainsKey(ReadCacheKey(fullPath, encoding, offset, limit))
                && _readCache.Count >= ReadCacheMaxEntries)
                return;
            _readCache[ReadCacheKey(fullPath, encoding, offset, limit)] = entry;
        }
    }

    /// <summary>
    /// 记下「这份文件的全文已经进过上下文」。
    /// <para>
    /// 两道闸门缺一不可：① <see cref="IsCompleteRead"/> 为假说明这次是分段读，
    /// <c>result</c> 尾部还有续读提示，模型手里不是全文；② <c>result</c> 超过
    /// <see cref="ToolResultBudget.DefaultMaxChars"/> 说明宿主的工具结果预算会截掉中间，
    /// 模型同样没看到全文——这两种情况都必须放行后续读取，否则模型永远拿不到缺的段落。
    /// </para>
    /// </summary>
    private void RememberFullRead(
        string fullPath, int offset, int limit, string text, string result,
        (long Length, DateTime WriteTimeUtc) version)
    {
        if (!IsCompleteRead(text, offset, limit)) return;
        if (result.Length > ToolResultBudget.DefaultMaxChars) return;

        var normalized = text.Replace("\r\n", "\n").Replace('\r', '\n');
        var lines = normalized.Split('\n');
        if (lines.Length > 1 && lines[^1].Length == 0)
            lines = lines[..^1];

        lock (_readCacheLock)
        {
            // 超上限只停止记录新文件（已有条目继续用于去重），避免无界增长。
            if (!_fullReadCache.ContainsKey(fullPath) && _fullReadCache.Count >= ReadCacheMaxEntries)
                return;
            _fullReadCache[fullPath] = new FullReadEntry(
                version.Length, version.WriteTimeUtc, lines.Length, result.Length);
        }
    }

    private void ForgetRead(string fullPath)
    {
        var prefix = fullPath + "\u0001";
        lock (_readCacheLock)
        {
            foreach (var key in _readCache.Keys.Where(k => k.StartsWith(prefix, StringComparison.OrdinalIgnoreCase)).ToList())
                _readCache.Remove(key);
            // 文件被写过之后「全文仍在上文」已经不成立，整篇记录一并作废。
            _fullReadCache.Remove(fullPath);
        }
    }

    /// <summary>
    /// 清空读取去重缓存。上下文被压缩/丢弃后，上文里的正文已经不在了，
    /// 此时再抑制重复读取会让模型永远拿不到内容——必须由宿主在压缩后调用。
    /// </summary>
    public void InvalidateReadCache()
    {
        lock (_readCacheLock)
        {
            _readCache.Clear();
            // 压缩后上文里的正文已经不在了：整篇记录必须一起清，
            // 否则模型会收到「全文已在上文」而实际上永远拿不到内容。
            _fullReadCache.Clear();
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
            && FitsInOneRead(text);
    }

    /// <summary>
    /// 单次 read_file 返回正文的字符上限：工具结果预算减去续读提示的余量。
    /// <para>
    /// 为什么按字符而不只按 50KB：宿主对每条工具结果统一收一道 <see cref="ToolResultBudget"/>（1.2 万字符），
    /// 超出就「保留头尾、挖掉中间」。50KB 以内的读取原先会整段返回、再被挖掉中间几千行——
    /// 模型拿到的是缺了中段的文件，还被记成「整篇读过」（随后整篇覆盖会把没看到的中段写丢，
    /// edit_file 也会按想象中的中段内容去匹配）。在这里先按整行分页，就不会被挖洞。
    /// </para>
    /// </summary>
    internal const int ReadMaxChars = ToolResultBudget.DefaultMaxChars - ReadHintReserve;

    /// <summary>为截断提示与重复读取提示预留的字符数。</summary>
    private const int ReadHintReserve = 800;

    /// <summary>整段文本是否能一次返回（字节与字符两道上限都不超）。</summary>
    private static bool FitsInOneRead(string text)
        => text.Length <= ReadMaxChars && Encoding.UTF8.GetByteCount(text) <= DefaultReadMaxBytes;

    internal static string SliceForRead(string text, int offset, int limit)
        => SliceForRead(text, offset, limit, out _, out _, out _);

    /// <summary>
    /// 按 offset/limit 切出读取结果；整文件都在预算内时原样返回。
    /// 截断时追加提示：总行数 + 「确实要读下一段才用 offset」+ 优先 grep/file_outline 定位。
    /// 只给下一个 offset 会把模型牵进「一段段往前翻」的线性扫描（实测同一文件按 16 个区间回扫），
    /// 所以续读建议必须排在定位建议之后，且明确写出「不要顺着往下翻」。
    /// 注意首句的 <c>已截断：显示第 </c> 是 <c>AgentService.DescribeReadCoverage</c> 的解析标记，不要改动。
    /// <para>
    /// 三道上限先到先切：行数（limit，默认 2000）、50KB、<see cref="ReadMaxChars"/> 字符；只按整行切，
    /// 因字符上限截断时提示里点明「从第 N 行继续」。<paramref name="firstLine"/>/<paramref name="lastLine"/>
    /// 是本次完整返回的行区间（没有完整返回任何一行时 lastLine &lt; firstLine），供分段读取的覆盖度累计。
    /// </para>
    /// </summary>
    internal static string SliceForRead(string text, int offset, int limit, out int firstLine, out int lastLine, out int totalLines)
    {
        firstLine = Math.Max(1, offset);
        lastLine = firstLine - 1;
        totalLines = 0;
        if (string.IsNullOrEmpty(text))
            return "";

        var normalized = text.Replace("\r\n", "\n").Replace('\r', '\n');
        var lines = normalized.Split('\n');
        // 以换行结尾的文件不把末尾空串算成一行
        if (lines.Length > 1 && lines[^1].Length == 0)
            lines = lines[..^1];

        var total = lines.Length;
        totalLines = total;
        var start = firstLine;
        if (start > total)
            return $"[... 起始行号 {start} 超出文件总行数 {total}。]";

        var maxLines = limit > 0 ? limit : DefaultReadMaxLines;

        // 快路径：全部在预算内 → 原样返回，不做任何重排/重新拼接
        if (start == 1 && total <= maxLines && FitsInOneRead(text))
        {
            lastLine = total;
            return text;
        }

        var end = Math.Min(total, start + maxLines - 1);
        var sb = new StringBuilder();
        var bytes = 0;
        var chars = 0;
        var taken = 0;
        var charBound = false;
        for (var i = start - 1; i < end; i++)
        {
            var line = lines[i];
            var lineBytes = Encoding.UTF8.GetByteCount(line) + 1;

            // 单行就超字节预算：只给该行的前一部分，并明确告知如何继续取
            if (taken == 0 && lineBytes > DefaultReadMaxBytes)
            {
                var raw = Encoding.UTF8.GetBytes(line);
                var clipped = Encoding.UTF8.GetString(raw, 0, DefaultReadMaxBytes);
                if (clipped.Length > ReadMaxChars) clipped = clipped[..ReadMaxChars];
                return clipped + LongLineNotice(start, line.Length, clipped.Length);
            }

            // 单行就超字符预算：同上，只是上限换成字符数
            if (taken == 0 && line.Length + 1 > ReadMaxChars)
            {
                var clipped = line[..ReadMaxChars];
                return clipped + LongLineNotice(start, line.Length, clipped.Length);
            }

            if (taken > 0 && bytes + lineBytes > DefaultReadMaxBytes)
                break;
            if (taken > 0 && chars + line.Length + 1 > ReadMaxChars)
            {
                charBound = true;
                break;
            }

            if (taken > 0)
                sb.Append('\n');
            sb.Append(line);
            bytes += lineBytes;
            chars += line.Length + 1;
            taken++;
        }

        if (taken == 0)
            return $"[... 第 {start} 行起没有可返回的内容。]";

        lastLine = start + taken - 1;
        var result = sb.ToString();
        if (lastLine < total)
        {
            var next = lastLine + 1;
            result += $"\n\n[... 已截断：显示第 {start}-{lastLine} 行，共 {total} 行。"
                    + (charBound
                        ? $"本段已到单次返回上限（约 {ReadMaxChars} 字符，按整行切分、没有挖掉中间），从第 {next} 行继续（offset={next}）。"
                        : "")
                    + $"确实要读紧接着的下一段才用 offset={next}&limit={Math.Min(maxLines, total - lastLine)}；"
                    + "但如果是在找某个定义、字段或调用点，不要顺着往下翻——先用 grep 拿到行号"
                    + "（只想知道哪些文件命中就设 outputMode=files），想知道文件有哪些成员用 file_outline，"
                    + "然后再用 offset+limit 只取那几十行。]";
        }
        else if (start > 1)
        {
            result += $"\n\n[... 显示第 {start}-{lastLine} 行，共 {total} 行。]";
        }

        return result;
    }

    /// <summary>
    /// 判定为二进制所需的「控制字符占比」下限（%）：前 8000 个字符里 NUL / 其它 C0 控制符的比例。
    ///
    /// **不能按「出现一个 NUL 就算二进制」判**（<see cref="LooksBinaryText"/> 原来的口径）。
    /// 实测会话 20261128-091837 第 15~21 步：模型从 EXE 里按 UTF-16LE 抽中文串写出
    /// <c>.agent-tmp/cn_strings.txt</c>，脚本的字节匹配把 <c>0x0000</c> 码元也收了进来——
    /// 一份 74 万字符、正常 UTF-8 的行式文本，首 8000 字符里有 153 个 U+0000（1.9%）。
    /// 于是 read_file 报「二进制、请用 strings」、grep 静默跳过，两边都不可用；
    /// `strings` 对一份文本文件毫无用处，模型只能把同一个筛选脚本再写一遍来滤掉不可打印字符。
    ///
    /// 真实二进制的量级完全不同（本机实测首 8000 字符）：EXE/PE 52%、DLL 62%、WIM 27%、
    /// 7z/ZIP（已压缩数据）15%。取 10% 作界：压缩容器仍有 5 个百分点的余量，
    /// 而带 NUL 的文本（表格导出、UTF-16 混入、本文这一例）全在 3% 以下——
    /// 它们按文本读得到正文，本来就该放行。
    /// </summary>
    internal const double BinaryControlRatioPercent = 10.0;

    /// <summary>采样窗口：前多少个字符参与二进制判定（与 <see cref="LooksBinary"/> 的 8000 字节对齐）。</summary>
    private const int BinarySampleChars = 8000;

    /// <summary>
    /// 样本短于这个长度时比例没有统计意义：3 个字符里 1 个 NUL 就是 33%，
    /// 用它判文本还是二进制只会得到噪声结论。此时沿用旧口径「有控制字符即二进制」——
    /// 短样本里的 NUL 几乎总是编码事故（见 E2E Part04 的 3 字节 bin.dat 用例）。
    /// 真正要修正的误判发生在 8000 字符的大样本上（1.9% NUL 的正常文本）。
    /// </summary>
    private const int BinaryMinSampleChars = 512;

    /// <summary>
    /// 解码后的文本是否其实是二进制（纯函数）：看前 8000 个字符里**控制字符的占比**，
    /// 达到 <see cref="BinaryControlRatioPercent"/> 才判二进制。
    ///
    /// 放在**解码之后**判断，是因为显式 <c>encoding=utf-16</c> 读真正的 UTF-16 文本时
    /// 原文里的 NUL 已经消失，不会误判；而二进制按任何编码解出来都留着大量 NUL/控制字符。
    /// 统计的是全部 C0 控制符（不含 \t \r \n），不只看 NUL：解成 GBK 的二进制可能一个 U+0000 都没有，
    /// 但 0x01~0x1F 遍地都是——只数 NUL 会把它们放进来（E2E 3.320 用真实样本覆盖）。
    /// </summary>
    internal static bool LooksBinaryText(string text)
    {
        if (string.IsNullOrEmpty(text)) return false;
        var n = Math.Min(text.Length, BinarySampleChars);
        var control = 0;
        for (var i = 0; i < n; i++)
        {
            var ch = text[i];
            if (ch < ' ' ? ch is not ('\t' or '\n' or '\r') : ch == '\u007f')
                control++;
        }
        // 短样本：比例没有统计意义（1 个 NUL 就能凑出两位数百分比），按旧口径「有控制字符即二进制」。
        if (n < BinaryMinSampleChars)
            return control > 0;
        return control * 100.0 / n >= BinaryControlRatioPercent;
    }

    /// <summary>单行超出单次上限时的提示：只给了前 <paramref name="shownChars"/> 个字符，其余改用命令取。</summary>
    private static string LongLineNotice(int line, int lineChars, int shownChars)
        => $"\n\n[... 第 {line} 行单行超过单次返回上限，已截断显示前 {shownChars} 字符（该行共 {lineChars} 字符）。"
         + $"需要该行其余内容时改用 run_command：PowerShell `(Get-Content -Path <文件> -TotalCount {line} | Select-Object -Last 1).Substring({shownChars})` 或 bash `sed -n '{line}p' <文件> | cut -c{shownChars + 1}-`]";

    /// <summary>
    /// 解码字节并返回所用编码（用于「读取—修改—写回」保持原编码，避免把 GBK 源码改成 UTF-8）。
    /// 规则：UTF-8 BOM → 严格 UTF-8 → 失败回退 GBK。
    /// </summary>
    internal static (string Text, Encoding Encoding) DecodeWithEncoding(byte[] bytes)
        => DecodeWithEncoding(bytes.AsSpan());

    /// <summary>Span 重载：调用方已有连续字节缓冲（如输出泵）时免去一次 ToArray 拷贝。</summary>
    internal static (string Text, Encoding Encoding) DecodeWithEncoding(ReadOnlySpan<byte> bytes)
    {
        // BOM 优先：返回带 BOM 的编码，保证「读出→修改→写回」后字节特征不变。
        // 特别是 UTF-16：其 ASCII 文本的字节（61 00 62 00）恰好是合法 UTF-8（含 NUL），
        // 不做 BOM 判定会被误判成 UTF-8，写回时把整个文件毁掉。
        if (bytes.Length >= 4 && bytes[0] == 0xFF && bytes[1] == 0xFE && bytes[2] == 0x00 && bytes[3] == 0x00)
        {
            var utf32Le = new UTF32Encoding(bigEndian: false, byteOrderMark: true);
            return (utf32Le.GetString(bytes[4..]), utf32Le);
        }
        if (bytes.Length >= 4 && bytes[0] == 0x00 && bytes[1] == 0x00 && bytes[2] == 0xFE && bytes[3] == 0xFF)
        {
            var utf32Be = new UTF32Encoding(bigEndian: true, byteOrderMark: true);
            return (utf32Be.GetString(bytes[4..]), utf32Be);
        }
        if (bytes.Length >= 2 && bytes[0] == 0xFF && bytes[1] == 0xFE)
        {
            var utf16Le = new UnicodeEncoding(bigEndian: false, byteOrderMark: true);
            return (utf16Le.GetString(bytes[2..]), utf16Le);
        }
        if (bytes.Length >= 2 && bytes[0] == 0xFE && bytes[1] == 0xFF)
        {
            var utf16Be = new UnicodeEncoding(bigEndian: true, byteOrderMark: true);
            return (utf16Be.GetString(bytes[2..]), utf16Be);
        }
        if (bytes.Length >= 3 && bytes[0] == 0xEF && bytes[1] == 0xBB && bytes[2] == 0xBF)
        {
            var utf8Bom = new UTF8Encoding(encoderShouldEmitUTF8Identifier: true);
            return (utf8Bom.GetString(bytes[3..]), utf8Bom);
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

        // 先校验再解码：GBK 文件走「严格 UTF-8 抛异常再回退」时每次都付一次异常开销，
        // 而 grep/批量编辑会对成百上千个文件逐个调用这里。Utf8.IsValid 与严格解码的判定一致（含超长编码/代理项）。
        return System.Text.Unicode.Utf8.IsValid(bytes)
            ? (Utf8NoBom.GetString(bytes), Utf8NoBom)
            : (GbkEncoding.GetString(bytes), GbkEncoding);
    }

    private static readonly UTF8Encoding Utf8NoBom = new(false);

    /// <summary>
    /// 解码**进程输出**一类的混合字节流：逐行判定编码，而不是整段一个编码。
    ///
    /// 实测会话 20261224-114818：中文 Windows 上 <c>dotnet test</c> 的 stdout 里，
    /// MSBuild / 测试宿主写的行是 UTF-8，而 VSTest 本地化汇总行（<c>已通过! - 失败: 0，通过: 15…</c>）、
    /// <c>失败 &lt;用例名&gt; [6 ms]</c> 是 GBK 字节。整段只要有一行不是合法 UTF-8，
    /// <see cref="DecodeWithEncoding(ReadOnlySpan{byte})"/> 就整段回退 GBK，于是 UTF-8 行全成
    /// 「鎬诲叡…」——汇总行解析不出、失败用例名乱码。
    ///
    /// 规则：带 BOM / 无 BOM UTF-16 或整段合法 UTF-8 时直接走 <see cref="DecodeWithEncoding(ReadOnlySpan{byte})"/>
    /// （与旧行为逐字一致）；否则按 <c>\n</c> 切行，每行（含 <c>\r</c>）UTF-8 合法就用 UTF-8，否则用 GBK。
    /// 纯文本文件读取不走这里（文件只能有一个编码，且读—改—写回要保编码）。
    /// </summary>
    internal static string DecodeMixedLines(ReadOnlySpan<byte> bytes)
    {
        if (bytes.Length == 0)
            return "";

        var hasBom = (bytes.Length >= 3 && bytes[0] == 0xEF && bytes[1] == 0xBB && bytes[2] == 0xBF)
            || (bytes.Length >= 2 && ((bytes[0] == 0xFF && bytes[1] == 0xFE) || (bytes[0] == 0xFE && bytes[1] == 0xFF)));
        if (hasBom || System.Text.Unicode.Utf8.IsValid(bytes)
            || TryDetectUtf16NoBom(bytes, out _))
            return DecodeWithEncoding(bytes).Text;

        var sb = new StringBuilder(bytes.Length);
        var start = 0;
        while (start < bytes.Length)
        {
            var nl = bytes[start..].IndexOf((byte)'\n');
            var end = nl < 0 ? bytes.Length : start + nl + 1;
            var line = bytes[start..end];
            sb.Append(System.Text.Unicode.Utf8.IsValid(line)
                ? Utf8NoBom.GetString(line)
                : GbkEncoding.GetString(line));
            start = end;
        }
        return sb.ToString();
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
                return DecodeWithEncoding(ReadAllBytesShared(full)).Encoding;
        }
        catch { }
        return new UTF8Encoding(false);
    }

    /// <summary>
    /// 新建文件用什么编码。默认 UTF-8 无 BOM；**PowerShell 脚本例外，必须带 BOM**。
    ///
    /// 原因（实测会话 20261116-075936）：新写的 <c>.agent-tmp/probe_exe.ps1</c> 里有一行
    /// <c>$p = 'E:\…\解压双击运行，用户名admin ,密码 1234 (10.12.108).EXE'</c>。
    /// 无 BOM 的 UTF-8 会被 Windows PowerShell 5.1 按 ANSI（中文系统 = GBK）解码，
    /// 路径变成 <c>瑙ｅ帇鍙屽嚮…</c>，于是 Get-Item 报「找不到路径」——整步报废，模型只能
    /// 绕开中文路径重写脚本。带 BOM 时 5.1 才会按 UTF-8 读（实测同一脚本 LEN 从 70 变回 64）。
    ///
    /// 只挑 <c>.ps1/.psm1</c>：cmd.exe 读批处理**不认** BOM（会把 BOM 当命令的一部分），
    /// 其它文本格式也各有自己的约定，一概不动。
    /// </summary>
    internal static Encoding EncodingForNewFile(string full)
        => IsPowerShellScript(full) ? new UTF8Encoding(encoderShouldEmitUTF8Identifier: true) : new UTF8Encoding(false);

    /// <summary>是否 PowerShell 脚本（按扩展名判定；<c>.ps1</c> / <c>.psm1</c>）。</summary>
    internal static bool IsPowerShellScript(string path)
        => path.EndsWith(".ps1", StringComparison.OrdinalIgnoreCase)
        || path.EndsWith(".psm1", StringComparison.OrdinalIgnoreCase);

    /// <summary>是否 Windows 批处理（<c>.bat</c> / <c>.cmd</c>）。</summary>
    internal static bool IsBatchScript(string path)
        => path.EndsWith(".bat", StringComparison.OrdinalIgnoreCase)
        || path.EndsWith(".cmd", StringComparison.OrdinalIgnoreCase);

    /// <summary>
    /// 批处理（<c>.bat</c>/<c>.cmd</c>）写入前统一换行为 CRLF：cmd.exe 在 **LF 行结束 + 含非 ASCII 字节**
    /// 时会按 GBK 解码 UTF-8 字节并把行解析切坏（实测会话 20261223-085827：`write_file` 写出 LF + 中文
    /// <c>rem</c> 注释的 <c>seam_diag.bat</c>，运行报 <c>'xpansion' 不是内部或外部命令</c>、退出码 255；
    /// 同脚本改 CRLF 或去掉中文都能跑）。模型给多行内容的 <c>\n</c> 几乎总是 LF——在这里统一转掉，
    /// 不靠模型自觉。只动批处理；其它扩展名原样返回（纯函数）。
    /// </summary>
    internal static string NormalizeBatchNewlines(string path, string? content)
    {
        if (string.IsNullOrEmpty(content) || !IsBatchScript(path)) return content ?? "";
        // 先把 CRLF 折回 LF 再整体转 CRLF：混合换行不会变成 \r\r\n，已规范的内容原样不变
        return content.Replace("\r\n", "\n").Replace('\r', '\n').Replace("\n", "\r\n");
    }

    /// <summary>
    /// 覆盖已有文件时用的编码：默认沿用原编码，但**.ps1/.psm1 若是无 BOM 的 UTF-8 就补上 BOM**。
    ///
    /// 无 BOM 的 UTF-8 PowerShell 脚本在 Windows PowerShell 5.1 下**必然**按 ANSI/GBK 解码，
    /// 只要脚本里有中文（路径、字面量）就是坏的——不存在「保持原样更好」的余地。
    /// 已有 BOM 的文件原样保留；GBK / UTF-16 等其它编码也一概不动（那可能是作者刻意的选择）。
    /// </summary>
    internal static Encoding DetectedWriteEncoding(string full)
    {
        var detected = DetectEncodingOrDefault(full);
        return IsPowerShellScript(full) && IsUtf8WithoutBom(detected)
            ? new UTF8Encoding(encoderShouldEmitUTF8Identifier: true)
            : detected;
    }

    /// <summary>编码是否「UTF-8 且不带 BOM」（与 <see cref="Utf8NoBom"/> 同口径）。</summary>
    internal static bool IsUtf8WithoutBom(Encoding encoding)
        => encoding is UTF8Encoding && encoding.GetPreamble().Length == 0;

    /// <summary>
    /// 读取文本：显式指定编码则用指定编码；否则自动识别（先 UTF-8 严格解码，失败/含替换符回退 GBK）。
    /// </summary>
    private static string ReadTextAutoDetect(string full, string? encoding)
    {
        var bytes = ReadAllBytesShared(full);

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
    [Tool("write_file")]
    [ToolContract("整篇写入/新建文件",
        "一次只写一个文件，写完确认成功再写下一个，不要在一条回复里生成多个大文件。")]
    [Description("将文本内容写入指定文件（覆盖已存在的内容）。只想改其中一部分时不要用它，改用 edit_file 局部替换。")]
    public string WriteFile(
        [Description("文件路径（相对基础目录）")] string path,
        [Description("要写入的文件内容")] string content,
        [Description("确认本次是有意大幅精简（新内容不足原文件的一半）时传 true，否则会被拦下；默认 false。只想改一部分请改用 edit_file")] bool allowShrink = false)
    {
        var full = ResolvePath(path);
        var rel = Path.GetRelativePath(_basePath, full);
        if (DeniedByPolicy(rel) is { } denied) return denied;

        // 只查一次 File.Exists：两次查询之间文件可能被创建/删除，前后判断不一致
        var isNew = !File.Exists(full);
        var oldText = isNew ? null : TryReadTextForDiff(full);
        // 整篇覆盖要求先完整读过（新建文件不需要）
        if (!isNew && CheckReadBeforeWrite(full, rel, requireComplete: true) is { } readDenied)
            return readDenied;
        // 撤销快照：按原始字节保存（不动编码/换行/BOM），撤销时原样写回
        var beforeBytes = isNew ? null : TryReadBytesForUndo(full);
        // 覆盖已有文件时沿用原编码：项目里有 GBK 业务文件，默认 UTF-8 写入会把它悄悄转码，
        // 下游按 GBK 读取就会乱码（edit_file 已经保持原编码，write_file 也要一致）。
        Encoding enc;
        try
        {
            enc = isNew ? EncodingForNewFile(full) : DetectedWriteEncoding(full);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            return $"写入失败: {rel}（{ex.Message}）{WriteFailureHint(ex)}";
        }
        // GBK 等旧编码写 emoji/特殊符号会被静默替换成 '?'，写前先拦下（新建的 UTF-8 文件不会有这问题）
        if (CheckLossyEncoding(content, enc) is { } lossy) return lossy;
        // 批处理必须 CRLF：LF + UTF-8 非 ASCII 字节会被 cmd 按 GBK 解码并切坏行解析（见 NormalizeBatchNewlines）
        content = NormalizeBatchNewlines(full, content);
        // 整篇覆盖的「灾难性缩减」护栏：原文件有内容、新内容却不足一半，几乎总是
        // 「上下文压缩后凭记忆整篇重写」，而不是真的想删掉一半。这里直接拒绝本次写入
        // （文件一字不动）并给出可操作的下一步；确认要大幅精简可传 allowShrink=true。
        // 必须在写盘之前、且交互与非交互都生效——ConfirmOrAbort 只在交互终端问，
        // 自动运行里没人拦得住（实测 14478 字节的 Index.vue 被覆盖成 1151 字节且无人察觉）。
        if (!isNew && !allowShrink && WriteGuard.BlockMessage(rel, oldText, content) is { } shrinkBlocked)
        {
            NudgeGate.Hit("write_guard");   // 安全类：只计命中，没有开关
            Console.WriteLine(WriteGuard.ConsoleLine(rel, oldText?.Length ?? 0, content?.Length ?? 0));
            return shrinkBlocked;
        }
        // 新内容本身过大时，逐行 diff 展示也无意义（会截断），回退到统计
        var contentBig = Encoding.UTF8.GetByteCount(content ?? string.Empty) > DiffMaxBytes;

        // 覆盖已有文件前：展示变更并请用户确认
        if (!isNew && oldText is not null && !contentBig)
        {
            var items = LineDiff(oldText, content);
            if (ConfirmOrAbort(full, rel, "写入文件", items, $"用户取消了写入 {rel}（未修改）") is { } aborted)
                return aborted;
        }
        else if (!isNew && (oldText is null || contentBig))
        {
            // 旧内容过大/不可读：只给统计确认，仍要用户点头（破坏性覆盖）
            Console.WriteLine(CommandOutput.Hint($"[写入文件] {rel}（旧内容过大/不可读，覆盖前请确认）"));
            if (ConfirmOrAbort(full, rel, "写入文件", [], $"用户取消了写入 {rel}（未修改）") is { } aborted)
                return aborted;
        }

        // 落盘：建目录/写文件失败时返回可读的中文提示，而不是把异常抛给工具调用方变成通用错误
        try
        {
            var dir = Path.GetDirectoryName(full);
            if (!string.IsNullOrEmpty(dir))
                Directory.CreateDirectory(dir);
            // 原子写入：写一半崩溃时目标文件不能变成半截（用户文件同样经不起截断）
            AtomicFile.WriteAllText(full, content, enc);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            return $"写入失败: {rel}（{ex.Message}）{WriteFailureHint(ex)}";
        }
        _journal?.Record("写入文件", full, rel, !isNew, beforeBytes);
        _reads?.MarkWritten(full);
        ForgetRead(full);

        if (contentBig)
        {
            Console.WriteLine(CommandOutput.Hint($"[写入文件] {rel}（内容较大，未展示逐行差异，写入 {LineCount(content)} 行）"));
        }
        else if (oldText is null && !isNew)
        {
            // 旧内容过大/不可读，只给统计
            Console.WriteLine(CommandOutput.Hint($"[写入文件] {rel}（旧内容过大，未展示逐行差异）"));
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
        // 线上属性名用 camelCase：参数说明里写的就是 oldText/newText，两边说法必须一致，
        // 否则模型按说明写 camelCase、Schema 里却是 PascalCase（绑定本身大小写不敏感，但 Schema 是模型的唯一依据）。
        [JsonPropertyName("oldText")]
        [Description("要在原文件中被替换的原文片段，必须与当前文件内容完全一致，且在整个文件中只出现一次")]
        public string OldText { get; set; } = "";

        [JsonPropertyName("newText")]
        [Description("替换后的新文本；空字符串表示删除该片段")]
        public string NewText { get; set; } = "";
    }

    /// <summary>
    /// 对已有文件做局部精确替换：所有 oldText 都针对**原始内容**匹配，全部匹配成功才一次性写入。
    /// 这是修改文件的推荐方式——整篇重写容易悄悄丢内容（占位符/字段/格式），局部替换不会。
    /// 写回时保持文件原编码（GBK 文件不会被改成 UTF-8）。
    /// </summary>
    [Tool("edit_file")]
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
        byte[] beforeBytes;
        try
        {
            beforeBytes = ReadAllBytesShared(full);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            return $"编辑未应用: {rel}（{ex.Message}）{WriteFailureHint(ex)}";
        }
        // 二进制文件也放行到了这一步（read_file / strings 记的是 Partial）：解出来的「文本」是乱码，
        // 任何 oldText 都不可能命中。与其抛一串「未找到原文片段」，不如直接说清楚该用什么工具。
        if (IsBinaryBytes(beforeBytes))
            return $"{rel} 是二进制文件，edit_file 只能改文本，已拒绝（文件未改动）。替换它请用 copy_file 覆盖，或 delete_file 后重新创建。";
        var (oldText, enc) = DecodeWithEncoding(beforeBytes);

        // 1) 逐条在**原始内容**上定位：必须唯一命中（不唯一说明上下文给得太短，容易改错地方）
        //    换行风格差异：read_file 截断大文件时会归一化成 \n，而 Windows 文件是 \r\n，
        //    所以精确匹配失败时按文件风格再试一次——否则大文件的跨行编辑永远「未找到原文片段」。
        var fileUsesCrlf = oldText.Contains("\r\n", StringComparison.Ordinal);
        var errors = new List<string>();
        var ranges = new List<(int Start, int Length, string New)>();
        var looseNotes = new List<string>();
        // 整批 edits 都没有 oldText：这是「参数整体退化/残缺」（模型只吐出了 newText 的尾段或空对象），
        // 不是某一条的字段名拼写错——两者混在一起报会让模型反复「检查拼写」而永远修不好
        // （会话 20261224-114818：147 次 edit_file 只成功 1 次，全是 [{},{"newText":"尾段"}] 这种形态）。
        if (edits.All(e => e is null || string.IsNullOrEmpty(e.OldText)))
            return DescribeMalformedEdits(edits);

        foreach (var edit in edits)
        {
            if (edit is null || string.IsNullOrEmpty(edit.OldText))
            {
                // 混合形态里的个别空元素：可能只绑上一半（oldText 空、newText 有值），
                // 也可能两个都空（字段名拼写不一致），也可能就是误传了空串。
                errors.Add(edit is not null && !string.IsNullOrEmpty(edit.NewText)
                    ? "oldText 为空但 newText 有值：本工具要求字段名为 oldText / newText，请检查 edits 里每个元素的 JSON 字段名拼写"
                    : "oldText 与 newText 都为空：本工具要求每个编辑项的 oldText 必须是文件里真实存在的原文片段、newText 是替换后的文本。常见原因是 edits 里每个元素的字段名写错（应为 oldText / newText），或误传了空串；要删除片段时 newText 可以留空，但 oldText 不能为空");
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

            // 精确与换行风格都没命中：再按「只差空白 / 缩进」整行比对一次，唯一命中就按文件实际缩进替换
            if (matched is null && WhitespaceTolerantMatch(oldText, edit.OldText, edit.NewText ?? "") is { } loose)
            {
                var looseReplacement = loose.Replacement;
                if (fileUsesCrlf && looseReplacement.Contains('\n') && !looseReplacement.Contains('\r'))
                    looseReplacement = looseReplacement.Replace("\n", "\r\n");
                ranges.Add((loose.Start, loose.Length, looseReplacement));
                looseNotes.Add($"第 {loose.FirstLine}-{loose.LastLine} 行");
                continue;
            }

            if (matched is null)
            {
                // 只报「未找到」时模型下一轮往往原样重发同一片段（实测连续两次整批拒绝），
                // 因为它不知道差在哪：可能是缩进/换行/标点变了，也可能是记错了行。
                // 这里给出文件里**相近行**的行号与原文，让它能直接按行号核对。
                var near = FindNearMatches(oldText, edit.OldText);
                var nearHint = near.Count > 0
                    ? "（文件里有相近内容: " + string.Join("；", near.Select(n => $"第 {n.Line} 行 \"{n.Text}\"")) + "）"
                      + "。做法：用 read_file 把 offset 设在那几行附近核对实际原文后再改 oldText；不要原样重试。"
                    : "。做法：先用 grep 定位或 read_file 重读目标区域，按文件里的实际原文（注意空格、缩进、换行、全半角标点）重写 oldText；不要原样重试。";
                errors.Add($"未找到原文片段: {PreviewFragment(edit.OldText)}{nearHint}");
                continue;
            }

            var first = oldText.IndexOf(matched, StringComparison.Ordinal);
            if (oldText.IndexOf(matched, first + 1, StringComparison.Ordinal) >= 0)
            {
                // 给出全部命中的行号：只说「不唯一」时模型只能猜是哪儿重复了，
                // 补一行上下文又可能撞到别处；有行号它直接去看那几行的区别。
                var lines = MatchLineNumbers(oldText, matched);
                var where = lines.Count > 0
                    ? $"（出现在第 {string.Join("、", lines)} 行{(lines.Count >= MatchLineNumberLimit ? " 等" : "")}）"
                    : "";
                // 光有行号还不够：模型仍要自己猜「该多带哪几行」才算唯一。实测同一字段
                // （Nullable<int> Industry）连着 4 次整批拒绝，每次都在换上下文的写法。
                // 这里直接把每处的最小唯一锚点算出来，它只要替换 oldText 即可。
                //
                // 顺序很关键：锚点必须排在建议**之前**。此前写成「先让你多带 3~5 行……
                // （后面附锚点）」，模型读到第一句就照着猜上下文，算好的锚点等于白给，
                // 实测仍要再试两轮。现在有锚点就只讲「照着换」，扩不出锚点才退回旧建议。
                var anchors = DescribeUniqueAnchors(oldText, matched);
                var advice = anchors.Length > 0
                    ? "。做法：把 oldText 直接换成上面列出的锚点（其中未改动的行原样保留）即可；"
                      + "几处都不想用时，再改用周围只出现一次的那一行作为锚点。不要原样重试。"
                    : "。做法：把 oldText 向上下各多带 3~5 行（直到与其它命中处出现差异），"
                      + "或改用周围只出现一次的那一行作为锚点；不要原样重试。";
                errors.Add($"原文片段不唯一（出现多次）{where}，请带上更多上下文使其唯一: {PreviewFragment(matched)}"
                    + anchors + advice);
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
        // 批处理写回统一 CRLF（含原本 LF 的旧批处理）；LineDiff 的 SplitLines 已归一换行，diff 不受影响
        if (IsBatchScript(full)) newText = NormalizeBatchNewlines(full, newText);

        if (newText == oldText)
        {
            // 点明成因：oldText 与 newText 一字不差是模型最容易犯的「自增空操作」
            // （会话 20261202-095642 第 32 步编辑了两个完全相同的字符串），
            // 它需要知道「这不算一次修改」，而不是以为已经改过了。
            var selfNoOp = edits.Count > 0 && edits.All(e => e is null || e.OldText == e.NewText);
            return selfNoOp
                ? $"未产生变化: {rel}（oldText 与 newText 相同，文件未修改；如需修改请给出不同的替换文本）"
                : $"未产生变化: {rel}（新内容与原文相同）";
        }

        // 局部替换也要过编码保真：往 GBK 文件里写 emoji 同样会被替换成 '?'
        if (CheckLossyEncoding(newText, enc) is { } lossy) return lossy;

        // 4) 展示 diff + 用户确认（临时目录内自动放行）
        var items = LineDiff(oldText, newText);
        if (ConfirmOrAbort(full, rel, "编辑文件", items, $"用户取消了编辑 {rel}（未修改）") is { } aborted)
            return aborted;

        try
        {
            AtomicFile.WriteAllText(full, newText, enc);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            return $"编辑未应用: {rel}（{ex.Message}）{WriteFailureHint(ex)}";
        }
        _journal?.Record("编辑文件", full, rel, existedBefore: true, beforeBytes);
        _reads?.MarkWritten(full);
        ForgetRead(full);
        PrintDiff(rel, "编辑文件", items);
        return $"已编辑 {rel}（{edits.Count} 处替换，{LineCount(newText)} 行）"
               + (looseNotes.Count > 0
                   ? $"\n注意：{looseNotes.Count} 处 oldText 与文件原文只差空白/缩进（{string.Join("、", looseNotes)}），"
                     + "已按文件的实际缩进匹配，newText 也换成了文件的缩进后写入。下次 oldText 请照 read_file 返回的原文逐字复制。"
                   : "")
               + VerifyWriteBack(full, newText, enc);
    }

    /// <summary>空白容错匹配的最少有效字符数：太短的片段（`}`、`return;`）按空白归一后到处命中，不做容错。</summary>
    private const int LooseMatchMinChars = 12;

    /// <summary>
    /// 报错里回显「本次实际收到」的 edits 时，每个元素最多截到这么多显示列（避免把模型发来的长 newText 原样糊回来）。
    /// </summary>
    private const int MalformedEditsEchoWidth = 36;

    /// <summary>
    /// 整批 edits 都没有 oldText 时（「参数整体退化」形态）的报错：把原因说成「参数残缺、要重新生成」，
    /// 而不是逐条报「字段名拼写错」——后者只会让模型反复检查拼写、原样重发（会话 20261224-114818 实测 147 次）。
    /// 旧文案里的「oldText 为空但 newText 有值」「oldText 与 newText 都为空」「oldText / newText」子串保留（E2E 3.183 断言）。
    /// </summary>
    private static string DescribeMalformedEdits(List<EditOperation> edits)
    {
        var allEmpty = edits.All(e => e is null || (string.IsNullOrEmpty(e.OldText) && string.IsNullOrEmpty(e.NewText)));
        var detail = allEmpty
            ? "oldText 与 newText 都为空：每个元素都是空对象 {}。"
            : "oldText 为空但 newText 有值：每条编辑都缺少 oldText，newText 只是零星片段（很像上一次输出被截尾后的残留）。";
        var guidance =
            "这是 edits 参数残缺（本次实际收到：" + FormatReceivedEdits(edits) + "）——不是字段名拼写问题（oldText / newText 字段名本身是对的）。" +
            "请重新生成完整的 edits 数组：每个元素同时带 oldText（文件里真实存在的原文片段，可先用 read_file 核对）与 newText，不要复用上一次的输出；" +
            "连续两次仍生成不完整，就直接改用 write_file：先 read_file 读全文，再整篇重写（保留未改部分）。";
        return "编辑未应用（整批拒绝，文件未修改）:\n- " + detail + guidance;
    }

    /// <summary>把模型实际传来的 edits 压成一行短回显，如 [{},{"newText":"尾段"}]（最多 4 个元素，每个 newText 按显示宽度截断）。</summary>
    private static string FormatReceivedEdits(List<EditOperation> edits)
    {
        string Quote(string s)
        {
            var flat = s.ReplaceLineEndings("\\n");
            if (TextWidth.Of(flat) > MalformedEditsEchoWidth)
            {
                var sb = new StringBuilder();
                var width = 0;
                foreach (var ch in flat)
                {
                    var w = TextWidth.Of(ch.ToString());
                    if (width + w > MalformedEditsEchoWidth) break;
                    sb.Append(ch);
                    width += w;
                }
                flat = sb.Append('…').ToString();
            }
            return "\"" + flat + "\"";
        }

        var shown = edits.Take(4).Select(e =>
        {
            if (e is null || (string.IsNullOrEmpty(e.OldText) && string.IsNullOrEmpty(e.NewText))) return "{}";
            var parts = new List<string>();
            if (!string.IsNullOrEmpty(e.OldText)) parts.Add("\"oldText\":" + Quote(e.OldText));
            if (!string.IsNullOrEmpty(e.NewText)) parts.Add("\"newText\":" + Quote(e.NewText));
            return "{" + string.Join(",", parts) + "}";
        });
        var more = edits.Count > 4 ? "… 共 " + edits.Count + " 个元素" : "";
        return "[" + string.Join(",", shown) + "]" + more;
    }

    /// <summary>
    /// edit_file 的**空白容错**兜底：oldText 与文件原文只差缩进 / 行尾空白 / 行内连续空白时，
    /// 按整行做「空白归一后相等」的比对；文件里**唯一**命中才返回，并把 newText 的缩进换成文件的实际缩进。
    /// <para>
    /// 为什么需要：模型从截断或压缩后的上下文里凭记忆写 oldText，最常见的偏差就是缩进（tab/空格、少一层），
    /// 精确匹配失败后它往往原样重试——实测一处字段改动连着两轮整批拒绝。内容一字不差、只差空白时，
    /// 意图是明确的，直接按文件的空白落地，并在结果里说明。
    /// </para>
    /// 只做整行匹配（片段首尾必须是整行）；不唯一、太短、空白归一后为空都返回 null，交回原有的「未找到」报错。
    /// 纯函数，无 IO。
    /// </summary>
    internal static LooseEditMatch? WhitespaceTolerantMatch(string fileText, string oldFragment, string newFragment)
    {
        if (string.IsNullOrEmpty(fileText) || string.IsNullOrWhiteSpace(oldFragment))
            return null;

        var oldNorm = oldFragment.Replace("\r\n", "\n").Replace('\r', '\n');
        var newNorm = (newFragment ?? "").Replace("\r\n", "\n").Replace('\r', '\n');
        // 片段首尾的空行不参与比对；对应地去掉 newText 首尾各一个换行，避免替换后多出空行
        if (oldNorm.EndsWith('\n') && newNorm.EndsWith('\n')) newNorm = newNorm[..^1];
        if (oldNorm.StartsWith('\n') && newNorm.StartsWith('\n')) newNorm = newNorm[1..];
        var oldLines = oldNorm.Trim('\n').Split('\n');
        var keys = oldLines.Select(WhitespaceKey).ToArray();
        if (keys.Sum(k => k.Replace(" ", "").Length) < LooseMatchMinChars)
            return null;

        // 文件按行切（记下每行起点与不含行尾 \r 的长度），逐窗口比对
        var starts = BuildLineStarts(fileText);
        var lineCount = fileText.EndsWith('\n') ? starts.Count - 1 : starts.Count;
        string FileLine(int i)
        {
            var s = starts[i];
            var e = i + 1 < starts.Count ? starts[i + 1] - 1 : fileText.Length;
            if (e > s && fileText[e - 1] == '\r') e--;
            return fileText[s..e];
        }

        var fileKeys = new string[lineCount];
        for (var i = 0; i < lineCount; i++)
            fileKeys[i] = WhitespaceKey(FileLine(i));

        var hit = -1;
        for (var i = 0; i + keys.Length <= lineCount; i++)
        {
            var same = true;
            for (var j = 0; j < keys.Length && same; j++)
                same = string.Equals(fileKeys[i + j], keys[j], StringComparison.Ordinal);
            if (!same) continue;
            if (hit >= 0) return null; // 不唯一：宁可报错让模型补上下文，也不猜
            hit = i;
        }
        if (hit < 0) return null;

        var lastIndex = hit + keys.Length - 1;
        var start = starts[hit];
        var end = starts[lastIndex] + FileLine(lastIndex).Length;

        // 缩进换算：以片段第一条非空行为基准，把 newText 每行开头的「片段缩进」换成「文件缩进」
        var baseIdx = Array.FindIndex(oldLines, l => l.Trim().Length > 0);
        var oldIndent = LeadingWhitespace(oldLines[baseIdx]);
        var fileIndent = LeadingWhitespace(FileLine(hit + baseIdx));
        var replacement = newNorm.Length == 0 || oldIndent == fileIndent
            ? newNorm
            : string.Join("\n", newNorm.Split('\n').Select(l =>
                l.Trim().Length == 0 ? l
                : l.StartsWith(oldIndent, StringComparison.Ordinal) ? fileIndent + l[oldIndent.Length..]
                : fileIndent + l.TrimStart()));

        return new LooseEditMatch(start, end - start, replacement, hit + 1, lastIndex + 1);
    }

    /// <summary>空白容错匹配的结果：原文区间、换算缩进后的替换文本、命中的 1 基行号范围。</summary>
    internal sealed record LooseEditMatch(int Start, int Length, string Replacement, int FirstLine, int LastLine);

    /// <summary>空白归一：去掉首尾空白，行内连续空白折成一个空格。</summary>
    private static string WhitespaceKey(string line)
    {
        var sb = new StringBuilder(line.Length);
        var pendingSpace = false;
        foreach (var ch in line.Trim())
        {
            if (char.IsWhiteSpace(ch)) { pendingSpace = true; continue; }
            if (pendingSpace) sb.Append(' ');
            pendingSpace = false;
            sb.Append(ch);
        }
        return sb.ToString();
    }

    private static string LeadingWhitespace(string line)
    {
        var n = 0;
        while (n < line.Length && (line[n] == ' ' || line[n] == '\t')) n++;
        return line[..n];
    }

    /// <summary>报错里最多列多少个命中行号（太多反而不好读，其余折成「等」）。</summary>
    private const int MatchLineNumberLimit = 12;

    /// <summary>给出 needle 在 text 里每一次命中的 1 基行号（最多 <see cref="MatchLineNumberLimit"/> 个）。</summary>
    private static List<int> MatchLineNumbers(string text, string needle)
    {
        var lines = new List<int>();
        if (string.IsNullOrEmpty(needle) || needle.Length > text.Length)
            return lines;

        // 预扫一遍行首，二分定位每次命中所在行，避免对每个命中都从头数换行
        var lineStarts = BuildLineStarts(text);

        for (var pos = 0; pos <= text.Length - needle.Length; )
        {
            var hit = text.IndexOf(needle, pos, StringComparison.Ordinal);
            if (hit < 0)
                break;
            lines.Add(LineOf(lineStarts, hit));
            if (lines.Count >= MatchLineNumberLimit)
                break;
            pos = hit + 1;
        }
        return lines;
    }

    /// <summary>报错里最多给出几行「相近内容」。</summary>
    private const int NearMatchLimit = 3;

    /// <summary>
    /// 为「没找到原文片段」找**相近行**：取 oldText 里较长的几行逐行在文件中搜，
    /// 命中即给出该行行号与文件里的实际原文。模型据此能直接核对差异（缩进/换行/标点），
    /// 而不是原样重发同一片段。
    /// </summary>
    private static List<(int Line, string Text)> FindNearMatches(string text, string needle)
    {
        var results = new List<(int Line, string Text)>();
        if (string.IsNullOrEmpty(needle) || text.Length == 0)
            return results;

        // 太短的行（`}`、`return;`）到处命中，没有定位价值
        const int minCandidateLength = 8;
        var candidates = needle
            .Split('\n', StringSplitOptions.RemoveEmptyEntries)
            .Select(l => l.Trim())
            .Where(l => l.Length >= minCandidateLength)
            .Distinct(StringComparer.Ordinal)
            .OrderByDescending(l => l.Length)
            .Take(6)
            .ToList();
        if (candidates.Count == 0)
            return results;

        var lineStarts = BuildLineStarts(text);
        var usedLines = new HashSet<int>();
        foreach (var candidate in candidates)
        {
            var pos = text.IndexOf(candidate, StringComparison.Ordinal);
            if (pos < 0)
                continue;
            var line = LineOf(lineStarts, pos);
            if (!usedLines.Add(line))
                continue;

            var start = lineStarts[line - 1];
            var end = text.IndexOf('\n', start);
            var actual = (end < 0 ? text[start..] : text[start..end]).Trim();
            results.Add((line, PreviewFragment(actual)));
            if (results.Count >= NearMatchLimit)
                break;
        }
        return results;
    }

    /// <summary>预扫各行起始下标（0 基），供二分定位行号。</summary>
    private static List<int> BuildLineStarts(string text)
    {
        var lineStarts = new List<int> { 0 };
        for (var i = 0; i < text.Length; i++)
            if (text[i] == '\n')
                lineStarts.Add(i + 1);
        return lineStarts;
    }

    /// <summary>把字符下标换算成 1 基行号。</summary>
    private static int LineOf(List<int> lineStarts, int pos)
    {
        var index = lineStarts.BinarySearch(pos);
        return (index >= 0 ? index : ~index - 1) + 1;
    }

    /// <summary>把用于报错的原文片段截短成一行，避免错误信息本身很长。</summary>
    private static string PreviewFragment(string text)
    {
        var oneLine = text.ReplaceLineEndings(" ").Trim();
        return oneLine.Length <= 60 ? oneLine : oneLine[..60] + "…";
    }

    /// <summary>报错里最多给几处「最小唯一锚点」。</summary>
    private const int AnchorSiteLimit = 3;

    /// <summary>自动扩锚点时最多向上/向下各多带几行。</summary>
    private const int AnchorExpandLimit = 8;

    /// <summary>单个锚点在报错里的最大展示长度（超出折成省略）。</summary>
    private const int AnchorDisplayChars = 400;

    /// <summary>
    /// 为「原文片段不唯一」算出**最小唯一锚点**：从每次命中所占的行开始，逐行向上下扩展，
    /// 直到该片段在文件里只出现一次，然后把可粘贴的扩写结果列出来。
    /// <para>
    /// 为什么需要：只报「出现在第 2、4 行」解决的是「重复在哪」，模型仍要自己猜「多带哪几行」
    /// 才算唯一——实测同一字段（Nullable&lt;int&gt; Industry）连着 4 次整批拒绝，每次都在换
    /// 上下文的写法。这里直接给出算好的锚点，模型只要把 oldText 换成它即可。
    /// </para>
    /// 纯字符串处理（无 IO、不抛异常）：扩不到唯一的跳过该处，全都扩不出来时返回空串，
    /// 不往报错里塞无用内容。
    /// </summary>
    private static string DescribeUniqueAnchors(string text, string needle)
    {
        if (string.IsNullOrEmpty(text) || string.IsNullOrEmpty(needle) || needle.Length > text.Length)
            return "";

        var lineStarts = BuildLineStarts(text);
        var lineCount = lineStarts.Count;
        var anchors = new List<(int Line, string Text)>();

        for (var pos = 0; pos <= text.Length - needle.Length && anchors.Count < AnchorSiteLimit; )
        {
            var hit = text.IndexOf(needle, pos, StringComparison.Ordinal);
            if (hit < 0)
                break;

            // needle 末尾若带换行，命中区间的最后一个字符属于下一行，回退一格再算行号
            var hitEnd = hit + needle.Length - 1;
            if (hitEnd > hit && text[hitEnd] == '\n')
                hitEnd--;

            var startLine = LineOf(lineStarts, hit);
            var endLine = Math.Max(startLine, LineOf(lineStarts, hitEnd));

            // 上下交替扩展，直到锚点在文件里唯一；两边都到头/到上限仍不唯一就放弃这一处
            var upExpand = 0;
            var downExpand = 0;
            var anchor = AnchorAt(text, lineStarts, startLine, endLine);
            while (!IsUniqueText(text, anchor))
            {
                var grew = false;
                if (upExpand < AnchorExpandLimit && startLine - upExpand > 1)
                {
                    upExpand++;
                    grew = true;
                    anchor = AnchorAt(text, lineStarts, startLine - upExpand, endLine + downExpand);
                    if (IsUniqueText(text, anchor))
                        break;
                }
                if (downExpand < AnchorExpandLimit && endLine + downExpand < lineCount)
                {
                    downExpand++;
                    grew = true;
                    anchor = AnchorAt(text, lineStarts, startLine - upExpand, endLine + downExpand);
                    if (IsUniqueText(text, anchor))
                        break;
                }
                if (!grew)
                    break;
            }

            if (IsUniqueText(text, anchor))
                anchors.Add((startLine, anchor));
            pos = hit + 1;
        }

        if (anchors.Count == 0)
            return "";

        var builder = new StringBuilder();
        builder.Append("\n     最小唯一锚点（把 oldText 换成下面这段即可，其中未改动的行原样保留）:");
        foreach (var (line, anchor) in anchors)
            builder.Append("\n       * 第 ").Append(line).Append(" 行起: \"").Append(EscapeAnchor(anchor)).Append('"');
        return builder.ToString();
    }

    /// <summary>取 1 基行号区间 [startLine, endLine] 对应的原文（去尾部换行）。</summary>
    private static string AnchorAt(string text, List<int> lineStarts, int startLine, int endLine)
    {
        startLine = Math.Max(1, startLine);
        endLine = Math.Min(lineStarts.Count, Math.Max(startLine, endLine));
        var start = lineStarts[startLine - 1];
        var end = endLine < lineStarts.Count ? lineStarts[endLine] : text.Length;
        return text[start..end].TrimEnd('\r', '\n');
    }

    /// <summary>片段在文件中是否只出现一次。</summary>
    private static bool IsUniqueText(string text, string candidate)
    {
        if (candidate.Length == 0)
            return false;
        var first = text.IndexOf(candidate, StringComparison.Ordinal);
        if (first < 0)
            return false;
        return text.IndexOf(candidate, first + 1, StringComparison.Ordinal) < 0;
    }

    /// <summary>把多行锚点压成一行可粘贴的形式（换行写成字面量 \n）。</summary>
    private static string EscapeAnchor(string text)
    {
        var oneLine = text.Replace("\r\n", "\n").Replace('\r', '\n')
            .Replace("\n", "\\n").Replace("\t", "\\t");
        return oneLine.Length <= AnchorDisplayChars ? oneLine : oneLine[..AnchorDisplayChars] + "…（已截断）";
    }

    /// <summary>追加文本到文件（不存在则创建），并在终端展示新增内容。</summary>
    [Tool("append_file")]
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
        // 往二进制尾部追加一行文本只会得到一个坏文件（压缩包/可执行文件连校验和都过不了）。
        // 提示里的「append_file 放行」仅指先读后写这一关，能不能追加还要看文件本身是不是文本。
        if (existed && IsBinaryTarget(full))
            return $"{rel} 是二进制文件，append_file 只能追加文本，已拒绝（文件未改动）。替换它请用 copy_file 覆盖。";
        var oldText = existed ? TryReadTextForDiff(full) : null;
        var beforeBytes = existed ? TryReadBytesForUndo(full) : null;
        // 编码探测也要容错：文件可能刚被删/被占用，不能让异常越过这里变成通用错误
        Encoding enc;
        try
        {
            // 追加也沿用原编码：否则往 GBK 文件里追加 UTF-8 字节，前后半段编码不一致
            enc = existed ? DetectedWriteEncoding(full) : EncodingForNewFile(full);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            return $"追加失败: {rel}（{ex.Message}）{WriteFailureHint(ex)}";
        }
        if (CheckLossyEncoding(content, enc) is { } lossy) return lossy;
        content = NormalizeBatchNewlines(full, content);

        // 追加到已有文件前：展示变更并请用户确认（新建文件不确认）
        if (existed)
        {
            var items = BuildAppendDiff(oldText, content);
            if (ConfirmOrAbort(full, rel, "追加内容", items, $"用户取消了追加 {rel}（未修改）") is { } aborted)
                return aborted;
        }

        try
        {
            var dir = Path.GetDirectoryName(full);
            if (!string.IsNullOrEmpty(dir))
                Directory.CreateDirectory(dir);

            // 追加的语义是"追加一行"：已有内容若不以换行结尾，先补一个换行再追加，
            // 避免"第1行内容新内容"挤成一行（如"今年3岁它最喜欢吃小鱼干"）。
            if (existed)
            {
                var raw = ReadAllTextShared(full, enc);
                if (raw.Length > 0 && raw[^1] is not '\n' and not '\r')
                    File.AppendAllText(full, Environment.NewLine, enc);
            }
            File.AppendAllText(full, content, enc);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            return $"追加失败: {rel}（{ex.Message}）{WriteFailureHint(ex)}";
        }
        _journal?.Record("追加内容", full, rel, existed, beforeBytes);
        _reads?.MarkWritten(full);
        ForgetRead(full);

        if (oldText is null)
        {
            Console.WriteLine(CommandOutput.Hint($"[追加内容] {rel}（原内容不可展示，+{LineCount(content)} 行）"));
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
            var actual = ReadAllTextShared(fullPath, encoding);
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
    /// <remarks>
    /// 默认输出只有名字——「哪个文件是刚生成的」「按时间排一下」这类问题看名字答不了，
    /// 模型只能退回 shell 的 <c>dir /o:d</c> 又被重定向（实测会话 20261130-143547 第 503 步）。
    /// 需要元数据时传 <c>detail="basic"</c>；需要按新旧排时传 <c>sort="time"</c>。
    /// 两个参数都缺省时输出与旧版**逐字一致**（不排序、不加字段），避免无谓的回归。
    /// </remarks>
    [Tool("list_files")]
    [ToolContract("列出目录内容",
        "默认只列名字；要看文件大小/修改时间传 detail=\"basic\"；要按修改时间从新到旧排序传 sort=\"time\"（常与 detail=\"basic\" 同用）。",
        Quiet = true,
        Parallel = true)]
    [Description("列出指定目录下的文件与子目录名称。需要大小/修改时间时传 detail=\"basic\"；需要按新旧排序时传 sort=\"time\"。")]
    public string ListFiles(
        [Description("目录路径（相对基础目录，空为根目录）")] string dir = "",
        [Description("可选：names（默认，只列名字）或 basic（文件带大小与修改时间）")] string detail = "names",
        [Description("可选：name（默认，按名字）或 time（按修改时间从新到旧）")] string sort = "name")
    {
        var detailMode = string.IsNullOrWhiteSpace(detail) ? "names" : detail.Trim().ToLowerInvariant();
        var sortMode = string.IsNullOrWhiteSpace(sort) ? "name" : sort.Trim().ToLowerInvariant();
        if (detailMode is not ("names" or "basic"))
            return $"detail 无效: {detail}（可选 names / basic）";
        if (sortMode is not ("name" or "time"))
            return $"sort 无效: {sort}（可选 name / time）";

        var full = string.IsNullOrWhiteSpace(dir) ? _basePath : ResolvePath(dir);
        if (!Directory.Exists(full))
            return File.Exists(full)
                ? FileNotDirectoryMessage(dir)
                : $"目录不存在: {dir}" + TempClearedNote(full, _tempRoot, isDirectory: true);

        // 中文不转义：默认编码器把每个汉字写成 \uXXXX（6 字符），实测一次 list_files
        // 返回 11,904 字符、解码后只有约 5,039——58% 的体积是纯转义噪声，全进了上下文。
        // 与 glob / repo_overview / read_json_path / list_knowledge 同口径。
        var jsonOptions = new JsonSerializerOptions
        {
            Encoder = JavaScriptEncoder.UnsafeRelaxedJsonEscaping,
            WriteIndented = true,
        };

        // 默认路径保持旧实现（不额外取文件信息）：输出必须逐字不变。
        if (detailMode == "names" && sortMode == "name")
        {
            var plainFiles = Directory.GetFiles(full).Select(Path.GetFileName);
            var plainDirs = Directory.GetDirectories(full).Select(Path.GetFileName);
            return new System.Text.Json.Nodes.JsonObject
            {
                ["文件夹"] = AppJson.StringArray(plainDirs),
                ["文件"] = AppJson.StringArray(plainFiles),
            }.ToJsonString(jsonOptions);
        }

        var info = new DirectoryInfo(full);
        var dirs = info.GetDirectories();
        var files = info.GetFiles();
        if (sortMode == "time")
        {
            dirs = dirs.OrderByDescending(d => d.LastWriteTimeUtc).ToArray();
            files = files.OrderByDescending(f => f.LastWriteTimeUtc).ToArray();
        }
        else
        {
            dirs = dirs.OrderBy(d => d.Name, StringComparer.OrdinalIgnoreCase).ToArray();
            files = files.OrderBy(f => f.Name, StringComparer.OrdinalIgnoreCase).ToArray();
        }

        var result = new System.Text.Json.Nodes.JsonObject();
        if (sortMode == "time")
            result["说明"] = "按修改时间从新到旧";
        result["文件夹"] = detailMode == "basic"
            ? EntryArray(dirs.Select(d => EntryNode(d.Name, null, d.LastWriteTime)))
            : AppJson.StringArray(dirs.Select(d => d.Name));
        result["文件"] = detailMode == "basic"
            ? EntryArray(files.Select(f => EntryNode(f.Name, f.Length, f.LastWriteTime)))
            : AppJson.StringArray(files.Select(f => f.Name));
        return result.ToJsonString(jsonOptions);

        // AOT：JsonArray.Add<T> 不可用（与 AppJson.StringArray 同一个坑），统一转成 JsonNode 再 Add。
        static System.Text.Json.Nodes.JsonNode EntryNode(string name, long? size, DateTime writeTime)
        {
            var node = new System.Text.Json.Nodes.JsonObject { ["名称"] = name };
            if (size is { } bytes) node["大小"] = bytes;
            node["修改时间"] = writeTime.ToString("yyyy-MM-dd HH:mm:ss");
            return node;
        }

        static System.Text.Json.Nodes.JsonArray EntryArray(IEnumerable<System.Text.Json.Nodes.JsonNode> items)
        {
            var array = new System.Text.Json.Nodes.JsonArray();
            foreach (var item in items)
                array.Add(item);
            return array;
        }
    }

    /// <summary>删除文件，并在终端展示被删除的内容。</summary>
    [Tool("delete_file")]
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
        if (ConfirmOrAbort(full, rel, "删除文件", confirmItems, $"用户取消了删除 {rel}（未删除）") is { } aborted)
            return aborted;

        try
        {
            File.Delete(full);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            return $"删除失败: {rel}（{ex.Message}）{WriteFailureHint(ex)}";
        }
        _journal?.Record("删除文件", full, rel, existedBefore: true, beforeBytes);
        _reads?.Forget(full);
        ForgetRead(full);

        if (text is null)
            Console.WriteLine(CommandOutput.Hint($"[删除文件] {rel}（内容过大/二进制不可读，已删除，未展示逐行差异）"));
        else
            PrintDiff(rel, "删除文件", LineDiff(text, ""));

        return $"已删除 {rel}（{lineCount} 行）";
    }

    /// <summary>复制文件（二进制安全），目标已存在时展示变化并请用户确认。</summary>
    [Tool("copy_file")]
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

        long srcLength;
        try
        {
            srcLength = new FileInfo(srcFull).Length;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            return $"复制未执行: 无法读取源文件 {srcRel}（{ex.Message}）";
        }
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
            if (ConfirmOrAbort(dstFull, dstRel, "复制文件", items, $"用户取消了复制到 {dstRel}（未修改）") is { } aborted)
                return aborted;
        }

        try
        {
            var dir = Path.GetDirectoryName(dstFull);
            if (!string.IsNullOrEmpty(dir))
                Directory.CreateDirectory(dir);

            File.Copy(srcFull, dstFull, overwrite: true);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            return $"复制失败: {srcRel} → {dstRel}（{ex.Message}）{WriteFailureHint(ex)}";
        }
        // 文件已复制后再读实际大小：源文件在复制期间可能变过，结果里写真实值
        try { srcLength = new FileInfo(srcFull).Length; } catch { /* 源已不可读时保留之前的大小 */ }
        _journal?.Record("复制文件", dstFull, dstRel, existedBefore: exists, beforeBytes);
        _reads?.MarkWritten(dstFull);
        ForgetRead(dstFull);

        if (!exists)
        {
            // 新目标：文本文件展示首尾片段（超过 12 行自动折叠，避免整篇刷屏）；二进制只给大小
            var newText = srcIsBinary ? null : TryReadTextForDiff(srcFull);
            if (newText is not null)
                PrintDiff(dstRel, "新建文件", LineDiff("", newText));
            else
                Console.WriteLine(CommandOutput.Hint($"[复制文件] {dstRel}（二进制/过大文件，{FormatSize(srcLength)}）"));
        }

        return exists
            ? $"已覆盖复制 {srcRel} → {dstRel}（{FormatSize(srcLength)}）"
            : $"已复制 {srcRel} → {dstRel}（{FormatSize(srcLength)}）";
    }

    /// <summary>查看基础目录（代理可访问范围）。</summary>
    [Tool("get_base_path")]
    [ToolContract("查看可操作的基础目录", Quiet = true, Parallel = true)]
    [Description("返回当前代理可访问的文件基础目录绝对路径。")]
    public string GetBasePath() => _basePath;

    // ------------------------------------------------------------------
    // 自检工具：用于客观验证（交付前自查），避免凭感觉
    // ------------------------------------------------------------------

    /// <summary>从任一 JSON 节点沿点号+下标路径导航（如 a.b 、items[0].name）。找不到返回 null。</summary>
    /// <remarks>
    /// 模型常按 JSONPath 习惯传根标记 <c>$</c> / <c>$.a.b</c> / <c>$[0]</c>（实测会话 20261224-114818：
    /// <c>read_json_path("$")</c> 被判成字段名 <c>$</c>，返回「未找到字段: $」）。这里先剥掉可选的
    /// 前导 <c>$</c> 与紧随的 <c>.</c>；剥完为空即根节点。
    /// </remarks>
    internal static JsonNode? NavigateJsonPath(JsonNode root, string jsonPath)
    {
        if (string.IsNullOrWhiteSpace(jsonPath))
            return root;
        var path = jsonPath.Trim();
        if (path[0] == '$')
        {
            path = path[1..].TrimStart();
            if (path.StartsWith('.'))
                path = path[1..];
            if (path.Length == 0)
                return root;
        }
        var node = root;
        foreach (var part in path.Split('.', StringSplitOptions.RemoveEmptyEntries))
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
    [Tool("read_json_path")]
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

    /// <summary>默认占位符正则（`{{...}}`）——最常见，静态编译一次复用。</summary>
    private const string DefaultPlaceholderPattern = @"\{\{[^}]+\}\}";

    private static readonly Regex DefaultPlaceholderRegex =
        new(DefaultPlaceholderPattern, RegexOptions.Compiled, TimeSpan.FromSeconds(1));

    /// <summary>非默认 pattern 的小缓存：模型给的自定义正则不重复编译（上限 16 条后清空，防止无限增长）。</summary>
    private static readonly System.Collections.Concurrent.ConcurrentDictionary<string, Regex> PlaceholderRegexCache =
        new(StringComparer.Ordinal);

    private static Regex GetPlaceholderRegex(string pattern)
    {
        if (pattern == DefaultPlaceholderPattern)
            return DefaultPlaceholderRegex;
        if (PlaceholderRegexCache.TryGetValue(pattern, out var cached))
            return cached;
        if (PlaceholderRegexCache.Count >= 16)
            PlaceholderRegexCache.Clear();
        var rx = new Regex(pattern, RegexOptions.Compiled, TimeSpan.FromSeconds(1));
        PlaceholderRegexCache[pattern] = rx;
        return rx;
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
            var rx = GetPlaceholderRegex(pattern);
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
    [Tool("check_placeholder_diff")]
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

        var bytes = ReadAllBytesShared(full);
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
        if (ConfirmOrAbort(full, rel, action, items, $"用户取消了{action} {rel}（未修改）") is { } aborted)
            return aborted;

        try
        {
            AtomicFile.WriteAllText(full, newJson, encoding);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            return $"{action}未应用: {rel}（{ex.Message}）{WriteFailureHint(ex)}";
        }
        _journal?.Record(action, full, rel, existedBefore: true, beforeBytes);
        _reads?.MarkWritten(full);
        ForgetRead(full);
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
    [Tool("notebook_read")]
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
    [Tool("notebook_edit")]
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

        var beforeBytes = ReadAllBytesShared(full);
        if (!NotebookEditor.TryReplace(notebook, cellIndex, source, cellType, out error))
            return $"编辑未应用：{error}";

        var newJson = SerializeNotebook(notebook, json);
        return SaveNotebook(full, rel, json, newJson, enc, beforeBytes, "编辑笔记本")
            ?? $"已更新 {rel} 第 {cellIndex} 个单元格（共 {NotebookEditor.Cells(notebook).Count} 个）";
    }

    /// <summary>在指定位置插入新单元格（index 等于单元格数表示追加到末尾）。</summary>
    [Tool("notebook_insert")]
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

        var beforeBytes = ReadAllBytesShared(full);
        if (!NotebookEditor.TryInsert(notebook, index, source, cellType, out error))
            return $"插入未应用：{error}";

        var newJson = SerializeNotebook(notebook, json);
        return SaveNotebook(full, rel, json, newJson, enc, beforeBytes, "插入笔记本单元格")
            ?? $"已在 {rel} 的第 {index} 个位置插入单元格（共 {NotebookEditor.Cells(notebook).Count} 个）";
    }

    /// <summary>删除指定单元格（其它单元格原样保留）。</summary>
    [Tool("notebook_delete")]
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

        var beforeBytes = ReadAllBytesShared(full);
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

    /// <summary>
    /// <see cref="IgnoredDirNames"/> 里**确实可能有用户想找的东西**的那一批：依赖缓存。
    /// 默认仍然跳过（否则每次 glob 都会被几十万个包文件淹没），但只要检索目标明确指向它们就放行。
    ///
    /// 为什么需要：实测会话 <c>20261116-001706</c> 里模型要找 <c>rea-agents</c> 这个包，
    /// 它真实存在于 <c>…/_npx/…/node_modules/</c> 下，而 <c>glob("**/rea-agents/package.json")</c>
    /// 与 <c>glob("**/rea.mjs")</c> 都返回 0——两处原因叠加：node_modules 被无条件剪掉，
    /// 而且 glob 只匹配文件、从不匹配目录名。模型只能绕道 <c>dir /s /b</c>，又被重定向挡回去，
    /// 这条死路整整耗掉一轮。构建产物（bin/obj/dist/build）不在此列：那里不会有原始依赖。
    /// </summary>
    private static readonly HashSet<string> DependencyDirNames = new(StringComparer.OrdinalIgnoreCase)
    {
        "node_modules", "bower_components", "jspm_packages", "packages",
        "site-packages", "dist-packages", ".nuget", ".npm", "npm-cache",
        "vendor", ".venv", "venv", ".m2", ".gradle", ".cargo", ".pnpm-store",
    };

    /// <summary>
    /// 构建产物目录：与依赖目录一样默认剪枝，但目标**明确指向它们**（pattern/glob 里写出目录名，
    /// 或 path 已落在其中）就放行。
    ///
    /// 为什么需要：实测会话 <c>20261224-114818</c> 里模型要找编译出的
    /// <c>src/VolCurTest.App/bin/Release/net10.0-windows/VolCurTest.App.exe</c>，
    /// <c>glob("src/VolCurTest.App/bin/Release/**/*.exe")</c> 返回 0——bin 被无条件剪掉，
    /// 零结果说明还只说「跳过了依赖目录」，把模型引向 includeDependencies 这条死路。
    /// 构建产物不是依赖包，所以 <c>includeDependencies=true</c> 不负责放行它们（3.256 g2 语义不变），
    /// 放行条件是「目标自己写出了 bin/obj/...」。
    /// </summary>
    private static readonly HashSet<string> BuildOutputDirNames = new(StringComparer.OrdinalIgnoreCase)
    {
        "bin", "obj", "dist", "build", "TestResults",
    };

    /// <summary>
    /// 本次检索是否该剪掉依赖/产物目录（纯函数，供测试）。
    ///
    /// 只在三种「明确指向那里」的情况下放行：调用方显式要求（<c>includeDependencies</c>）、
    /// pattern 里写出依赖目录名（<c>**/node_modules/x/**</c>）、path 直接落在依赖目录里。
    /// 其余情况保持原剪枝行为——否则一次普通 glob 会在 node_modules 上翻几十万个文件，
    /// 把耗时、结果条数和上下文一起撑爆。
    /// </summary>
    internal static bool ShouldPruneIgnoredDirs(string? pattern, string? path, bool includeDependencies = false)
    {
        if (includeDependencies) return false;
        if (MentionsDependencyDir(pattern)) return false;
        if (!string.IsNullOrWhiteSpace(path) && IsUnderDependencyDir(path)) return false;
        return true;
    }

    private static bool MentionsDependencyDir(string? text)
        => MentionsDirIn(text, DependencyDirNames);

    private static bool MentionsBuildOutputDir(string? text)
        => MentionsDirIn(text, BuildOutputDirNames);

    private static bool MentionsDirIn(string? text, HashSet<string> names)
    {
        if (string.IsNullOrWhiteSpace(text)) return false;
        foreach (var segment in text.Split(['/', '\\'], StringSplitOptions.RemoveEmptyEntries))
            if (names.Contains(segment.Trim('*', '?')))
                return true;
        return false;
    }

    /// <summary>路径本身是否位于（或就是）某个依赖目录下。</summary>
    private static bool IsUnderDependencyDir(string path)
        => IsUnderDirIn(path, DependencyDirNames);

    private static bool IsUnderBuildOutputDir(string path)
        => IsUnderDirIn(path, BuildOutputDirNames);

    private static bool IsUnderDirIn(string path, HashSet<string> names)
    {
        var full = path.Replace('\\', '/');
        foreach (var segment in full.Split('/', StringSplitOptions.RemoveEmptyEntries))
            if (names.Contains(segment))
                return true;
        return false;
    }

    /// <summary>
    /// 本次检索是否该放行构建产物目录（纯函数，供测试）。
    ///
    /// 与依赖目录的豁免分开判定：<c>includeDependencies=true</c> **只**放行依赖缓存（找包时没有理由翻 bin/obj，
    /// E2E 3.256 g2 也锁定了这个语义）；构建产物只在「目标自己写出了它」时放行——
    /// pattern/glob 里点名了 bin/obj/dist/build/TestResults，或 path 已经落在其中。
    /// </summary>
    internal static bool AllowsBuildOutputs(string? pattern, string? path)
        => MentionsBuildOutputDir(pattern)
           || (!string.IsNullOrWhiteSpace(path) && IsUnderBuildOutputDir(path));

    /// <summary>
    /// glob 零结果时的剪枝说明（纯函数，供测试）。只点名本次**真正跳过**的那一类：
    /// 没跳依赖就不提 includeDependencies（否则模型照做一次还是 0）；跳了构建产物就给出
    /// 「把 path 指到那个目录 / 在 pattern 里写出目录名」两条正确做法。
    /// </summary>
    internal static string GlobSkippedDirNote(bool depsSkipped, bool buildOutputsSkipped)
    {
        if (!depsSkipped && !buildOutputsSkipped) return "";
        var sb = new StringBuilder("未命中，且本次跳过了");
        if (depsSkipped) sb.Append(" node_modules / .nuget / site-packages 等依赖目录");
        if (depsSkipped && buildOutputsSkipped) sb.Append("与");
        if (buildOutputsSkipped) sb.Append(" bin / obj / dist / build / TestResults 等构建产物目录");
        sb.Append("；");
        if (depsSkipped)
            sb.Append("要找依赖包里的文件请传 includeDependencies=true，或把 path 指到那个依赖目录");
        if (depsSkipped && buildOutputsSkipped) sb.Append("；");
        if (buildOutputsSkipped)
            sb.Append("要找构建产物请把 path 指到那个目录（如 bin/Release），或在 pattern 里写出该目录名（如 **/bin/**/*.exe）");
        sb.Append('。');
        return sb.ToString();
    }

    /// <summary>grep 零结果时的剪枝说明（与 <see cref="GlobSkippedDirNote"/> 同一口径，见其说明）。</summary>
    internal static string GrepSkippedDirNote(bool depsSkipped, bool buildOutputsSkipped)
    {
        var parts = new List<string>();
        if (depsSkipped) parts.Add("依赖目录（node_modules / .nuget / site-packages 等）");
        if (buildOutputsSkipped) parts.Add("构建产物目录（bin / obj / dist 等）");
        if (parts.Count == 0) return "";
        return $"；{string.Join("与", parts)}未参与搜索，要找那里的内容请把 path 指到具体目录"
            + (buildOutputsSkipped ? "，或在 glob 里写出该目录名（如 bin/**）" : "");
    }

    /// <summary>
    /// glob 零结果的完整说明（纯函数，供测试）：
    /// ① 只点名**本次遍历中真实遇到并整棵剪掉**的目录类别——树里根本没有 node_modules 时
    ///    再叫模型传 includeDependencies 只会让它白跑一次（会话 20261226-151148 T4）；
    /// ② pattern 含 `/` 却零命中时说明匹配基准：按「相对基础目录」和「相对 path 目录」两种
    ///    路径都试过，避免模型以为 path 已经让 pattern 自动相对化而反复改写（同会话 T1/T4）。
    /// </summary>
    internal static string GlobNoMatchNote(string pattern, string? path, bool depsSkipped,
        bool buildOutputsSkipped, bool sawSkippedDeps, bool sawSkippedBuild, bool complete = true)
    {
        var parts = new List<string>();
        if (depsSkipped && sawSkippedDeps)
            parts.Add("本次跳过了 node_modules / .nuget / site-packages 等依赖目录；"
                      + "要找依赖包里的文件请传 includeDependencies=true，或把 path 指到那个依赖目录");
        if (buildOutputsSkipped && sawSkippedBuild)
            parts.Add("本次跳过了 bin / obj / dist / build / TestResults 等构建产物目录（按目录名整棵跳过，没有往下遍历）；"
                      + "要找构建产物请把 path 指到那个目录（如 bin/Release），或在 pattern 里写出该目录名（如 **/bin/**/*.exe）");
        if (complete && !string.IsNullOrWhiteSpace(pattern) && pattern.Contains('/'))
        {
            parts.Add(string.IsNullOrWhiteSpace(path)
                ? "pattern 含 / 时按「相对基础目录」的路径匹配（如 src/foo/*.cs）；只想按文件名找就写成 **/文件名"
                : $"pattern 含 / 时已按「相对基础目录」和「相对 path（{path}）」两种路径各试一次；只想按文件名找就写成 **/文件名");
        }
        if (parts.Count == 0) return "";
        return (complete ? "未命中：" : "") + string.Join("；", parts) + "。";
    }

    /// <summary>
    /// pattern 首段是**字面目录名**（不含通配符）且该子目录真实存在时，把扫描起点收窄到那个目录。
    /// 不做这一步的话，<c>system.io.ports/**/*.nuspec</c> 在 <c>~/.nuget/packages</c>（几万个包目录）
    /// 上会先从根扫起，还没走到目标目录就撞上扫描上限被中止（会话 20261226-151148 T1）。
    /// 匹配仍按「相对基础目录 / 相对 path 目录」的完整路径算，所以结果形态不变。
    /// </summary>
    internal static string NarrowGlobRoot(string root, string? pattern)
    {
        if (string.IsNullOrWhiteSpace(pattern)) return root;
        var p = pattern.Replace('\\', '/').TrimStart('/');
        if (!p.Contains('/')) return root;
        var first = p.Split('/')[0];
        if (first.Length == 0 || first.Contains('*') || first.Contains('?') || first is "." or "..") return root;
        // 不可忽略目录（.git/.svn/.vs/.idea/.agent-tmp）照旧被剪枝：不能靠收窄把起点直接塞进去绕过剪枝。
        if (IgnoredDirNames.Contains(first)) return root;
        try
        {
            var candidate = Path.Combine(root, first);
            return Directory.Exists(candidate) ? candidate : root;
        }
        catch
        {
            return root;
        }
    }

    /// <summary>
    /// 遍历途中「确实遇到并整棵剪掉」的目录计数，用来决定零结果说明里点不点名某类目录。
    /// 迭代器方法不能带 out 参数，所以用一个可变计数器经回调累积。
    /// </summary>
    private sealed class SkipCounts
    {
        public int Deps;
        public int Build;

        public void Record(string prunedDirName)
        {
            if (DependencyDirNames.Contains(prunedDirName)) Deps++;
            else if (BuildOutputDirNames.Contains(prunedDirName)) Build++;
        }
    }


    /// <summary>grep 单文件大小上限：更大的文件通常是数据/日志，不是要搜的源码。</summary>
    private const long GrepMaxFileBytes = 2 * 1024 * 1024;

    /// <summary>
    /// 递归遍历文件，跳过 <see cref="IgnoredDirNames"/> 与符号链接（防目录环）。
    /// <paramref name="includeDependencies"/> 为真时只放行 <see cref="DependencyDirNames"/>
    /// （依赖缓存），构建产物仍然剪掉——找包时没有理由翻 bin/obj。
    /// <paramref name="includeBuildOutputs"/> 为真时放行 <see cref="BuildOutputDirNames"/>
    /// （目标已明确指向 bin/obj 等，见 <see cref="AllowsBuildOutputs"/>）。
    ///
    /// <paramref name="budget"/> 非空时按它计数并可能提前中止：目录与文件都算一个条目。
    /// 没有上限时一次 <c>grep(path=用户主目录)</c> 会真的走完 21 万个文件（实测 343 秒）。
    /// **注意**：枚举器在预算用尽后自然结束，调用方应检查 <see cref="ScanBudget.Stopped"/>
    /// 把「结果不全」写进返回值，否则模型会以为「搜遍了都没有」。
    /// </summary>
    private static IEnumerable<string> EnumerateFilesPruned(string root, bool includeDependencies = false,
        ScanBudget? budget = null, bool includeBuildOutputs = false, Action<string>? onPruned = null)
    {
        var stack = new Stack<string>();
        stack.Push(root);
        while (stack.Count > 0)
        {
            var dir = stack.Pop();
            if (budget is not null && !budget.TryTake())
                yield break;

            IEnumerable<string> files;
            try { files = Directory.EnumerateFiles(dir); }
            catch { continue; }
            foreach (var f in files)
            {
                if (budget is not null && !budget.TryTake())
                    yield break;
                yield return f;
            }

            IEnumerable<string> subs;
            try { subs = Directory.EnumerateDirectories(dir); }
            catch { continue; }
            foreach (var sub in subs)
            {
                if (budget is not null && !budget.TryTake())
                    yield break;
                var name = Path.GetFileName(sub);
                var allowedIgnored = (includeDependencies && DependencyDirNames.Contains(name))
                                     || (includeBuildOutputs && BuildOutputDirNames.Contains(name));
                if (IgnoredDirNames.Contains(name) && !allowedIgnored)
                {
                    onPruned?.Invoke(name);
                    continue;
                }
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
        return GetGlobRegex(p) is { } regex
            ? regex.IsMatch(target)
            : string.Equals(target, p, StringComparison.OrdinalIgnoreCase);
    }

    /// <summary>
    /// 通配符 → 正则的缓存。glob/grep 对每个候选文件都调一次 <see cref="GlobMatch"/>，
    /// 原先每次都重新拼正则串、再查 Regex 的静态缓存（只有 15 项，并发多模式时会互相挤掉）。
    /// 值为 null 表示该模式翻译出的正则无效，按字面比较。
    /// </summary>
    private static readonly ConcurrentDictionary<string, Regex?> GlobRegexCache = new(StringComparer.Ordinal);

    private const int GlobRegexCacheLimit = 256;

    private static Regex? GetGlobRegex(string pattern)
    {
        if (GlobRegexCache.TryGetValue(pattern, out var cached))
            return cached;
        if (GlobRegexCache.Count >= GlobRegexCacheLimit)
            GlobRegexCache.Clear();
        Regex? regex;
        try
        {
            regex = new Regex(GlobToRegex(pattern), RegexOptions.IgnoreCase | RegexOptions.CultureInvariant);
        }
        catch (ArgumentException)
        {
            regex = null;
        }
        return GlobRegexCache.GetOrAdd(pattern, regex);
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

    /// <summary>
    /// 字节层面的二进制探测：前 8KB 里**控制字节**（C0，不含 \t \n \r 与 DEL）的占比
    /// 达到 <see cref="BinaryControlRatioPercent"/> 才算二进制。
    ///
    /// 与 <see cref="LooksBinaryText"/> 用同一个阈值，依据是「高熵数据的控制字节占比有下界」：
    /// 压缩/加密/图像这类数据的字节近似均匀分布，落在 0x00~0x1F 的比例稳定在 29/256 ≈ 11.3%
    /// （本机实测 7z 11.6%、ZIP 12.6%、WIM 24%、EXE 52%、DLL 62%），而文本是 0%~3%。
    /// 这条界比「NUL 密度」宽得多——7z 的 NUL 只有 0.4%，按 NUL 判会把它当成文本；
    /// 反方向的误伤也很小：带 ANSI 颜色的日志每个转义序列约占 5 个字节、只贡献 1 个控制字节，
    /// 要到 10% 得每 3 个字符刷一次颜色，现实中不存在。
    /// </summary>
    private static bool LooksBinary(ReadOnlySpan<byte> bytes)
    {
        var n = Math.Min(bytes.Length, 8000);
        var control = 0;
        var nul = 0;
        for (var i = 0; i < n; i++)
        {
            var b = bytes[i];
            if (b < 0x20 ? b is not ((byte)'\t' or (byte)'\n' or (byte)'\r') : b == 0x7F)
                control++;
            if (b == 0)
                nul++;
        }
        // 短样本：比例没有统计意义，按旧口径「有控制字符即二进制」（见 LooksBinaryText 同一处说明）。
        if (n < BinaryMinSampleChars)
            return control > 0;
        // 实际数据是 UTF-16 且**没有 BOM**：ASCII 高位字节全是 00，控制字节占比天然接近 50%，
        // 按比例判必然误伤。无 BOM 嗅探比比例更准，这里是它在字节层的前置判定。
        if (nul * 100 / n >= 10 && TryDetectUtf16NoBom(bytes[..n], out _))
            return false;
        return control * 100.0 / n >= BinaryControlRatioPercent;
    }

    /// <summary>
    /// 「这个工具处理不了」用的二进制判定：控制字节成片（占比 ≥<see cref="BinaryControlRatioPercent"/>，短样本按「有即二进制」），
    /// 且<see cref="DecodeWithEncoding"/> 也还原不成文本。
    /// 控制字节成片却仍是文本的有两种，都必须放过，否则 edit_file / append_file 会被无理由拒绝：
    ///   ① 带 BOM 的 UTF-16/UTF-32（<c>Encoding.Unicode</c> 写出来的文件，短文本可能只有 1 个 NUL，
    ///      靠 NUL 计数嗅探不出来，只能认 BOM）——AppendFile 的「保编码」用例就是这种；
    ///   ② 无 BOM 的 UTF-16（onnxruntime 的 C++ 日志，<see cref="TryDetectUtf16NoBom"/>）。
    /// read_file 判的是解码后的文本（<see cref="LooksBinaryText"/>），这里与它同口径。
    /// </summary>
    internal static bool IsBinaryBytes(ReadOnlySpan<byte> bytes)
    {
        if (!LooksBinary(bytes))
            return false;
        if (HasUnicodeBom(bytes))
            return false;
        return !TryDetectUtf16NoBom(bytes, out _);
    }

    /// <summary>UTF-16/UTF-32 的字节序标记（<see cref="DecodeWithEncoding"/> 据此选编码）。</summary>
    private static bool HasUnicodeBom(ReadOnlySpan<byte> bytes)
        => (bytes.Length >= 2 && ((bytes[0] == 0xFF && bytes[1] == 0xFE) || (bytes[0] == 0xFE && bytes[1] == 0xFF)))
        || (bytes.Length >= 4 && ((bytes[0] == 0x00 && bytes[1] == 0x00 && bytes[2] == 0xFE && bytes[3] == 0xFF)
                               || (bytes[0] == 0xFF && bytes[1] == 0xFE && bytes[2] == 0x00 && bytes[3] == 0x00)));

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

    /// <summary>
    /// 路径确实不存在（纯函数）：带上解析后的绝对路径，便于核对相对路径基准。
    ///
    /// 首行固定以 <c>路径不存在: </c> 开头——<see cref="ToolFailure"/> 靠这个前缀判失败、
    /// E2E 也直接断言该前缀在最前面，因此相近名提示只能**追加在尾部**（与
    /// <c>GrepLowYieldHint</c> 同一套做法），绝不能在前面加字。
    ///
    /// 为什么要提相近名：实测会话 20261108-193709 把仓库里的 <c>Entites</c> 写成了
    /// <c>Entities</c>，从第 4 步到第 8 步（约 14 秒、5 次往返）全花在换 glob 通配上盲猜，
    /// 因为原文案只回了「路径不存在 + 解析后的绝对路径」，模型拿不到任何拼写线索。
    /// </summary>
    internal static string PathMissingMessage(string path, string full, IReadOnlyList<string>? siblings = null,
        string? tempRoot = null)
    {
        var message = $"路径不存在: {path}（解析为 {full}）。相对路径以基础目录为基准。";

        var near = FindNearMissNames(path, siblings);
        if (near.Count > 0)
            message += "\n\n提示: 同目录下相近名称: " + string.Join("、", near)
                + "。多半是名字拼错（大小写差异 / 复数与单数 / 相邻字母颠倒），"
                + "请核对后用正确名称重试，或先 list_files 看一眼目录内容。";

        // 临时目录里的文件**是真的没了**，不是名字拼错：程序启动与退出都会清空整个目录
        // （<see cref="TempDirCleanup"/>）。实测会话 20261203-085848：重启后模型回头读
        // 上轮写在 .agent-tmp 的成品，只拿到「路径不存在」+ 相近名提示，于是开始换写法重试；
        // 它需要知道的是「这个目录不保存东西，要重新生成并写到项目根」。
        // 追加在尾部：首行「路径不存在: 」是 ToolFailure 的前缀判据，不能动。
        // siblings 传进 TempClearedNote：目录里还有文件（本次运行生成的）时不能再说「文件被清空了」——
        // 会话 20261217-171859 模型猜的文件名少了参数后缀（zl_p2_top.jpg vs zl_p2_top_0_0_2124_800.jpg），
        // 拿到「之前写在那里的文件已经不在了」会更糊涂。
        return message + TempClearedNote(full, tempRoot, siblings);
    }

    /// <summary>
    /// 解析后路径落在临时脚本目录时返回一段说明，否则返回空串（纯函数）。
    /// 两种口径：
    /// <list type="bullet">
    ///   <item>同目录<b>还有文件</b>（<paramref name="siblings"/> 非空，本次运行生成）→ 文件没被清，
    ///         多半是名字没对上：列同词干前缀的文件（脚本生成的文件名常带参数后缀），先 list_files 核对。</item>
    ///   <item>没有文件（目录空 / 不存在）→ 临时目录在启动与退出时都会被清空，
    ///         「不存在」不是拼错，而是程序删的——换名字重试永远不会成功，需要就重新生成并写到项目根。</item>
    /// </list>
    /// </summary>
    internal static string TempClearedNote(string full, string? tempRoot, IReadOnlyList<string>? siblings = null,
        bool isDirectory = false)
    {
        if (!IsUnderRoot(full, tempRoot)) return "";

        if (siblings is { Count: > 0 } && !isDirectory)
        {
            var prefixed = FindPrefixedNames(full, siblings);
            var hint = prefixed.Count > 0
                ? "同目录下名字相近的文件: " + string.Join("、", prefixed) + "。"
                : "";
            return "\n\n提示: 这个路径在**临时脚本目录**里，该目录当前还有文件——"
                   + hint + "脚本生成的文件名常带参数后缀，先 list_files 或 glob 核对真实文件名再调用。"
                   + "若清单里就是没有你要的文件，那是程序重启时清空了临时目录（启动与退出都会清空），"
                   + "需要它就重新生成，并且成品要写到项目根目录（临时目录只放中间脚本）。";
        }

        // 目录本身（临时目录根）还不存在：从没建过，不能说是「被清空」。
        if (isDirectory && tempRoot is not null
            && string.Equals(full.Replace('\\', '/').TrimEnd('/'),
                Path.GetFullPath(tempRoot).Replace('\\', '/').TrimEnd('/'), StringComparison.OrdinalIgnoreCase))
            return "\n\n提示: 临时脚本目录还没有创建（第一次往里面写文件时会自动建）。"
                   + "注意该目录在程序启动与退出时会自动清空，成品要写到项目根目录（临时目录只放中间脚本）。";

        return "\n\n提示: 这个路径在**临时脚本目录**里——程序启动与退出时会自动清空该目录，"
               + "之前写在那里的文件已经不在了。需要它就重新生成，并且成品要写到项目根目录（临时目录只放中间脚本）。";
    }

    /// <summary>
    /// 按「去扩展名的词干前缀」找同目录文件（纯函数）：脚本生成的文件常把参数拼在原名后
    /// （<c>zl_p2_top.jpg</c> → <c>zl_p2_top_0_0_2124_800.jpg</c>），编辑距离远超
    /// <see cref="FindNearMissNames"/> 的阈值 2，靠它识别不出来。
    /// 判定：两个词干互为前缀（忽略大小写），且较长一方的下一字符是分隔符 <c>_ - .</c> 或结尾；
    /// 词干短于 3 个字符不参与（避免 <c>a.png</c> 匹配满目录）。最多列 <see cref="MaxNearMissNames"/> 个。
    /// </summary>
    internal static IReadOnlyList<string> FindPrefixedNames(string path, IReadOnlyList<string>? siblings)
    {
        if (siblings is null || siblings.Count == 0)
            return Array.Empty<string>();

        var name = LeafName(path);
        var dot = name.LastIndexOf('.');
        var stem = dot > 0 ? name[..dot] : name;
        if (stem.Length < 3)
            return Array.Empty<string>();

        var hits = new List<string>();
        foreach (var entry in siblings)
        {
            var candidate = LeafName(entry);
            if (candidate.Length == 0 || candidate.Length > 120) continue;
            if (string.Equals(candidate, name, StringComparison.OrdinalIgnoreCase)) continue;
            var cdot = candidate.LastIndexOf('.');
            var cstem = cdot > 0 ? candidate[..cdot] : candidate;
            if (cstem.Length < stem.Length) continue;
            if (!cstem.StartsWith(stem, StringComparison.OrdinalIgnoreCase)) continue;
            if (cstem.Length == stem.Length) continue;
            var next = cstem[stem.Length];
            if (next is not ('_' or '-' or '.')) continue;
            hits.Add(candidate);
        }

        return hits
            .OrderBy(h => h, StringComparer.OrdinalIgnoreCase)
            .Distinct(StringComparer.OrdinalIgnoreCase)
            .Take(MaxNearMissNames)
            .ToList();
    }

    /// <summary>path 是否等于 root 或位于其下；root 为空时恒为 false（纯函数）。</summary>
    private static bool IsUnderRoot(string path, string? root)
    {
        if (string.IsNullOrWhiteSpace(root)) return false;
        if (string.Equals(path, root, StringComparison.OrdinalIgnoreCase)) return true;
        var prefix = root.EndsWith(Path.DirectorySeparatorChar) ? root : root + Path.DirectorySeparatorChar;
        return path.StartsWith(prefix, StringComparison.OrdinalIgnoreCase);
    }

    /// <summary>相近名最多列几个：再多就是噪音，模型也读不完。</summary>
    private const int MaxNearMissNames = 5;

    /// <summary>
    /// 在给出的一组同目录条目名里，找出与目标叶子名相近的几个（纯函数，不访问磁盘）。
    /// 判定：忽略大小写后完全相同（只是大小写写错）或编辑距离 ≤ 2。
    /// 例如 <c>Entities</c> 会命中 <c>Entites</c>（少一个 i，距离 1）。
    /// </summary>
    internal static IReadOnlyList<string> FindNearMissNames(string path, IReadOnlyList<string>? siblings)
    {
        if (siblings is null || siblings.Count == 0)
            return Array.Empty<string>();

        var name = LeafName(path);
        if (name.Length == 0)
            return Array.Empty<string>();

        var hits = new List<(string Name, int Distance)>();
        foreach (var entry in siblings)
        {
            var candidate = LeafName(entry);
            if (candidate.Length == 0 || candidate.Length > 80)
                continue;

            var distance = EditDistance(name, candidate);
            var sameIgnoringCase = distance == 0;
            if (!sameIgnoringCase && (distance > 2 || candidate.Length < 3))
                continue;

            hits.Add((candidate, distance));
        }

        return hits
            .OrderBy(h => h.Distance)
            .ThenBy(h => h.Name, StringComparer.OrdinalIgnoreCase)
            .Select(h => h.Name)
            .Distinct(StringComparer.OrdinalIgnoreCase)
            .Take(MaxNearMissNames)
            .ToList();
    }

    /// <summary>取路径的最后一段（去掉尾部分隔符），失败时退回原文（纯函数）。</summary>
    private static string LeafName(string? value)
    {
        var text = (value ?? "").Trim().TrimEnd('/', '\\');
        if (text.Length == 0) return "";
        try
        {
            var leaf = Path.GetFileName(text);
            return string.IsNullOrEmpty(leaf) ? text : leaf;
        }
        catch
        {
            return text;
        }
    }

    /// <summary>
    /// 编辑距离（Levenshtein，纯函数，大小写不敏感）。文件名都很短，直接算满即可，
    /// 不做剪枝——这条路径只在「路径不存在」时走一次，不值得为几微秒引入剪枝 bug。
    /// </summary>
    private static int EditDistance(string a, string b)
    {
        if (a.Length == 0) return b.Length;
        if (b.Length == 0) return a.Length;

        var prev = new int[b.Length + 1];
        var cur = new int[b.Length + 1];
        for (var j = 0; j <= b.Length; j++)
            prev[j] = j;

        for (var i = 1; i <= a.Length; i++)
        {
            cur[0] = i;
            for (var j = 1; j <= b.Length; j++)
            {
                var cost = char.ToLowerInvariant(a[i - 1]) == char.ToLowerInvariant(b[j - 1]) ? 0 : 1;
                cur[j] = Math.Min(Math.Min(cur[j - 1] + 1, prev[j] + 1), prev[j - 1] + cost);
            }
            (prev, cur) = (cur, prev);
        }

        return prev[b.Length];
    }

    /// <summary>
    /// 安全列出一个路径的父目录下的全部条目名（目录 + 文件），供上面那条相近名提示使用。
    /// 目录不存在 / 无权限 / 任何 IO 异常一律返回空列表，绝不抛出——这条路径本来就在报错，
    /// 「帮忙找相近名」不能再把真正的错误盖掉（同文件已有 UnauthorizedAccessException 先例）。
    /// </summary>
    internal static IReadOnlyList<string> ListSiblingNames(string full)
    {
        try
        {
            var parent = Path.GetDirectoryName(full);
            if (string.IsNullOrEmpty(parent) || !Directory.Exists(parent))
                return Array.Empty<string>();

            var names = new List<string>();
            foreach (var dir in Directory.GetDirectories(parent))
                names.Add(Path.GetFileName(dir));
            foreach (var file in Directory.GetFiles(parent))
                names.Add(Path.GetFileName(file));
            return names;
        }
        catch
        {
            return Array.Empty<string>();
        }
    }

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
            : PathMissingMessage(path, full, ListSiblingNames(full), _tempRoot);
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
        return (false, "", null, PathMissingMessage(path, full, ListSiblingNames(full), _tempRoot));
    }

    /// <summary>
    /// grep 低产出时追加的方向性建议（纯函数，供插件与离线测试共用）。
    ///
    /// 为什么需要：真实会话里同一个词被 grep 了 5 次、换了 11 种近似写法，每次都只得到
    /// 少量命中，步数与上下文全耗在「换关键词」上。命中很少时正确的动作不是继续换词，
    /// 而是换工具——想看结构用 file_outline，想按名字找文件用 glob。
    /// 只追加在结果尾部、不改首行，`未找到匹配` 仍按「正常完成」判定（不是失败）。
    /// </summary>
    internal static string GrepLowYieldHint(int matches)
        => matches == 0
            ? "\n\n提示: 换关键词反复 grep 通常还是搜不到。确认某个定义在哪，改用 file_outline（看结构）"
              + "或 glob（按文件名找）；确认名字拼写时先搜更短的核心词（类型名/参数名），不要搜整句。"
            : "\n\n提示: 命中这么少时继续换词收益很低。改用 file_outline 看目标文件结构，"
              + "或直接读命中文件的相关片段确认。";

    /// <summary>本回合内连续多少次低产出 grep 后升级为熔断提示。</summary>
    private const int GrepLowYieldStreakLimit = 3;

    /// <summary>
    /// 搜索目标是**日志/构建输出**：<c>.log</c> 文件，或位于 <c>.agent-tmp</c> 下的文件。
    ///
    /// 会话 20261202-095642 第 48 步：模型在 <c>.agent-tmp/build-….log</c> 里搜 <c>error TS</c> 零命中，
    /// 拿到的是「换工具：file_outline / glob」——日志里没有「定义」，这两个工具完全帮不上忙；
    /// 正确动作是照日志自己的词（<c> - error </c>、<c>Found </c>）搜或按行号读。纯函数，供 E2E 断言。
    /// </summary>
    internal static bool LooksLikeLogTarget(string? path)
    {
        if (string.IsNullOrWhiteSpace(path)) return false;
        var normalized = path.Replace('\\', '/');
        return normalized.EndsWith(".log", StringComparison.OrdinalIgnoreCase)
            || normalized.Contains("/.agent-tmp/", StringComparison.OrdinalIgnoreCase)
            || normalized.StartsWith(".agent-tmp/", StringComparison.OrdinalIgnoreCase);
    }

    /// <summary>
    /// 日志文件专用低产出提示：指向「照日志自己的词搜 / 按行号读」，并给出程序已经数出来的
    /// 「该文件里 error 行数」——不让模型靠猜「是不是关键词不对」。
    /// </summary>
    internal static string GrepLowYieldHintForLog(int matches, int errorLines)
    {
        var counted = errorLines > 0
            ? $"本文件有 {errorLines} 行含 error/错误——直接搜 error（不要加 TS 等后缀），或按这些行号 read_file。"
            : "本文件里没有含 error/错误 的行——它可能不是失败输出，先 read_file 看前后文。";
        var body = matches == 0
            ? $"这是日志文件，不是源码：file_outline / glob 对它没有意义。{counted}"
            : $"这是日志文件，命中少不代表搜错——{counted}先按行号 read_file 看上下文，不要为日志换关键词。";
        return "\n\n提示: " + body;
    }

    /// <summary>统计一段输出里含 error / 错误 的行数（口径与 <see cref="BuildPlugin.CountErrorLines"/> 同一份）。</summary>
    internal static int CountErrorLines(string? text) => BuildPlugin.CountErrorLines(text);

    private readonly object _grepStatsLock = new();

    /// <summary>本回合已经搜过的「完整调用签名」→ 当时文件改动编号（有写操作后允许重搜）。</summary>
    private readonly Dictionary<string, int> _grepPatternsThisTurn = new(StringComparer.OrdinalIgnoreCase);

    /// <summary>本回合连续低产出（命中 &lt; 3）的 grep 次数；出现一次正常产出即清零。</summary>
    private int _grepLowYieldStreak;

    /// <summary>每轮开头重置 grep 统计（回合内有效，避免跨轮误伤）。</summary>
    internal void ResetGrepStats()
    {
        lock (_grepStatsLock)
        {
            _grepPatternsThisTurn.Clear();
            _grepLowYieldStreak = 0;
        }
    }

    /// <summary>
    /// 同一「完整调用签名」在本回合已经搜过、且此后没有任何文件改动 → 返回跳过说明；否则 null。
    /// 有写操作后允许重搜（改完代码再确认一遍是正常流程）。
    ///
    /// 签名必须覆盖**所有会改变结果的参数**（模式、范围、大小写、输出模式、上下文行数、上限）：
    /// 早先只取「模式 + path + glob」，于是 `grep("Foo")` 与 `grep("foo", ignoreCase:false)`、
    /// 以及同一模式的 content / files / count 三种输出被当成同一次搜索，后两次直接返回
    /// 「已搜索过」的说明——用户要的是同一模式的不同视图，不是重复搜索。
    /// </summary>
    private string? TryGetDuplicateGrepNotice(
        string pattern, string? path, string glob, bool ignoreCase, string mode, int ctx, int maxResults)
    {
        var key = $"{pattern.Trim()}\u0001{path?.Trim()}\u0001{glob.Trim()}"
                + $"\u0001{(ignoreCase ? 1 : 0)}\u0001{mode}\u0001{ctx}\u0001{maxResults}";
        var lastChange = _journal?.LastId ?? 0;
        lock (_grepStatsLock)
        {
            if (_grepPatternsThisTurn.TryGetValue(key, out var atChange) && atChange == lastChange)
                return $"该模式本回合已搜索过: {pattern.Trim()}\n"
                     + "重复同样的搜索不会得到新结果，本次未执行。换角度：用 file_outline 看结构、"
                     + "用 glob 按文件名找，或缩小 path/glob 只搜相关文件。";
            _grepPatternsThisTurn[key] = lastChange;
        }
        return null;
    }

    /// <summary>
    /// 记录一次搜索结果并给出尾部提示：连续低产出达到阈值时升级为「熔断」文案
    ///（明确要求换工具，而不是继续换关键词）。
    /// </summary>
    private string RecordGrepOutcome(int matches, string? targetPath = null, int errorLines = 0)
    {
        int streak;
        lock (_grepStatsLock)
        {
            _grepLowYieldStreak = matches < 3 ? _grepLowYieldStreak + 1 : 0;
            streak = _grepLowYieldStreak;
        }
        if (matches >= 3) return "";

        // 日志/构建输出：源码工具（file_outline / glob）对它没有意义，提示按日志的口径给
        if (LooksLikeLogTarget(targetPath))
            return streak < GrepLowYieldStreakLimit
                ? GrepLowYieldHintForLog(matches, errorLines)
                : "\n\n提示: 本回合已连续 " + streak + " 次 grep 低产出，但目标是日志文件——"
                  + "问题多半不在关键词：搜 error（不加 TS 等后缀）或按行号 read_file 看上下文；"
                  + "日志里没有「定义」，file_outline / glob 帮不上忙。"
                  + (errorLines > 0 ? $"（程序统计：本文件有 {errorLines} 行含 error/错误）" : "");

        if (streak < GrepLowYieldStreakLimit) return GrepLowYieldHint(matches);
        return $"\n\n提示: 本回合已连续 {streak} 次 grep 低产出，继续换关键词基本不会命中。"
             + "停止换词：确认定义位置改看 file_outline，按文件名找用 glob，"
             + "确认某处代码就直接 read_file 相关片段（先用 file_outline 拿行号）。";
    }

    /// <summary>
    /// 日志目标低产出时，程序自己数出「该文件有多少行含 error/错误」——把「是不是关键词不对」
    /// 这个猜测变成确定的事实。只在单文件、且文件不超过 grep 上限时做，失败就当 0。
    /// </summary>
    private int CountErrorLinesInFile(string? file)
    {
        if (file is null) return 0;
        try
        {
            var info = new FileInfo(file);
            if (!info.Exists || info.Length > GrepMaxFileBytes) return 0;
            var bytes = ReadAllBytesShared(file);
            if (LooksBinary(bytes)) return 0;
            return CountErrorLines(DecodeWithEncoding(bytes).Text);
        }
        catch
        {
            return 0;
        }
    }

    /// <summary>
    /// 在文件中按正则搜索内容，返回「文件:行号: 内容」。
    /// 这是定位代码/配置的第一手段——比逐个 read_file 翻看快得多，也不浪费上下文。
    /// 默认递归、跳过构建产物与依赖目录、忽略大小写、跳过二进制与超大文件。
    /// </summary>
    [Tool("grep")]
    [ToolContract("按正则搜索文件内容",
        "定位某个标识符/字段/字符串在哪些文件里出现时，先用 grep（可加 glob 限定类型），不要逐个 read_file 翻；只想看哪些文件命中就设 outputMode=files。",
        "path 也可以直接指向单个文件——只想在某个文件里找内容时传它，不要再为此改用 read_file 逐行翻。",
        "glob 按相对基础目录的路径匹配；传了 path 目录时，相对该目录的写法也同样认。",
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
        => GrepCore(pattern, path, glob, maxResults, ignoreCase, outputMode, context, budgetOverride: null);

    /// <summary>
    /// E2E 专用：用极小的扫描预算走一遍完整 grep，验证「中止」这条路径的文案。
    /// 默认预算要真造五万个文件才触发，测试里换成几十个条目就能覆盖。
    /// </summary>
    internal string GrepWithBudget(string pattern, int budgetEntries, string? path = null)
        => GrepCore(pattern, path, "*", 200, ignoreCase: true, outputMode: "content", context: 0,
            budgetOverride: new ScanBudget(budgetEntries, maxMilliseconds: 300_000));

    private string GrepCore(string pattern, string? path, string glob, int maxResults, bool ignoreCase,
        string outputMode, int context, ScanBudget? budgetOverride)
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

        // 同一模式 + 同一范围 + 同一输出形态在本回合已经搜过、且之后没有任何文件改动 → 不再重复执行。
        // （只想确认「刚才那次搜索的结果」时，重复跑一遍纯属烧上下文；但换输出模式/大小写属于新查询。）
        // 放在正则编译之后：写错的正则不该被记成「已搜索过」，否则模型第二次试同样的错会收到
        // 去重提示而不是「正则无效」，反而更找不到问题在哪。
        if (TryGetDuplicateGrepNotice(pattern, path, glob, ignoreCase, mode, ctx, maxResults) is { } duplicate)
            return duplicate;

        var limit = Math.Clamp(maxResults, 1, 2000);
        var searched = 0;
        var skippedBinary = 0;
        var skippedBig = 0;
        var truncated = false;
        var matchedFiles = new List<(string Rel, int Count)>();
        var content = new StringBuilder();
        var matchCount = 0;
        var lines = new List<(int Start, int Length)>();
        var lineMatches = new List<int>();
        // 单文件模式是用户点名的那一个文件，遍历量恒为 1，不必为了它记账。
        var budget = singleFile is null ? budgetOverride ?? new ScanBudget() : null;

        // 与 glob 同一条口径：path 或 glob 已经指进依赖目录时不该再剪枝，否则
        // grep(pattern, path="node_modules/pkg") 会静默返回 0，模型只能以为代码不存在。
        // 构建产物同理：glob 写出 bin/** 或 path 落在 bin 里时放行（会话 20261224-114818）。
        var withDeps = !ShouldPruneIgnoredDirs(pattern: glob, path: path);
        var withBuild = AllowsBuildOutputs(glob, path);
        var skipCounts = new SkipCounts();
        IEnumerable<string> candidates = singleFile is not null
            ? [singleFile]
            : EnumerateFilesPruned(target.Root, withDeps, budget, withBuild, skipCounts.Record);
        foreach (var file in candidates)
        {
            // 统一用 / 作为分隔符（与模型给出的模式一致，也不受 Windows \ 转义困扰）
            var rel = Path.GetRelativePath(_basePath, file).Replace('\\', '/');
            if (singleFile is null && !GlobMatchesUnderPath(glob, rel, file, target.Root, path))
                continue;

            string text;
            try
            {
                var size = new FileInfo(file).Length;
                if (size > GrepMaxFileBytes)
                {
                    // 单文件是用户/模型明确点名的目标：跳过只会得到「未找到匹配」这种误导性结论。
                    // 建议要分二进制/文本——超限的二进制多半是压缩包/可执行文件，叫它 read_file 分段
                    // 只会再撞一次「按文本读取只会得到乱码」，白白多一轮。只读文件头 8KB 判断，不整份读。
                    if (singleFile is not null)
                        return $"{rel} 过大（{FormatSize(size)}），超过 grep 单文件上限 2MB；"
                            + (ImageInput.IsSupportedImage(file)
                                ? $"它是图片——要看画面请用 view_image(path=\"{rel}\")。"
                                : IsBinaryTarget(file)
                                    ? "它是二进制文件，grep 与 read_file 都不适用——找明文请用 strings(path=…)，用 offset/length 圈窗口扫。"
                                    : "请用 read_file 分段读取。");
                    skippedBig++;
                    continue;
                }
                var bytes = ReadAllBytesShared(file);
                if (LooksBinary(bytes))
                {
                    if (singleFile is not null)
                    {
                        if (ImageInput.IsSupportedImage(file))
                            return $"{rel} 是图片，无法用 grep 搜索；要看画面请用 view_image(path=\"{rel}\")。";
                        return $"{rel} 是二进制文件，无法用 grep 搜索；找里面的明文请用 strings(path=…)，用 offset/length 圈窗口扫。";
                    }
                    skippedBinary++;
                    continue;
                }
                text = DecodeWithEncoding(bytes).Text;
            }
            catch
            {
                continue; // 无权限/被占用：跳过该文件，不影响整体搜索
            }

            // 解出来仍然像二进制（UTF-8/GBK 都能解、但控制字符成片）：与字节层同一个口径再判一次。
            if (LooksBinaryText(text))
            {
                skippedBinary++;
                continue;
            }

            searched++;
            // 按行区间在 span 上匹配，不再 Split 成整篇的行字符串数组：绝大多数文件一处都不命中，
            // 原写法每个文件都要分配「行数」个字符串。只有输出用到的行才会真正截出字符串。
            if (text.Contains('\r'))
                text = text.Replace("\r\n", "\n").Replace('\r', '\n');
            SplitLineRanges(text, lines);
            lineMatches.Clear();
            for (var i = 0; i < lines.Count; i++)
            {
                bool matched;
                try { matched = rx.IsMatch(text.AsSpan(lines[i].Start, lines[i].Length)); }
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
                var to = Math.Min(lines.Count - 1, ln + ctx);
                if (lastEmitted >= 0 && from > lastEmitted + 1)
                    content.AppendLine("--");   // 与上一组不连续（grep -C 风格）
                for (var j = from; j <= to; j++)
                {
                    if (j <= lastEmitted)
                        continue;
                    var line = text.AsSpan(lines[j].Start, lines[j].Length).Trim().ToString();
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

        // 零结果且搜的是整个基础目录时，补一句「哪些目录没参与搜索」——与 glob 的 note 同一口径，
        // 且只点名本次**真正遇到并跳过**的那一类（与 GlobNoMatchNote 同理：树里根本没有
        // node_modules 时再叫模型传 includeDependencies 只会让它白跑一次，会话 20261226-151148 T4）。
        // 只在 path 省略时给：模型明确指了 src/ 还没搜到，那就与依赖目录无关，多说一句只是噪音。
        var countNote = string.IsNullOrWhiteSpace(path)
            ? GrepSkippedDirNote(depsSkipped: !withDeps && skipCounts.Deps > 0,
                buildOutputsSkipped: !withBuild && skipCounts.Build > 0)
            : "";

        // 被跳过的文件必须**说出来**，否则「已搜索 0 个文件」只能被读成「这里没有文件」——
        // 会话 20261128-091837 第 15 步正是这样：模型以为自己写出的 cn_strings.txt 没落地，
        // 只好把同一个脚本再写一遍。真实原因是那份文本混进了 U+0000，被当时的二进制判定整份跳过。
        var skipNote = new StringBuilder();
        if (skippedBinary > 0 || skippedBig > 0)
        {
            var parts = new List<string>();
            if (skippedBinary > 0) parts.Add($"{skippedBinary} 个二进制文件");
            if (skippedBig > 0) parts.Add($"{skippedBig} 个超过 {FormatSize(GrepMaxFileBytes)} 的文件");
            skipNote.Append($"\n（另有 {string.Join("、", parts)}未参与搜索）");
        }

        // 扫描被预算中止：结果**不完整**。不明说的话，模型会把它读成「搜遍了都没有」，
        // 于是换个关键词再来一次——而每一次都要再付一次上限（实测会话 20261116-122802
        // 里那一次无界 grep 花了 343 秒，返回的 200 条还全是 Notepad++ 备份）。
        var scanNote = budget is { Stopped: true } stoppedBudget
            ? $"\n⚠ 扫描已中止：{stoppedBudget.Describe()}，上面的结果**不完整**。\n" + ScanAbortAdvice
            : "";

        // 模式太短时的子串误命中：`grep "rea"` 命中的 58 条里，大部分是
        // `cacheRe**a**dInputTokens` / `reactVulnerabilityCache`——看着像「查到了」，实际零信息。
        var noiseNote = mode == "files" ? "" : ShortPatternNoise(pattern, matchCount);

        if (mode == "files")
        {
            if (matchedFiles.Count == 0)
                return $"未找到匹配: {pattern}（已搜索 {searched} 个文件）{countNote}{skipNote}" + scanNote + RecordGrepOutcome(0, singleFile, singleFile is null ? 0 : CountErrorLinesInFile(singleFile));
            var head = truncated
                ? $"共 {matchedFiles.Count} 个文件命中（已达上限 {limit}，结果被截断；搜索 {searched} 个文件）："
                : $"共 {matchedFiles.Count} 个文件命中（搜索 {searched} 个文件）：";
            return head + "\n" + string.Join("\n", matchedFiles.Select(f => f.Rel)) + scanNote + skipNote;
        }

        if (mode == "count")
        {
            if (matchedFiles.Count == 0)
                return $"未找到匹配: {pattern}（已搜索 {searched} 个文件）{countNote}{skipNote}" + scanNote + RecordGrepOutcome(0, singleFile, singleFile is null ? 0 : CountErrorLinesInFile(singleFile));
            var head = truncated
                ? $"共 {matchCount} 处匹配，涉及 {matchedFiles.Count} 个文件（已达上限 {limit}，结果被截断；搜索 {searched} 个文件）："
                : $"共 {matchCount} 处匹配，涉及 {matchedFiles.Count} 个文件（搜索 {searched} 个文件）：";
            return head + "\n" + string.Join("\n", matchedFiles.Select(f => $"{f.Rel}: {f.Count} 处")) + scanNote + skipNote + noiseNote;
        }

        if (matchCount == 0)
            return $"未找到匹配: {pattern}（已搜索 {searched} 个文件）{countNote}{skipNote}" + scanNote + RecordGrepOutcome(0, singleFile, singleFile is null ? 0 : CountErrorLinesInFile(singleFile));

        var contentHead = truncated
            ? $"共 {matchCount} 条匹配（已达上限 {limit}，结果被截断；搜索 {searched} 个文件）："
            : $"共 {matchCount} 条匹配（搜索 {searched} 个文件）：";
        // 命中很少（1~2 条）时继续换词收益极低，尾部给一次换工具的提示；
        // 本回合连续多次低产出则升级为熔断文案（只换词不再有用）。
        var tail = RecordGrepOutcome(matchCount, singleFile, singleFile is null ? 0 : CountErrorLinesInFile(singleFile));
        return contentHead + "\n" + content.ToString().TrimEnd() + scanNote + skipNote + noiseNote + tail;
    }

    /// <summary>
    /// 扫描被预算中止时给出的下一步（grep / glob 共用一段，避免两处文案漂移）。
    ///
    /// 核心信息是「别在原地重来」：同样的 path 再跑一次会再撞一次上限，只是把 343 秒再花一遍。
    /// 正确动作是**先收窄范围**——这正是模型在这次事故里始终没做的一步。
    /// </summary>
    internal const string ScanAbortAdvice =
        "下一步不要再对同一个 path 重跑（会再撞一次同样的上限）："
        + "① 把 path 收窄到具体目录，或用 glob 限定文件类型；"
        + "② 按名字找文件用 glob(pattern=\"**/名字\")，比全盘 grep 快几个数量级；"
        + "③ 要找「某个包装在哪」先看系统提示【本机工具链】的缓存位置，或直接 `npx -y 包名@latest --help` 试跑一次——"
        + "在磁盘上找它是最慢的一条路。";

    /// <summary>短模式判定：纯字面量、长度不超过这个值才算「太短」。</summary>
    internal const int ShortPatternMaxLiteral = 3;

    /// <summary>命中达到这么多条时，短模式的子串误命中才值得提醒。</summary>
    internal const int ShortPatternNoiseMinMatches = 50;

    /// <summary>
    /// 模式太短导致大量子串误命中时，返回一句提醒；否则空串。纯函数，供 E2E 直接断言。
    ///
    /// 实测会话 20261116-122802：<c>grep("rea", path="C:\Users\<用户名>")</c> 命中 58 条，
    /// 逐条看下去是 <c>cacheReadInputTokens</c>、<c>reactVulnerabilityCache</c> 这类子串，
    /// 与「rea-agents 在哪」毫无关系，但结果看起来是「查到了东西」，模型于是继续在这条路上
    /// 换输出模式而不是换做法。
    ///
    /// **只对纯字面量提醒**：模式里带正则元字符（<c>\b</c>、<c>^</c>、<c>.*</c>）说明模型已经
    /// 在做精确匹配了，再说「加边界」就是废话。
    /// </summary>
    internal static string ShortPatternNoise(string? pattern, int matches)
    {
        var p = (pattern ?? "").Trim();
        if (p.Length is 0 or > ShortPatternMaxLiteral) return "";
        if (matches < ShortPatternNoiseMinMatches) return "";
        foreach (var c in p)
            if (!char.IsLetterOrDigit(c) && c != '_' && c != '-')
                return "";   // 含正则元字符：已经是精确匹配，不必提醒
        return $"\n\n提示: 模式「{p}」只有 {p.Length} 个字符，命中 {matches} 条里多数是其它单词的子串"
             + "（如 cacheReadInputTokens、reactVulnerabilityCache 里的那一段），看着像结果其实是噪声。"
             + "换成更长的特征词（完整标识符、包名、错误码），或加词边界与后缀"
             + $"（正则 `\\b{p}\\b`、`{p}-`、`{p}.`）再搜一次；不要在同一范围里换输出模式重跑。";
    }

    /// <summary>
    /// 按 '\n' 切出各行的 (起点, 长度)，结果写入 <paramref name="ranges"/>（先清空）。
    /// 与 <c>text.Split('\n')</c> 一一对应（含末尾换行后的空行），供 grep 在 span 上逐行匹配。纯函数，供测试。
    /// </summary>
    internal static void SplitLineRanges(string text, List<(int Start, int Length)> ranges)
    {
        ranges.Clear();
        var start = 0;
        int nl;
        while ((nl = text.IndexOf('\n', start)) >= 0)
        {
            ranges.Add((start, nl - start));
            start = nl + 1;
        }
        ranges.Add((start, text.Length - start));
    }

    /// <summary>
    /// 按通配符查找文件路径。按名字找文件时用它，而不是用 list_files 逐层翻目录。
    /// </summary>
    [Tool("glob")]
    [ToolContract("按通配符查找文件",
        "按名字找文件用 glob（如 **/*.csproj），不要用 list_files 逐层翻目录。",
        "只需确认某个已知文件是否符合命名时，path 可以直接传那个文件，不必扫描整个目录。",
        "默认跳过 node_modules / .nuget / site-packages 等依赖目录；要找依赖包里的文件（如 **/rea-agents/package.json）必须传 includeDependencies=true，或把 path 指到那个依赖目录。",
        "pattern 按相对基础目录的路径匹配；传了 path 目录时，相对该目录的写法（如 path=\"App\"、pattern=\"bin/**/*.exe\"）也同样认。",
        Quiet = true,
        Parallel = true)]
    [Description("按通配符查找文件路径，返回相对路径列表。支持 **（任意层目录）、*（文件名片段）、?（单个字符），如 **/*.csproj、src/**/*.ts。path 可以指向目录（递归查找）或单个文件（只判断它是否匹配）。按名字找文件时用它，不要用 list_files 逐层翻目录。默认跳过 node_modules、.nuget、site-packages 等依赖目录以控制耗时；要连依赖目录一起搜（找某个包的入口/清单）时传 includeDependencies=true。")]
    public string Glob(
        [Description("通配符模式，如 **/*.cs 或 docs/*.md；不含 / 时只匹配文件名（如 *.json）")] string pattern,
        [Description("可选：搜索起始目录或单个文件（相对基础目录），默认整个基础目录")] string? path = null,
        [Description("可选：最多返回多少个路径，默认 500")] int maxResults = 500,
        [Description("可选：是否连 node_modules / .nuget / site-packages 等依赖目录一起找，默认 false（跳过）。找依赖包里的文件时传 true")] bool includeDependencies = false)
        => GlobCore(pattern, path, maxResults, includeDependencies, budgetOverride: null);

    /// <summary>E2E 专用：用极小的扫描预算走一遍 glob，验证 note 里的中止说明。</summary>
    internal string GlobWithBudget(string pattern, int budgetEntries, string? path = null)
        => GlobCore(pattern, path, 500, includeDependencies: false,
            budgetOverride: new ScanBudget(budgetEntries, maxMilliseconds: 300_000));

    private string GlobCore(string pattern, string? path, int maxResults, bool includeDependencies,
        ScanBudget? budgetOverride)
    {
        var target = ResolveSearchTarget(path);
        if (target.Error is not null)
            return ErrJson(target.Error);

        var limit = Math.Clamp(maxResults, 1, 5000);
        // 目标明确指向依赖目录/构建产物时自动放行：模型已经把 path 或 pattern 写到那里，再剪枝只会返回空。
        // 构建产物只认「目标自己写出了它」（AllowsBuildOutputs），includeDependencies 不负责放行它们。
        var withDeps = !ShouldPruneIgnoredDirs(pattern, path, includeDependencies);
        var withBuild = AllowsBuildOutputs(pattern, path);
        var files = new List<string>();
        // 单文件模式只判断一个路径，遍历量恒为 1；目录模式同样要给遍历封顶，
        // 否则 glob("**/x", path=用户主目录) 与 grep 一样会走完全盘（只是不读文件内容，快一些但仍会卡住）。
        var budget = target.File is not null
            ? null
            : budgetOverride ?? new ScanBudget();
        // pattern 首段是字面目录名时把扫描起点收窄到那个子目录：否则在大目录（如 ~/.nuget/packages，
        // 几万个包）上会先从根扫起，还没走进目标目录就撞上扫描上限（会话 20261226-151148 T1）。
        var scanRoot = target.File is not null ? target.Root : NarrowGlobRoot(target.Root, pattern);
        var skipCounts = new SkipCounts();
        IEnumerable<string> candidates = target.File is not null
            ? [target.File]
            : EnumerateFilesPruned(scanRoot, withDeps, budget, withBuild, skipCounts.Record);
        foreach (var file in candidates)
        {
            var rel = Path.GetRelativePath(_basePath, file).Replace('\\', '/');
            if (GlobMatchesUnderPath(pattern, rel, file, target.Root, path))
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
        // 零结果时把「为什么是 0」直接说出来：只点名本次真正遇到并剪掉的目录类别
        // （见 GlobNoMatchNote），并说明 pattern 的匹配基准（会话 20261226-151148 T1/T4：
        // path=X 时模型写了相对 X 的 pattern 却期望按基础目录匹配，两次白扫）。
        if (files.Count == 0)
        {
            var noMatchNote = GlobNoMatchNote(pattern, path, depsSkipped: !withDeps, buildOutputsSkipped: !withBuild,
                sawSkippedDeps: skipCounts.Deps > 0, sawSkippedBuild: skipCounts.Build > 0,
                complete: budget is not { Stopped: true });
            if (noMatchNote.Length > 0)
                obj["note"] = noMatchNote;
        }
        // 扫描被上限中止：结果可能不全，必须说出来（否则「没命中」被读成「全盘都没有」）。
        if (budget is { Stopped: true } stoppedGlob)
        {
            var scanNote = $"扫描已中止：{stoppedGlob.Describe()}，结果**不完整**。" + ScanAbortAdvice;
            obj["note"] = obj["note"] is { } existing
                ? existing.GetValue<string>() + "\n" + scanNote
                : scanNote;
        }
        return obj.ToJsonString(new JsonSerializerOptions
        {
            Encoder = JavaScriptEncoder.UnsafeRelaxedJsonEscaping,
            WriteIndented = true,
        });
    }

    /// <summary>
    /// glob / grep 的 glob 参数匹配：先按「相对基础目录」的路径匹配（既有语义）；
    /// path 指向目录时再按「相对 target.Root 的路径」试一次——模型常把 path 与 pattern
    /// 写成相对关系（path="AsdaE3Rs485Tool"、pattern="bin/**/*.exe"），两种写法都认，
    /// 向后兼容（3.256 / 3.394 的既有命中断言不变）。
    /// </summary>
    private static bool GlobMatchesUnderPath(string pattern, string relToBase, string file, string root, string? path)
    {
        if (GlobMatch(pattern, relToBase))
            return true;
        if (string.IsNullOrWhiteSpace(path))
            return false;
        string relToRoot;
        try { relToRoot = Path.GetRelativePath(root, file).Replace('\\', '/'); }
        catch { return false; }
        return relToRoot != relToBase && GlobMatch(pattern, relToRoot);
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
    [Tool("repo_overview")]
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
            return File.Exists(root)
                ? FileNotDirectoryMessage(path ?? "")
                : $"目录不存在: {path}" + TempClearedNote(root, _tempRoot, isDirectory: true);

        var depthClamped = Math.Clamp(depth, 1, 8);
        var entryLimit = Math.Clamp(maxEntries, 1, 2000);

        var node = new DirNode();
        var totalFiles = 0;
        long totalBytes = 0;
        var extCounts = new Dictionary<string, int>(StringComparer.OrdinalIgnoreCase);
        var keyFiles = new List<string>();
        var scanTruncated = false;
        // 与 grep / glob 同一条口径：path 也可能是用户主目录这类大得离谱的起点，
        // 所以除了「文件数上限」还要有墙钟兜底，并且文件与目录都计一次。
        var budget = new ScanBudget();

        foreach (var file in EnumerateFilesPruned(root, budget: budget))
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

        // 用户点名的子目录即使一个文件都没有也要列出来（见 AppendEmptyNamedDirs 的来历）。
        var emptyDirs = new List<string>();
        AppendEmptyNamedDirs(root, budget, emptyDirs);
        foreach (var emptyRel in emptyDirs)
            InsertIntoTree(node, emptyRel, -1);   // -1 = 空目录标记，不计入文件统计

        var sb = new StringBuilder();
        // 绝对路径必须是第一行：实测会话 20261211-110721 里项目根当时是空的，概览只给
        // 「（基础目录）」与「文件: 0」——模型没有任何能核对「我在哪」的坐标，于是自建了
        // pc-web/ 与 mobile/ 两个目录，而用户点名的是 UI/ 与 App/。相对标签保留在后面，
        // 两种视角（相对/绝对）在同一行，不额外占行。
        var rootLabel = Path.GetRelativePath(_basePath, root).Replace('\\', '/');
        sb.AppendLine(rootLabel is "." or ""
            ? $"项目概览: {root}（基础目录）"
            : $"项目概览: {root}（相对基础目录: {rootLabel}）");
        sb.AppendLine($"文件: {totalFiles}（总大小 {FormatSize(totalBytes)}）");
        if (emptyDirs.Count > 0)
            sb.AppendLine("空目录: " + string.Join("、", emptyDirs));
        if (scanTruncated)
            sb.AppendLine($"⚠ 已扫描 {RepoOverviewMaxScanFiles} 个文件后停止（目录过大，统计不完整）");
        // 预算中止（条目数或耗时）：与文件数上限是两回事，原因和下一步都不同，分开说。
        if (budget.Stopped)
            sb.AppendLine($"⚠ 扫描已中止：{budget.Describe()}，统计**不完整**。" + ScanAbortAdvice);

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

    /// <summary>
    /// repo_overview 最多列几个空目录（再多就只是噪声，用户要看的是「我点名的那几个在不在」）。
    /// </summary>
    private const int MaxEmptyDirEntries = 40;

    /// <summary>
    /// 收集扫描范围内**一个文件都没有**的目录（相对根路径）。
    ///
    /// 来历（实测会话 20261211-110721）：用户在首条消息里点名「UI 目录放 PC 端、App 放手机端」，
    /// 这两个目录当时都是空的——`repo_overview` 是按**文件**建树的，空目录连一个节点都不会出现，
    /// 概览只回「文件: 0」。模型于是按自己的命名另起 `desktop/`（后又 `move desktop pc-web`）
    /// 和 `mobile/`，交付物落在了用户没点名的目录里。空目录本身是**程序能算出来的事实**，
    /// 不该等模型自己 list_files 去发现。
    ///
    /// 只向下钻到 <see cref="RepoOverviewEmptyDirDepth"/> 层：更深的空目录多半是构建产物残留，
    /// 列出来只会挤掉真正有用的信息；剪枝规则与文件遍历一致（bin/obj/node_modules… 不钻）。
    /// </summary>
    private static void AppendEmptyNamedDirs(string root, ScanBudget budget, List<string> output)
    {
        if (budget.Stopped) return;
        Walk(root, 0);
        return;

        void Walk(string dir, int depth)
        {
            if (output.Count >= MaxEmptyDirEntries || budget.Stopped || depth > RepoOverviewEmptyDirDepth)
                return;
            IEnumerable<string> subs;
            try { subs = Directory.EnumerateDirectories(dir); }
            catch { return; }
            foreach (var sub in subs)
            {
                if (output.Count >= MaxEmptyDirEntries || budget.Stopped) return;
                if (!budget.TryTake()) return;

                var name = Path.GetFileName(sub);
                // 与 EnumerateFilesPruned 同一套剪枝：构建产物/依赖/临时目录不钻
                if (IgnoredDirNames.Contains(name)) continue;
                FileAttributes attrs;
                try { attrs = File.GetAttributes(sub); }
                catch { continue; }
                if ((attrs & FileAttributes.ReparsePoint) != 0) continue;

                var hasFiles = false;
                var hasSubs = false;
                try
                {
                    foreach (var _ in Directory.EnumerateFiles(sub))
                    {
                        hasFiles = true;
                        break;
                    }
                }
                catch { continue; }
                if (!hasFiles)
                {
                    try { hasSubs = Directory.EnumerateDirectories(sub).Any(); }
                    catch { hasSubs = false; }
                }
                if (!hasFiles)
                {
                    var rel = Path.GetRelativePath(root, sub).Replace('\\', '/');
                    // 全是空子目录的父目录也记一条（如 UI/ 下只有空的 pages/），信息量一样
                    output.Add(rel);
                    if (!hasSubs) continue;   // 空叶子目录不再往下钻（下面全是空的，列出来是重复）
                }
                Walk(sub, depth + 1);
            }
        }
    }

    /// <summary>空目录猎取的深度上限：只关心「用户点名的那层」，不往深里挖。</summary>
    private const int RepoOverviewEmptyDirDepth = 2;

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
            // -1 是「空目录」占位（AppendEmptyNamedDirs）：打「空」而不是一个假的 0 B 文件大小
            sb.AppendLine($"{prefix}{(last ? "└──" : "├──")} {name}  ({(size < 0 ? "空目录" : FormatSize(size))})");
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
    [GeneratedRegex(
        @"^\s*(?:(?:public|private|protected|internal|static|abstract|sealed|partial|final|export|default|declare|open|pub|unsafe|readonly|data|new)\s+)*(?:class|interface|struct|enum|record|trait|impl)\s+[A-Za-z_]")]
    private static partial Regex OutlineTypeDecl { get; }

    /// <summary>带修饰符的方法/构造函数（C# / Java / Kotlin 等）。</summary>
    [GeneratedRegex(
        @"^\s*(?:(?:public|private|protected|internal|static|virtual|override|abstract|sealed|async|extern|unsafe|partial|synchronized|native|final|new)\s+)+[^;={}]*\b[A-Za-z_]\w*\s*\(")]
    private static partial Regex OutlineModifierMethod { get; }

    /// <summary>JS/TS 的 function 声明与箭头函数赋值。</summary>
    [GeneratedRegex(
        @"^\s*(?:export\s+(?:default\s+)?)?(?:async\s+)?function\s*\*?\s*[A-Za-z_$]|^\s*(?:export\s+)?(?:const|let|var)\s+[A-Za-z_$][\w$]*\s*=\s*(?:async\s*)?(?:\([^)]*\)\s*=>|function)")]
    private static partial Regex OutlineJsFunction { get; }

    /// <summary>JS/TS 类方法（缩进后「名字(...) {」）。</summary>
    [GeneratedRegex(
        @"^\s{2,}(?:(?:public|private|protected|static|async|readonly|get|set)\s+)*[A-Za-z_$][\w$]*\([^)]*\)\s*(?::\s*[^={]+)?\{")]
    private static partial Regex OutlineJsMethod { get; }

    [GeneratedRegex(@"^\s*(?:async\s+)?def\s+[A-Za-z_]")]
    private static partial Regex OutlinePyDef { get; }
    [GeneratedRegex(@"^\s*func\s+(?:\([^)]*\)\s*)?[A-Za-z_]")]
    private static partial Regex OutlineGoFunc { get; }
    [GeneratedRegex(@"^\s*(?:pub(?:\([^)]*\))?\s+)?(?:async\s+)?fn\s+[A-Za-z_]")]
    private static partial Regex OutlineRustFn { get; }
    [GeneratedRegex(@"^(#{1,6})\s+\S")]
    private static partial Regex OutlineMarkdownHeading { get; }

    /// <summary>
    /// 文件大纲：只列结构（类型/方法/标题/顶层键），不把全文塞进上下文。
    /// 先看大纲定位，再用 read_file 按 offset 精确读目标段。
    /// </summary>
    [Tool("file_outline")]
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
            if (info.Length > GrepMaxFileBytes)   // 建议前只看文件头 8KB 判断是不是二进制，不整份读
                return $"{path} 过大（{FormatSize(info.Length)}），不适合生成大纲；"
                    + (ImageInput.IsSupportedImage(full)
                        ? $"它是图片——要看画面请用 view_image(path=\"{path}\")。"
                        : IsBinaryTarget(full)
                            ? "它是二进制文件，大纲与 read_file 都不适用——找明文请用 strings(path=…)。"
                            : "请用 read_file 分段读取。");

            var bytes = ReadAllBytesShared(full);
            var (text, _) = DecodeWithEncoding(bytes);
            if (LooksBinaryText(text))
            {
                if (ImageInput.IsSupportedImage(full))
                    return $"{path} 是图片，无法生成大纲；要看画面请用 view_image(path=\"{path}\")。";
                return $"{path} 是二进制文件，无法生成大纲；找里面的明文请用 strings(path=…)。";
            }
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

    // ------------------------------------------------------------------
    // strings：二进制里的可打印串（相当于内置的 strings，不依赖任何外部工具链）
    // ------------------------------------------------------------------

    /// <summary>单次 strings 最多扫描多少字节（超出部分不扫，结果里明确说明）。</summary>
    private const int StringsMaxScanBytes = 32 * 1024 * 1024;

    /// <summary>strings 结果总字符上限（超出按条截断并提示继续用的 offset）。</summary>
    private const int StringsMaxResultChars = 12_000;

    /// <summary>
    /// 提取二进制文件里的可打印字符串（UTF-8/ASCII/GBK/UTF-16 可混在一趟里扫）。
    /// <para>
    /// <b>为什么内置</b>：实测会话 <c>20261116-140646</c> 分析一个 28MB 的 PE 安装包时，
    /// <c>read_file</c> 拒绝二进制、<c>grep</c> 跳过二进制、<c>file_outline</c> 说不适用，
    /// 模型没有任何工具能看到二进制里的明文——它于是去调外部 <c>strings</c> / <c>rizin</c>
    /// （本机都没装），最后手写 Python 脚本、跑完又删掉。而答案（产品名「计量业务管理平台」、
    /// 「Wise Installation 向导」）就在 <c>0x3a61</c> 起的一段 GBK 串里，
    /// <b>一个 grep 级别的确定性能力就能拿到</b>。
    /// </para>
    /// <para>
    /// 判据全部是程序算的：字节类别、编码合法性、词形。加密/压缩数据的「可打印串」绝大多数是
    /// 随机字节碰巧合法，所以默认 <paramref name="wordOnly"/> 过滤掉不像词的串，并在结果尾部
    /// 报告「词形占比」——占比很低就说明这段是密文，别再逐个窗口翻。
    /// </para>
    /// </summary>
    [Tool("strings")]
    [ToolContract("二进制可打印串（相当于内置 strings）",
        "分析可执行文件/二进制/未知格式时用它：read_file 读不了二进制、grep 会跳过二进制。"
        + "先用 offset/length 扫文件头与资源段，拿到明文（产品名、路径、DLL 名、错误文案）再决定下一步。",
        "它只做字节→文本的确定性提取，不解密不反编译；结果里词形占比很低说明该段是压缩/加密数据，换窗口而不是加大 length。",
        Quiet = true,
        Parallel = true)]
    [Description("从二进制文件里提取可打印字符串（内置实现，不需要外部 strings 工具）。encoding=auto 同时识别 ASCII/UTF-8 与 GBK 中文；也可指定 utf8/ascii/gbk/utf16le/utf16be。offset/length 按字节限定扫描窗口（大文件必用：先扫文件头 0..64KB 看格式与资源，再扫别处）。minLength 是字符串最小长度，wordOnly=true（默认）只保留像词/路径/句子的串，把随机字节噪声过滤掉。结果每行是「偏移 + 文本」，可用 offset 直接回到原位置。")]
    public string Strings(
        [Description("文件路径（相对基础目录）")] string path,
        [Description("可选：起始偏移（字节，支持 0x 前缀），默认 0")] string? offset = null,
        [Description("可选：扫描多少字节，默认读到文件尾（单次最多 32MB）")] string? length = null,
        [Description("可选：编码 auto（默认，混扫 ASCII/UTF-8/GBK）/ utf8 / ascii / gbk / utf16le / utf16be")] string encoding = "auto",
        [Description("可选：字符串最短长度，默认 4（1-64）")] int minLength = 4,
        [Description("可选：最多返回多少条，默认 200（1-2000）")] int maxResults = 200,
        [Description("可选：true（默认）只保留像词/路径/句子的串；false 返回全部可打印串（噪声多，像 GNU strings）")] bool wordOnly = true)
    {
        var full = ResolveExistingFile(path, out var pathError);
        if (full is null)
            return pathError;

        try
        {
            var info = new FileInfo(full);
            var start = Math.Clamp(ParseByteCount(offset, 0), 0, info.Length);
            var requested = length is null ? info.Length - start : ParseByteCount(length, info.Length - start);
            var remaining = Math.Max(0, info.Length - start);
            var take = (int)Math.Min(Math.Max(0, requested), Math.Min(remaining, StringsMaxScanBytes));

            if (take == 0)
            {
                return start >= info.Length
                    ? $"偏移 {start} 已到文件末尾（文件共 {info.Length} 字节）。用 offset=0 从头扫，或换更小的 offset。"
                    : $"{path} 在偏移 {start} 起没有可扫描的字节（length={requested}）。";
            }

            var bytes = new byte[take];
            using (var stream = new FileStream(full, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete))
            {
                stream.Position = start;
                var read = 0;
                while (read < take)
                {
                    var n = stream.Read(bytes, read, take - read);
                    if (n <= 0) break;
                    read += n;
                }
                if (read < take) Array.Resize(ref bytes, read);
            }

            var min = Math.Clamp(minLength, 1, 64);
            var limit = Math.Clamp(maxResults, 1, 2000);
            // 多取一些再截断：条数上限按「过滤后」计，否则噪声会把额度吃光、一条正文都不剩
            var extracted = ExtractStrings(bytes, encoding, min, wordOnly, limit,
                out var scannedRuns, out var wordRuns);
            var rel = Path.GetRelativePath(_basePath, full).Replace('\\', '/');

            var note = start <= 32 * 1024 && offset is null && length is null
                ? "（未指定 offset/length，已扫全文件；大文件建议先扫文件头）"
                : "";
            var sb = new StringBuilder();
            sb.AppendLine($"文件: {rel}（{FormatSize(info.Length)}，扫描 0x{start:X}..0x{start + bytes.Length:X} 共 "
                + $"{FormatSize(bytes.Length)}）{note}");
            sb.AppendLine($"编码: {encoding}，minLength={min}，wordOnly={(wordOnly ? "true" : "false")}；"
                + (wordOnly && wordRuns != scannedRuns
                    ? $"像词的 {wordRuns} 条（可打印串共 {scannedRuns} 条），显示 {Math.Min(extracted.Count, limit)} 条。"
                    : $"可打印串共 {scannedRuns} 条，显示 {Math.Min(extracted.Count, limit)} 条。"));

            var shown = 0;
            foreach (var (off, text, enc) in extracted)
            {
                if (shown >= limit) break;
                var line = $"0x{start + off:X}  [{enc}]  {text}";
                if (sb.Length + line.Length > StringsMaxResultChars)
                {
                    sb.AppendLine($"…（已达字符上限 {StringsMaxResultChars}，结果不完整：用 offset=0x{start + off:X} 从这里继续扫）");
                    break;
                }
                sb.AppendLine(line);
                shown++;
            }

            if (shown == 0)
                sb.AppendLine(wordOnly
                    ? "（这一段没有词形可读的串：多半是压缩/加密数据或纯代码。可试 wordOnly=false，或换一个 offset 窗口。）"
                    : "（这一段没有达到 minLength 的可打印串。可调小 minLength，或换一个 offset 窗口。）");
            else if (wordOnly && scannedRuns > 0 && wordRuns * 10 < scannedRuns)
                sb.AppendLine($"提示: 像词的只有 {wordRuns} 条，可打印串共 {scannedRuns} 条（其余多是随机字节），"
                    + "这一段大概率是压缩/加密数据——换窗口比加大 length 更有效。");

            // 扫过就算看过：copy_file 覆盖 / delete_file 的「先读后写」据此放行。
            // 记 Partial —— strings 只覆盖一个窗口，不等于掌握了整篇内容。
            _reads?.Record(full, complete: false);
            return sb.ToString().TrimEnd();
        }
        catch (Exception ex)
        {
            return $"读取失败: {ex.Message}";
        }
    }

    /// <summary>解析「字节数」参数：支持十进制与 <c>0x</c> 前缀；空/非法回退到 <paramref name="fallback"/>。</summary>
    internal static long ParseByteCount(string? text, long fallback)
    {
        var t = (text ?? "").Trim();
        if (t.Length == 0) return fallback;
        try
        {
            if (t.StartsWith("0x", StringComparison.OrdinalIgnoreCase))
                return long.TryParse(t[2..], System.Globalization.NumberStyles.HexNumber,
                    System.Globalization.CultureInfo.InvariantCulture, out var hex) ? hex : fallback;
            return long.TryParse(t, System.Globalization.NumberStyles.Integer,
                System.Globalization.CultureInfo.InvariantCulture, out var dec) ? dec : fallback;
        }
        catch (ArgumentException)
        {
            return fallback;
        }
    }

    /// <summary>提取结果：<c>Offset</c> 是相对窗口起点的字节偏移，<c>Encoding</c> 是命中的编码标签。</summary>
    internal readonly record struct FoundString(int Offset, string Text, string Encoding);

    /// <summary>
    /// 纯函数：从字节窗口里提取可打印串（供 E2E 直接喂合成字节验证，不依赖任何文件）。
    /// <paramref name="scannedRuns"/> 是过滤前命中的可打印串总数——调用方用它判断
    /// 「是数据里没东西」还是「过滤太严」，两种情况的下一步完全不同。
    /// <paramref name="wordRuns"/> 是其中「像词」的条数（不受 <paramref name="limit"/> 截断），
    /// 调用方据此给出准确的词形占比，而不是拿「显示了几条」当分母。
    /// </summary>
    internal static List<FoundString> ExtractStrings(byte[] bytes, string encoding, int minLength,
        bool wordOnly, int limit, out int scannedRuns)
        => ExtractStrings(bytes, encoding, minLength, wordOnly, limit, out scannedRuns, out _);

    internal static List<FoundString> ExtractStrings(byte[] bytes, string encoding, int minLength,
        bool wordOnly, int limit, out int scannedRuns, out int wordRuns)
    {
        var mode = (encoding ?? "auto").Trim().ToLowerInvariant();
        var results = new List<FoundString>();
        scannedRuns = 0;
        wordRuns = 0;

        if (mode is "utf16" or "utf16le" or "utf-16" or "utf-16le" or "unicode" or "utf16be" or "utf-16be")
        {
            var bigEndian = mode is "utf16be" or "utf-16be";
            ScanUtf16(bytes, bigEndian, minLength, wordOnly, limit, results, ref scannedRuns, ref wordRuns);
            return results;
        }

        var allowGbk = mode is "auto" or "gbk" or "gb2312" or "cp936" or "936";
        ScanUtf8Like(bytes, allowGbk, minLength, wordOnly, limit, results, ref scannedRuns, ref wordRuns);
        return results;
    }

    /// <summary>
    /// GBK 与 UTF-8 的两字节序列在 0xB0-0xF7 / 0xA1-0xBF 这片区域重叠：GBK 的「业」(D2 B5) 按 UTF-8 解
    /// 恰好是一个合法的西里尔字母（ҵ），于是中文串会被拆成「计量ҵ务管理ƽ̨」这种怪串。
    /// <para>
    /// 但不能见到合法 GB2312 对就改判——「café」的 é（C3 A9）也是合法 GB2312 对，按 GBK 会变「茅」。
    /// 所以只在<b>上下文已经能确认是中文</b>时改判：前面已经解出汉字，或紧跟其后的又是一对 GB2312 汉字。
    /// 真实的中文串至少有一个汉字不是「两字节碰巧合法」——后者在随机数据里极少连成片。
    /// </para>
    /// </summary>
    private static bool PreferGbkPair(byte[] bytes, int i, Rune utf8Rune, StringBuilder run)
    {
        if (IsCjkRune(utf8Rune.Value)) return false;
        if (!IsGb2312Pair(bytes, i)) return false;
        if (run.Length > 0 && IsCjk(run[^1])) return true;
        return IsGb2312Pair(bytes, i + 2);
    }

    private static bool IsGb2312Pair(byte[] bytes, int i)
    {
        if (i + 1 >= bytes.Length) return false;
        if (bytes[i] < 0xB0 || bytes[i] > 0xF7 || bytes[i + 1] < 0xA1 || bytes[i + 1] > 0xFE) return false;
        var pair = GbkEncoding.GetString(bytes, i, 2);
        return pair.Length == 1 && IsCjk(pair[0]);
    }

    /// <summary>汉字本体 + 全角/中文标点（判断「这段 UTF-8 解出来像不像中文」）。</summary>
    private static bool IsCjkRune(int value) => value is >= 0x4E00 and <= 0x9FFF or >= 0x3400 and <= 0x4DBF
        or >= 0x3000 and <= 0x303F or >= 0xFF00 and <= 0xFFEF;

    /// <summary>
    /// ASCII / UTF-8 / GBK 混扫（<paramref name="allowGbk"/> 为 false 时只按 UTF-8 解）。
    /// 一段连续的「可打印字节」算一条串，起点记的是第一个字节的偏移。
    /// </summary>
    private static void ScanUtf8Like(byte[] bytes, bool allowGbk, int minLength, bool wordOnly, int limit,
        List<FoundString> results, ref int scannedRuns, ref int wordRuns)
    {
        var sb = new StringBuilder();
        var start = 0;
        var hasNonAscii = false;
        var usedGbk = false;
        var i = 0;
        var found = 0;   // 局部累计：local function 捕获不了 ref/out 形参
        var looked = 0;

        void Flush()
        {
            if (sb.Length >= minLength)
            {
                found++;
                if (!wordOnly || IsWordLikeString(sb.ToString()))
                {
                    looked++;
                    if (results.Count < limit)
                        results.Add(new FoundString(start, TruncateString(sb.ToString()), usedGbk ? "gbk" : hasNonAscii ? "utf8" : "ascii"));
                }
            }
            sb.Clear();
            hasNonAscii = false;
            usedGbk = false;
        }

        while (i < bytes.Length)
        {
            var b = bytes[i];

            // 1) ASCII 可打印（含空格与制表以外的常见符号）
            if (b >= 0x20 && b <= 0x7E)
            {
                if (sb.Length == 0) start = i;
                sb.Append((char)b);
                i++;
                continue;
            }

            // 2) UTF-8 多字节：Rune 严格解出一个合法码位（控制字符/非法序列不算）
            if (System.Text.Rune.DecodeFromUtf8(bytes.AsSpan(i), out var rune, out var consumed) == OperationStatus.Done
                && consumed > 1 && rune.Value >= 0xA0 && !Rune.IsControl(rune)
                && !(allowGbk && PreferGbkPair(bytes, i, rune, sb)))
            {
                if (sb.Length == 0) start = i;
                sb.Append(rune.ToString());
                hasNonAscii = true;
                i += consumed;
                continue;
            }

            // 3) GB2312 常用汉字（GBK 的超集判据不唯一，这里只认最常见的 GB2312 区，减少误判）
            if (allowGbk && b >= 0xB0 && b <= 0xF7 && i + 1 < bytes.Length
                && bytes[i + 1] >= 0xA1 && bytes[i + 1] <= 0xFE)
            {
                var pair = GbkEncoding.GetString(bytes, i, 2);
                if (pair.Length == 1 && IsCjk(pair[0]))
                {
                    if (sb.Length == 0) start = i;
                    sb.Append(pair);
                    hasNonAscii = true;
                    // 纯汉字串没有 ASCII 特征，单独标成 gbk 便于模型判断来源
                    usedGbk = true;
                    i += 2;
                    continue;
                }
            }

            Flush();
            i++;
        }
        Flush();
        scannedRuns += found;
        wordRuns += looked;
    }

    /// <summary>UTF-16 扫描：ASCII 低字节 + 0x00 高位，或汉字码元；两种对齐都试，取串更多的一侧。</summary>
    private static void ScanUtf16(byte[] bytes, bool bigEndian, int minLength, bool wordOnly, int limit,
        List<FoundString> results, ref int scannedRuns, ref int wordRuns)
    {
        ScanUtf16Aligned(bytes, bigEndian, 0, minLength, wordOnly, limit, results, ref scannedRuns, ref wordRuns);
        if (scannedRuns == 0)
            ScanUtf16Aligned(bytes, bigEndian, 1, minLength, wordOnly, limit, results, ref scannedRuns, ref wordRuns);
    }

    private static void ScanUtf16Aligned(byte[] bytes, bool bigEndian, int align, int minLength, bool wordOnly,
        int limit, List<FoundString> results, ref int scannedRuns, ref int wordRuns)
    {
        var sb = new StringBuilder();
        var start = 0;
        var found = 0;   // 局部累计：local function 捕获不了 ref/out 形参
        var looked = 0;
        void Flush()
        {
            if (sb.Length >= minLength)
            {
                found++;
                if (!wordOnly || IsWordLikeString(sb.ToString()))
                {
                    looked++;
                    if (results.Count < limit)
                        results.Add(new FoundString(start, TruncateString(sb.ToString()), "utf16"));
                }
            }
            sb.Clear();
        }

        for (var i = align; i + 1 < bytes.Length; i += 2)
        {
            var lo = bigEndian ? bytes[i + 1] : bytes[i];
            var hi = bigEndian ? bytes[i] : bytes[i + 1];
            var code = (char)((hi << 8) | lo);
            if (code >= 0x20 && code <= 0x7E || IsCjk(code))
            {
                if (sb.Length == 0) start = i;
                sb.Append(code);
                continue;
            }
            Flush();
        }
        Flush();
        scannedRuns += found;
        wordRuns += looked;
    }

    private static bool IsCjk(char ch) => ch is >= '一' and <= '鿿' or >= '㐀' and <= '䶿';

    /// <summary>基本拉丁 + 西文扩展（é è ü ø...）——后者在 binary 里也是常见的「真词」字符。</summary>
    private static bool IsLatinLetter(char ch) => ch is >= 'A' and <= 'Z' or >= 'a' and <= 'z'
        or >= 'À' and <= 'Ö' or >= 'Ø' and <= 'ö' or >= 'ø' and <= 'ÿ';

    private static bool IsLatinVowel(char ch) => char.ToLowerInvariant(ch)
        is 'a' or 'e' or 'i' or 'o' or 'u' or 'y'
        or 'à' or 'á' or 'â' or 'ã' or 'ä' or 'å' or 'è' or 'é' or 'ê' or 'ë'
        or 'ì' or 'í' or 'î' or 'ï' or 'ò' or 'ó' or 'ô' or 'õ' or 'ö'
        or 'ù' or 'ú' or 'û' or 'ü';

    /// <summary>单条字符串的展示上限（再长对定位没有帮助）。</summary>
    private const int StringsShowMaxChars = 200;

    private static string TruncateString(string text)
        => text.Length > StringsShowMaxChars ? text[..StringsShowMaxChars] + "…" : text;

    /// <summary>
    /// 「像词」判据（纯函数，E2E 直接验证）。
    /// <para>
    /// 判据来自真实样本（28MB Wise 安装包）：随机/压缩段的「可打印串」大量是
    /// <c>SVWj</c>、<c>PQSSPQSS</c>、<c>ZjBIhb</c> 这种大小写乱跳、几乎无元音的字母组合。
    /// 所以 ASCII 部分不看「是不是字母」，而看**像不像词**：一段 ≥4 的字母连续段，
    /// 元音占比 ≥25%、且大小写翻转不超过长度的 1/3 才算一个词。
    /// </para>
    /// <para>
    /// 汉字则直接算：连续 4 个以上 GB2312 汉字在随机字节里几乎不可能凑出来。
    /// 末尾返回的是「含 ≥2 个词」或「含一个 ≥5 字母的词」或「路径形态的词」，单凭
    /// 「有 4 个字母」不再放过。
    /// </para>
    /// </summary>
    internal static bool IsWordLikeString(string text)
    {
        if (text.Length == 0) return false;

        var maxCjk = 0;
        var cjkRun = 0;
        var hasSpace = false;
        var hasPathish = false;

        // ASCII 字母段：长度、元音数、大小写翻转数
        var runLength = 0;
        var runVowels = 0;
        var runTransitions = 0;
        var prevUpper = false;
        var wordRuns = 0;
        var maxWordRun = 0;

        void EndRun()
        {
            // ≥4 字母、元音占比 ≥25%、大小写翻转 ≤ 长度 1/3 → 像一个词（GlobalLock / KERNEL / GetProcAddressA）
            if (runLength >= 4 && runVowels * 4 >= runLength && runTransitions * 3 <= runLength)
            {
                wordRuns++;
                if (runLength > maxWordRun) maxWordRun = runLength;
            }
            runLength = 0;
            runVowels = 0;
            runTransitions = 0;
        }

        foreach (var ch in text)
        {
            if (IsCjk(ch))
            {
                EndRun();
                cjkRun++;
                if (cjkRun > maxCjk) maxCjk = cjkRun;
                continue;
            }
            cjkRun = 0;
            if (ch == ' ') hasSpace = true;
            if (ch is '.' or '\\' or '/') hasPathish = true;
            // 西文重音字母（é è ü ø …）也算字母，否则 "café crème" 会被切成 "caf"+"cr" 两段
            if (IsLatinLetter(ch))
            {
                var upper = ch is <= 'Z' or >= 'À' and <= 'Þ';
                if (runLength > 0 && upper != prevUpper) runTransitions++;
                prevUpper = upper;
                runLength++;
                if (IsLatinVowel(ch)) runVowels++;
            }
            else EndRun();
        }
        EndRun();

        // 6 个以上连续汉字在随机字节里几乎凑不出来（真实样本里密文段的假汉字最多 4-5 个）；
        // 4-5 个则要旁边确实有词或空格，否则就是错位解码。
        if (maxCjk >= 6) return true;
        if (maxCjk >= 4) return hasSpace || wordRuns >= 1 || hasPathish;   // 「用户手册.pdf」

        // 1-3 个零星汉字：可能是「Wise Installation 向导」这种中英混排，
        // 也可能是错位解码把随机字节解成了假汉字。要求前半截确实像词。
        if (maxCjk > 0) return hasSpace && wordRuns >= 1;

        if (hasSpace && wordRuns >= 2) return true;              // "Wise Installation System"
        if (maxWordRun >= 5) return true;                        // "GlobalLock" / "ExitProcess"
        if (hasPathish && maxWordRun >= 4) return true;          // "KERNEL32.dll" / ".text"
        return false;
    }

    /// <summary>replace_in_files 的扫描文件数上限（防止在超大目录上耗时失控）。</summary>
    private const int ReplaceMaxScanFiles = 20000;

    /// <summary>
    /// 批量替换默认跳过的「非源码产物」扩展名：日志、临时文件、锁文件、编辑器备份。
    /// 它们不是要改的源码，却常常正好含有被替换的关键字。
    ///
    /// 实测会话 20261120-144004：一次文案统一把 <c>.claude/hooks/pre-edit.log</c> 重写了 562 次、
    /// <c>pre-write.log</c> 234 次——既不产生任何有效改动，又把命中清单、预览和 /undo 快照全撑满了。
    /// 用户确实要改这些文件时，glob 明确指出扩展名（<c>*.log</c>）或 path 直接指向单个文件即可放行。
    /// </summary>
    internal static readonly HashSet<string> NonSourceExtensions = new(StringComparer.OrdinalIgnoreCase)
    {
        ".log", ".tmp", ".temp", ".lock", ".pid", ".cache", ".bak", ".orig", ".swp", ".swo",
        ".part", ".crdownload", ".stackdump", ".etl", ".dmp",
    };

    /// <summary>
    /// 这个文件是否该在批量替换里默认跳过（纯函数，供测试）。
    /// </summary>
    /// <param name="relativePath">相对基础目录的路径。</param>
    /// <param name="glob">调用方给的 glob；明确指出该扩展名时不跳过。</param>
    /// <param name="explicitTarget">path 直接指向这个单文件：调用方已经明确了目标，一律不跳过。</param>
    internal static bool IsNonSourceArtifact(string relativePath, string glob, bool explicitTarget)
    {
        if (explicitTarget) return false;
        var name = Path.GetFileName(relativePath);
        if (name.Length == 0) return false;

        var ext = Path.GetExtension(name);
        var hit = ext.Length > 0 && NonSourceExtensions.Contains(ext);
        if (!hit && ext.Length > 0)
        {
            // 轮转日志：app.log.1 / app.log.20260101
            var marker = name.LastIndexOf(".log.", StringComparison.OrdinalIgnoreCase);
            if (marker > 0 && name[(marker + 5)..].All(char.IsAsciiDigit))
            {
                hit = true;
                ext = ".log";
            }
        }
        if (!hit) return false;

        // glob 点名了这个扩展名就是用户要改，别拦（*.log / src/*.tmp / pre-edit.log）。
        return !glob.EndsWith(ext, StringComparison.OrdinalIgnoreCase);
    }

    /// <summary>
    /// 跨文件批量替换。**默认 dryRun=true 只预览不写盘**——批量改文件代价高，
    /// 先让模型/用户看清命中范围，确认后再传 dryRun=false。
    /// </summary>
    [Tool("replace_in_files")]
    [ToolContract("跨文件批量替换（默认只预览）",
        "重命名字段、统一改一段文案时才用；默认 dryRun=true 只返回预览，确认无误后再传 dryRun=false 落盘。",
        "单文件精确改动仍用 edit_file；不要用它改二进制、配置密钥或做大范围重构。默认跳过日志/临时文件（.log/.tmp/.lock/.bak 等），真要改就在 glob 里点名扩展名。",
        "glob 按相对基础目录的路径匹配；传了 path 目录时，相对该目录的写法也同样认。",
        Parallel = false)]
    [Description("在多个文件中批量替换文本。默认 dryRun=true 只预览（列出命中文件与处数、前几处上下文），不会修改任何文件；确认范围正确后再调用并传 dryRun=false 写入。默认按字面量匹配（regex=true 才按正则），保持每个文件的原编码，写入前按审批模式确认，写入后可用 /undo 撤销。日志/临时/锁/备份类文件（.log/.tmp/.lock/.bak 等）默认跳过并在回执里说明；确实要改就用 glob 指定扩展名（如 *.log）或把 path 指向那个文件。")]
    public string ReplaceInFiles(
        [Description("要查找的文本；regex=true 时按正则（.NET 语法）")] string find,
        [Description("替换成的文本；regex=true 时可用 $1 等分组引用")] string replace,
        [Description("可选：搜索起始目录或单个文件（相对基础目录），默认整个基础目录")] string? path = null,
        [Description("可选：只处理匹配该通配符的文件，如 *.cs 或 src/**/*.ts，默认 *")] string glob = "*",
        [Description("可选：是否区分大小写，默认 false")] bool caseSensitive = false,
        [Description("可选：是否把 find 当正则，默认 false（字面量更安全）")] bool regex = false,
        [Description("可选：true（默认）只预览不写盘；确认范围后再传 false")] bool dryRun = true,
        [Description("可选：最多处理多少个文件，默认 50（1-500）")] int maxFiles = 50)
        => ReplaceInFilesCore(find, replace, path, glob, caseSensitive, regex, dryRun, maxFiles,
            budgetOverride: null);

    /// <summary>E2E 专用：用极小的扫描预算走一遍批量替换，验证中止时那条「拒绝写盘」的分支。</summary>
    internal string ReplaceInFilesWithBudget(string find, string replace, int budgetEntries, bool dryRun,
        string? path = null)
        => ReplaceInFilesCore(find, replace, path, "*", caseSensitive: false, regex: false, dryRun,
            maxFiles: 50, budgetOverride: new ScanBudget(budgetEntries, maxMilliseconds: 300_000));

    private string ReplaceInFilesCore(string find, string replace, string? path, string glob,
        bool caseSensitive, bool regex, bool dryRun, int maxFiles, ScanBudget? budgetOverride)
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
        var skippedArtifacts = new List<string>();   // 因是日志/临时文件而未处理的（要在回执里点名）
        var explicitTarget = target.File is not null;
        // 同 grep / glob：path 可以指到任何大目录，文件数上限之外还要有墙钟兜底。
        var budget = budgetOverride ?? new ScanBudget();

        // 与 grep / glob 同一口径：path 落在依赖目录或构建产物里、或 glob 点名了它们时不再剪枝，
        // 否则点名 bin/ 里的文件会静默返回「未找到匹配」（会话 20261224-114818 同类）。
        var withDepsReplace = !ShouldPruneIgnoredDirs(glob, path);
        var withBuildReplace = AllowsBuildOutputs(glob, path);
        foreach (var file in EnumerateFilesPruned(root, withDepsReplace, budget, withBuildReplace))
        {
            if (++scanned > ReplaceMaxScanFiles)
            {
                scanTruncated = true;
                break;
            }

            var rel = Path.GetRelativePath(_basePath, file).Replace('\\', '/');
            if (!GlobMatchesUnderPath(glob, rel, file, root, path))
                continue;

            // 日志/临时文件默认不参与批量替换：它们多半只是「恰好含这个关键字」，
            // 改它们既没有意义，还会把命中清单与 /undo 快照撑满。
            if (IsNonSourceArtifact(rel, glob, explicitTarget))
            {
                skippedArtifacts.Add(rel);
                continue;
            }

            try
            {
                var info = new FileInfo(file);
                if (info.Length > GrepMaxFileBytes)
                    continue;
                var bytes = ReadAllBytesShared(file);
                var (oldText, enc) = DecodeWithEncoding(bytes);
                // 判解码后的文本，与 read_file 同一个口径：UTF-8/GBK 都能解、但控制字符成片的文件
                // 同样不该参与文本批量替换。
                if (LooksBinaryText(oldText))
                    continue;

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

        // 扫描被预算中止：命中为空时最容易被读成「全盘都没有」，所以无论命中与否都说出来。
        // 写入模式（dryRun=false）尤其要说：范围不全时贸然写盘，漏掉的部分就再也补不上了。
        var budgetNote = budget.Stopped
            ? $"\n⚠ 扫描已中止：{budget.Describe()}，本次结果**不完整**（可能还有未处理到的文件）。"
              + (dryRun ? "" : "\n**未修改任何文件**——请先缩小 path/glob 重新预览。")
              + "\n" + ScanAbortAdvice
            : "";

        // 跳过了日志/临时文件就必须说出来：否则模型看到「命中 3 个文件」会以为已经覆盖全部，
        // 而它想改的可能恰好就在被跳过的那批里。
        var artifactNote = skippedArtifacts.Count == 0
            ? ""
            : $"\n（已跳过 {skippedArtifacts.Count} 个日志/临时文件，如 "
              + string.Join("、", skippedArtifacts.Take(3))
              + (skippedArtifacts.Count > 3 ? " 等" : "")
              + "；确实要改它们就用 glob 指定扩展名，如 glob=\"*.log\"）";

        if (hits.Count == 0)
            return $"未找到匹配: {find}（已扫描 {Math.Min(scanned, ReplaceMaxScanFiles)} 个文件"
                + (scanTruncated ? "，已达扫描上限，可缩小 path/glob 范围" : "") + "）" + artifactNote + budgetNote;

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
            Console.WriteLine(CommandOutput.Hint($"[批量替换·预览] {hits.Count} 个文件 / {totalMatches} 处（未写入）"));
            sb.Append(artifactNote);
            sb.Append(budgetNote);
            sb.Append("未写入任何文件（dryRun=true）。确认无误后再次调用并传 dryRun=false。");
            return sb.ToString().TrimEnd();
        }

        // 扫描没走完就写盘，是最糟的一种「半成品」：写进去的改不回来，没扫到的永远漏掉。
        // 预览阶段就要求缩小范围（Model 也只能照着这条建议改 path/glob 再来一次）。
        if (budget.Stopped)
            return $"批量替换未执行（**未修改任何文件**）：扫描已中止，{budget.Describe()}，"
                 + "搜索范围过大、结果**不完整**——这种状态下写盘会漏改一半，且写进去的部分撤不回来。\n"
                 + "先把 path 收窄到具体目录，或用 glob 限定文件类型，重新用 dryRun=true 预览。\n"
                 + ScanAbortAdvice;

        // 3) 写入前确认：deny 直接拒绝；Ask 模式在交互终端问一次（批量不逐文件打扰）
        var mode = EffectiveApproval;
        if (mode == FileApprovalMode.Deny)
            return $"审批模式为 deny，已拒绝批量替换（未修改任何文件）；如需修改请让用户执行 /approve ask 或 /approve auto。";

        // 临时脚本目录内的文件与单文件写一样自动放行，不打断
        if (mode == FileApprovalMode.Ask && Prompt.IsInteractive && !hits.All(h => IsInTempDir(h.Full)))
        {
            Console.WriteLine(CommandOutput.Warning($"[批量替换] 将修改 {hits.Count} 个文件，共 {totalMatches} 处："));
            foreach (var h in hits.Take(8))
                Console.WriteLine(CommandOutput.Detail($"- {h.Rel}: {h.Count} 处"));
            if (hits.Count > 8)
                Console.WriteLine(CommandOutput.Detail($"- …（还有 {hits.Count - 8} 个）"));
            // 提示行不写 `⚠`：U+26A0 是 East-Asian Ambiguous，中文终端按双列渲染会让选项框错列；
            // 风险已经由上面那条 `! ` 警告槽表达。
            // 「沟通讨论」与「取消」在这里**不是**同一件事（前者 DiscussOutcome、后者 CancelOutcome），
            // 与单文件写确认门（ApplyConfirmChoice）保持同一套口径，两个都保留。
            var choice = Prompt.AskChoice("是否执行批量替换？", ["确认", "取消"], defaultIndex: 0, addDiscuss: true);
            if (choice.IsDiscuss)
            {
                _stop?.Discuss("批量替换");
                return WithStopped("用户取消了批量替换（未修改任何文件）。", $"用户选择了「{ChoiceResult.DiscussLabel}」");
            }
            if (choice.IsCancel)
            {
                _stop?.Cancel("批量替换");
                return WithStopped("用户取消了批量替换（未修改任何文件）。", "用户取消了确认");
            }
        }

        // 4) 逐文件写入（保持原编码，记录撤销快照）
        var written = 0;
        foreach (var h in hits)
        {
            try
            {
                AtomicFile.WriteAllText(h.Full, h.NewText, h.Enc);
                _journal?.Record("批量替换", h.Full, h.Rel, existedBefore: true, h.Before);
                ForgetRead(h.Full);
                written++;
            }
            catch (Exception ex)
            {
                sb.AppendLine($"[失败] {h.Rel}: {ex.Message}{WriteFailureHint(ex)}");
            }
        }

        Console.WriteLine(CommandOutput.Success($"[批量替换] 已修改 {written} 个文件，共 {totalMatches} 处（可用 /undo 撤销）"));
        sb.AppendLine($"已修改 {written} 个文件，共 {totalMatches} 处（可用 /undo 撤销本次改动）。");
        sb.Append(artifactNote);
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
