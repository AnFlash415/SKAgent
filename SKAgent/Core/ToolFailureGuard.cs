using System.Text;
using SKAgent.Llm;

namespace SKAgent.Core;

/// <summary>
/// 重复失败护栏：识别「同一次调用（工具 + 参数完全相同）反复失败」、「一轮里连续失败太多次」
/// 与「一轮里换着参数试了很多次都失败」，把模型从原地打转里拽出来。
///
/// 模型常见坏习惯：命令报错后不改参数原样重试，或换个等价写法继续试，
/// 结果把步数和上下文全烧在同一个死路上（实测会话里出现过连续 4 次相同的
/// <c>type "…"</c> 失败）。这里做四件事：
/// <list type="number">
///   <item>同签名失败第 2 次：在工具结果尾部追加提示，劝它别再原样重试；</item>
///   <item>同签名失败第 3 次之后：**直接拦截**，本次不执行，返回可读原因并记为失败
///         （不再消耗一次真实调用的时间与输出）。</item>
///   <item>**同类失败**（工具 + 错误类别相同，参数每次都不一样）第 3 次之前：同样拦截。
///         实测会话 <c>20261224-114818</c> 的 edit_file 换了 147 次参数、每次都是
///         <c>[{},{newText:"尾段"}]</c> 这类残缺载荷——签名每次都不同，同签名护栏一次都拦不住；
///         归到类别后 3 次就能拦住，并在第 2 次失败起由程序把 edit_file 从工具集里临时剔除
///         （<see cref="NoEdit"/>），逼它走 write_file 整篇重写。</item>
///   <item>一轮内任意工具连续失败第 5 次：追加一次通用提示（只提示一次，不刷屏）。</item>
///   <item>一轮内**不同签名**累计失败第 6 次：追加一次「换思路」提示（见
///         <see cref="WarnAtDistinctFailures"/>）；同类失败再往后还会触发一次**升级提醒**。</item>
/// </list>
///
/// **为什么第 4 条不能用「连续失败」代替**：实测会话 <c>20261117-140403</c> 用 rea 逆向一个
/// Wise 自解压安装包，33 次调用里 12 次失败——但同一轮里还穿插着成功的 <c>--help</c>、<c>pip install</c>、
/// <c>py -3 --version</c>，**最长连续失败只有 2**，第 3 条永远等不到。模型试了 8 种解包手段
/// （7z、py7zr、npx 包、手写脚本…），每次失败就换一个参数再来，而正确答案是**换一类思路**：
/// 这个格式有公开的解包器 / 本机同级目录里上次已经解过同一个文件（SHA256 相同）。
/// 现有三条护栏全都只看「原地重试」，没有任何一条能说「你在同一个工具族里试了太多次」。
///
/// 判据刻意取「**不同签名**」：同一个调用失败 6 次是死循环，归第 1/2 条管；不断换参数的
/// 失败才是「思路堵死」的信号。**构建/测试类的失败不计入**——编译错误逐个变着花样报是正常的
/// 迭代反馈（归 <see cref="VerifyReminder"/> 与构建预算管），把它算进「换思路」只会干扰正常修错。
/// **命令护栏的拒执**（<c>错误: 未执行——…</c>，见 <see cref="ToolFailure.IsRedirectRefusal"/>）
/// 同样不计入：它是在把命令改指向正确的专用工具，不是在证明这条路走不通。
///
/// 状态**每轮对话重置**（<see cref="Reset"/> 在 <c>SendAsync</c> 开头调用）：
/// 用户下一句可能已经修好了环境，不该被上一轮的拦截永久封死。
/// 纯内存、无 IO、线程安全（并行批次会并发记录）。新增规则时优先改阈值而不是加分支。
/// </summary>
internal sealed class ToolFailureGuard
{
    /// <summary>同一签名累计失败到这个次数后，再调用就直接拦截（不执行）。</summary>
    public const int BlockAtIdenticalFailures = 3;

    /// <summary>同一签名第 2 次失败起，在结果尾部追加「别再原样重试」提示。</summary>
    public const int WarnAtIdenticalFailures = 2;

    /// <summary>一轮内连续失败（不区分工具）到这个次数，追加一次通用提示。</summary>
    public const int WarnAtConsecutiveFailures = 5;

    /// <summary>
    /// 一轮内**不同签名**累计失败到这个次数，追加一次「换思路」提示。
    /// 取 6 而不是 3：偶发两三次环境类失败（路径写错、工具没装）很常见，
    /// 到第 6 个不同调用还失败，基本可以断定不是参数问题而是这条路走不通。
    /// </summary>
    public const int WarnAtDistinctFailures = 6;

    /// <summary>
    /// 同一失败类别（工具 + 错误类别）累计到这个次数：先拦住后续同类调用（见 <see cref="BlockReason"/>），
    /// 同时把 edit_file 从工具集里临时剔除（参数残缺形态）。取 3 与同签名一致——
    /// 换了三次参数还是同一个毛病，说明不是偶发抖动而是这条路本身失效。
    /// </summary>
    public const int BlockAtCategoryFailures = 3;

    /// <summary>同类失败到第 2 次：提前在结果尾部点明「同一类问题」，edit_file 参数残缺已足够触发临时禁用。</summary>
    public const int WarnAtCategoryFailures = 2;

    /// <summary>
    /// 提醒升级阈值（P1-1）：连续失败 / 不同签名失败到这些次数时**再响一次**，但换的是更重的动作——
    /// 不再说「换方法」，而是收紧工具集 / 阻断当前路径并告知用户。一次性闩锁只响一次的后果是：
    /// 模型在第 5 次看到「换方法，不要继续盲试」后照样盲试到第 15 次，程序全程沉默。
    /// </summary>
    public const int EscalateAtConsecutiveFailures = 8;

    /// <summary>不同签名失败到第 12 次：在「换思路」之后追加一次升级提醒（只说一次，避免刷屏）。</summary>
    public const int EscalateAtDistinctFailures = 12;

    /// <summary>不同的失败类别到这个数：说明问题不是「这一次写坏了」，而是「这类活干不了」→ 提示停下来问用户。</summary>
    public const int EscalateAtDistinctCategories = 5;

    private readonly object _gate = new();

    /// <summary>签名 → 累计失败次数。</summary>
    private readonly Dictionary<string, int> _identicalFailures = new(StringComparer.Ordinal);

    /// <summary>
    /// 签名 → 最近一次失败的**结果原文**。护栏给建议时要以真实原因为依据：
    /// 按工具名猜出来的「内容过长」「补齐必填参数」在写入被拦、本轮未开放、lint 只有 info 这些
    /// 场景下全是错的（实测会话 20261207-143528 三种都撞上了）。只存最近一条，成功即删。
    /// </summary>
    private readonly Dictionary<string, string> _lastFailures = new(StringComparer.Ordinal);

    /// <summary>
    /// 本轮**不同**失败签名（去重、只增不减）与它们所属的工具名（首次出现顺序）。
    /// 刻意不随成功清零——正是「夹杂着成功」让连续失败计数永远攒不满。
    /// </summary>
    private readonly HashSet<string> _distinctFailures = new(StringComparer.Ordinal);
    private readonly List<string> _distinctFailedTools = [];

    /// <summary>
    /// 失败类别 → 累计失败次数（只按**工具 + 错误类别**算，与具体参数无关；用来抓「换了参数还是同一个毛病」的循环）。
    /// 与 <see cref="_identicalFailures"/> 并存：同签名管「一模一样的调用反复跑」，类别管「同一类错误反复犯」。
    /// </summary>
    private readonly Dictionary<string, int> _categoryFailures = new(StringComparer.Ordinal);

    /// <summary>本轮出现过的不同失败类别（去重、只增不减）：用来判断「是不是好几类活都干不了」。</summary>
    private readonly HashSet<string> _distinctCategories = new(StringComparer.Ordinal);

    /// <summary>工具名（小写）→ 这个工具最近一次失败所属的类别（拦截时按它找计数，参数不同也能对上）。</summary>
    private readonly Dictionary<string, string> _lastCategoryByTool = new(StringComparer.Ordinal);

    /// <summary>类别 → 这个类别最近一次失败的原文（BlockReason 里 RetryAdvice 要以它为据）。</summary>
    private readonly Dictionary<string, string> _lastResultByCategory = new(StringComparer.Ordinal);

    /// <summary>
    /// edit_file 是否因「参数残缺」达到阈值而应暂时从工具集剔除（<see cref="ToolTightening.Filter"/> 的 noEdit）。
    /// 用属性而不是只给个 bool 字段：调用方（AgentService 循环头）每次请求前读一次，判据**收在护栏里**——
    /// 类别键只有护栏知道，调用方凭类别名猜就会两头漂移。
    /// </summary>
    public bool NoEdit
    {
        get
        {
            lock (_gate)
                return _categoryFailures.TryGetValue(EditArgsIncompleteCategory, out var n)
                    && n >= WarnAtCategoryFailures;
        }
    }

    private int _consecutiveFailures;
    private bool _consecutiveHintEmitted;
    private bool _distinctHintEmitted;
    private bool _escalatedConsecutive;
    private bool _escalatedDistinct;
    private bool _escalatedCategories;

    /// <summary>每轮对话开始时清空（与 <c>_toolErrors.Clear()</c> 同处调用）。</summary>
    public void Reset()
    {
        lock (_gate)
        {
            _identicalFailures.Clear();
            _lastFailures.Clear();
            _distinctFailures.Clear();
            _distinctFailedTools.Clear();
            _categoryFailures.Clear();
            _distinctCategories.Clear();
            _lastCategoryByTool.Clear();
            _lastResultByCategory.Clear();
            _consecutiveFailures = 0;
            _consecutiveHintEmitted = false;
            _distinctHintEmitted = false;
            _escalatedConsecutive = false;
            _escalatedDistinct = false;
            _escalatedCategories = false;
        }
    }

    /// <summary>
    /// 调用前检查：同一签名已失败到上限时返回拦截原因（调用方**不要执行**这次调用，
    /// 把原因作为工具结果回给模型）；否则返回 null。
    /// 不修改计数——被拦下的重复尝试不再累加，避免提示里出现「已失败 17 次」这种噪声。
    /// </summary>
    public string? BlockReason(FunctionCallContent call) => BlockDecision(call)?.Reason;

    /// <summary>
    /// 与 <see cref="BlockReason"/> 同一次判定，但同时带回「为什么拦」的计数信息（终端提示行用：
    /// 同签名拦截说「连续失败 N 次」，同类失败拦截说「同类失败 N 次」——两类原因不能混着报）。
    /// </summary>
    internal (string Reason, bool IsCategoryBlock, int Count)? BlockDecision(FunctionCallContent call)
    {
        var signature = Signature(call);
        var tool = ToolNameKey(call);
        lock (_gate)
        {
            _lastFailures.TryGetValue(signature, out var last);
            _identicalFailures.TryGetValue(signature, out var count);

            // 同类失败优先于同签名检查：同签名在拦截前已被拦住，走不到这里；先看类别能把
            // 「换了参数还在犯同一个错」在更早的时机（第 3 次同类失败）拦下。
            if (BlockableCall(call, last)
                && _lastCategoryByTool.TryGetValue(tool, out var category)
                && _categoryFailures.TryGetValue(category, out var categoryCount)
                && categoryCount >= BlockAtCategoryFailures)
            {
                var categoryLast = _lastResultByCategory.GetValueOrDefault(category) ?? last;
                // 一次性闸门：拦下这一次后把该类计数清零——模型按建议（先 read_file 再改 / 改用 write_file）
                // 重来一次仍在同类上栽跟头时重新累计。**参数残缺类不清零**：它走的是 NoEdit 整轮停用
                // （edit_file 已从工具集剔除），清零会让 NoEdit 立刻翻回 false、下一轮又把坏工具发回去；
                // 清零只影响「未找到原文 / 不唯一」这类不该整轮封死 edit_file 的类别。
                if (!string.Equals(category, EditArgsIncompleteCategory, StringComparison.Ordinal))
                    _categoryFailures[category] = 0;
                return (BuildCategoryBlock(call, categoryLast, category, categoryCount), true, categoryCount);
            }

            if (count < BlockAtIdenticalFailures)
                return null;

            // 构建 / 测试 / 静态检查**永远不拦**：合法的「改 → 验证 → 再改 → 再验证」循环本来就带同一签名
            // （run_lint 的参数全是可选的，模型通常一个都不传），第 3 次验证失败正说明错误还没修完，
            // 恰恰是最需要它的时候。实测会话 20261207-143528 第 15:11 步：run_lint 因只有 info 被误判失败
            // 3 次，之后每次调用都被拦成「一个参数都没传」——验证工具在最需要它时整个不可用。
            // 跑飞的控制交给 MaxVerifySteps / VerifyReminder（它们才是预算类闸门）；
            // 每次失败的提示（含调整方向）仍由 Record 追加到结果尾部。
            if (StepBudget.IsVerificationTool(call.FunctionName))
                return null;

            // 等用户动手的失败（「没有选中图层」等）：改参数、换工具都无解，拦下只会让模型换出更难解释的错误
            // （实测会话里就是这样换出了「未解析出合法的节点 ID」）。判断依据是**上一次失败的原文**
            // （Record 存下的），不是工具名——同一工具也可能因别的原因为失败。建议由 FailureHint 给出。
            if (ToolFailure.NeedsUserAction(last))
                return null;

            return ($"已拦截：同一个调用（{Label(call)}，工具与参数完全相同）已连续失败 {count} 次，本次未执行。"
                + $"请停下来重新分析失败原因：先读一遍上面的错误信息，再按这个方向调整——{RetryAdvice(call, last)}；"
                + "确实走不通就直接向用户说明卡在哪里，不要继续原样重试。", false, count);
        }
    }

    /// <summary>工具名归一化（去插件前缀、转小写），作为类别计数的工具键。</summary>
    private static string ToolNameKey(FunctionCallContent call)
        => ToolFailure.ToolName(call.FunctionName).ToLowerInvariant();

    /// <summary>这次调用是否适合参与「同类失败」归类与拦截（验证类不拦、等用户动手的不拦）。</summary>
    private static bool BlockableCall(FunctionCallContent call, string? last)
        => !StepBudget.IsVerificationTool(call.FunctionName) && !ToolFailure.NeedsUserAction(last);

    /// <summary>
    /// 该 tool 的名字：目前只有 edit_file 的编辑失败做「类别」归类（参数残缺 / 未找到 / 不唯一 / 缺失）。
    /// 其它工具按类别拦会误伤正常迭代（如构建、搜索换关键词），不是本护栏的职责——
    /// 不过类别只认结果原文里明确的几种文案，不按工具名硬猜。
    /// </summary>
    internal static string? CategoryOf(FunctionCallContent call, string? result)
    {
        if (string.IsNullOrEmpty(result)) return null;
        if (ToolNameKey(call) != "edit_file") return null;

        if (result.Contains("edits 参数残缺", StringComparison.Ordinal)
            || result.Contains("oldText 为空但 newText 有值", StringComparison.Ordinal)
            || result.Contains("oldText 与 newText 都为空", StringComparison.Ordinal)
            || result.Contains("edits 为空", StringComparison.Ordinal))
            return EditArgsIncompleteCategory;
        if (result.Contains("未找到原文片段", StringComparison.Ordinal))
            return "edit_file.edit_not_found";
        if (result.Contains("原文片段不唯一", StringComparison.Ordinal))
            return "edit_file.edit_not_unique";
        if (result.Contains("重叠范围", StringComparison.Ordinal))
            return "edit_file.edit_overlap";
        if (result.Contains("缺少必填参数", StringComparison.Ordinal)
            || result.Contains("一个参数都没传", StringComparison.Ordinal)
            || result.Contains("参数 JSON 无法解析", StringComparison.Ordinal)
            || result.Contains("参数类型不正确", StringComparison.Ordinal)
            || result.Contains("参数不是合法的 JSON", StringComparison.Ordinal))
            return "edit_file.edit_args_missing";
        return null;
    }

    /// <summary>类别的中文说明（提示文案里点名「错在哪一类」用）。</summary>
    private static string DescribeCategory(string category) => category switch
    {
        EditArgsIncompleteCategory => "edits 参数残缺：oldText 为空或只吐出了 newText 尾段",
        "edit_file.edit_not_found" => "oldText 在文件里找不到",
        "edit_file.edit_not_unique" => "oldText 在文件里不唯一",
        "edit_file.edit_overlap" => "多条 edits 的范围重叠",
        "edit_file.edit_args_missing" => "参数缺失或格式不对",
        _ => category,
    };

    private static string BuildCategoryBlock(
        FunctionCallContent call, string? last, string category, int count)
        => $"已拦截：{Label(call)} 的同类失败（{DescribeCategory(category)}）已累计 {count} 次"
            + "（参数每次不同，错因是同一种），本次未执行。"
            + $"请按这个方向换做法——{RetryAdvice(call, last)}；"
            + "确实走不通就直接向用户说明卡在哪里，不要继续换参数试错。";

    /// <summary>升级提醒的分类（不同阈值对应不同的动作）。</summary>
    private enum EscalationKind
    {
        Consecutive,
        Distinct,
        Categories,
    }

    /// <summary>
    /// 升级提醒（P1-1）：到更高阈值时再响一次，且这次不再重复劝说而是给出**动作**——
    /// 按失败类别给处方（参数残缺 → 重新生成参数 / 改用 write_file；没找到原文 → 先 read_file），
    /// 或要求停下来把卡点交给用户。早先的一次性闩锁在第 5/6 次提示之后全程沉默，
    /// 模型盲试到第 15 次也没人再说一句话。
    /// </summary>
    private string BuildEscalationHint(EscalationKind kind, FunctionCallContent call, string? last)
    {
        var advice = RetryAdvice(call, last);
        return kind switch
        {
            EscalationKind.Consecutive =>
                $"\n\n⚠ 已连续失败 {_consecutiveFailures} 次工具调用——前面的提醒没有改变做法。"
                + $"现在换动作：先停掉刚才那套试法，按这个方向做——{advice}。"
                + "做不到就直接把卡住的位置、已经排除过哪些方向告诉用户，请用户决定下一步。",
            EscalationKind.Distinct =>
                $"\n\n⚠ 本轮已失败 {_distinctFailures.Count} 次不同调用——换了参数还在失败。"
                + "停止在当前工具族里打转：按上面列出的方向选一条**完全不同的手段**去做；"
                + "三条都走不通就直接把卡点和已排除的方向交给用户定夺。",
            _ =>
                $"\n\n⚠ 本轮已出现 {_distinctCategories.Count} 类不同的失败（不是某一个参数写坏了）。"
                + "停下来把当前状态、已经排除的方向和你的建议整理给用户，请用户确认方向后再继续。",
        };
    }

    /// <summary>
    /// 调用结束后记录结果，返回**要追加到工具结果尾部**的提示（null 表示无需提示）。
    /// 追加而不是单独回一条消息：模型在同一步就能看到，历史回放也不会丢。
    /// </summary>
    /// <param name="call">本次调用（用于取函数名与参数签名）。</param>
    /// <param name="failed">这次调用是否失败（见 <see cref="ToolFailure"/>）。</param>
    /// <param name="result">
    /// 可选：工具结果原文。传了就据此把「命令护栏的拒执」（<see cref="ToolFailure.IsRedirectRefusal"/>）
    /// 排除在「不同调用接连失败 → 换思路」的计数之外——重定向是在把路指对，不是「这条路走不通」。
    /// 同签名重复 / 连续失败照常计数（防死循环的口径不变）。不传时行为与旧版一致。
    /// </param>
    public string? Record(FunctionCallContent call, bool failed, string? result = null)
    {
        var signature = Signature(call);
        var label = Label(call);

        // 等用户动手的失败（「没有选中图层」等）不归模型管：不计数、不提示「换参数、换工具」，
        // 由 FailureHint 直接告诉它「请用户选中后原样再调」。实测会话 20261207-143528 第 2 次
        // 「没有选中图层」就被护栏劝去换参数，换出了一个更难解释的「未解析出合法的节点 ID」。
        if (failed && ToolFailure.NeedsUserAction(result))
            return null;

        var verification = IsVerificationCall(call);

        lock (_gate)
        {
            if (!failed)
            {
                // 成功了：这个签名的计数清零；连续失败计数也归零
                _identicalFailures.Remove(signature);
                _lastFailures.Remove(signature);
                _consecutiveFailures = 0;
                return null;
            }

            // 连续两次失败**原因不同**（如重定向退回后又真跑了一次），说明模型在换方向而不是原地重试，
            // 旧签名计数不再代表「同一件事反复失败」——从 1 重新算。实测会话 20261207-143528 的 run_lint：
            // 先是「只有 info」（应为通过）→「有 error」→「只有 info」，三种结果共用同一个空参数签名。
            _lastFailures.TryGetValue(signature, out var previous);

            // 记住这次失败原文：后续提示要按**真实原因**给建议，而不是按工具名猜。
            // 结果为空串时**不覆盖**旧值（Record(call, failed, "") 在并行批次/异常路径上会传空串，
            // 覆盖成空会让下一次 BlockReason 的 RetryAdvice(call, last) 拿不到真实原因）。
            if (!string.IsNullOrWhiteSpace(result))
                _lastFailures[signature] = result;

            _identicalFailures.TryGetValue(signature, out var count);
            count++;
            if (result is not null && previous is not null
                && !string.Equals(previous, result, StringComparison.Ordinal))
                count = 1;
            _identicalFailures[signature] = count;
            _consecutiveFailures++;

            var hint = new StringBuilder();

            // ---- 同类失败（工具 + 错误类别，参数每次不同）：换了参数还在犯同一个错 ----
            // 会话 20261224-114818：edit_file 147 次失败里大量是 [{},{newText:"…"}] 这种残缺参数，
            // 每次参数都不同 → 同签名护栏永远不触发。按类别累计到 3 次就拦，并让工具集剔除 edit_file。
            string? category = null;
            var categoryCount = 0;
            if (BlockableCall(call, result) && CategoryOf(call, result) is { } cat)
            {
                category = cat;
                _categoryFailures.TryGetValue(cat, out categoryCount);
                categoryCount++;
                _categoryFailures[cat] = categoryCount;
                _distinctCategories.Add(cat);
                _lastCategoryByTool[ToolNameKey(call)] = cat;
                if (!string.IsNullOrWhiteSpace(result))
                    _lastResultByCategory[cat] = result;
            }

            if (categoryCount == WarnAtCategoryFailures)
            {
                // 只在不是「同签名重复」时提示（同签名那套更精确的话术已经说过了）
                hint.Append($"\n\n⚠ 同类失败（{label}，{DescribeCategory(category!)}）已累计 {categoryCount} 次，"
                    + "参数每次都不同但错因是同一种。")
                    .Append($"调整方向：{RetryAdvice(call, result)}；")
                    .Append(NoEdit ? "这样试下去没用——edit_file 已从本轮工具集剔除，"
                        : $"第 {BlockAtCategoryFailures} 次同类失败后会被直接拦截，")
                    .Append("别继续换参数重试，按这个方向换做法。");
            }

            if (count == WarnAtIdenticalFailures)
            {
                hint.Append($"\n\n⚠ 同一个调用（{label}，工具与参数完全相同）已连续失败 {count} 次。")
                    .Append("不要再原样重试：先读上面的错误原因，再按这个方向调整——")
                    .Append(RetryAdvice(call, result))
                    .Append(verification
                        ? "；验证类工具不会因连续失败被拦截，按 file:line 修完后照常重跑。"
                        : $"; 第 {BlockAtIdenticalFailures} 次相同失败后会被直接拦截。");
            }
            else if (count >= BlockAtIdenticalFailures)
            {
                // 说明这几次是在拦截阈值生效之前/并行批次里跑掉的，补一句强化
                hint.Append(verification
                        ? $"\n\n⚠ 同一个验证调用（{label}）已累计失败 {count} 次。"
                        : $"\n\n⚠ 同一个调用（{label}）已累计失败 {count} 次，后续相同调用会被直接拦截。")
                    .Append($"调整方向：{RetryAdvice(call, result)}。");
            }

            if (_consecutiveFailures >= WarnAtConsecutiveFailures && !_consecutiveHintEmitted)
            {
                _consecutiveHintEmitted = true;
                hint.Append($"\n\n⚠ 本轮已连续失败 {_consecutiveFailures} 次工具调用。")
                    .Append("停下来复核：是环境/路径问题，还是思路本身有误？")
                    .Append("换方法，或向用户说明现状，不要继续盲试。");
            }

            // 思路级计数：只在**首次**出现这个签名时记一笔（同一个调用重复失败归上面两条），
            // 构建/测试类失败不计入——改代码后编译报错是正常的迭代信号，不是「思路堵死」。
            // 命令护栏的拒执同样不计入：命令没跑，结果里已经给出正确的专用工具——这不是走不通。
            if (!verification && !IsRedirectRefusal(result) && _distinctFailures.Add(signature))
                _distinctFailedTools.Add(ToolFailure.ToolName(call.FunctionName));

            if (_distinctFailures.Count >= WarnAtDistinctFailures && !_distinctHintEmitted)
            {
                // 只提示一次；开关关掉时同样置位，免得每次失败都白过一遍闸门
                _distinctHintEmitted = true;
                if (NudgeGate.Fire("mindset", true))
                    hint.Append(BuildMindsetHint(_distinctFailures.Count, _distinctFailedTools));
            }

            // ---- 升级提醒（P1-1）：一次性闩锁只响一次，模型照样盲试到第 15 次程序全程沉默。
            // 到更高阈值时再响一次，并且这次给的是**动作**（收紧工具集 / 停下来问用户），不是重复劝说。
            if (_consecutiveFailures >= EscalateAtConsecutiveFailures && !_escalatedConsecutive)
            {
                _escalatedConsecutive = true;
                if (NudgeGate.Fire("failure_escalate", true))
                    hint.Append(BuildEscalationHint(EscalationKind.Consecutive, call, result));
            }

            if (_distinctFailures.Count >= EscalateAtDistinctFailures && !_escalatedDistinct
                && _distinctHintEmitted)
            {
                _escalatedDistinct = true;
                if (NudgeGate.Fire("failure_escalate", true))
                    hint.Append(BuildEscalationHint(EscalationKind.Distinct, call, result));
            }

            if (_distinctCategories.Count >= EscalateAtDistinctCategories && !_escalatedCategories)
            {
                _escalatedCategories = true;
                if (NudgeGate.Fire("failure_escalate", true))
                    hint.Append(BuildEscalationHint(EscalationKind.Categories, call, result));
            }

            return hint.Length == 0 ? null : hint.ToString();
        }
    }

    /// <summary>本次 record 后 <see cref="NoEdit"/> 是否应生效（edit_file 参数残缺已到阈值）。</summary>
    private const string EditArgsIncompleteCategory = "edit_file.edit_args_incomplete";

    /// <summary>本轮出现过的**不同**失败调用数（测试与 <c>--debug</c> 用）。</summary>
    public int DistinctFailures
    {
        get { lock (_gate) return _distinctFailures.Count; }
    }

    /// <summary>
    /// 「换思路」提示：**故意不复述具体命令或参数**。
    /// 前面几条提示都在说「这次调用怎么改」，模型于是继续在同一个工具里换参数——
    /// 而它真正缺的是「该换哪一类手段」的清单。三类方向按成本从低到高排，最后一条是体面退出。
    /// </summary>
    private static string BuildMindsetHint(int count, IReadOnlyCollection<string> tools)
    {
        var tried = DescribeTriedTools(tools);
        var sb = new StringBuilder();
        sb.Append($"\n\n⚠ 本轮已失败 {count} 次，且每次都是**不同的调用**（已试过 {tried}）。")
          .Append("这不是参数写错了——同一个调用改两三次还是错才叫参数问题。")
          .Append("接连不同的调用都失败，说明当前这条**路**走不通，继续换参数只会越陷越深。")
          .Append("\n换的是思路，不是措辞。按成本从低到高过一遍：")
          .Append("\n1) **先弄清它到底是什么**：把报错里出现的格式名/工具名当关键词去查资料——")
          .Append("能联网就查官方文档/项目主页（有已知网址用 web_fetch；工具表里有 web_search 时也可先用它找入口，没有就别找它）；")
          .Append("不能联网就先在本机找文档，不要再拿同类现成工具硬套。")
          .Append("\n2) **再看本机有没有现成成果**：先查系统提示里的【本机其他项目（跨项目索引）】一节")
          .Append("（没有这一节 = 本机还没登记过别的项目），那里列着谁在哪做过什么")
          .Append("（路径 / 知识分类 / 产出指纹）；上级/同级目录、别的工作目录、知识库里也可能有——")
          .Append("同类文件先比 SHA256 确认是不是同一个样本。")
          .Append("\n3) **最后才换工具族**：不要继续在同一个工具里改参数，换一类完全不同的手段——")
          .Append("现成工具 → 自己写脚本解析 → 借别人的解包器/库 → 直接问用户。")
          .Append("\n三条都走不通就停下来，如实说明卡在哪、已经排除了哪些方向——这比继续盲试有用。");
        return sb.ToString();
    }

    /// <summary>
    /// 提示里「已试过 …」那一串：**先按工具名去重再取前几个**。
    /// 同一个工具换 5 次参数只会得到一个名字——「run_command / strings / write_file」
    /// 比刷五行 <c>run_command</c> 更能说明问题，也省提示长度。
    /// </summary>
    internal static string DescribeTriedTools(IEnumerable<string> tools)
        => string.Join(" / ", tools.Distinct(StringComparer.OrdinalIgnoreCase).Take(6));

    /// <summary>
    /// 这次失败是不是构建/测试调用。判据与 <see cref="VerifyStaleness"/> 同一口径
    /// （命令形态的构建如 <c>npm run build</c> 走 <c>run_command</c> 也算）。
    /// </summary>
    /// <summary>
    /// 这次失败是不是命令护栏的拒执（见 <see cref="ToolFailure.IsRedirectRefusal"/>）。
    /// 只有调用方**传了**结果原文才能判断；没传时一律按「不是」处理（与旧版行为一致）。
    /// </summary>
    private static bool IsRedirectRefusal(string? result)
        => ToolFailure.IsRedirectRefusal(result);

    private static bool IsVerificationCall(FunctionCallContent call)
        => VerifyStaleness.IsVerification(
            call.FunctionName,
            VerifyStaleness.ResolveCommand(call.FunctionName, call.Arguments));

    /// <summary>当前签名的累计失败次数（测试与 <c>--debug</c> 用）。</summary>
    public int FailureCount(FunctionCallContent call)
    {
        lock (_gate)
            return _identicalFailures.TryGetValue(Signature(call), out var count) ? count : 0;
    }

    /// <summary>一轮内的连续失败次数（测试用）。</summary>
    public int ConsecutiveFailures
    {
        get { lock (_gate) return _consecutiveFailures; }
    }

    /// <summary>
    /// 调用签名：函数名 + 按 key 排序后的参数。参数顺序不同但内容相同视为同一个调用
    /// （模型有时会打乱参数顺序，那不该逃过护栏）；值截断 400 字符，避免超长内容进 key 拖慢比较。
    /// </summary>
    internal static string Signature(FunctionCallContent call)
    {
        var sb = new StringBuilder(call.FunctionName ?? "");
        if (call.Arguments is { Count: > 0 })
        {
            sb.Append('|');
            foreach (var kv in call.Arguments.OrderBy(k => k.Key, StringComparer.Ordinal))
            {
                var value = kv.Value?.ToString() ?? "";
                if (value.Length > 400) value = value[..400];
                sb.Append(kv.Key).Append('=').Append(value).Append(';');
            }
        }
        return sb.ToString();
    }

    private static string Label(FunctionCallContent call)
    {
        var plugin = call.PluginName;
        var fn = call.FunctionName ?? "";
        return string.IsNullOrEmpty(plugin) ? fn : $"{plugin}.{fn}";
    }

    /// <summary>
    /// 按工具给「下一步具体怎么做」的建议，替换原来那句放之四海皆准的
    /// 「换参数、换工具或换思路」。
    /// <para>
    /// 起因是实测会话里 <c>replace_in_files</c> 的载荷过大：3 次真实失败 + 之后约 18 次被本护栏拦下，
    /// 模型每次收到的都是通用结论，它并不知道该把载荷拆开，只能原样再试。
    /// 只有点到「这类调用最常见的失败原因 + 具体拆法」才有用。
    /// </para>
    /// 工具名大小写不敏感，<c>Plugin.fn</c> 形式取末段（与其它工具名判定同一口径）。
    ///
    /// <para>
    /// <paramref name="result"/> 是这次失败的**结果原文**（调用方从 <see cref="Record"/> 存下的
    /// 最近一次失败取）。给建议的顺序是「真实原因 → 工具名兜底」：
    /// 按工具名猜出来的话在下面几种场景里全是错的，实测会话 20261207-143528 一次全撞上——
    /// write_file 被「先读后写」闸门拒了，建议却是「内容过长、分批写」；
    /// edit_file 是「本轮未开放」，建议却是「oldText 太长」；
    /// run_lint 只有 info 被判失败，建议却是「一个参数都没传，补齐必填参数」（它根本没有必填参数）。
    /// 结果原文为空时退回旧口径，行为与改动前一致。
    /// </para>
    /// </summary>
    private static string RetryAdvice(FunctionCallContent call, string? result = null)
    {
        // 等用户动手的失败：护栏不再计数（Record 直接跳过），但模型被拦在别处、或历史回放时仍可能问到。
        if (ToolFailure.NeedsUserAction(result))
            return "问题不在调用写法上：结果里写明了需要用户先动手（如 MasterGo 画布上选中图层），"
                 + "请用户处理后**原样再调一次**；不要改参数、换工具或另想办法绕过——那只会换来另一种错误";

        // 命令护栏的改向必须**先于验证分支**：`run_command("flutter analyze")` 会被识别成验证调用，
        // 但这次根本没执行（被改指向 run_lint），按「代码没修完」回答会丢掉结果里最关键的出口。
        if (IsRedirectRefusal(result))
            return "这条命令被护栏改指向专用工具了（命令整条没有执行）：按结果里的「建议:」换成对应的"
                 + "专用工具（run_lint / list_files / read_file / grep 等），它可以直接返回结构化结果";

        // 验证类工具：run_build / run_tests / run_lint 的参数**全部可选**，模型通常一个都不传，
        // 这不是「空参数导致没执行」。实测会话 20261207-143528 第 15:11 步的 run_lint 明明跑完了
        // （还返回了 file:line），却被下面的空参分支答成「一个参数都没传，工具没有执行，
        // 按工具要求把必填参数补齐」——它根本没有必填参数。永远不要走空参分支。
        if (IsVerificationCall(call))
            return "构建 / 测试 / 静态检查的失败是在告诉你代码还没修完，不是调用写法问题（这类工具的"
                 + "参数都是可选的，不传参数也会正常执行）：按结果里的 file:line 逐条修，改完一批再重跑；"
                 + "静态检查只有 info / warning、没有 error 时其实已经算通过，不要去改本来没问题的代码";

        // **空参数**必须单独说：`arguments` 为空时工具压根没执行，
        // 「内容过长 / 载荷过大」这类建议只说对了一半原因。实测会话 20261126-135729 第 24/32 步
        // write_file 两次空参失败，结果里已经由 InvalidToolArgs 写明「一个参数都没传」，
        // 本类却又并列追加了一句「多半是单次内容过长」——两段结论互相打架，
        // 模型直到下一步才自己想明白「脚本内容过长导致提交失败，改为分批写入」。
        // 只在**确实一次都没传**时改口；传了参数但内容过长仍走下面的原建议。
        if (InvalidToolArgs.IsEmptyArguments(call))
            return "这次调用一个参数都没传（arguments 为空），工具没有执行，"
                 + "所以不是参数内容的问题。按工具要求把必填参数补齐再调用；"
                 + "内容确实很长时分段写（write_file 写前半段 + append_file 追加），不要一次提交整篇";

        // ---- 以下按**结果里写明的真实原因**回答（排在工具名之前） ----

        // 文件工具的「先读后写」「缩水护栏」「编码」三种拒绝：出口都是「先读 / 改局部」，
        // 与「内容过长」无关——照后者做只会把同一份内容再提交一次。
        if (result is not null)
        {
            if (result.Contains("就尝试修改", StringComparison.Ordinal))
                return "写入被「先读后写」闸门拒绝了，文件一字未动：先用 read_file 把该文件完整读一遍，"
                     + "再决定怎么改；只改一小部分就用 edit_file 局部替换，不要凭记忆整篇重写";

            if (result.Contains("的一部分", StringComparison.Ordinal))
                return "上次只读到了这个文件的一部分，整篇覆盖被拒绝：用 read_file 按提示的 offset 读完全文"
                     + "（或分几段读完）再写；只改局部就用 edit_file，不需要整篇覆盖";

            if (result.Contains("写入被拦下", StringComparison.Ordinal))
                return "写入因「大幅缩减」被拦下，文件未改动：① 只改其中一部分 → 用 edit_file 局部替换；"
                     + "② 确实要大幅精简 → 先用 read_file 核对原文，再显式传 allowShrink=true 确认";

            if (result.Contains("写入被拒绝", StringComparison.Ordinal))
                return "写入被拒绝（结果里写明了原因），文件未改动：按那条原因处理——"
                     + "编码问题就去掉目标编码表示不了的字符，或改为写一个新的 UTF-8 文件";

            if (result.Contains("编辑未应用", StringComparison.Ordinal)
                || result.Contains("插入未应用", StringComparison.Ordinal)
                || result.Contains("删除未应用", StringComparison.Ordinal))
            {
                // **参数残缺**与**oldText 没对上**是两码事，给同一句「修 oldText」等于没说
                // （会话 20261224-114818：147 次 edit_file 只成功 1 次，全是 [{},{newText:"尾段"}] 的残缺载荷，
                // 收到的却是「缩到能唯一定位的几行」——它根本没有 oldText 可缩）。
                var incomplete = result.Contains("oldText 与 newText 都为空", StringComparison.Ordinal)
                    || result.Contains("oldText 为空但 newText 有值", StringComparison.Ordinal)
                    || result.Contains("edits 参数残缺", StringComparison.Ordinal)
                    || result.Contains("edits 为空", StringComparison.Ordinal);
                if (incomplete)
                    return "edits 参数本身残缺（本次没带出完整的 oldText / newText），不是 oldText 选得不好——"
                         + "重新生成完整的 edits 数组：每个元素同时带 oldText（文件里真实存在的原文片段，"
                         + "先用 read_file 核对）与 newText，不要复用上一次的输出；"
                         + "连续两次仍不完整就直接改用 write_file：先 read_file 读全文，再整篇重写（保留未改部分）";
                return "编辑没有应用（文件未改动），原因在结果里逐条列出了：按那几条修 oldText——"
                     + "缩到能唯一定位的几行、确认与原文逐字一致，多处改动拆成多次调用";
            }

            // 因同类失败被临时停用（edit_file 参数残缺）：出口是换成 write_file，**不是**「等下一轮」。
            // 必须排在下面「本轮未开放该工具」之前——两条共用同一个前缀。
            if (result.Contains(ToolOfferGuard.TemporarilyDisabledMarker, StringComparison.Ordinal))
                return "edit_file 已因「edits 参数连续残缺」被暂时停用（不是收尾轮收紧，等下一轮也没用）："
                     + "改用 write_file——先 read_file 读全文，再整篇重写（未改部分原样保留）；"
                     + "不要再调 edit_file 试参数";

            // 本轮工具集被收紧：结果里已经写清这一轮只开放哪些，下一轮会自动恢复。
            if (result.Contains("本轮未开放该工具", StringComparison.Ordinal))
                return "这个工具本轮没有开放（收尾阶段只保留验证/收尾工具），调用没有执行——"
                     + "按结果提示跑完可用的验证/收尾动作，或直接给出文字结论；下一轮工具集会恢复，不要重复试探";
        }

        // ---- 结果里没有可用的具体原因时，退回按工具名的经验判断 ----

        var fn = ToolFailure.ToolName(call.FunctionName).ToLowerInvariant();

        return fn switch
        {
            "replace_in_files" =>
                "这类调用最常见的失败原因是载荷过大（find/replace 文本或文件太多）。"
                + "拆成多次：每次只处理 3~5 个文件、单次 find/replace 控制在几千字符以内；"
                + "大块文本改用 edit_file 逐处局部替换，或先缩小 glob/path 范围",
            "write_file" or "append_file" =>
                "多半是单次内容过长：先用 write_file 写前半段，再用 append_file 分批追加"
                + "（每次几千字符），不要一次提交整篇大文件",
            "edit_file" =>
                "多半是 oldText 太长或不够唯一：缩小到能唯一定位的几行再改，"
                + "多处改动拆成多次调用，不要整段贴进去",
            "run_command" =>
                "这次命令本身没跑通：先看结果里的报错行，改成专用工具（read_file / grep / list_files）"
                + "一般能绕开 shell 引号与转义问题；多行脚本先写成文件再执行，不要反复试转义",
            _ => "换参数、换工具或换思路",
        };
    }
}
