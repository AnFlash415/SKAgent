using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using SKAgent.Llm;

namespace SKAgent.Core;

/// <summary>
/// 会话持久化存储：把对话历史按行写入 <c>&lt;StateDir&gt;/Sessions/&lt;时间戳&gt;.jsonl</c>，
/// 支持列出会话、载入续聊、按行回退（/rewind）。对标 Claude Code 的 sessions 目录。
/// 状态目录默认在用户级位置（见 <see cref="StateRoot"/>），**不在 bin 构建产物里**。
///
/// 文件格式：每行一个 JSON 对象，统一带 "ts"（时间戳）与 "role"，后续字段依 role 不同：
///   - header   : { role, version, ts }                           （文件级元数据，首行、每文件一条）
///   - system   : { role, ts, content }
///   - user     : { role, ts, content }
///   - assistant: { role, ts, content }                          （纯文本回复）
///   - tool_call: { role, ts, plugin, function, arguments }      （模型请求调用工具）
///   - tool_result: { role, ts, plugin, function, result, isError }
///   - meta     : { role, ts, summary }                          （会话元数据/压缩摘要）
///
/// 事件脊柱（只负责记录执行轨迹，不参与对话重建；所有读取侧对未知 role 静默忽略）：
///   - turn/start      : { role, ts, turn, model }
///   - turn/end        : { role, ts, turn, outcome, replyChars, steps, interrupted? }   （interrupted:true = 用户中断/取消，该轮仍按未完成提示）
///   - step/start      : { role, ts, turn, step }
///   - step/end        : { role, ts, turn, step, toolCalls }
///   - request/header  : { role, ts, turn, step, attempt, model, messages, estimatedTokens, maxTokens, streaming, calibratedTokens? }
///   - assistant/attempt: { role, ts, turn, step, attempt, outcome, latencyMs, contentChars, toolCalls, error?, finishReason? }
///   - notice          : { role, ts, turn, step, level, content }   （过程告警落盘：如输出截断可能让工具参数残缺）
///   - deliverables/presented: { role, ts, turn, files:[{path, description}] }   （present 声明的交付物）
///   - workspace/changes: { role, ts, turn, files:[{path, action, added, removed, deleted}], added, removed }
///   - session/title   : { role, ts, title }                    （首条用户消息压成的会话标题）
///   - job/registered  : { role, ts, jobId, pid, command, logPath, startedAt }   （后台任务已启动）
///   - job/settled     : { role, ts, jobId, pid, outcome, exitCode, durationMs } （后台任务已结算，终态）
///   - goal/change     : { role, ts, operation, goal?, clearedId?, clearedRevision?, reason? } （跨轮目标变更，唯一真源）
///   - goal/round      : { role, ts, goalId, round, maxRounds, content }         （自动续行注入的提示词）
///   - workflow/run-start : { role, ts, turn, runId, name, nodeCount, maxParallel }
///   - workflow/node-start: { role, ts, turn, runId, seq, nodeId, phase }
///   - workflow/node-end  : { role, ts, turn, runId, seq, nodeId, phase, outcome, steps, durationMs, error }
///   - workflow/run-end   : { role, ts, turn, runId, name, outcome, durationMs, error }
///   - notification    : { role, ts, content }                   （系统注入的完成通知，非用户消息）
///
/// 兼容策略：<see cref="CurrentVersion"/> 为当前文件版本；旧会话没有 header 时按 v0 读取，
/// **不回写、不迁移**——只在新文件第一次写入前补 header，旧文件保持原样继续可续聊。
/// </summary>
public sealed class SessionStore
{
    private const string FileExt = ".jsonl";

    /// <summary>当前会话文件格式版本（header.version）。v0 = 无 header 的旧文件。</summary>
    public const int CurrentVersion = 1;

    /// <summary>
    /// 文件级元数据 role：header 与事件脊柱。它们不是对话内容，
    /// 不参与历史重建、不计入 <see cref="TrimTrailing"/> 的回退条数。
    /// </summary>
    private static readonly HashSet<string> MetadataRoles = new(StringComparer.OrdinalIgnoreCase)
    {
        "header", "turn/start", "turn/end", "step/start", "step/end", "request/header", "assistant/attempt",
        "notice",
        "deliverables/presented", "workspace/changes", "session/title",
        "job/registered", "job/settled", "goal/change", "goal/round",
        "workflow/run-start", "workflow/node-start", "workflow/node-end", "workflow/run-end",
        "compaction",
    };

    /// <summary>判断一行记录的 role 是否属于文件级元数据（header/事件脊柱）。解析失败按非元数据处理。</summary>
    internal static bool IsMetadataRole(string? role) => !string.IsNullOrEmpty(role) && MetadataRoles.Contains(role);

    /// <summary>从原始行里取 role（坏行返回空串，调用方按普通记录处理）。</summary>
    private static string ReadRole(string line)
    {
        try
        {
            using var doc = JsonDocument.Parse(line);
            var root = doc.RootElement;
            if (root.ValueKind != JsonValueKind.Object) return "";
            return root.TryGetProperty("role", out var r) && r.ValueKind == JsonValueKind.String
                ? r.GetString() ?? ""
                : "";
        }
        catch
        {
            return "";
        }
    }

    /// <summary>
    /// 从原始行里取最大的 turn 编号（续聊时恢复编号，避免新一轮又和旧记录撞号）。
    /// 纯函数，坏行/非 turn/start 行一律跳过。
    /// </summary>
    public static int MaxTurnNumber(IReadOnlyList<string>? lines)
    {
        var max = 0;
        if (lines is null) return 0;
        foreach (var line in lines)
        {
            if (string.IsNullOrWhiteSpace(line)) continue;
            try
            {
                using var doc = JsonDocument.Parse(line);
                var root = doc.RootElement;
                if (root.ValueKind != JsonValueKind.Object) continue;
                if (!root.TryGetProperty("role", out var roleEl) || roleEl.ValueKind != JsonValueKind.String
                    || !string.Equals(roleEl.GetString(), "turn/start", StringComparison.OrdinalIgnoreCase))
                    continue;
                if (root.TryGetProperty("turn", out var turnEl) && turnEl.TryGetInt32(out var turn) && turn > max)
                    max = turn;
            }
            catch
            {
                // 坏行跳过
            }
        }
        return max;
    }

    /// <summary>会话概要（列表展示用）。</summary>
    public sealed record SessionInfo(
        string Id,            // 文件名（不含扩展名）
        string FilePath,      // 完整路径
        DateTime CreatedAt,   // 首个消息时间
        int MessageCount,     // 消息条数（不含 meta）
        string Summary,       // 会话标题（旧会话回退首条用户消息/摘要）
        string SourceDir = ""); // 所属目录（当前目录为 ""，跨构建目录时是完整路径）

    /// <summary>单条记录的统一字段名。</summary>
    private static readonly JsonSerializerOptions JsonOpts = new() { WriteIndented = false };

    /// <summary>
    /// 会话文件写入编码：UTF-8 <b>不带 BOM</b>。<see cref="Encoding.UTF8"/> 在**新建文件**时会写入
    /// <c>EF BB BF</c>，而 JSONL 的首行必须是可以直接解析的纯 JSON——带 BOM 后 Python 的
    /// <c>json.loads</c> 直接抛 <c>Unexpected UTF-8 BOM</c>、<c>jq</c> 也解析失败，会话文件就无法被
    /// 外部工具链读取（Claude Code 的 .jsonl 同样没有 BOM）。读侧不受影响：
    /// <c>StreamReader</c>/<c>File.ReadLines</c> 默认会识别并剥掉 BOM，所以旧文件仍可正常续聊。
    /// </summary>
    private static readonly Encoding NoBomUtf8 = new UTF8Encoding(false);

    private readonly string _sessionsDir;
    private string _activeFile;
    private readonly object _lock = new();
    // 磁盘 IO 锁：串行化「追加一行」与「整份重写」的落盘顺序（追加不能插进 TrimTrailing 的重写里），
    // 与 _lock（只保护 _headerEnsuredFile 这类内存状态）分开，热路径的锁临界区只有一次比较。
    private readonly object _ioGate = new();

    /// <summary>
    /// 旧版本存放会话的目录（<c>bin/&lt;配置&gt;/*/Sessions</c>）。会话迁到用户级状态目录后，
    /// 这里只用于「跨构建查找」兜底——用户仍可能用旧构建跑过、或迁移被跳过。
    /// </summary>
    private readonly IReadOnlyList<string> _legacyDirs;

    /// <summary>当前会话 ID（文件名，不含扩展名）。</summary>
    public string SessionId { get; private set; }

    /// <summary>会话标题最大字符数（超出截断并加 …）。</summary>
    public const int TitleMaxChars = 30;

    /// <summary>
    /// 当前会话标题：首条用户消息压成 ≤30 字。旧会话载入时从首条用户消息推导；
    /// 还没有任何用户消息时为 null（状态栏回退显示会话 ID）。
    /// </summary>
    public string? Title { get; private set; }

    /// <summary>会话存储目录。</summary>
    public string SessionsDir => _sessionsDir;

    /// <summary>
    /// 派生会话的源 ID（仅 <c>--fork-session</c> 且指定了 <c>--resume</c>/<c>--continue</c> 时有值）。
    /// </summary>
    public string? ForkedFrom { get; private set; }

    /// <summary>派生时是否成功复制了源会话记录（false 表示源不存在，实际已是全新会话）。</summary>
    public bool ForkCopied { get; private set; }

    /// <summary>
    /// 是否落盘（<c>--no-session-persistence</c> 时为 false）：所有写入都是空操作，
    /// 不会创建/修改任何会话文件；<see cref="SessionId"/> 仍然给出（供日志/JSON 结果展示）。
    /// </summary>
    public bool PersistEnabled { get; }

    /// <summary>
    /// 新建或载入会话。
    /// </summary>
    /// <param name="sessionsRoot">会话目录（脚本目录/Sessions）。</param>
    /// <param name="resumeId">要续聊的会话 ID；为 null/空则新建。</param>
    /// <param name="fork">
    /// <c>--fork-session</c>：把 <paramref name="resumeId"/> 的记录**复制**到一个新会话再从那里继续，
    /// 原会话文件保持不变（它可能还在别处被用，写回去会污染历史）。
    /// </param>
    /// <param name="persist">
    /// <c>--no-session-persistence</c>：为 false 时不落盘（写入空操作、载入为空，连目录都不建）。
    /// 与 <paramref name="resumeId"/>/<paramref name="fork"/> 互斥，由 <see cref="CliOptions"/> 在解析期保证。
    /// </param>
    /// <param name="legacyDirs">
    /// 旧版本存放会话的目录（供跨构建查找兜底）；null = 从当前运行目录推导 <c>bin/**/Sessions</c>。
    /// </param>
    /// <param name="workingRoot">
    /// 本次运行的**绝对**工作目录，写进文件头（<c>cwd</c>）。会话日志因此能自证「在哪跑的」——
    /// 实测会话 20261211-110721 结束时用户问「为什么没在我指定的文件夹里开发」，
    /// 而文件头只有版本号：程序、用户、复盘者三方都拿不到这个坐标，只能靠状态目录反推。
    /// 旧 v0 文件不补写；续聊既有会话时沿用原头（它记录的是那次运行的位置）。
    /// </param>
    public SessionStore(string sessionsRoot, string? resumeId = null, bool fork = false, bool persist = true,
        IReadOnlyList<string>? legacyDirs = null, string? workingRoot = null)
    {
        _sessionsDir = sessionsRoot ?? throw new ArgumentNullException(nameof(sessionsRoot));
        PersistEnabled = persist;
        _workingRoot = string.IsNullOrWhiteSpace(workingRoot) ? null : workingRoot;
        // --no-session-persistence 连目录都不建：不落盘就该真正零痕迹（此前会留下空 Sessions/）
        if (persist) Directory.CreateDirectory(_sessionsDir);

        // 旧版本把会话存在运行目录（bin/<配置>/net10.0/Sessions）里，这里保留跨构建查找兜底；
        // 新版本的状态目录通常在用户级，不会出现在这些旧路径中（迁移后来源应为空）。
        _legacyDirs = legacyDirs ?? StateRoot.LegacySessionDirs(AppContext.BaseDirectory);

        if (!persist)
        {
            // 不落盘：给一个一眼能认出的临时 ID（结果 JSON 里可追溯），但不复制、不建文件；
            // 后续 Append* 全部空操作。带随机后缀，避免并发 CI 运行拿到同一个 ID。
            SessionId = $"ephemeral-{DateTime.Now:yyyyMMdd-HHmmss}-{Guid.NewGuid().ToString("N")[..4]}";
            _activeFile = Path.Combine(_sessionsDir, SessionId + FileExt);
        }
        else if (string.IsNullOrWhiteSpace(resumeId))
        {
            SessionId = UniqueSessionId();
            _activeFile = Path.Combine(_sessionsDir, SessionId + FileExt);
        }
        else if (fork)
        {
            var sourceId = SanitizeId(resumeId);
            var sourceFile = Path.Combine(_sessionsDir, sourceId + FileExt);
            // 跨构建（Debug/Release）定位出的会话同样可以派生：复制进当前目录，之后就是普通会话
            if (!File.Exists(sourceFile))
                sourceFile = FindSessionAcrossBuilds(sourceId) ?? sourceFile;

            SessionId = UniqueSessionId();
            _activeFile = Path.Combine(_sessionsDir, SessionId + FileExt);
            ForkedFrom = sourceId;
            if (File.Exists(sourceFile))
            {
                try
                {
                    File.Copy(sourceFile, _activeFile, overwrite: false);
                    ForkCopied = true;
                }
                catch
                {
                    // 复制失败退化为空会话：宁可丢历史，也不能把新内容写回源会话
                    ForkCopied = false;
                }
            }
        }
        else
        {
            SessionId = SanitizeId(resumeId);
            var file = Path.Combine(_sessionsDir, SessionId + FileExt);
            // 当前构建目录找不到时，跨构建目录（Debug/Release）查找——用户常记混用了哪个构建
            _activeFile = File.Exists(file) ? file : (FindSessionAcrossBuildsIfMissing(SessionId) ?? file);
        }

        // 续聊/派生时先把已有标题读回来：否则续聊后首条新消息会被误当成「首条用户消息」，
        // 把会话标题写成第二句而不是会话真正的第一句。
        if (PersistEnabled && File.Exists(_activeFile)) CaptureTitleFromFile();

        DebugLog.Write(DebugLog.Category.Session,
            $"会话初始化 id={SessionId} persist={PersistEnabled} fork={ForkedFrom ?? "-"} file={_activeFile}");
    }

    /// <summary>生成新的会话 ID（同一秒内重复时追加序号，绝不复用已有文件）。</summary>
    private string UniqueSessionId()
    {
        var id = DateTime.Now.ToString("yyyyMMdd-HHmmss");
        var candidate = id;
        for (var i = 2; File.Exists(Path.Combine(_sessionsDir, candidate + FileExt)); i++)
            candidate = $"{id}-{i}";
        return candidate;
    }

    /// <summary>仅在 _activeFile 不存在时做跨构建查找，返回命中的完整路径；找不到返回 null。</summary>
    private string? FindSessionAcrossBuildsIfMissing(string id)
    {
        if (File.Exists(_activeFile)) return null;
        var found = FindSessionAcrossBuilds(id);
        return found;
    }

    private static string SanitizeId(string id) =>
        Path.GetFileNameWithoutExtension(id.Trim());

    /// <summary>
    /// 切换到另一个会话作为当前活动会话（供 /resume 用）。
    /// 优先在当前 Sessions 目录查找；找不到时跨构建目录搜索（Debug/Release）——
    /// 因为运行目录（bin/<Cfg>/net10.0/）各自独立存 Sessions，用户往往会记错用了哪个构建。
    /// 跨目录找到时会把 SessionId/File 切换过去（副本不在当前目录，不会误写回）。
    /// </summary>
    public void Resume(string resumeId, Action<string>? notify = null)
    {
        if (!PersistEnabled) return;   // 不落盘时没有会话可切
        var id = SanitizeId(resumeId);
        if (string.IsNullOrWhiteSpace(id)) return;

        var file = Path.Combine(_sessionsDir, id + FileExt);
        if (File.Exists(file))
        {
            SessionId = id;
            _activeFile = file;
            ResetTitleForActiveFile();
            DebugLog.Write(DebugLog.Category.Session, $"切换会话 id={id} file={file}");
            return;
        }

        var found = FindSessionAcrossBuilds(id);
        if (found is not null)
        {
            notify?.Invoke($"    ↳ 已从其它构建目录找到会话: {found}");
            _activeFile = found;
            SessionId = id;
            ResetTitleForActiveFile();
            DebugLog.Write(DebugLog.Category.Session, $"切换会话 id={id} 跨构建 file={found}");
        }
    }

    /// <summary>当前会话是否已锁定到指定 ID（.jsonl 既可能在当前目录，也可能是跨构建定位出的路径）。</summary>
    public bool IsActiveFile(string id)
    {
        var sanitized = SanitizeId(id);
        return string.Equals(SessionId, sanitized, StringComparison.OrdinalIgnoreCase);
    }

    /// <summary>
    /// 在旧版本的 session 目录里搜索同名会话（跨 Debug/Release 等构建目录）。
    /// 旧布局是 <c>bin/&lt;Config&gt;/net10.0/Sessions</c>；新版本已把这些会话迁移到用户级状态目录，
    /// 这里只作兜底（迁移被跳过、或用户还在用旧构建写的会话）。返回完整路径；找不到返回 null。
    /// </summary>
    private string? FindSessionAcrossBuilds(string id)
    {
        var name = id + FileExt;
        foreach (var dir in EnumerateLegacyDirs())
        {
            try
            {
                var cand = Path.Combine(dir, name);
                if (File.Exists(cand) && !string.Equals(cand, _activeFile, StringComparison.OrdinalIgnoreCase))
                    return cand;
            }
            catch
            {
                // 单个目录不可读不影响其它候选
            }
        }
        return null;
    }

    /// <summary>旧版本会话目录（排除当前会话目录本身，避免把自己当「跨构建」重复列一遍）。</summary>
    private IEnumerable<string> EnumerateLegacyDirs()
    {
        foreach (var dir in _legacyDirs)
        {
            if (string.Equals(dir, _sessionsDir, StringComparison.OrdinalIgnoreCase)) continue;
            yield return dir;
        }
    }

    // ------------------------------------------------------------------
    // 会话列表
    // ------------------------------------------------------------------

    /// <summary>列出所有会话，按创建时间倒序。当前目录内的会话排在前面；跨构建目录的会话也会带出。</summary>
    public IReadOnlyList<SessionInfo> ListSessions(bool includeCrossBuild = true)
    {
        var list = new List<SessionInfo>();
        if (Directory.Exists(_sessionsDir))
        {
            foreach (var file in Directory.EnumerateFiles(_sessionsDir, "*" + FileExt))
            {
                var info = ReadSessionSummary(file);
                if (info is not null) list.Add(info);
            }
        }

        if (includeCrossBuild)
        {
            foreach (var file in ListCrossBuildSessionFiles())
            {
                var info = ReadSessionSummary(file);
                if (info is null) continue;
                // 跳过已在当前目录的同名会话（避免重复）
                if (list.Any(x => string.Equals(x.Id, info.Id, StringComparison.OrdinalIgnoreCase)))
                    continue;
                list.Add(info with { SourceDir = Path.GetDirectoryName(file) ?? "" });
            }
        }

        return list.OrderByDescending(s => s.CreatedAt).ToList();
    }

    /// <summary>
    /// 找最近一次有内容的会话 ID（<c>-c/--continue</c> 用）。
    /// 排序口径与 <see cref="ListSessions"/> 一致（创建时间倒序），并包含跨构建目录。
    /// 只做读操作，不会新建会话文件。
    /// </summary>
    public static string? FindLatestSessionId(string sessionsRoot, bool includeCrossBuild = true)
    {
        if (string.IsNullOrWhiteSpace(sessionsRoot) || !Directory.Exists(sessionsRoot))
            return null;
        var probe = new SessionStore(sessionsRoot);
        return probe.ListSessions(includeCrossBuild).FirstOrDefault()?.Id;
    }

    /// <summary>列出旧版本会话目录里存在的 <会话ID>.jsonl 完整路径（供 /sessions 展示辅助）。</summary>
    public IReadOnlyList<string> ListCrossBuildSessionFiles()
    {
        var files = new List<string>();
        foreach (var dir in EnumerateLegacyDirs())
        {
            try
            {
                foreach (var f in new DirectoryInfo(dir).EnumerateFiles("*" + FileExt))
                    files.Add(f.FullName);
            }
            catch
            {
                // 单个目录不可读不影响其它候选
            }
        }
        return files.Distinct().ToList();
    }

    /// <summary>
    /// 在全部已保存会话里搜索关键词（当前目录优先，其次跨构建目录）。
    /// 返回命中列表，按会话创建时间倒序、会话内按行号升序。
    /// </summary>
    public IReadOnlyList<SessionHit> Search(string keyword, int maxResults = 100)
    {
        var hits = new List<SessionHit>();
        if (string.IsNullOrWhiteSpace(keyword) || maxResults <= 0) return hits;

        foreach (var (id, file) in EnumerateSearchTargets())
        {
            if (hits.Count >= maxResults) break;
            try
            {
                var remaining = maxResults - hits.Count;
                // File.ReadLines 惰性逐行读取：命中够了就停止，不会把整个文件读进内存
                hits.AddRange(SessionSearch.SearchLines(id, File.ReadLines(file, Encoding.UTF8), keyword, remaining));
            }
            catch
            {
                // 单个文件损坏/被占用不影响其它会话
            }
        }
        return hits;
    }

    /// <summary>搜索目标：当前 Sessions 目录 + 跨构建目录（同名去重），新会话在前。</summary>
    private IEnumerable<(string Id, string File)> EnumerateSearchTargets()
    {
        var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        var files = new List<string>();

        if (Directory.Exists(_sessionsDir))
        {
            files.AddRange(Directory.EnumerateFiles(_sessionsDir, "*" + FileExt)
                .OrderByDescending(f => f, StringComparer.OrdinalIgnoreCase));
        }
        foreach (var file in ListCrossBuildSessionFiles())
            files.Add(file);

        foreach (var file in files)
        {
            var id = Path.GetFileNameWithoutExtension(file);
            if (!seen.Add(id)) continue;
            yield return (id, file);
        }
    }

    private static SessionInfo? ReadSessionSummary(string file)
    {
        try
        {
            var id = Path.GetFileNameWithoutExtension(file);
            DateTime created = default;
            int count = 0;
            string summary = "";
            string title = "";
            using var reader = new StreamReader(file, Encoding.UTF8);
            string? line;
            while ((line = reader.ReadLine()) is not null)
            {
                if (string.IsNullOrWhiteSpace(line)) continue;
                using var doc = JsonDocument.Parse(line);
                var root = doc.RootElement;
                var role = root.TryGetProperty("role", out var r) ? r.GetString() : "";
                var ts = root.TryGetProperty("ts", out var t) && t.TryGetDateTime(out var dt) ? dt : default;
                if (created == default && ts != default) created = ts;

                switch (role)
                {
                    case "session/title":
                    {
                        var value = root.TryGetProperty("title", out var tv) ? tv.GetString() : "";
                        if (!string.IsNullOrWhiteSpace(value)) title = value;
                        break;
                    }
                    case "user":
                    {
                        count++;
                        var c = root.TryGetProperty("content", out var cc) ? cc.GetString() : "";
                        if (summary.Length == 0 && !string.IsNullOrWhiteSpace(c))
                            summary = c.Length > 60 ? c[..60] + "…" : c;
                        break;
                    }
                    case "assistant" or "tool_call" or "tool_result":
                        count++;
                        break;
                    case "meta":
                        if (summary.Length == 0)
                        {
                            var s = root.TryGetProperty("summary", out var sv) ? sv.GetString() : "";
                            if (!string.IsNullOrWhiteSpace(s))
                                summary = s.Length > 60 ? s[..60] + "…" : s;
                        }
                        break;
                }
            }
            // 标题是会话身份的显示名，优先于首条消息截断摘要（旧会话没有标题事件才回退）
            if (title.Length > 0)
                summary = title.Length > 60 ? title[..60] + "…" : title;
            return new SessionInfo(id, file, created, count, summary);
        }
        catch
        {
            return null;
        }
    }

    // ------------------------------------------------------------------
    // 写入
    // ------------------------------------------------------------------

    /// <summary>
    /// 向当前会话追加一行（线程安全）。新文件首次写入前自动补 <c>header</c> 行。
    /// 记录用 <see cref="JsonObject"/> 拼（AOT 下不能反射序列化匿名对象）：键按写入顺序输出，
    /// null 写 <c>null</c>，DateTime 与序列化器同格式——与原先匿名对象的输出逐字节一致，旧会话照常可读。
    /// </summary>
    public void AppendLine(JsonObject record)
    {
        if (!PersistEnabled) return;   // --no-session-persistence：写得再多也不落盘
        var json = record.ToJsonString(JsonOpts);
        lock (_ioGate)
        {
            var file = _activeFile;
            if (!HeaderEnsured(file)) EnsureHeader(file);
            File.AppendAllText(file, json + Environment.NewLine, NoBomUtf8);
        }
    }

    private bool HeaderEnsured(string file)
    {
        lock (_lock) return string.Equals(_headerEnsuredFile, file, StringComparison.Ordinal);
    }

    /// <summary>
    /// 惰性写文件头：仅当目标文件不存在或为空时写一条
    /// <c>{"role":"header","version":1,"ts":…,"cwd":"…"}</c>。
    /// 旧会话（v0，已有内容但没有 header）**不补写、不重写**，保持原样继续可读。
    /// </summary>
    /// <summary>写文件头（调用方须持有 _ioGate；快照 _activeFile，避免中途换会话写错文件）。</summary>
    private void EnsureHeader(string file)
    {
        // 每条记录都会走到这里；同一文件确认过非空后就不再查文件系统（原先每行一次 Exists + FileInfo）。
        // 切换会话时 _activeFile 变了自然失效；TrimTrailing 可能把文件清空，会主动作废。
        if (HeaderEnsured(file)) return;
        try
        {
            if (!File.Exists(file) || new FileInfo(file).Length == 0)
            {
                var header = new JsonObject
                {
                    ["role"] = "header", ["version"] = CurrentVersion, ["ts"] = DateTime.Now,
                };
                // 绝对工作目录：会话文件据此自证运行位置（旧文件没有这一项，读取侧不依赖它）。
                if (_workingRoot is not null)
                    header["cwd"] = _workingRoot;
                File.AppendAllText(file, header.ToJsonString(JsonOpts) + Environment.NewLine, NoBomUtf8);
            }
            lock (_lock) _headerEnsuredFile = file;
        }
        catch
        {
            // 头部写失败不影响后续记录追加（退化为 v0 文件）
        }
    }

    /// <summary>本次运行的绝对工作目录（写进文件头 <c>cwd</c>）；未提供时为 null。</summary>
    private readonly string? _workingRoot;

    /// <summary>已确认带文件头（或为不补头的旧版非空文件）的会话文件；null = 需重新检查。</summary>
    private string? _headerEnsuredFile;

    /// <summary>
    /// 追加用户消息。新会话的第一条用户消息会顺带写一条 <c>session/title</c> 事件
    /// （首条消息压成 ≤30 字），供 <c>/sessions</c>、<c>/resume</c> 选择器与状态栏 <c>{session}</c> 统一展示。
    /// </summary>
    public void AppendUser(string content)
    {
        AppendLine(new JsonObject { ["role"] = "user", ["ts"] = DateTime.Now, ["content"] = content });
        AppendTitleIfFirst(content);
    }

    private void AppendTitleIfFirst(string content)
    {
        if (!PersistEnabled || Title is not null) return;
        var title = MakeTitle(content);
        if (title.Length == 0) return;
        Title = title;
        AppendLine(new JsonObject { ["role"] = "session/title", ["ts"] = DateTime.Now, ["title"] = title });
    }

    /// <summary>切换会话后重置标题状态并立即从目标文件恢复。</summary>
    private void ResetTitleForActiveFile()
    {
        Title = null;
        CaptureTitleFromFile();
    }

    /// <summary>
    /// 从已有会话文件恢复标题（只读到首条 user 或 session/title 即停，不整篇读取）。
    /// 解析失败/读不到文件时静默放弃——标题只是展示信息，不能影响会话加载。
    /// </summary>
    private void CaptureTitleFromFile()
    {
        try
        {
            if (!File.Exists(_activeFile)) return;
            foreach (var line in File.ReadLines(_activeFile, Encoding.UTF8))
            {
                if (string.IsNullOrWhiteSpace(line)) continue;
                try
                {
                    using var doc = JsonDocument.Parse(line);
                    var root = doc.RootElement;
                    if (root.ValueKind != JsonValueKind.Object) continue;
                    var role = root.TryGetProperty("role", out var r) && r.ValueKind == JsonValueKind.String
                        ? r.GetString()
                        : null;
                    if (string.Equals(role, "session/title", StringComparison.OrdinalIgnoreCase))
                    {
                        var t = root.TryGetProperty("title", out var tv) && tv.ValueKind == JsonValueKind.String
                            ? tv.GetString()
                            : null;
                        if (!string.IsNullOrWhiteSpace(t)) Title = t.Length > TitleMaxChars ? MakeTitle(t) : t;
                        return;
                    }
                    if (string.Equals(role, "user", StringComparison.OrdinalIgnoreCase))
                    {
                        var c = root.TryGetProperty("content", out var cv) && cv.ValueKind == JsonValueKind.String
                            ? cv.GetString()
                            : null;
                        var derived = MakeTitle(c);
                        if (derived.Length > 0) Title = derived;
                        return;
                    }
                }
                catch
                {
                    // 坏行跳过，继续找
                }
            }
        }
        catch
        {
            // 读不到就当没有标题
        }
    }

    /// <summary>
    /// 把首条用户消息压成一行标题：空白（含换行/制表）折叠为单个空格，超 <see cref="TitleMaxChars"/> 字截断加 …。
    /// 纯函数，供 E2E 直接验证。
    /// </summary>
    internal static string MakeTitle(string? content)
    {
        if (string.IsNullOrWhiteSpace(content)) return "";
        var sb = new StringBuilder(Math.Min(content.Length, TitleMaxChars + 8));
        var pendingSpace = false;
        foreach (var ch in content)
        {
            if (char.IsWhiteSpace(ch))
            {
                pendingSpace = sb.Length > 0;
                continue;
            }
            if (pendingSpace)
            {
                sb.Append(' ');
                pendingSpace = false;
            }
            sb.Append(ch);
        }
        var text = sb.ToString();
        return text.Length > TitleMaxChars ? text[..(TitleMaxChars - 1)] + "…" : text;
    }

    /// <summary>
    /// 从已在内存里的会话行恢复标题：优先最后一条 <c>session/title</c> 事件，
    /// 旧会话没有该事件时用首条用户消息推导。已有标题时不覆盖（续聊/回退不改会话身份）。
    /// </summary>
    internal void CaptureTitle(IReadOnlyList<string>? lines)
    {
        if (Title is not null || lines is null) return;
        string? eventTitle = null;
        string? firstUser = null;
        foreach (var line in lines)
        {
            if (string.IsNullOrWhiteSpace(line)) continue;
            try
            {
                using var doc = JsonDocument.Parse(line);
                var root = doc.RootElement;
                if (root.ValueKind != JsonValueKind.Object) continue;
                var role = root.TryGetProperty("role", out var r) && r.ValueKind == JsonValueKind.String
                    ? r.GetString()
                    : null;
                if (string.Equals(role, "session/title", StringComparison.OrdinalIgnoreCase))
                {
                    var t = root.TryGetProperty("title", out var tv) && tv.ValueKind == JsonValueKind.String
                        ? tv.GetString()
                        : null;
                    if (!string.IsNullOrWhiteSpace(t)) eventTitle = t;
                }
                else if (firstUser is null && string.Equals(role, "user", StringComparison.OrdinalIgnoreCase))
                {
                    firstUser = root.TryGetProperty("content", out var c) && c.ValueKind == JsonValueKind.String
                        ? c.GetString()
                        : null;
                }
            }
            catch
            {
                // 坏行跳过
            }
        }
        var derived = string.IsNullOrWhiteSpace(eventTitle) ? MakeTitle(firstUser) : eventTitle;
        Title = derived.Length == 0 ? null : derived;
    }

    public void AppendSystem(string content)
        => AppendLine(new JsonObject { ["role"] = "system", ["ts"] = DateTime.Now, ["content"] = content });
    /// <summary>
    /// 追加一条助手消息。<paramref name="partial"/> 表示这条不是本轮最终结论，而是工具调用前的
    /// **过程说明**（"我先看一下目录"）——它同样要落盘（<c>/resume</c>/<c>/export</c>/<c>/search</c>
    /// 才看得到模型的判断），但 <c>partial: true</c> 让它不被 <c>/stats</c>、<c>/usage</c> 当成一轮对话。
    /// 非 partial 的行保持原有形状不变（旧会话文件与新文件格式一致）。
    /// </summary>
    public void AppendAssistant(string content, bool partial = false)
    {
        var record = new JsonObject { ["role"] = "assistant", ["ts"] = DateTime.Now, ["content"] = content };
        if (partial) record["partial"] = true;
        AppendLine(record);
    }

    /// <summary>
    /// 追加一条模型用量记录（每个模型一轮一条）。供 <c>/usage</c> 跨会话统计——
    /// 用量只是旁路数据，不参与对话重建（<see cref="AgentService"/> 的 switch 默认分支会忽略它）。
    /// </summary>
    public void AppendUsage(string model, TokenUsage usage)
    {
        if (usage.Requests == 0) return;
        AppendLine(new JsonObject
        {
            ["role"] = "usage",
            ["ts"] = DateTime.Now,
            ["model"] = model,
            ["prompt"] = usage.PromptTokens,
            ["completion"] = usage.CompletionTokens,
            ["cached"] = usage.CachedTokens,
            ["reasoning"] = usage.ReasoningTokens,
            ["requests"] = usage.Requests,
        });
    }

    /// <summary>
    /// 追加一条提醒命中记录（一轮一条，只含本轮有增量的提醒）。供 <c>/stats</c> 跨会话统计——
    /// 与 <c>usage</c> 一样是旁路数据，不参与对话重建（重放时走 switch 默认分支忽略）。
    /// 用对象而不是字符串数组：将来要加「被关闭挡掉的次数」等字段时不用改解析。
    /// </summary>
    public void AppendNudgeHits(IReadOnlyDictionary<string, int> hits)
    {
        if (hits.Count == 0) return;
        var counts = new JsonObject();
        foreach (var (name, count) in hits)
            if (count > 0) counts[name] = count;
        AppendLine(new JsonObject { ["role"] = "nudge", ["ts"] = DateTime.Now, ["hits"] = counts });
    }

    /// <summary>记录模型请求的工具调用。参数按模型给出的键序写成对象（null 参数集写 <c>null</c>）。</summary>
    public void AppendToolCall(string plugin, string function, ToolArguments? arguments) =>
        AppendLine(new JsonObject
        {
            ["role"] = "tool_call", ["ts"] = DateTime.Now, ["plugin"] = plugin, ["function"] = function,
            ["arguments"] = AppJson.ToNode(arguments),
        });

    public void AppendToolResult(string plugin, string function, string? result, bool isError = false) =>
        AppendLine(new JsonObject
        {
            ["role"] = "tool_result", ["ts"] = DateTime.Now, ["plugin"] = plugin, ["function"] = function,
            ["result"] = result, ["isError"] = isError,
        });

    /// <summary>
    /// 记录任务清单快照。续聊时据此恢复编排：清单本来只在插件内存里，
    /// 长任务（前两步就可能几百行）重开后续不上，模型只剩「调用过哪些工具」。
    /// 空数组表示「已清空」，恢复时同样生效（不能让它退回上一版清单）。
    /// </summary>
    public void AppendTodo(IReadOnlyList<Plugins.TodoPlugin.TodoItem> items)
    {
        var array = new JsonArray();
        foreach (var i in items)
            array.Add((JsonNode)new JsonObject { ["content"] = i.Content, ["status"] = i.Status });
        AppendLine(new JsonObject { ["role"] = "todo", ["ts"] = DateTime.Now, ["items"] = array });
    }

    /// <summary>
    /// 记录用户已确认的一条决策（clarify / ask_questions 的答案）。用独立 role（不是 meta）：
    /// 摘要是模型的产物、会随压缩改写，而「用户拍板了什么」必须是不可改写的原始事实。
    /// 续聊 / /rewind 由 <see cref="DecisionLog.ParseFromLines"/> 回放恢复。
    /// </summary>
    public void AppendDecision(string question, string answer, IReadOnlyList<string>? supersedes = null)
    {
        // supersedes 只在新版、且确有其事时才写：旧会话行没有这个键，回放时按「没有取代」处理。
        var line = new JsonObject
        {
            ["role"] = "decision", ["ts"] = DateTime.Now, ["question"] = question, ["answer"] = answer,
        };
        if (supersedes is { Count: > 0 })
        {
            var array = new JsonArray();
            // 显式走 JsonNode 隐式转换（JsonValue 非泛型重载）；泛型 Add<T> 在 AOT/裁剪下有告警
            foreach (var q in supersedes) array.Add((JsonNode)q);
            line["supersedes"] = array;
        }
        AppendLine(line);
    }

    /// <summary>
    /// 记录执行计划（<c>show_intent</c> 展示时即记，<paramref name="confirmed"/> 标明用户是否真的点过头）。
    /// 与 decision 同一个理由用独立 role：计划正文不能只存在于会被摘要改写的模型正文里，
    /// 续聊 / /rewind 由 <see cref="DecisionLog.ParsePlanFromLines"/> 回放恢复。
    /// </summary>
    public void AppendPlan(string understanding, string plan, string? objective = null, bool confirmed = true) =>
        AppendLine(new JsonObject
        {
            ["role"] = "plan", ["ts"] = DateTime.Now,
            // objective 只有新版才写：旧会话行没有这个键，回放时退回 understanding（旧语义下它就是目标）。
            ["objective"] = objective is { Length: > 0 } ? objective : null,
            // status 同理：只在「展示即记录」时写，确认过的计划不带这个键（旧行也一样按已确认读）。
            ["status"] = confirmed ? null : DecisionLog.UnconfirmedMarker,
            ["understanding"] = understanding, ["plan"] = plan,
        });

    public void AppendMeta(string summary)
    {
        DebugLog.Write(DebugLog.Category.Session, $"摘要落盘 {summary?.Length ?? 0} 字符");
        AppendLine(new JsonObject { ["role"] = "meta", ["ts"] = DateTime.Now, ["summary"] = summary });
    }

    /// <summary>
    /// 记录系统注入的后台任务完成通知。用独立 role（不是 user）：重建历史时映射为带注入标记的
    /// User 消息，压缩摘要不会把它当成「用户最新指令」；导出/续聊复盘按「通知」渲染。
    /// </summary>
    public void AppendNotification(string content) =>
        AppendLine(new JsonObject { ["role"] = "notification", ["ts"] = DateTime.Now, ["content"] = content });

    // ------------------------------------------------------------------
    // 事件脊柱（turn / step / request / attempt）
    // 只记录执行轨迹，供审计与后续调度复用；不参与对话重建。
    // ------------------------------------------------------------------

    public void AppendTurnStart(int turn, string model) =>
        AppendLine(new JsonObject { ["role"] = "turn/start", ["ts"] = DateTime.Now, ["turn"] = turn, ["model"] = model });

    public void AppendTurnEnd(int turn, string outcome, int replyChars, int steps, bool interrupted = false)
    {
        var row = new JsonObject
        {
            ["role"] = "turn/end", ["ts"] = DateTime.Now, ["turn"] = turn, ["outcome"] = outcome,
            ["replyChars"] = replyChars, ["steps"] = steps,
        };
        // 只有中断（用户取消/异常）才写这个字段：正常收尾不多一列；
        // <see cref="SessionTimeline.DetectUnfinishedTurn"/> 看到 interrupted:true 的 turn/end 时
        // 不把该轮当成「正常结束」——被中断的轮仍算未完成，续聊时照常提示。
        if (interrupted) row["interrupted"] = true;
        AppendLine(row);
    }

    public void AppendStepStart(int turn, int step) =>
        AppendLine(new JsonObject { ["role"] = "step/start", ["ts"] = DateTime.Now, ["turn"] = turn, ["step"] = step });

    public void AppendStepEnd(int turn, int step, int toolCalls) =>
        AppendLine(new JsonObject
        {
            ["role"] = "step/end", ["ts"] = DateTime.Now, ["turn"] = turn, ["step"] = step, ["toolCalls"] = toolCalls,
        });

    /// <summary>
    /// 记录一次压缩尝试（成功、跳过、失败都记）。<c>outcome</c> 是结论码：summarized / structural /
    /// low-gain / no-safe-cut / hook-blocked / summary-error / summary-empty / negative-gain /
    /// summary-error-&gt;structural 等；<c>modelRequested</c> 表示是否发过摘要请求。
    /// 成功压缩另有 <c>meta</c> 行承载摘要正文，这里只记时序与收益，供复盘「时间花在哪」。
    /// <para>
    /// <c>error</c>：摘要请求失败的原因原文（异常类型 + 消息，见 <c>DescribeException</c>）。
    /// 结论码只说「哪一档失败」，说明不了「为什么」——会话 20261117-162111 有一次
    /// <c>summary-error-&gt;structural</c>（230,244 → 35,738 单位、38.5 秒），原因当时
    /// 只写进 <c>--debug</c> 日志，而那次没开 debug，事后完全无从复盘。
    /// 为空时不写这个字段（成功/跳过的行不该多出一列 null）。
    /// </para>
    /// <para>
    /// 字段名刻意用 <c>error</c> 而不是 <c>reason</c>：后者已被「触发原因」（manual / mid-turn / auto）占用。
    /// </para>
    /// </summary>
    public void AppendCompaction(
        int turn, int step, string reason, string outcome, long durationMs,
        long beforeUnits, long afterUnits, int messagesBefore, int messagesAfter,
        bool structural, bool modelRequested, string? error = null)
    {
        var row = new JsonObject
        {
            ["role"] = "compaction", ["ts"] = DateTime.Now, ["turn"] = turn, ["step"] = step,
            ["reason"] = reason, ["outcome"] = outcome, ["durationMs"] = durationMs,
            ["beforeUnits"] = beforeUnits, ["afterUnits"] = afterUnits,
            ["messagesBefore"] = messagesBefore, ["messagesAfter"] = messagesAfter,
            ["structural"] = structural, ["modelRequested"] = modelRequested,
        };
        if (!string.IsNullOrWhiteSpace(error))
            row["error"] = error.Length <= 200 ? error : error[..200] + "…";
        AppendLine(row);
    }

    /// <summary>
    /// 记一行请求头。<paramref name="estimatedTokens"/> 是**未校准**的原始估算单位
    /// （逐条消息字符累加，历史口径），<paramref name="calibratedTokens"/> 是按网关真实
    /// <c>prompt_tokens</c> 校准后、与 <see cref="AgentSettings.MaxContextTokens"/> 同口径的用量。
    ///
    /// 为什么要多记一个：压缩阈值比的是校准后的数，而复盘时只能看到估算值。实测会话
    /// 20261125-142447 末步 estimatedTokens = 153,886、阈值 120,000——看起来像「超了却没压缩」，
    /// 实际校准后约 86K，不压缩是正确的。只留一个数，事后每次都要重新推算才能判断。
    /// 校准值只在有样本时才给（首步还没有真实用量），此时不写该字段。
    /// </summary>
    public void AppendRequestHeader(
        int turn, int step, int attempt, string model, int messages, long estimatedTokens, int maxTokens, bool streaming,
        long? calibratedTokens = null)
    {
        var row = new JsonObject
        {
            ["role"] = "request/header", ["ts"] = DateTime.Now, ["turn"] = turn, ["step"] = step,
            ["attempt"] = attempt, ["model"] = model, ["messages"] = messages,
            ["estimatedTokens"] = estimatedTokens, ["maxTokens"] = maxTokens, ["streaming"] = streaming,
        };
        if (calibratedTokens is { } calibrated)
            row["calibratedTokens"] = calibrated;
        AppendLine(row);
    }

    public void AppendAttempt(
        int turn, int step, int attempt, string outcome, long latencyMs, int contentChars, int toolCalls,
        string? error = null, string? finishReason = null) =>
        AppendLine(new JsonObject
        {
            ["role"] = "assistant/attempt", ["ts"] = DateTime.Now, ["turn"] = turn, ["step"] = step,
            ["attempt"] = attempt, ["outcome"] = outcome, ["latencyMs"] = latencyMs,
            ["contentChars"] = contentChars, ["toolCalls"] = toolCalls, ["error"] = error,
            // finish_reason 原文（stop / length / tool_calls …）：复盘时据此判断这次回复是不是被
            // MaxTokens 截断的——只记 outcome=ok 看不出半句话被当成完整结论交付。
            ["finishReason"] = finishReason,
        });

    /// <summary>
    /// 记录一条过程告警（如 <see cref="OutputTruncation"/> 的「工具参数可能不完整」）。
    /// 与 <see cref="AppendNotification"/> 不同：不参与对话重建，只作执行轨迹留痕，
    /// 复盘时能看到当时确实警告过参数残缺（事件脊柱口径，见 <see cref="MetadataRoles"/>）。
    /// </summary>
    public void AppendNotice(int turn, int step, string level, string content) =>
        AppendLine(new JsonObject
        {
            ["role"] = "notice", ["ts"] = DateTime.Now, ["turn"] = turn, ["step"] = step,
            ["level"] = level, ["content"] = content,
        });

    /// <summary>记录模型声明的交付物（deliverables/presented）。只存路径与描述，不复制文件内容。</summary>
    public void AppendPresented(int turn, IReadOnlyList<(string Path, string Description)> files)
    {
        var array = new JsonArray();
        foreach (var f in files)
            array.Add((JsonNode)new JsonObject { ["path"] = f.Path, ["description"] = f.Description });
        AppendLine(new JsonObject
        {
            ["role"] = "deliverables/presented", ["ts"] = DateTime.Now, ["turn"] = turn, ["files"] = array,
        });
    }

    /// <summary>
    /// 记录后台任务启动（job/registered）。registered 必须早于该任务的任何输出与结算记录，
    /// 这样「只读会话文件」也能重建任务的生命周期，而不是要靠工具调用时间戳猜。
    /// </summary>
    public void AppendJobRegistered(string jobId, int pid, string command, string logPath, DateTime startedAt) =>
        AppendLine(new JsonObject
        {
            ["role"] = "job/registered", ["ts"] = DateTime.Now, ["jobId"] = jobId, ["pid"] = pid,
            ["command"] = command, ["logPath"] = logPath, ["startedAt"] = startedAt,
        });

    /// <summary>记录后台任务结算（job/settled，终态只写一次；durationMs 便于回看耗时）。</summary>
    public void AppendJobSettled(string jobId, int pid, string outcome, int? exitCode, long durationMs) =>
        AppendLine(new JsonObject
        {
            ["role"] = "job/settled", ["ts"] = DateTime.Now, ["jobId"] = jobId, ["pid"] = pid,
            ["outcome"] = outcome, ["exitCode"] = exitCode, ["durationMs"] = durationMs,
        });

    /// <summary>
    /// 记录一次跨轮目标变更（goal/change）。这是目标的唯一真源：续聊时严格回放这些事件即可还原状态。
    /// clear 是墓碑事件（goal 为空，clearedId/clearedRevision 记录被清除的目标）。
    /// </summary>
    public void AppendGoalChange(GoalChangeEvent change) =>
        AppendLine(new JsonObject
        {
            ["role"] = "goal/change",
            ["ts"] = DateTime.Now,
            ["operation"] = change.Operation,
            ["goal"] = change.Goal is not { } goal
                ? null
                : new JsonObject
                {
                    ["id"] = goal.Id,
                    ["revision"] = goal.Revision,
                    ["objective"] = goal.Objective,
                    ["phase"] = GoalStore.PhaseName(goal.Phase),
                    ["roundsStarted"] = goal.RoundsStarted,
                    ["maxGoalRounds"] = goal.MaxGoalRounds,
                    ["blockedReason"] = goal.BlockedReason is not { } blocked
                        ? null
                        : new JsonObject { ["code"] = blocked.Code, ["message"] = blocked.Message },
                    ["createdAt"] = goal.CreatedAt,
                    ["updatedAt"] = goal.UpdatedAt,
                },
            ["clearedId"] = change.ClearedId,
            ["clearedRevision"] = change.ClearedRevision,
            ["reason"] = change.Reason,
        });

    /// <summary>记录一轮自动续行的注入提示词（goal/round）。重建历史时映射为带注入标记的 User 消息。</summary>
    public void AppendGoalRound(string goalId, int round, int maxRounds, string content) =>
        AppendLine(new JsonObject
        {
            ["role"] = "goal/round", ["ts"] = DateTime.Now, ["goalId"] = goalId, ["round"] = round,
            ["maxRounds"] = maxRounds, ["content"] = content,
        });

    /// <summary>
    /// 记录工作流事件（workflow/run-start、node-start、node-end、run-end）。
    /// 按 Kind 写对应 role；未知 Kind 静默忽略。事件顺序即写入顺序，可直接回放执行轨迹。
    /// </summary>
    public void AppendWorkflowEvent(int turn, WorkflowEvent evt)
    {
        switch (evt.Kind)
        {
            case "run-start":
                AppendLine(new JsonObject
                {
                    ["role"] = "workflow/run-start", ["ts"] = DateTime.Now, ["turn"] = turn,
                    ["runId"] = evt.RunId, ["name"] = evt.Name, ["nodeCount"] = evt.NodeCount,
                    ["maxParallel"] = evt.MaxParallel,
                });
                break;
            case "node-start":
                AppendLine(new JsonObject
                {
                    ["role"] = "workflow/node-start", ["ts"] = DateTime.Now, ["turn"] = turn,
                    ["runId"] = evt.RunId, ["seq"] = evt.Seq, ["nodeId"] = evt.NodeId, ["phase"] = evt.Phase,
                });
                break;
            case "node-end":
                AppendLine(new JsonObject
                {
                    ["role"] = "workflow/node-end", ["ts"] = DateTime.Now, ["turn"] = turn,
                    ["runId"] = evt.RunId, ["seq"] = evt.Seq, ["nodeId"] = evt.NodeId, ["phase"] = evt.Phase,
                    ["outcome"] = evt.Outcome, ["steps"] = evt.Steps, ["durationMs"] = evt.DurationMs,
                    ["error"] = evt.Error,
                });
                break;
            case "run-end":
                AppendLine(new JsonObject
                {
                    ["role"] = "workflow/run-end", ["ts"] = DateTime.Now, ["turn"] = turn,
                    ["runId"] = evt.RunId, ["name"] = evt.Name, ["outcome"] = evt.Outcome,
                    ["durationMs"] = evt.DurationMs, ["error"] = evt.Error,
                });
                break;
        }
    }

    /// <summary>记录轮末的改动汇总（workspace/changes），供审计与后续调度复用。</summary>
    public void AppendWorkspaceChanges(
        int turn, IReadOnlyList<WorkspaceChangeFile> files, int added, int removed)
    {
        var array = new JsonArray();
        foreach (var f in files)
        {
            array.Add((JsonNode)new JsonObject
            {
                ["path"] = f.RelPath,
                ["action"] = f.Action,
                ["added"] = f.Added,
                ["removed"] = f.Removed,
                ["deleted"] = f.Deleted,
            });
        }
        AppendLine(new JsonObject
        {
            ["role"] = "workspace/changes", ["ts"] = DateTime.Now, ["turn"] = turn,
            ["files"] = array, ["added"] = added, ["removed"] = removed,
        });
    }

    // ------------------------------------------------------------------
    // 载入 / 回退
    // ------------------------------------------------------------------

    /// <summary>
    /// 载入会话的全部记录为原始 JSON 行（供重建 ChatHistory）。
    /// 无参时读<em>当前活动文件</em>（_activeFile，可能是跨构建定位出的路径）；
    /// 传 resumeId 时先查当前目录，再回退跨构建搜索。
    /// </summary>
    public IReadOnlyList<string> LoadRawLines(string? resumeId = null)
    {
        if (!PersistEnabled) return [];   // 不落盘：内存历史由调用方自己维护
        var file = ResolveLoadFile(resumeId);
        if (file is null || !File.Exists(file))
            return [];
        try
        {
            var lines = File.ReadAllLines(file, Encoding.UTF8)
                .Where(l => !string.IsNullOrWhiteSpace(l))
                // header 是文件级元数据：对所有记录级读取者（历史重建/导出/统计/测试）不可见。
                // 先用廉价子串预过滤，避免每行都 JsonDocument.Parse。
                .Where(l => !l.Contains("header", StringComparison.OrdinalIgnoreCase)
                            || !string.Equals(ReadRole(l), "header", StringComparison.OrdinalIgnoreCase))
                .ToList();
            CaptureTitle(lines);
            return lines;
        }
        catch
        {
            return [];
        }
    }

    /// <summary>
    /// 读取指定会话的原始 JSON 行，供跨会话引用（@session / read_session）使用。
    /// 与 <see cref="LoadRawLines"/> 的关键区别：**不调用 <see cref="CaptureTitle"/>**——
    /// 读别人的会话绝不能把它的标题写成当前会话的标题（当前会话身份不能被引用污染）。
    /// header 行同样过滤掉（文件级元数据，不参与正文渲染）。
    /// </summary>
    public IReadOnlyList<string> ReadSessionLines(string sessionId)
    {
        var file = ResolveLoadFile(sessionId);
        if (file is null || !File.Exists(file))
            return [];
        try
        {
            return File.ReadAllLines(file, Encoding.UTF8)
                .Where(l => !string.IsNullOrWhiteSpace(l))
                .Where(l => !l.Contains("header", StringComparison.OrdinalIgnoreCase)
                            || !string.Equals(ReadRole(l), "header", StringComparison.OrdinalIgnoreCase))
                .ToList();
        }
        catch
        {
            return [];
        }
    }

    /// <summary>
    /// 按 ID 取会话概要（当前目录优先、跨构建目录兜底），找不到返回 null。
    /// 供跨会话引用与 read_session 使用；只读，不切换当前会话。
    /// </summary>
    public SessionInfo? FindSession(string sessionId)
    {
        if (string.IsNullOrWhiteSpace(sessionId)) return null;
        var file = ResolveLoadFile(sessionId);
        if (file is null || !File.Exists(file)) return null;
        return ReadSessionSummary(file);
    }

    private string? ResolveLoadFile(string? resumeId)
    {
        // 未指定 resumeId：读当前活动文件（含跨构建定位结果）
        if (string.IsNullOrWhiteSpace(resumeId))
            return _activeFile;

        var id = SanitizeId(resumeId);
        var file = Path.Combine(_sessionsDir, id + FileExt);
        if (File.Exists(file)) return file;

        // 当前构建没有则跨构建找
        var found = FindSessionAcrossBuilds(id);
        return found ?? file;
    }

    /// <summary>
    /// 从当前会话文件末尾移除最后 <paramref name="n"/> 条<em>内容</em>记录（用于 /rewind 回退）。
    /// header 与事件脊柱行不算内容记录：它们会随切点之后的记录一起删除，但不会让
    /// 「/rewind 1」只删掉一条 turn/end 事件；文件头在任何情况下都保留。
    /// 返回实际移除的内容记录条数（与旧版语义一致——旧文件没有事件行，返回值不变）。
    /// </summary>
    public int TrimTrailing(int n)
    {
        if (!PersistEnabled || n <= 0) return 0;
        lock (_ioGate)
        {
            var file = _activeFile;
            if (!File.Exists(file)) return 0;
            var lines = File.ReadAllLines(file, Encoding.UTF8)
                .Where(l => !string.IsNullOrWhiteSpace(l)).ToList();
            if (lines.Count == 0) return 0;

            // 从尾部向前数「内容记录」；cut 指向最早被删的那条内容记录。
            var removedContent = 0;
            var cut = -1;
            for (var i = lines.Count - 1; i >= 0 && removedContent < n; i--)
            {
                if (IsMetadataRole(ReadRole(lines[i]))) continue;
                removedContent++;
                cut = i;
            }
            if (removedContent == 0 || cut < 0) return 0;

            var kept = lines.Take(cut).ToList();
            // 去掉切割后悬在末尾的事件行（但永远保留文件头）
            while (kept.Count > 1 && IsMetadataRole(ReadRole(kept[^1])))
                kept.RemoveAt(kept.Count - 1);

            DebugLog.Write(DebugLog.Category.Session,
                $"回退会话 请求={n} 实际内容记录={removedContent} 剩余行={kept.Count}");
            lock (_lock) _headerEnsuredFile = null;
            // 原子写入：回退会话是整份重写，写一半崩掉会把整段历史变成半截
            var text = kept.Count == 0 ? "" : string.Join(Environment.NewLine, kept) + Environment.NewLine;
            AtomicFile.WriteAllText(file, text, NoBomUtf8);
            return removedContent;
        }
    }

    // ------------------------------------------------------------------
    // 导出（/export）
    // ------------------------------------------------------------------

    /// <summary>
    /// 把当前会话导出为 Markdown。返回输出文件完整路径；失败/无内容时返回 null 并给出原因。
    /// 输出 UTF-8 无 BOM，直接覆盖同名文件。
    /// </summary>
    public string? ExportMarkdown(string outputPath, out string message)
    {
        try
        {
            var lines = LoadRawLines();
            if (lines.Count == 0)
            {
                message = "当前会话还没有任何记录，无需导出。";
                return null;
            }

            var full = Path.GetFullPath(outputPath);
            var dir = Path.GetDirectoryName(full);
            if (!string.IsNullOrEmpty(dir)) Directory.CreateDirectory(dir);

            var markdown = SessionExporter.RenderMarkdown(lines, SessionId, DateTime.Now);
            File.WriteAllText(full, markdown, new UTF8Encoding(false));
            // 记录条数只数真实对话记录（header/事件脊柱/session title 是文件元数据，不是记录）
            var records = lines.Count(l => !IsMetadataRole(ReadRole(l)));
            message = $"已导出 {records} 条记录到 {full}（{markdown.Length:N0} 字符）";
            return full;
        }
        catch (Exception ex)
        {
            message = $"导出失败: {ex.Message}";
            return null;
        }
    }

    /// <summary>原样复制当前会话的 JSONL（备份/外部分析用）。返回输出路径；失败返回 null。</summary>
    public string? ExportJsonl(string outputPath, out string message)
    {
        try
        {
            if (!File.Exists(_activeFile))
            {
                message = "当前会话还没有任何记录，无需导出。";
                return null;
            }

            var full = Path.GetFullPath(outputPath);
            var dir = Path.GetDirectoryName(full);
            if (!string.IsNullOrEmpty(dir)) Directory.CreateDirectory(dir);

            if (string.Equals(full, Path.GetFullPath(_activeFile), StringComparison.OrdinalIgnoreCase))
            {
                message = "导出路径与当前会话文件相同，已取消（会破坏原文件）。请换一个路径。";
                return null;
            }

            File.Copy(_activeFile, full, overwrite: true);
            message = $"已复制会话记录到 {full}";
            return full;
        }
        catch (Exception ex)
        {
            message = $"导出失败: {ex.Message}";
            return null;
        }
    }
}
