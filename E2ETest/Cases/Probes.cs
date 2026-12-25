using System.Text.Json.Nodes;
using SKAgent.Plugins;
using SKAgent.Llm;

// 探针只为复现真实工具的参数形状，不需要 [Description]
#pragma warning disable SKTG004

partial class Program
{
    /// <summary>
    /// 把一个工具调用回放成请求体，取出线上发出的 <c>arguments</c> 文本——
    /// 用来验证「原文原样回放」与「中文不转义」。
    /// </summary>
    internal static string ReplayedArguments(FunctionCallContent call)
    {
        var message = new ChatMessageContent(AuthorRole.Assistant, "");
        message.Items.Add(call);
        var body = ChatClient.PreviewRequest("m", [message], new ChatRequestOptions(), stream: false);
        return JsonNode.Parse(body)!["messages"]![0]!["tool_calls"]![0]!["function"]!["arguments"]!.GetValue<string>();
    }
}

// ------------------------------------------------------------
// 测试 3.183 的探针插件：与真实 edit_file 同形（PascalCase 属性 + List<EditOperation> 参数），
// 用来确认 SK 的参数绑定是否大小写敏感。刻意不依赖 FileSystemPlugin，避免把被测量和测量手段混在一起。
// ------------------------------------------------------------
public sealed class EditProbe183
{
    [Tool("edit_file")]
    public string EditFile(string path, List<FileSystemPlugin.EditOperation> edits)
    {
        var e = edits[0];
        return $"path={path}; count={edits.Count}; OldText=[{e.OldText}]; NewText=[{e.NewText}]";
    }
}

// ------------------------------------------------------------
// 测试 3.185 的探针插件：`todos` 声明为 **string**（与 todo_write / present 同形）。
// 用来守住「字符串形态的 JSON 载荷不能被参数还原改写」这条契约。
// ------------------------------------------------------------
public sealed class StringArgProbe185
{
    [Tool("todo_write")]
    public string TodoProbe(string todos) => $"raw={todos}";
}

// ------------------------------------------------------------
// 测试 3.193 的探针插件：与真实 run_command 同形（command 必填、workdir 可选）。
// 用来确认「参数为空」时能拿到工具声明里的必填参数清单。
// ------------------------------------------------------------
public sealed class CommandProbe193
{
    [Tool("run_command")]
    public string RunCommand(string command, string workdir = "") => $"cmd={command}; wd={workdir}";
}

// ------------------------------------------------------------
// 测试 3.217 的探针插件：与真实 replace_in_files 同形（find / replace 必填、path 与 dryRun 可选）。
// 用来确认「缺少必填参数」时能从工具声明里取到完整的必填清单，而不是只点名异常里那一个。
// ------------------------------------------------------------
public sealed class ReplaceProbe217
{
    [Tool("replace_in_files")]
    public string ReplaceInFiles(string find, string replace, string path = "", string glob = "", bool dryRun = false)
        => $"find={find}; replace={replace}; path={path}; glob={glob}; dry={dryRun}";
}

// ------------------------------------------------------------
// 测试 3.292 的探针：子代理「强制收尾」后模型仍发调用时，这次调用到底有没有真的执行。
// 只数调用次数，不碰磁盘。
// ------------------------------------------------------------
public sealed class SubagentWriteProbe292
{
    public int Invocations { get; private set; }

    [Tool("write_file")]
    public string WriteFile(string path)
    {
        Invocations++;
        return $"已写入: {path}";
    }
}
