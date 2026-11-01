namespace SKAgent.Core;

/// <summary>
/// 越界路径的会话级授权模式（配置项 <c>PathAccessMode</c>）。
/// public 是因为 <c>FileSystemPlugin</c> 的公开构造函数带这个参数（E2E 也直接构造插件）。
/// </summary>
public enum PathAccessMode
{
    /// <summary>交互终端里询问用户（默认）；非交互环境一律拒绝。</summary>
    Ask = 0,
    /// <summary>直接放行并把目录加入可访问范围（无人值守/受信任环境）。</summary>
    Auto = 1,
    /// <summary>不授权（只允许 /add-dir 显式添加）。</summary>
    Deny = 2,
}

/// <summary>一次越界访问的处理方式。</summary>
internal enum PathAccessDecision
{
    /// <summary>直接授权。</summary>
    Grant = 0,
    /// <summary>弹窗询问用户。</summary>
    Ask = 1,
    /// <summary>拒绝。</summary>
    Refuse = 2,
}

/// <summary>
/// 文件工具越界访问的决策逻辑（纯函数，无 IO、无 Console，供
/// <c>FileSystemPlugin</c> 与离线 E2E 共用）。
///
/// 为什么需要：实测一处会话里，工作目录是 A 项目，用户实际要改的是 B 项目，
/// 于是 <c>read_file</c>/<c>grep</c>/<c>edit_file</c> 全部被边界拒绝（27 次），
/// 模型只好改用 <c>run_command</c> 的 <c>findstr /n "^"</c>、<c>powershell Get-Content</c>、
/// <c>copy /Y</c> 绕过——那条路没有编码识别、没有行号、没有 diff 与审批，
/// 而且一个会话烧掉了 565 次 run_command（91 次失败）。
///
/// 现在的做法：模型不需要预先知道边界，**第一次撞墙时**就地问一次
/// 「允许本次会话访问这个目录吗」，用户同意后目录进入可访问范围、原调用直接继续，
/// 不浪费一步。
/// </summary>
internal static class PathAccessPolicy
{
    /// <summary>
    /// 解析配置值：<c>ask</c>/空/无法识别 → <see cref="PathAccessMode.Ask"/>（安全默认）；
    /// <c>auto</c>/<c>allow</c>/<c>grant</c>/<c>yes</c> → Auto；<c>deny</c>/<c>off</c>/<c>none</c>/<c>no</c> → Deny。
    /// </summary>
    public static PathAccessMode Parse(string? text)
    {
        var value = text?.Trim();
        if (string.IsNullOrEmpty(value)) return PathAccessMode.Ask;
        return value.ToLowerInvariant() switch
        {
            "auto" or "allow" or "grant" or "yes" => PathAccessMode.Auto,
            "deny" or "off" or "none" or "no" => PathAccessMode.Deny,
            _ => PathAccessMode.Ask,
        };
    }

    /// <summary>
    /// 决定本次越界怎么处理。非交互（管道/CI/print 模式）**永远不会**返回 Ask
    /// ——没人能确认，问了只会挂起或默默拒绝，不如直接拒绝并给出可读原因。
    /// </summary>
    public static PathAccessDecision Decide(PathAccessMode mode, bool interactive) => mode switch
    {
        PathAccessMode.Auto => PathAccessDecision.Grant,
        PathAccessMode.Deny => PathAccessDecision.Refuse,
        _ => interactive ? PathAccessDecision.Ask : PathAccessDecision.Refuse,
    };

    /// <summary>拒绝文案里追加的那句「为什么不要用 shell 绕过」（三种模式共用，避免各写一份）。</summary>
    public const string NoShellWorkaroundNote =
        "不要改用 run_command 的 type/findstr/powershell Get-Content 绕过：那条路没有编码识别、行号、diff 与审批。";
}
