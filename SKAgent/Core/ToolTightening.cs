using SKAgent.Llm;

namespace SKAgent.Core;

/// <summary>
/// 「这一轮临时收紧工具集」的过滤规则（落盘轮 / 侦察只写轮 / 侦察禁读轮 / 验证强制轮 /
/// 构建预算用尽五条路径共用）。
///
/// 抽成纯函数有两个原因：
/// <list type="bullet">
///   <item>调用方要按**收紧后的真实结果**判断这一轮还剩几个工具（空表就别发，
///     见 <c>AgentService.TightenedChoice</c>）——那需要一份能单独调用的过滤；</item>
///   <item>E2E 要能断言过滤本身，而不是在测试里再抄一遍同样的 Where 链（抄的那份会和实现漂移）。</item>
/// </list>
///
/// 权限判定（<see cref="ToolPolicy.IsAllowed"/>）也在这里：模型看不到被拦截的工具，
/// 就不会反复尝试（与 <c>BuildToolChoice</c> 一直以来的行为一致）。
/// </summary>
internal static class ToolTightening
{
    /// <summary>按收紧条件过滤工具表，保持原有顺序。</summary>
    /// <param name="functions">完整工具表。</param>
    /// <param name="policy">权限策略（被禁用的工具先剔掉）。</param>
    /// <param name="excludeVerification">构建/测试预算用尽：剔除 run_build / run_tests / run_lint。</param>
    /// <param name="writeOnly">只保留落盘轮工具（写文件类 + 构建/测试类，见 <see cref="StepBudget.IsFlushRoundTool"/>）。</param>
    /// <param name="verifyOnly">只保留构建/测试类（见 <see cref="StepBudget.IsVerificationTool"/>）。</param>
    /// <param name="noRecon">剔除纯侦察类（见 <see cref="ReconBudget.IsReadTool"/>）。</param>
    /// <param name="noEdit">
    /// 剔除 <c>edit_file</c>：重复失败护栏发现 edit_file 连续因「edits 参数残缺」被拒（同类失败 ≥ 2）后，
    /// 把这条退路从工具集里拿走，逼模型改用 write_file 整篇重写（会话 20261224-114818：
    /// 同一残缺形态反复重试 147 次只成功 1 次，收回工具比再劝一遍有效）。下一轮循环头重算时再按护栏状态决定。
    /// </param>
    public static List<ToolFunction> Filter(
        IEnumerable<ToolFunction> functions,
        ToolPolicy policy,
        bool excludeVerification = false,
        bool writeOnly = false,
        bool verifyOnly = false,
        bool noRecon = false,
        bool noEdit = false)
    {
        var result = functions
            .Where(f => policy.IsAllowed(f.Name, out _))
            .Where(f => !excludeVerification || !StepBudget.IsVerificationTool(f.Name))
            .Where(f => !verifyOnly || StepBudget.IsVerificationTool(f.Name))
            .Where(f => !noRecon || !ReconBudget.IsReadTool(f.Name))
            .Where(f => !noEdit || !string.Equals(f.Name, "edit_file", StringComparison.OrdinalIgnoreCase))
            .ToList();

        if (!writeOnly)
            return result;

        // 写类工具在，就必须连带发它的「前置读」：FileSystemPlugin 有先读后写闸门
        // （write_file / edit_file / append_file / delete_file / copy_file），
        // 只给写工具等于把「没读过的文件」变成死路——模型只能写脚本绕过，或被
        // 先读后写整批拒绝（会话 20261124-161754 的落盘轮就是这个形态）。
        // 前提是**确实还有写类工具可用**：只读模式下写类被策略剔光，这时再留 read_file
        // 只会拼出一张「只能读、不能写」的表，模型白烧一次请求（E2E 3.293 的形态）。
        var hasWritable = result.Any(f => VerifyReminder.IsWriteTool(f.Name));
        return result
            .Where(f => StepBudget.IsFlushRoundTool(f.Name)
                || (hasWritable && !noRecon && StepBudget.IsWriteSupportTool(f.Name)))
            .ToList();
    }
}
