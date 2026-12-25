using SKAgent.Plugins;

namespace SKAgent.Core;

/// <summary>
/// 核心提示词外置文件（<c>SKAgent.md</c>）的定位与读取。
///
/// 为什么外置：这段提示词有六七千字、几十条规则，写在 <c>appsettings.json</c> 里必须把每个换行
/// 写成字面量 <c>\n</c>——改一句话要在一整行里数转义，历史上已多次因为少写一个反斜杠
/// 把整段提示弄坏。放到独立 Markdown 文件后可以正常分行编辑、用 diff 审阅。
///
/// 优先级：**文件 &lt; 分层设置 &lt; 命令行**。调用方在 <see cref="AgentService.CreateAsync"/> 里
/// 于「分层设置与 --system-prompt 应用之前」读入它，因此显式配置仍然能覆盖文件。
/// 文件缺失不算启动失败：回退到配置里的 <c>SystemPrompt</c>，由调用方打印提示。
/// </summary>
internal static class SystemPromptFile
{
    /// <summary>默认文件名（相对运行目录；缺失时再找源码树）。</summary>
    public const string DefaultFileName = "SKAgent.md";

    /// <summary>
    /// 定位提示词文件：绝对路径原样使用；相对路径先按运行目录（<paramref name="runtimeDir"/>，exe 所在处）
    /// 找，再按源码树（<paramref name="scriptRoot"/>）找。都不存在返回 null。纯 IO 探测，不抛异常。
    /// </summary>
    public static string? Resolve(string? configured, string runtimeDir, string scriptRoot)
    {
        var name = string.IsNullOrWhiteSpace(configured) ? DefaultFileName : configured.Trim();

        string[] candidates;
        try
        {
            candidates = Path.IsPathRooted(name)
                ? [name]
                : [Path.Combine(runtimeDir, name), Path.Combine(scriptRoot, name)];
        }
        catch (Exception ex) when (ex is ArgumentException or NotSupportedException or PathTooLongException)
        {
            return null;
        }

        foreach (var candidate in candidates)
        {
            try
            {
                if (File.Exists(candidate)) return Path.GetFullPath(candidate);
            }
            catch (Exception ex) when (ex is ArgumentException or NotSupportedException
                                          or PathTooLongException or IOException
                                          or UnauthorizedAccessException)
            {
                // 某个候选路径不合法/无权限：继续试下一个
            }
        }
        return null;
    }

    /// <summary>
    /// 读取并规范化：自动识别 UTF-8 / UTF-16 / GBK（复用 <see cref="FileSystemPlugin.DecodeWithEncoding"/>），
    /// 统一换行。文件不存在、读取失败、内容全空白都返回 null（绝不抛出）。
    /// </summary>
    public static string? Read(string? path)
    {
        if (string.IsNullOrWhiteSpace(path)) return null;
        try
        {
            var text = FileSystemPlugin.DecodeWithEncoding(File.ReadAllBytes(path)).Text
                .Replace("\r\n", "\n")
                .Replace('\r', '\n')
                .Trim();
            return text.Length == 0 ? null : text;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException
                                      or ArgumentException or NotSupportedException)
        {
            return null;
        }
    }
}
