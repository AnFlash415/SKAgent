using System.Text;
using SKAgent.Llm;

namespace SKAgent.Core;

/// <summary>
/// 「调用了不存在的参数」的识别与提示。
///
/// 绑定器（<c>Llm/ToolBinding.cs</c>）与 SK 语义一致：多余的键**静默忽略**、工具照常执行。
/// 但实测会话 20261224-114818 里 <c>write_file</c> 收到 <c>{path, content(截断), x(剩余内容)}</c>——
/// 工具返回「已写入」成功，文件却只有半截，模型完全不知道后半段被丢掉了；同一会话里
/// <c>list_files(path, recursive)</c>、<c>run_build(path)</c>、<c>read_json_path(depth)</c>
/// 也都「成功」了但参数根本没生效，模型反复重试同一组参数。
///
/// 这里**不改绑定语义**（<c>sk-binding-matrix.json</c> 的对照表保持逐条不变），只在工具结果尾部
/// 追加一条警告，把「哪些参数被忽略、正确参数名是什么」直接告诉模型。
/// MCP 工具（<see cref="ToolFunction.AllowUnknownArguments"/>）参数字典原样透传，跳过。
/// 纯函数、无 IO、永不抛异常；主 Agent 与子代理共用。
/// </summary>
internal static class UnknownToolArgs
{
    /// <summary>警告首行的标记（E2E 与日志识别用）。</summary>
    internal const string Marker = "⚠ 未声明的参数已被忽略";

    /// <summary>常见「叫错名字」的参数提示：键为 <c>函数名|参数名</c>（函数名小写、剥掉插件前缀）。</summary>
    private static readonly Dictionary<string, string> AliasHints = new(StringComparer.OrdinalIgnoreCase)
    {
        ["list_files|path"] = "list_files 用 dir 指定目录（不是 path）",
        ["list_files|recursive"] = "list_files 只列一层目录；要递归找文件请用 glob",
        ["run_build|path"] = "run_build 用 target 指定目录/项目（不是 path）",
        ["run_tests|path"] = "run_tests 用 target 指定目录/项目（不是 path）",
        ["run_lint|path"] = "run_lint 用 target 指定目录/项目（不是 path）",
        ["glob|dir"] = "glob 用 path 指定起始目录（不是 dir）",
        ["grep|dir"] = "grep 用 path 指定起始目录（不是 dir）",
    };

    /// <summary>写文件类工具（内容被丢进未声明键时，文件可能不完整）。</summary>
    private static readonly HashSet<string> WriteTools = new(StringComparer.OrdinalIgnoreCase)
    {
        "write_file", "append_file", "edit_file", "replace_in_files",
    };

    /// <summary>
    /// 本次调用里模型传了、但工具声明里没有的参数名（保持模型给出的顺序）。
    /// 找不到工具 / MCP 透传工具 / 没有参数时返回空。
    /// </summary>
    internal static IReadOnlyList<string> Undeclared(ToolRegistry tools, FunctionCallContent call)
    {
        if (call.Arguments is not { Count: > 0 } args) return [];
        if (!tools.TryGetFunction(call.PluginName, call.FunctionName, out var fn)) return [];
        if (fn.AllowUnknownArguments) return [];
        return UndeclaredIn(fn, args);
    }

    /// <summary>
    /// 把警告追加到工具结果尾部（**首行不动**，<see cref="ToolFailure"/> 的首行失败判定不受影响）。
    /// 没有未声明参数时返回 null，调用方保持原结果对象不变。
    /// </summary>
    internal static string? AppendWarning(ToolRegistry tools, FunctionCallContent call, string? result)
    {
        if (call.Arguments is not { Count: > 0 } args) return null;
        if (!tools.TryGetFunction(call.PluginName, call.FunctionName, out var fn)) return null;
        if (fn.AllowUnknownArguments) return null;

        var undeclared = UndeclaredIn(fn, args);
        if (undeclared.Count == 0) return null;

        // 声明清单直接取自 ToolFunction.Parameters（与下发给模型的 Schema 同源）
        var name = Normalize(call.FunctionName);
        var declaredNames = fn.Parameters.Select(p => p.Name).ToList();

        var sb = new StringBuilder();
        sb.Append("\n\n").Append(Marker).Append('：')
          .Append(string.Join("、", undeclared.Select(k => $"`{k}`")));
        if (declaredNames.Count == 0)
            sb.Append($"（`{name}` 不接受任何参数）");
        else
            sb.Append($"（`{name}` 只接受 {string.Join("、", declaredNames)}）");
        sb.Append("，本次只按已声明的参数执行。");
        if (WriteTools.Contains(name))
            sb.Append("如果被忽略的键里有本该写入的内容，文件可能不完整——请用 read_file 复核后再用 edit_file / write_file 补齐。");
        else
            sb.Append("如果其中内容本应属于某个参数，请按工具声明的参数名重新完整调用。");

        var hints = new List<string>();
        foreach (var key in undeclared)
        {
            if (AliasHints.TryGetValue($"{name}|{key}", out var hint) && !hints.Contains(hint))
                hints.Add(hint);
        }
        if (hints.Count > 0)
            sb.Append(" 提示：").Append(string.Join("；", hints)).Append('。');

        return (result ?? "") + sb;
    }

    /// <summary>
    /// 执行一次工具调用并附上未声明参数警告（主 Agent 串行/并行与子代理共用的唯一入口）。
    /// 警告追加在结果尾部时新建 <see cref="FunctionResultContent"/>，无警告时原样返回工具结果对象。
    /// </summary>
    internal static async Task<FunctionResultContent> InvokeAsync(
        ToolRegistry tools, FunctionCallContent call, CancellationToken ct)
    {
        var result = await call.InvokeAsync(tools, ct);
        var text = result.Result?.ToString() ?? "";
        return AppendWarning(tools, call, text) is { } warned
            ? new FunctionResultContent(call, warned)
            : result;
    }

    private static List<string> UndeclaredIn(ToolFunction fn, ToolArguments args)
    {
        var declared = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        foreach (var p in fn.Parameters) declared.Add(p.Name);

        List<string>? extra = null;
        foreach (var key in args.Keys)
            if (!declared.Contains(key))
                (extra ??= []).Add(key);
        return extra ?? [];
    }

    /// <summary>剥掉 <c>Plugin.</c> 前缀并转小写（与 <see cref="ToolFailure.ToolName"/> 同口径）。</summary>
    private static string Normalize(string? functionName)
        => ToolFailure.ToolName(functionName).ToLowerInvariant();
}
