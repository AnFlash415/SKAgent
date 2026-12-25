using System.Text.RegularExpressions;
using SKAgent.Llm;

namespace SKAgent.Core;

/// <summary>
/// 网关「不认识这个模型名」的识别与提示（纯函数，供离线 E2E 覆盖）。
///
/// 为什么单独成类：实测会话 <c>20261116-001706</c> 第 1 轮第 4 步，同一个模型名
/// <c>auto/hy4free</c> 前三步都是 200，第四步网关返回
/// <c>HTTP 404 not_found_error: magpie knows no model "group/auto-hy4free"; did you mean …?</c>
/// ——这是网关动态路由组被摘除后的结果，不是本地代码写的错名字。旧处置把它当普通错误：
/// 只打一行原始报错、结束本轮，既不提示用户 <c>/model</c> 可以换一个网关认的名字，
/// 也不允许自动切备用模型（<see cref="AgentService.IsModelUnavailable"/> 刻意把 404 排除在外，
/// 因为「换模型也解决不了」——这条判断对「模型名不存在」恰好是反的）。
///
/// 这里只做两件事：<see cref="IsUnknownModel"/> 判定 + <see cref="Hint"/> 生成可执行提示。
/// 网关消息里的候选模型名用正则原样提取，不猜、不硬编码模型清单。
/// </summary>
internal static class ModelNameResolver
{
    /// <summary>
    /// 网关「模型不存在」的错误标记。宁少勿多：普通的 404（路由/路径不对）不该被误判成模型问题，
    /// 所以除了 <c>not_found_error</c> 还要求消息里出现 model 字样，或命中更具体的措辞。
    /// </summary>
    private static readonly string[] Markers =
    [
        "knows no model",
        "model_not_found",
        "no such model",
        "unknown model",
        "model not found",
        "不认识的模型",
        "模型不存在",
        "未知模型",
    ];

    /// <summary>网关消息里形如 <c>did you mean a, b, c?</c> 的候选清单。</summary>
    private static readonly Regex RxDidYouMean = new(
        @"did you mean\s+(?<list>[^?\r\n]+)\?", RegexOptions.IgnoreCase | RegexOptions.CultureInvariant);

    /// <summary>是否为「模型名不被网关接受」。纯函数（不读实例状态）。</summary>
    public static bool IsUnknownModel(Exception? ex)
    {
        for (var e = ex; e is not null; e = e.InnerException)
        {
            var message = e.Message;
            if (string.IsNullOrEmpty(message)) continue;

            foreach (var marker in Markers)
                if (message.Contains(marker, StringComparison.OrdinalIgnoreCase))
                    return true;

            // 部分兼容网关只说 not_found_error + model：两个词同时出现才算，
            // 避免把「工具名不存在」之类的 404 也算进来。
            if (message.Contains("not_found_error", StringComparison.OrdinalIgnoreCase)
                && message.Contains("model", StringComparison.OrdinalIgnoreCase))
                return true;
        }
        return false;
    }

    /// <summary>从网关消息里提取候选模型名（<c>did you mean …?</c>），没有则返回空列表。</summary>
    public static List<string> Suggestions(Exception? ex)
    {
        for (var e = ex; e is not null; e = e.InnerException)
        {
            var message = e.Message;
            if (string.IsNullOrEmpty(message)) continue;
            var match = RxDidYouMean.Match(message);
            if (!match.Success) continue;

            var list = new List<string>();
            foreach (var part in match.Groups["list"].Value.Split(','))
            {
                var name = part.Trim().Trim('`', '"', '\'', '。', '.');
                if (name.Length > 0 && !list.Contains(name, StringComparer.OrdinalIgnoreCase))
                    list.Add(name);
            }
            if (list.Count > 0) return list;
        }
        return [];
    }

    /// <summary>
    /// 给用户的可执行提示：说明网关不认识哪个模型、列出候选、指向 <c>/model</c>。
    /// 模型名与候选都来自实际消息，不编造。
    /// </summary>
    public static string Hint(Exception? ex, string? currentModel)
    {
        var sb = new System.Text.StringBuilder();
        var model = string.IsNullOrWhiteSpace(currentModel) ? "（未知）" : currentModel.Trim();
        sb.Append($"~ 网关不认识当前模型「{model}」（HTTP 404）。");
        sb.Append("用 /model <模型名> 切换后重试；/model 不带参数可列出配置里预置的模型。");

        var suggestions = Suggestions(ex);
        if (suggestions.Count > 0)
            sb.Append("\n  网关给出的可用模型：").Append(string.Join("、", suggestions));
        else
            sb.Append("\n  可用模型以网关 /v1/models 的实际返回为准。");
        return sb.ToString();
    }

    /// <summary>终端提示（<see cref="Hint"/> 的单行化版本，供 stream-json 等宿主写日志）。</summary>
    public static string OneLine(Exception? ex, string? currentModel)
        => Hint(ex, currentModel).ReplaceLineEndings(" ");
}
