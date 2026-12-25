namespace SKAgent.Core;

/// <summary>
/// 验证密度提醒：模型连续修改文件却一次都没验证（run_build / run_tests / run_lint）时，
/// 在下一次模型请求前注入「改完就验证」，并在越过硬阈值时把劝告升级为**事实约束**——
/// 下一步只开放验证类工具，而不是继续请求模型配合。
///
/// 为什么需要：验证类工具本来就有独立步数预算（见 <see cref="StepBudget.IsVerificationTool"/>），
/// 不会吃掉写代码的步数，但此前**没有任何机制催促**模型去用——实测一次真实任务里文件改动 25 次、
/// 构建/测试只有 5 次（≈3.8%），而同类任务在 Claude Code 里的验证占比约 23%。
/// 提示词里的「交付前自检」只在最后说一遍，覆盖不了「连续改 5 个文件却一次构建都不跑」的中途漂移。
///
/// **为什么要分级**：第一版是「达到阈值就提示一次并把计数清零」，于是每再累计
/// <see cref="WriteThreshold"/> 处未验证的改动就把**同一句话**再注入一遍。这与
/// <see cref="ReconBudget"/> 当初被修掉的缺陷完全同源（那个会话里同一句提醒连触发 4 次、
/// 4 次都被忽略）——同一句话重复说并不构成压力，模型只会把它当背景音。
/// 现在计数**不再清零**，而是按窗口升级（3 处初犯 / 6 处第二次 / 9 处起强制），
/// 越过 <see cref="HardThreshold"/> 时由调用方开放一轮「只开放验证类工具」的工具集。
///
/// 纯函数、无状态：调用方维护「自上次验证以来累计改了几处」与一次性强制标记。
/// </summary>
internal static class VerifyReminder
{
    /// <summary>自上次验证以来累计修改多少处文件后提醒一次（每跨过一个窗口提醒一次）。</summary>
    public const int WriteThreshold = 3;

    /// <summary>
    /// 硬阈值：累计这么多处未验证的改动仍未验证，说明劝告无效，下一步强制只开放验证类工具。
    /// 取三个窗口是刻意留足余地——模型可能确实在连着改一处相关的多个文件，
    /// 但 9 处改动一次构建/测试都不跑已经远超合理范围。
    /// </summary>
    public const int HardThreshold = WriteThreshold * 3;

    /// <summary>会改动文件、改完值得验证的写类工具（不含创建/删除技能等配置类操作）。</summary>
    private static readonly HashSet<string> WriteTools = new(StringComparer.OrdinalIgnoreCase)
    {
        "write_file", "append_file", "edit_file", "delete_file", "copy_file",
        "replace_in_files",
        "notebook_edit", "notebook_insert", "notebook_delete",
    };

    /// <summary>
    /// 该工具是否属于「写类」（支持 <c>Plugin.fn</c> 写法，取末段、大小写不敏感）。
    /// 注意 <c>run_command</c> 不在此列：它大量用于只读查询，按命令名猜写操作会误报。
    /// </summary>
    public static bool IsWriteTool(string? toolName)
        => WriteTools.Contains(ToolFailure.ToolName(toolName));

    /// <summary>
    /// 这次写操作是否落在**临时脚本目录**里（`<WorkingRoot>/.agent-tmp/**`）。
    ///
    /// 临时目录里的文件是 Agent 自己的脚手架（核对脚本、中间产物），不是用户的代码：
    /// 写它们既不需要验证，也验证不了——而按工具名一刀切会把它们全部计成「改了没验证」。
    /// 实测会话 20261124-161754（PDF→Word）：32 处写入全在 `.agent-tmp/`，项目里一个文件都没动，
    /// 却触发 10 次「已连续修改 N 处文件，但还没有验证过」，最后强制开了一轮**空表**——
    /// 那个目录里连 package.json 都没有。程序算出的结论和事实正好相反。
    ///
    /// 注意这里**不**把「跑自写脚本核对产物」算作验证：那样一句 `dir` 成功就能清零计数。
    /// 真正的修法是问「改的是不是用户代码」——改的不是，就不该进这个计数。
    ///
    /// 判定口径与 <c>FileSystemPlugin.IsInTempDir</c> 一致（同样按前缀比较、大小写不敏感），
    /// 取不到路径或解析失败时按「不是临时目录」处理：
    /// 宁可多算一次待验证的改动，也不要把真实代码的改动漏记。
    /// </summary>
    /// <param name="toolName">线上工具名（含 <c>copy_file</c> 等以别的键表示目标的写法）。</param>
    /// <param name="arguments">调用参数。</param>
    /// <param name="workingRoot">项目根目录。</param>
    /// <param name="tempDir">临时脚本目录的**相对**名（<see cref="AgentSettings.TempDir"/>，默认 <c>.agent-tmp</c>）。</param>
    public static bool IsTempScopedWrite(
        string? toolName,
        IEnumerable<KeyValuePair<string, object?>>? arguments,
        string? workingRoot,
        string? tempDir)
    {
        if (string.IsNullOrWhiteSpace(workingRoot) || string.IsNullOrWhiteSpace(tempDir)) return false;
        if (!IsWriteTool(toolName)) return false;
        if (WriteTargetPath(toolName, arguments) is not { Length: > 0 } raw) return false;

        try
        {
            // 相对路径按项目根解析——与 FileSystemPlugin.ResolvePath 同一个基准
            var full = Path.GetFullPath(Path.IsPathRooted(raw) ? raw : Path.Combine(workingRoot, raw));
            var temp = Path.GetFullPath(Path.Combine(workingRoot, tempDir));
            var prefix = Path.TrimEndingDirectorySeparator(temp) + Path.DirectorySeparatorChar;
            return full.StartsWith(prefix, StringComparison.OrdinalIgnoreCase);
        }
        catch (Exception ex) when (ex is ArgumentException or NotSupportedException
                                      or PathTooLongException or IOException
                                      or UnauthorizedAccessException)
        {
            return false;
        }
    }

    /// <summary>
    /// 这次调用是否算「改了**项目里**的文件」——失败的写（文件没动）与写在临时脚本目录里的
    /// 脚手架都不算。验证密度、验证过期、轮末推荐三处共用这一条，避免各自拼一半条件：
    /// 早先轮末推荐只问 <see cref="IsWriteTool"/>，于是被拒绝的编辑也会让「上次验证已过期」，
    /// 而临时目录里的核对脚本又会让它以为改过用户代码。
    /// </summary>
    /// <param name="failed">调用是否失败（调用方传 <see cref="ToolFailure.Judge"/> 的结论或被拦截的事实）。</param>
    public static bool CountsAsProjectWrite(
        string? toolName,
        bool failed,
        IEnumerable<KeyValuePair<string, object?>>? arguments,
        string? workingRoot,
        string? tempDir)
        => !failed && IsWriteTool(toolName)
           && !IsTempScopedWrite(toolName, arguments, workingRoot, tempDir);

    /// <summary>
    /// 写类工具实际改动的**目标**路径（纯字符串，不碰磁盘）。
    /// <c>copy_file</c> 的写入目标是 <c>destination</c>（<c>source</c> 只读），
    /// <c>replace_in_files</c> 的 <c>path</c> 是搜索起点而非单个目标——它没有可靠的单一路径，
    /// 返回 null（按「可能改到项目」处理，不享受临时目录豁免）。
    /// </summary>
    internal static string? WriteTargetPath(
        string? toolName, IEnumerable<KeyValuePair<string, object?>>? arguments)
    {
        if (arguments is null) return null;
        var name = ToolFailure.ToolName(toolName);
        if (name.Equals("replace_in_files", StringComparison.OrdinalIgnoreCase)) return null;

        var wanted = name.Equals("copy_file", StringComparison.OrdinalIgnoreCase)
            ? "destination"
            : "path";

        foreach (var (key, value) in arguments)
            if (key.Equals(wanted, StringComparison.OrdinalIgnoreCase))
                return value?.ToString()?.Trim();
        return null;
    }

    /// <summary>累计未验证改动数对应的提醒等级（0 初犯 / 1 再犯 / 2 强制）。</summary>
    public static int Level(int writesSinceVerify)
        => Math.Clamp(writesSinceVerify / WriteThreshold - 1, 0, 2);

    /// <summary>
    /// 跨过新的窗口时返回要注入的提示，否则 null。
    ///
    /// 两种调用形式：<paramref name="previousWrites"/> 省略（&lt;0）时按「达到阈值就返回」的老语义，
    /// 供离线测试与一次性判断使用；调用方在循环里传本批前后的累计数，则只在**跨窗口**时返回一次
    /// （3→5 不重复，3→6 才再提醒），因此同一窗口不会每批刷屏。
    /// </summary>
    public static string? HintFor(
        int writesSinceVerify, int previousWrites = -1, bool verificationAvailable = true)
    {
        if (writesSinceVerify < WriteThreshold) return null;
        if (previousWrites < 0) return Format(writesSinceVerify, verificationAvailable: verificationAvailable);
        return writesSinceVerify / WriteThreshold > previousWrites / WriteThreshold
            ? Format(writesSinceVerify, verificationAvailable: verificationAvailable)
            : null;
    }

    /// <summary>是否已越过硬阈值：调用方据此在下一步只开放验证类工具（一次性）。</summary>
    public static bool ShouldForceVerify(int writesSinceVerify) => writesSinceVerify >= HardThreshold;

    /// <summary>
    /// 这一轮到底是该「强制验证」，还是只是「提醒验证」。
    ///
    /// 强制的前提是**真的验证得了**：<paramref name="verificationAvailable"/> 为 false 时
    /// 不开收紧轮——那种目录里 <c>run_build / run_tests / run_lint</c> 一个都跑不起来，
    /// 收紧后工具表是空的，模型除了干等什么也做不了；而计数不会因此清零，跨过硬阈值又再开一次。
    /// 实测会话 20261124-161754：目录里只有 PDF 与临时脚本，被强制开了一轮空表。
    ///
    /// 不强制时<see cref="HintFor"/> 照样返回第 3 档文案，而那一档本身就写着「用能客观核对产物的方式
    /// 做一次真实验证」——降级后依然给得出可执行的动作，不是撒手不管。
    /// </summary>
    public static bool ShouldForceVerify(int writesSinceVerify, bool verificationAvailable)
        => verificationAvailable && ShouldForceVerify(writesSinceVerify);

    /// <summary>
    /// 提醒文案：逐级加重。三条都带固定片段「但还没有验证过」供 <c>IsInjectedPrompt</c> 识别，
    /// 否则压缩时会被当成用户的最新指令写进摘要头部。
    /// </summary>
    /// <param name="writes">自上次验证以来累计修改的处数。</param>
    /// <param name="level">提醒等级；省略时按处数推算（见 <see cref="Level"/>）。</param>
    /// <param name="verificationAvailable">
    /// 这个目录有没有跑得起来的构建/测试/检查。为 false 时不开收紧轮，
    /// 第 3 档也不能再说「下一步只开放验证类工具」——那是程序说到做不到的话。
    /// </param>
    public static string Format(int writes, int? level = null, bool verificationAvailable = true)
        => (level ?? Level(writes)) switch
        {
            // 没有可跑的构建/测试时不能点名 run_build / run_tests——数据可视化、海报、文档这类
            // 产物型任务确实没有构建系统，但「渲染 → 量尺寸 → OCR → 像素比对」同样是真实验证。
            // 实测会话 20261202-134147：目录里没有 package.json/csproj，第 2 档却让模型「立刻运行
            // run_build / run_tests」，而它当时正对着渲染图做客观核对——提醒在劝一条不存在的路。
            <= 0 when !verificationAvailable =>
                $"⚠ 本轮已连续修改 {writes} 处文件，但还没有做过客观核对。改完就检查，不要攒到最后："
                + "这个目录没有可执行的构建/测试，用能客观核对产物的方式验证——"
                + "重新渲染/生成一次看输出、读取产物比对、check_placeholder_diff 校验占位符、read_json_path 核对字段。"
                + "验证步数有独立预算，不会挤占写代码的步数，不要为省步数跳过验证。",
            1 when !verificationAvailable =>
                $"⚠ 本轮已连续修改 {writes} 处文件，但还没有做过客观核对——这是第 2 次提醒，上一次的「改完就验证」没有生效。"
                + "这个目录没有可执行的构建/测试，现在停止继续改新的地方，先对最新产物做一次客观核对"
                + "（重新生成一次比对结果、读取产物比对、check_placeholder_diff / read_json_path），拿到真实结果再继续。",
            <= 0 => $"⚠ 本轮已连续修改 {writes} 处文件，但还没有验证过。改完就验证，不要攒到最后："
                  + "有构建/测试的项目现在跑 run_build 或 run_tests；没有构建系统的，用能客观核对结果的方式验证"
                  + "（check_placeholder_diff 校验占位符、read_json_path 核对字段、读取产物比对、run_command 实际跑一次看输出）。"
                  + "验证步数有独立预算，不会挤占写代码的步数，不要为省步数跳过验证。",
            1 => $"⚠ 本轮已连续修改 {writes} 处文件，但还没有验证过——这是第 2 次提醒，上一次的「改完就验证」没有生效。"
               + "现在停止继续改新的地方：立刻运行 run_build / run_tests 拿到真实结果，"
               + "没有构建系统的项目用 check_placeholder_diff / read_json_path / run_command 实跑一次核对产物。"
               + "构建已经报错时先修这批错误，再改别的；继续叠加未验证的改动只会让问题越滚越大。",
            // 没有可跑的验证手段时不说「下一步只开放验证类工具」——那一步的工具表会是空的
            _ when !verificationAvailable =>
                $"⚠ 本轮已连续修改 {writes} 处文件，但还没有验证过，已经超出提醒阈值。"
               + "这个目录里没有可执行的构建/测试/检查，所以不会为此收紧工具集；"
               + "请用能客观核对产物的方式做一次真实验证（run_command 实跑一次看输出、"
               + "check_placeholder_diff 校验占位符、read_json_path 核对字段、读取产物比对），"
               + "在拿到结果之前不要再 write_file / edit_file 扩大改动面；"
               + "确实无从核对时，直接在结论里写明「尚未验证」及原因。",
            _ => $"⚠ 本轮已连续修改 {writes} 处文件，但还没有验证过，已经超出提醒阈值，下一步只开放验证类工具一轮。"
               + "本轮必须用 run_build / run_tests / run_lint 或能客观核对产物的方式做一次真实验证，"
               + "在拿到结果之前不要再 write_file / edit_file 扩大改动面。"
               + "若项目确实无法验证（没有可执行的构建/测试/核对手段），直接在结论里写明「尚未通过构建验证」及原因。",
        };

    /// <summary>终端一行提示（具体文案留给模型）。</summary>
    /// <param name="verificationAvailable">同 <see cref="Format"/>：为 false 时不谎称收紧了工具集。</param>
    public static string ConsoleLine(int writes, int? level = null, bool verificationAvailable = true)
        => (level ?? Level(writes)) switch
        {
            // 与 Format 同口径：没有构建能力时不介绍「跑构建」
            <= 0 when !verificationAvailable =>
                $"! 已连续修改 {writes} 处文件仍未做客观核对，已提醒模型先核对产物再继续（本目录无可执行的构建/测试）",
            1 when !verificationAvailable =>
                $"! 已连续修改 {writes} 处文件仍未做客观核对（第 2 次提醒），已要求模型停止新改动、先核对产物（本目录无可执行的构建/测试）",
            <= 0 => $"! 已连续修改 {writes} 处文件仍未验证，已提醒模型先验证再继续",
            1 => $"! 已连续修改 {writes} 处文件仍未验证（第 2 次提醒），已要求模型停止新改动、立刻验证",
            _ when !verificationAvailable =>
                $"! 已连续修改 {writes} 处文件仍未验证（已超出提醒阈值），本目录无可执行的构建/测试，未收紧工具集",
            _ => $"! 已连续修改 {writes} 处文件仍未验证（已升级为强制），已只开放验证类工具一轮",
        };
}
