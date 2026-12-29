using SKAgent.Plugins;

namespace SKAgent.Core;

/// <summary>一次工具调用对「当前验证是否仍然有效」的影响（见 <see cref="VerifyStaleness.Classify"/>）。</summary>
internal enum VerificationVerdict
{
    /// <summary>与验证无关的调用（读文件、搜索、非构建类 run_command…）。</summary>
    None,

    /// <summary>改动了文件——此前的验证因此不再代表当前代码。</summary>
    Write,

    /// <summary>一次**成功**完成的构建 / 测试 / 静态检查。</summary>
    Verified,
}

/// <summary>
/// 验证过期提醒：一次构建/测试**成功之后**又改了文件，那次验证就不再代表当前代码，
/// 在下一步模型请求前注入一句「重新验证，别拿旧结果当已验证」。
///
/// 为什么需要（与 <see cref="VerifyReminder"/> 互补，各管一面）：
/// <see cref="VerifyReminder"/> 管「改了不验证」；它对「已经验证过」的批次会把计数清零，
/// 于是**验证之后再改**这条路径完全无人覆盖。实测会话 20261107-083551：
/// 08:45:31 第一次 `npm run build:prod` 成功（exit 0，51946ms），
/// 08:45:38 又改了 `Customer/Index.vue` 修领取按钮的 bug，08:45:50 只好再跑一次（52300ms）。
/// 两次构建的 chunk 哈希不同（`index.44bc8c78` → `index.56f6b613`），说明第二次是真重跑——
/// 一次 52 秒的构建被白烧掉，而这本可以在改完那一刻就提醒「这次改完要重新验证」。
///
/// 注意判据是「验证**成功**之后又有写操作」，**不是**「构建还在跑的时候改文件」：
/// 实测那次 `wait_command` 会阻塞到进程结算，改动发生在构建结束 6.8 秒之后，
/// 「构建中」守卫根本不会触发。真正的缺陷是旧验证结果没有被标记为过期。
///
/// 纯函数、无状态：调用方维护「自上次成功验证以来改了几处」与「本轮是否已提醒」两个量
/// （<see cref="NotVerifiedYet"/> 表示本轮还没成功验证过，此时写操作不计数——那种情况归
/// <see cref="VerifyReminder"/> 管），因此每轮至多提醒一次。
/// </summary>
internal static class VerifyStaleness
{
    /// <summary>验证成功之后改动到第几处文件就提醒一次。</summary>
    public const int StaleWriteThreshold = 1;

    /// <summary>「本轮还没有成功验证过」的哨兵值：此时写操作不累计（交给 <see cref="VerifyReminder"/>）。</summary>
    public const int NotVerifiedYet = -1;

    /// <summary>
    /// 判定这次调用属于哪一类。<paramref name="command"/> 由
    /// <see cref="ResolveCommand"/> 给出：run_command 取自身的 command 参数，
    /// wait_command 按 pid 反查它等的那个后台任务（结算后条目仍在，可查到）。
    ///
    /// <paramref name="outcome"/> 来自 <see cref="ToolFailure.Judge"/>——**成功与否只认它**。
    /// 早先这里自带一套「首行是不是 <c>退出码: 0</c> / 是不是 <c>（退出码 0，用时</c>」的字符串匹配，
    /// 与 <see cref="ToolFailure"/> 是同一份规则抄了两遍：插件改了结果格式，两边必须同时改，
    /// 漏一处就会出现「同一个结果终端判失败、提醒判成功」的分歧。结果文本只有一份，
    /// 判定也就只该有一处。
    /// </summary>
    public static VerificationVerdict Classify(
        string? toolName, string? command, ToolFailure.ToolOutcome outcome,
        string? result = null)
    {
        var name = Normalize(toolName);
        // 写操作**失败**等于文件没动：它不该让「上次验证已过期」的计数 +1，
        // 更不该被计成「改了一处却没验证」（实测里 edit_file 的 oldText 不唯一会整批拒绝）。
        // **零变化**同理：oldText 与 newText 写成一模一样时 edit_file 回「未产生变化」，
        // 文件一个字节都没动——它被 ToolFailure 归为非失败，若再计成 Write，验证密度就被推高
        // （会话 20261202-095642 第 32 步，S68 的 verify_density/verify_stale 都有它的份）。
        if (VerifyReminder.IsWriteTool(name))
            return outcome == ToolFailure.ToolOutcome.Failure || IsNoChange(result)
                ? VerificationVerdict.None
                : VerificationVerdict.Write;
        if (!IsVerification(name, command)) return VerificationVerdict.None;
        return outcome == ToolFailure.ToolOutcome.Success
            ? VerificationVerdict.Verified
            : VerificationVerdict.None;
    }

    /// <summary>写入工具「正常完成但没改动」：edit_file / write_file / 笔记本的零变化回执。</summary>
    private static bool IsNoChange(string? result)
        => !string.IsNullOrWhiteSpace(result)
           && result.TrimStart().StartsWith("未产生变化", StringComparison.Ordinal);

    /// <summary>
    /// 累计计数：成功验证清零（此后改动的都算「过期」），验证后的写操作 +1，
    /// 还没成功验证过时不计数。调用方应在 <see cref="VerificationVerdict.Verified"/> 时
    /// 一并清掉「已提醒」标记。
    /// </summary>
    public static int Advance(int staleWrites, VerificationVerdict verdict)
        => verdict switch
        {
            VerificationVerdict.Verified => 0,
            VerificationVerdict.Write when staleWrites >= 0 => staleWrites + 1,
            _ => staleWrites,
        };

    /// <summary>达到阈值且本轮没提醒过 → 返回要注入的提示，否则 null。</summary>
    public static string? HintFor(int staleWrites, bool nudged)
        => !nudged && staleWrites >= StaleWriteThreshold ? Format(staleWrites) : null;

    /// <summary>终端一行提示（具体文案留给模型）。</summary>
    public static string ConsoleLine(int writes)
        => $"! 验证成功后又改了 {writes} 处文件（验证已过期），已提醒模型重新验证";

    /// <summary>
    /// 提醒文案。首句含固定片段「那次验证已经过期」供注入识别——不要与
    /// <see cref="VerifyReminder.Format"/> 的「但还没有验证过」混淆，两者是相反的场景。
    /// </summary>
    public static string Format(int writes)
        => $"⚠ 上一次构建/测试通过之后又改了 {writes} 处文件，那次验证已经过期，不再代表当前代码。"
         + "交付前请重新跑一次验证（run_build / run_tests，或原来那条构建命令），确认最新改动也能通过。"
         + "不要拿旧的构建结果当「已验证」，也不要为了省步数跳过——"
         + "构建/测试步数有独立预算，重新验证不会挤占写代码的步数。";

    /// <summary>
    /// 取出这次调用实际在跑什么命令：run_command 取自身的 command 参数；
    /// wait_command 按 pid 反查后台任务（<see cref="BackgroundCommandRegistry"/> 保留已结算条目）。
    /// 其余工具返回 null。
    /// </summary>
    public static string? ResolveCommand(string? toolName, IEnumerable<KeyValuePair<string, object?>>? arguments)
    {
        var name = Normalize(toolName);
        if (name == "run_command")
            return ToolFailure.CommandOf(toolName, arguments);
        if (name != "wait_command" || arguments is null) return null;

        var pid = 0;
        foreach (var (key, value) in arguments)
        {
            if (!key.Equals("pid", StringComparison.OrdinalIgnoreCase)) continue;
            _ = int.TryParse(value?.ToString(), out pid);
            break;
        }
        if (pid <= 0) return null;

        return BackgroundCommandRegistry.Shared.List()
            .FirstOrDefault(s => s.Pid == pid)?.Command;
    }

    /// <summary>
    /// 该工具 + 命令是否属于一次验证。命令形态的构建（`npm run build:prod`、`dotnet test`…）
    /// 走与压缩摘要 <c>CollectBuildStates</c> 同一个判定 <see cref="BuildPlugin.LooksLikeBuildCommand"/>，
    /// 否则实测里最常见的后台构建路径根本不会被识别。
    ///
    /// 公开给 <see cref="TurnToolLedger"/>：判断「这次失败是不是验证失败」必须与这里同一口径，
    /// 否则会出现「终端判失败、轮末推荐判不是验证」的分歧。
    /// </summary>
    public static bool IsVerification(string? toolName, string? command)
    {
        var name = Normalize(toolName);
        return StepBudget.IsVerificationTool(name)
               || ((name is "run_command" or "wait_command") && BuildPlugin.LooksLikeBuildCommand(command));
    }

    /// <summary>
    /// 该验证是否是一次**测试**（<c>run_tests</c>，或 run_command 里跑的是测试命令）。
    /// 构建（run_build / dotnet build / npm run build）与 lint 都不算——「构建能过 ≠ 行为对了」，
    /// 修 bug 类任务的交付闸门据此要求「至少成功跑过一次测试」（见 <see cref="DeliveryVerification"/>）。
    /// 判定只认常见生态的测试入口，不按「命令里有没有 test 字样」猜（`test-utils` 之类的路径不算）。
    /// </summary>
    public static bool IsTestVerification(string? toolName, string? command)
    {
        var name = Normalize(toolName);
        if (name == "run_tests") return true;
        if (name is not ("run_command" or "wait_command") || string.IsNullOrWhiteSpace(command)) return false;

        var tokens = command.ToLowerInvariant()
            .Split([' ', '\t', '\r', '\n', '&', '|', ';', '(', ')', '"', '\''], StringSplitOptions.RemoveEmptyEntries);
        for (var i = 0; i < tokens.Length; i++)
        {
            var t = tokens[i];
            if (t is "pytest" or "jest" or "vitest" or "ctest") return true;
            if (t == "test" && i >= 1
                && tokens[i - 1] is "dotnet" or "npm" or "pnpm" or "yarn" or "bun"
                    or "cargo" or "go" or "flutter" or "gradle" or "gradlew")
                return true;
            if (t == "test" && i >= 2 && tokens[i - 1] == "run"
                && tokens[i - 2] is "npm" or "pnpm" or "yarn" or "bun")
                return true;
        }
        return false;
    }

    /// <summary>剥掉 <c>Plugin.</c> 前缀并转小写。</summary>
    private static string Normalize(string? toolName)
        => ToolFailure.ToolName(toolName).ToLowerInvariant();
}
