using System.Text;
using System.Text.Encodings.Web;
using System.Text.Json;
using System.Text.Json.Nodes;

namespace SKAgent.Core;

/// <summary>评审意见的来源：行内评审线程 / PR 讨论区评论 / 整篇评审结论。</summary>
public enum PrCommentKind
{
    /// <summary>行内评审线程（<c>reviewThreads</c>，带文件与行号，可标记已解决）。</summary>
    ReviewThread,
    /// <summary>PR 讨论区的普通评论（<c>gh pr view --json comments</c>）。</summary>
    IssueComment,
    /// <summary>review 的正文（<c>gh pr view --json reviews</c>，如「要求修改」时写的说明）。</summary>
    Review,
}

/// <summary>
/// 一条 PR 评审意见。行内线程带 <see cref="Path"/>/<see cref="Line"/> 与解决状态，
/// 讨论区评论与 review 正文只有作者和正文。
/// </summary>
public sealed record PrComment(
    PrCommentKind Kind,
    string Author,
    string Body,
    string? Path = null,
    int? Line = null,
    bool Resolved = false,
    bool Outdated = false,
    string? Url = null,
    string? State = null,
    int Replies = 0)
{
    /// <summary>评审状态的展示文案（仅 review 有效）。</summary>
    public string StateLabel => State?.ToUpperInvariant() switch
    {
        "APPROVED" => "已批准",
        "CHANGES_REQUESTED" => "要求修改",
        "COMMENTED" => "评论",
        "DISMISSED" => "已忽略",
        "PENDING" => "待提交",
        null or "" => "",
        _ => State!,
    };

    /// <summary>展示用位置：<c>src/a.cs:42</c> / <c>src/a.cs</c> / <c>评审意见（要求修改）</c> / <c>讨论评论</c>。</summary>
    public string Location
    {
        get
        {
            if (Path is { Length: > 0 })
                return Line is > 0 ? $"{Path}:{Line}" : Path;
            return Kind == PrCommentKind.Review
                ? StateLabel.Length > 0 ? $"评审意见（{StateLabel}）" : "评审意见"
                : "讨论评论";
        }
    }
}

/// <summary>PR 的元数据（<c>gh pr view --json number,title,url,state,isDraft,baseRefName,headRefName,reviewDecision</c>）。</summary>
public sealed record PrInfo(
    int Number,
    string Title,
    string Url,
    string State,
    bool IsDraft,
    string BaseRefName,
    string HeadRefName,
    string ReviewDecision)
{
    /// <summary>状态展示：草稿明确标成 <c>DRAFT</c>，否则用 OPEN / MERGED / CLOSED。</summary>
    public string StateLabel => IsDraft ? "DRAFT" : (State.Length > 0 ? State.ToUpperInvariant() : "UNKNOWN");

    /// <summary>评审状态展示（中文）。</summary>
    public string ReviewLabel => ReviewDecision.ToUpperInvariant() switch
    {
        "APPROVED" => "已批准",
        "CHANGES_REQUESTED" => "要求修改",
        "REVIEW_REQUIRED" => "待评审",
        "" => "无要求",
        _ => ReviewDecision,
    };

    /// <summary>分支流向展示：<c>feat/x → main</c>。</summary>
    public string BranchLabel => $"{HeadRefName} → {BaseRefName}";
}

/// <summary>
/// PR 评审意见：把 <c>gh pr view --json</c> 与 <c>gh api graphql</c> 的输出变成
/// 「哪些意见还没解决 + 每一条在哪 + 正文」，并拼成可以直接交给模型处理的任务提示。
///
/// 与 <see cref="PullRequestPlanner"/> 同一思路：**本类不执行任何 gh 命令、不访问网络**，
/// 解析 / 过滤 / 渲染 / 提示词全是可以离线测的纯函数；抓取与展示在命令层（<c>/pr-comments</c>）。
/// 所有解析对坏 JSON、缺字段、null 宽容，绝不抛异常。
/// </summary>
public static class PrComments
{
    /// <summary>摘要里单条正文的开头最多保留的字符数。</summary>
    public const int MaxBodyPreviewChars = 400;

    /// <summary>摘要里单条正文最多保留的行数。</summary>
    public const int MaxBodyPreviewLines = 8;

    /// <summary>交接给模型的提示里单条正文最多保留的字符数（比摘要宽，模型要看全）。</summary>
    public const int MaxBodyPromptChars = 4000;

    /// <summary>一次最多带入提示的意见条数（防止超长 PR 把上下文撑爆）。</summary>
    public const int MaxPromptComments = 60;

    /// <summary>行内线程查询（一个 PR 最多取 100 个线程 × 每线程 50 条回复）。</summary>
    public const string ReviewThreadsQuery =
        "query($owner:String!,$name:String!,$number:Int!){repository(owner:$owner,name:$name){" +
        "pullRequest(number:$number){reviewThreads(first:100){nodes{" +
        "isResolved isOutdated path line originalLine " +
        "comments(first:50){nodes{author{login} body url}}}}}}}";

    // ------------------------------------------------------------------
    // 解析（纯函数）
    // ------------------------------------------------------------------

    /// <summary>
    /// 解析 <c>gh pr view --json number,title,url,state,isDraft,baseRefName,headRefName,reviewDecision,comments,reviews</c>。
    /// 返回值里 <see cref="PrInfo"/> 为 null 表示整体不可用（此时 <c>Error</c> 有原因）；
    /// 评论列表即使元数据有问题也会尽量解析。
    /// </summary>
    public static (PrInfo? Info, IReadOnlyList<PrComment> Comments, string? Error) ParsePrView(string? json)
    {
        var comments = new List<PrComment>();
        if (string.IsNullOrWhiteSpace(json))
            return (null, comments, "输出为空");

        JsonNode? root;
        try
        {
            root = JsonNode.Parse(json);
        }
        catch (Exception ex)
        {
            return (null, comments, $"JSON 解析失败：{ex.Message}");
        }
        if (root is not JsonObject obj)
            return (null, comments, "输出不是 JSON 对象");

        var number = GetInt(obj, "number") ?? 0;
        if (number <= 0)
        {
            // gh 出错时通常是 {"message": "..."} 或空对象
            var message = GetStr(obj, "message");
            return (null, comments, message.Length > 0 ? message : "缺少 PR 编号");
        }

        var info = new PrInfo(
            number,
            GetStr(obj, "title"),
            GetStr(obj, "url"),
            GetStr(obj, "state"),
            GetBool(obj, "isDraft"),
            GetStr(obj, "baseRefName"),
            GetStr(obj, "headRefName"),
            GetStr(obj, "reviewDecision"));

        foreach (var item in Items(obj, "comments"))
        {
            var body = GetStr(item, "body");
            if (body.Trim().Length == 0)
                continue;
            comments.Add(new PrComment(
                PrCommentKind.IssueComment,
                GetStr(item["author"] as JsonObject, "login"),
                body,
                Url: GetStr(item, "url")));
        }

        foreach (var item in Items(obj, "reviews"))
        {
            var body = GetStr(item, "body");
            if (body.Trim().Length == 0)
                continue;
            comments.Add(new PrComment(
                PrCommentKind.Review,
                GetStr(item["author"] as JsonObject, "login"),
                body,
                State: GetStr(item, "state")));
        }

        return (info, comments, null);
    }

    /// <summary>
    /// 解析 <c>gh api graphql</c> 的 <c>reviewThreads</c> 结果。
    /// 每个线程合成一条 <see cref="PrComment"/>（正文取线程首条评论，<see cref="PrComment.Replies"/> 记回复数）。
    /// GraphQL 报错（<c>errors[].message</c>）或 PR 不存在时返回 <c>Error</c>，列表为空。
    /// </summary>
    public static (IReadOnlyList<PrComment> Threads, string? Error) ParseReviewThreads(string? json)
    {
        var threads = new List<PrComment>();
        if (string.IsNullOrWhiteSpace(json))
            return (threads, "输出为空");

        JsonNode? root;
        try
        {
            root = JsonNode.Parse(json);
        }
        catch (Exception ex)
        {
            return (threads, $"JSON 解析失败：{ex.Message}");
        }
        if (root is not JsonObject obj)
            return (threads, "输出不是 JSON 对象");

        var errors = Items(obj, "errors");
        if (errors.Count > 0)
        {
            var message = GetStr(errors[0], "message");
            return (threads, message.Length > 0 ? message : "GraphQL 返回错误");
        }

        var pullRequest = obj["data"]?["repository"]?["pullRequest"] as JsonObject;
        if (pullRequest is null)
            return (threads, "没有找到该 PR（仓库或编号不对？）");

        foreach (var node in Items(pullRequest["reviewThreads"] as JsonObject, "nodes"))
        {
            var nodes = Items(node["comments"] as JsonObject, "nodes");
            if (nodes.Count == 0)
                continue;

            var first = nodes[0];
            var body = GetStr(first, "body");
            threads.Add(new PrComment(
                PrCommentKind.ReviewThread,
                GetStr(first["author"] as JsonObject, "login"),
                body,
                Path: GetStr(node, "path"),
                Line: GetInt(node, "line") ?? GetInt(node, "originalLine"),
                Resolved: GetBool(node, "isResolved"),
                Outdated: GetBool(node, "isOutdated"),
                Url: GetStr(first, "url"),
                Replies: Math.Max(0, nodes.Count - 1)));
        }

        return (threads, null);
    }

    /// <summary>解析 <c>gh repo view --json nameWithOwner</c> 的 <c>owner/name</c>；不可用时返回 null。</summary>
    public static string? ParseNameWithOwner(string? json)
    {
        if (string.IsNullOrWhiteSpace(json))
            return null;
        try
        {
            var obj = JsonNode.Parse(json) as JsonObject;
            var value = GetStr(obj, "nameWithOwner").Trim();
            if (value.Length == 0)
            {
                var owner = GetStr(obj?["owner"] as JsonObject, "login");
                var name = GetStr(obj, "name");
                value = owner.Length > 0 && name.Length > 0 ? $"{owner}/{name}" : "";
            }
            return IsOwnerAndName(value) ? value : null;
        }
        catch
        {
            return null;
        }
    }

    /// <summary>PR 编号：接受 <c>12</c> / <c>#12</c>，必须为正整数。</summary>
    public static bool TryParseNumber(string? value, out int number)
    {
        number = 0;
        var text = (value ?? "").Trim().TrimStart('#');
        return text.Length > 0
            && int.TryParse(text, out number)
            && number > 0;
    }

    // ------------------------------------------------------------------
    // 过滤与渲染（纯函数）
    // ------------------------------------------------------------------

    /// <summary>
    /// 选要展示的意见：<paramref name="includeResolved"/> 为 false 时丢掉已解决的行内线程；
    /// <paramref name="onlyInline"/> 为 true 时只看行内线程（不要讨论区评论与 review 正文）。
    /// 顺序：未解决行内 → 已解决行内 → 讨论/review，同组按文件与行号排序。
    /// </summary>
    public static IReadOnlyList<PrComment> Filter(
        IReadOnlyList<PrComment> comments,
        bool includeResolved = false,
        bool onlyInline = false)
    {
        return comments
            .Where(c => onlyInline ? c.Kind == PrCommentKind.ReviewThread : true)
            .Where(c => includeResolved || !c.Resolved)
            .OrderBy(c => c.Kind == PrCommentKind.ReviewThread ? 0 : 1)
            .ThenBy(c => c.Resolved ? 1 : 0)
            .ThenBy(c => c.Path ?? "")
            .ThenBy(c => c.Line ?? 0)
            .ToList();
    }

    /// <summary>
    /// 终端摘要：头部（编号/标题/分支/状态/链接）、计数行、逐条意见。
    /// <paramref name="info"/> 可为 null（只知道意见时也能展示）。
    /// </summary>
    public static string FormatSummary(PrInfo? info, IReadOnlyList<PrComment> comments, bool includeResolved)
    {
        var sb = new StringBuilder();
        if (info is not null)
        {
            sb.AppendLine(CommandOutput.Head($"[PR #{info.Number}] {info.Title}"));
            sb.AppendLine(CommandOutput.Detail($"- {info.BranchLabel} · {info.StateLabel} · 评审：{info.ReviewLabel}"));
            if (info.Url.Length > 0)
                sb.AppendLine(CommandOutput.Detail($"- {info.Url}"));
        }

        var unresolved = comments.Count(c => c.Kind == PrCommentKind.ReviewThread && !c.Resolved);
        var resolved = comments.Count(c => c.Kind == PrCommentKind.ReviewThread && c.Resolved);
        var discussion = comments.Count(c => c.Kind != PrCommentKind.ReviewThread);
        sb.AppendLine(CommandOutput.Detail($"- 未解决 {unresolved} · 已解决 {resolved} · 讨论 {discussion}"));

        var display = Filter(comments, includeResolved);
        if (display.Count == 0)
        {
            sb.Append(unresolved == 0 && resolved == 0 && discussion == 0
                ? CommandOutput.Hint("没有任何评审意见。")
                : CommandOutput.Success("没有未解决的评审意见（--all 可连同已解决的一起看）。"));
            return sb.ToString().TrimEnd();
        }

        // 分隔线改成区块标题：`─` 是 East-Asian Ambiguous（中文终端按双列渲染），
        // 且固定 60 列在窄窗口会折行、在宽窗口又显得没对齐。
        sb.AppendLine(CommandOutput.Section($"评审意见 {display.Count} 条"));
        foreach (var comment in display)
        {
            // 状态槽直接表达审阅状态（ASCII 两列）：未解决 `! `、已解决 `+ `、讨论 `~ `
            var mark = comment.Kind != PrCommentKind.ReviewThread
                ? CommandOutput.HintMark
                : comment.Resolved ? CommandOutput.SuccessMark : CommandOutput.WarningMark;
            var label = comment.Kind != PrCommentKind.ReviewThread
                ? ""
                : comment.Resolved ? "已解决  " : "未解决  ";
            var suffix = new StringBuilder();
            if (comment.Outdated)
                suffix.Append(" · 已过期");
            if (comment.Replies > 0)
                suffix.Append($" · 另有 {comment.Replies} 条回复");
            sb.AppendLine(CommandOutput.Line(mark, $"{label}{comment.Location} · {comment.Author}{suffix}"));
            var body = TrimBody(comment.Body, MaxBodyPreviewChars, MaxBodyPreviewLines);
            foreach (var line in body.Split('\n'))
                sb.AppendLine(CommandOutput.Detail($"    {line}"));
        }
        return sb.ToString().TrimEnd();
    }

    /// <summary>
    /// 把未解决的意见拼成交给模型处理的任务提示（<c>/pr-comments --fix</c>）。
    /// 要求逐条处理、改完自检、不采纳要说明理由，最后给出对照表。
    /// </summary>
    public static string BuildFixPrompt(PrInfo? info, IReadOnlyList<PrComment> comments)
    {
        var pending = Filter(comments, includeResolved: false);
        var sb = new StringBuilder();
        var title = info is null ? "当前 PR" : $"PR #{info.Number}「{info.Title}」";
        sb.AppendLine($"{title}上有 {pending.Count} 条未解决的评审意见，请逐条处理。");
        sb.AppendLine();

        var index = 0;
        foreach (var comment in pending.Take(MaxPromptComments))
        {
            index++;
            var suffix = comment.Outdated ? "（已过期，可能已被后续提交改掉）" : "";
            sb.AppendLine($"{index}. [{comment.Location}] {comment.Author}{suffix}");
            var body = TrimBody(comment.Body, MaxBodyPromptChars, MaxBodyPreviewLines * 8);
            foreach (var line in body.Split('\n'))
                sb.AppendLine($"   {line}");
        }
        if (pending.Count > MaxPromptComments)
            sb.AppendLine($"……（还有 {pending.Count - MaxPromptComments} 条未列出，请先用 /pr-comments 查看全部）");

        sb.AppendLine();
        sb.AppendLine("处理要求：");
        sb.AppendLine("1. 先读懂每条意见的意图；意图不清时用 read_file / grep 看上下文，仍不清楚就问用户，不要猜。");
        sb.AppendLine("2. 能直接改的就用 edit_file 局部替换改掉，不要整篇重写。");
        sb.AppendLine("3. 改完用 run_build / run_tests 客观验证，没通过就修完再交。");
        sb.AppendLine("4. 确实不采纳的要在结论里说明理由，不要静默跳过。");
        sb.AppendLine("5. 最后给出一份「意见 → 处理结果（改了什么文件 / 为什么不改）」的对照表。");
        return sb.ToString().TrimEnd();
    }

    /// <summary>结构化输出（<c>/pr-comments --json</c>），中文不转义，便于直接读。</summary>
    public static string FormatJson(PrInfo? info, IReadOnlyList<PrComment> comments)
    {
        var root = new JsonObject();
        if (info is not null)
        {
            root["pr"] = new JsonObject
            {
                ["number"] = info.Number,
                ["title"] = info.Title,
                ["url"] = info.Url,
                ["state"] = info.State,
                ["isDraft"] = info.IsDraft,
                ["baseRefName"] = info.BaseRefName,
                ["headRefName"] = info.HeadRefName,
                ["reviewDecision"] = info.ReviewDecision,
            };
        }

        var array = new JsonArray();
        foreach (var comment in comments)
        {
            array.Add((JsonNode)new JsonObject
            {
                ["kind"] = comment.Kind switch
                {
                    PrCommentKind.ReviewThread => "review_thread",
                    PrCommentKind.IssueComment => "issue_comment",
                    _ => "review",
                },
                ["author"] = comment.Author,
                ["body"] = comment.Body,
                ["path"] = comment.Path,
                ["line"] = comment.Line,
                ["resolved"] = comment.Resolved,
                ["outdated"] = comment.Outdated,
                ["url"] = comment.Url,
                ["state"] = comment.State,
                ["replies"] = comment.Replies,
            });
        }
        root["comments"] = array;

        return root.ToJsonString(new JsonSerializerOptions
        {
            WriteIndented = true,
            Encoder = JavaScriptEncoder.UnsafeRelaxedJsonEscaping,
        });
    }

    // ------------------------------------------------------------------
    // gh 参数组装（纯函数）
    // ------------------------------------------------------------------

    /// <summary><c>gh pr view</c> 的参数（含编号时定位指定 PR，否则按当前分支猜）。</summary>
    public static IReadOnlyList<string> BuildGhPrViewArgs(int? number = null)
    {
        var fields = "number,title,url,state,isDraft,baseRefName,headRefName,reviewDecision,comments,reviews";
        var args = new List<string> { "pr", "view" };
        if (number is > 0)
            args.Add(number.Value.ToString());
        args.Add("--json");
        args.Add(fields);
        return args;
    }

    /// <summary><c>gh api graphql</c> 的参数：查询走 <c>-f query=</c>，变量分别用 <c>-f</c>（字符串）与 <c>-F</c>（数字）。</summary>
    public static IReadOnlyList<string> BuildGraphQLArgs(string owner, string name, int number) =>
    [
        "api", "graphql",
        "-f", $"query={ReviewThreadsQuery}",
        "-f", $"owner={owner}",
        "-f", $"name={name}",
        "-F", $"number={number}",
    ];

    /// <summary><c>gh repo view --json nameWithOwner</c> 的参数。</summary>
    public static IReadOnlyList<string> BuildRepoViewArgs() => ["repo", "view", "--json", "nameWithOwner"];

    // ------------------------------------------------------------------
    // 内部工具
    // ------------------------------------------------------------------

    private static bool IsOwnerAndName(string value)
    {
        var parts = value.Split('/');
        if (parts.Length != 2)
            return false;
        foreach (var part in parts)
        {
            if (part.Length == 0 || part.Any(char.IsWhiteSpace))
                return false;
        }
        return true;
    }

    private static List<JsonObject> Items(JsonObject? obj, string key)
    {
        var list = new List<JsonObject>();
        if (obj?[key] is not JsonArray array)
            return list;
        foreach (var item in array)
        {
            if (item is JsonObject o)
                list.Add(o);
        }
        return list;
    }

    private static string GetStr(JsonObject? obj, string key)
        => obj?[key] is JsonValue value && value.TryGetValue<string>(out var s) ? s : "";

    private static int? GetInt(JsonObject? obj, string key)
        => obj?[key] is JsonValue value && value.TryGetValue<int>(out var i) ? i : null;

    private static bool GetBool(JsonObject? obj, string key)
        => obj?[key] is JsonValue value && value.TryGetValue<bool>(out var b) && b;

    private static string TrimBody(string? body, int maxChars, int maxLines)
    {
        var text = (body ?? "").Replace("\r\n", "\n").Replace('\r', '\n').Trim();
        if (text.Length == 0)
            return "";

        var lines = text.Split('\n');
        var sb = new StringBuilder();
        for (var i = 0; i < lines.Length && i < maxLines; i++)
        {
            if (sb.Length > 0)
                sb.Append('\n');
            sb.Append(lines[i].TrimEnd());
            if (sb.Length >= maxChars)
                break;
        }

        var truncated = lines.Length > maxLines || sb.Length > maxChars;
        var result = sb.ToString();
        if (result.Length > maxChars)
            result = result[..maxChars].TrimEnd();
        return truncated ? result + "\n…" : result;
    }
}
