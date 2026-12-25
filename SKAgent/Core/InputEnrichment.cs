namespace SKAgent.Core;

/// <summary>预处理提示的级别：跟正文一起回显到终端时区分「已附加」与「未附加/警告」。</summary>
public enum InputNoticeLevel
{
    /// <summary>成功信息（已附加图片/文件/会话）。</summary>
    Info,

    /// <summary>未能附加的原因（图片超限、文件不存在…）。</summary>
    Warning,
}

/// <summary>一条给用户看的预处理提示（已附加几张图、哪个文件不存在…）。</summary>
public sealed record InputNotice(InputNoticeLevel Level, string Text);

/// <summary>
/// 一条用户输入经过预处理后的结果：替换占位后的文本、随消息发送的图片附件、终端提示。
/// </summary>
/// <param name="Text">替换了 <c>[图片 N：路径]</c> / <c>[文件 N：路径]</c> 占位、追加了引用块的文本。</param>
/// <param name="Images">要作为 <see cref="Llm.ImageContent"/> 随这条消息发送的图片。</param>
/// <param name="Notices">给用户看的提示（调用方负责打印，顺序即产生顺序）。</param>
public sealed record EnrichedInput(string Text, IReadOnlyList<ImageAttachment> Images, IReadOnlyList<InputNotice> Notices);

/// <summary>
/// 用户输入的**统一预处理管线**：图片附件 → <c>@session</c> 引用 → <c>@文件</c> 引用。
///
/// 为什么需要：这三个识别器原先只接在交互模式的**轮首输入**路径上（<c>Program.cs</c> 的
/// 对话循环）。于是另外两处入口天然漏掉了它们——
/// <list type="bullet">
///   <item><b>执行中消息</b>（<c>AgentService.DrainUserInputsAsync</c>）：用户一边跑一边发的图片路径
///         只剩一段裸路径文本。实测会话 20261202-134147：13:47:06 用户在执行中发了一张 3.7MB 的背景图，
///         模型拿不到图片，只好写 ASCII 亮度网格、edge-energy、三版 OCR、色块统计去「间接看图」——
///         54 次调用、7.1 万字符工具结果，整轮跑到 92 步；</item>
///   <item><b>无界面模式</b>（<c>PrintMode</c>）：<c>-p "看看 shot.png"</c> 同样只有裸路径。</item>
/// </list>
/// 预处理本身是纯逻辑（只读文件 + 一个会话加载委托），放在这里统一实现，
/// 三处入口共用同一份顺序与同一套上限，避免再各漏一处。
///
/// 顺序与交互模式一致，不要交换：图片先替换（否则 <c>@文件</c> 会把图片当文本读）、
/// <c>@session</c> 在 <c>@文件</c> 之前（<c>@session:</c> 的冒号不是合法路径字符）。
/// </summary>
public static class InputEnrichment
{
    /// <summary>只发图片、没写文字时补的一句提示（与交互模式既有行为一致）。</summary>
    public const string ImageOnlyFallback = "请查看这张图片。";

    /// <summary>
    /// 预处理一条用户输入。<paramref name="sessionLoader"/> 为 null 时不处理 <c>@session:</c>
    /// （例如调用方没有会话存储）。
    /// </summary>
    public static EnrichedInput Prepare(
        string input,
        string baseDirectory,
        Func<string, SessionReferenceContent?>? sessionLoader = null)
    {
        input ??= "";
        var notices = new List<InputNotice>();

        // 图片：路径替换为 [图片 N：完整路径]，字节作为附件随消息发送
        var imageInput = ImageInput.ExtractAndLoad(input, baseDirectory);
        foreach (var warning in imageInput.Warnings)
            notices.Add(new InputNotice(InputNoticeLevel.Warning, $"[图片] {warning}"));
        if (imageInput.Images.Count > 0)
            notices.Add(new InputNotice(InputNoticeLevel.Info,
                $"[图片] 已附加 {imageInput.Images.Count} 张：{ImageInput.Describe(imageInput.Images)}"));
        input = imageInput.Text;
        if (imageInput.Images.Count > 0 && string.IsNullOrWhiteSpace(input))
            input = ImageOnlyFallback;

        // @session：把另一个已保存会话的历史记录随消息注入（不可信内容块，只作参考）
        if (sessionLoader is not null)
        {
            var sessionRefs = SessionReference.ExtractAndLoad(input, sessionLoader);
            foreach (var warning in sessionRefs.Warnings)
                notices.Add(new InputNotice(InputNoticeLevel.Warning, $"[会话] {warning}"));
            if (sessionRefs.Sessions.Count > 0)
                notices.Add(new InputNotice(InputNoticeLevel.Info,
                    $"[会话] 已引用 {sessionRefs.Sessions.Count} 个会话：{SessionReference.Describe(sessionRefs.Sessions)}"));
            input = sessionRefs.Text;
        }

        // @文件：内容随消息注入（图片扩展名由 ImageInput 处理，这里只注入文本文件）
        var mentions = FileMention.ExtractAndLoad(input, baseDirectory);
        foreach (var warning in mentions.Warnings)
            notices.Add(new InputNotice(InputNoticeLevel.Warning, $"[引用] {warning}"));
        if (mentions.Files.Count > 0)
            notices.Add(new InputNotice(InputNoticeLevel.Info,
                $"[引用] 已附加 {mentions.Files.Count} 个文件：{FileMention.Describe(mentions.Files)}"));
        input = mentions.Text;

        return new EnrichedInput(input, imageInput.Images, notices);
    }
}
