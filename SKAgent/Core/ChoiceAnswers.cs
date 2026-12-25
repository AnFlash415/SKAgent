using System.ComponentModel;
using System.Text.Json;
using System.Text.Json.Serialization;

namespace SKAgent.Core;

/// <summary>
/// 一个候选选项：Title 是短决策动作（一句话说清要选什么），Description 是可选的解释
/// （条件 / 代价 / 后果），有说明的选项渲染成两行（第二行缩进），没有说明的只占一行。
/// Preview 是可选的**排版示意**（等宽 ASCII 框图，<c>\n</c> 分隔多行）：设计/排版类选择
/// 光看文字说不清，终端够宽时这些行会画在高亮候选的右侧，随上下键切换。
/// 支持从字符串隐式转换，旧调用点无需改写。
/// </summary>
[JsonConverter(typeof(OptionSpecJsonConverter))]
public sealed class OptionSpec
{
    [Description("选项标题：一句话说清选它会得到什么（必填）")]
    public string Title { get; set; } = "";

    [Description("选项的补充说明：条件 / 代价 / 后果，一两句话即可；不填则只占一行")]
    public string? Description { get; set; }

    /// <summary>
    /// 排版示意（多行纯 ASCII 框图）。用于页面结构、列表布局、文档格式、目录组织这类
    /// **看图比读字快**的选择；模型用它画出「选了这个会长什么样」。
    /// </summary>
    [Description("排版示意：用等宽 ASCII 字符画出选了这个会长什么样（多行用 \\n 分隔，画框用 +-|，≤16 行、每行 ≤40 列，不要用全角字符和制表符）；只在页面/列表/文档/目录等排版类选择时填写，非排版类留空")]
    public string? Preview { get; set; }

    public OptionSpec() { }

    public OptionSpec(string title, string? description = null, string? preview = null)
    {
        Title = title ?? "";
        Description = description;
        Preview = preview;
    }

    public static implicit operator OptionSpec(string title) => new(title);

    public override string ToString() => Title;
}

/// <summary>
/// OptionSpec 的宽容 JSON 转换器：模型可能传字符串（"是"）或对象（{"title":"是","description":"…"}）。
/// System.Text.Json 不应用 C# 隐式转换，没有它时字符串数组会整体反序列化失败。
/// </summary>
internal sealed class OptionSpecJsonConverter : JsonConverter<OptionSpec>
{
    public override OptionSpec Read(ref Utf8JsonReader reader, Type typeToConvert, JsonSerializerOptions options)
    {
        switch (reader.TokenType)
        {
            case JsonTokenType.String:
                return new OptionSpec(reader.GetString() ?? "");
            case JsonTokenType.StartObject:
            {
                var title = "";
                string? description = null;
                string? preview = null;
                while (reader.Read())
                {
                    if (reader.TokenType == JsonTokenType.EndObject) break;
                    if (reader.TokenType != JsonTokenType.PropertyName) continue;
                    var name = reader.GetString();
                    if (!reader.Read()) break;
                    if (string.Equals(name, "title", StringComparison.OrdinalIgnoreCase))
                        title = reader.TokenType == JsonTokenType.String ? reader.GetString() ?? "" : "";
                    else if (string.Equals(name, "description", StringComparison.OrdinalIgnoreCase))
                        description = reader.TokenType == JsonTokenType.String ? reader.GetString() : null;
                    else if (string.Equals(name, "preview", StringComparison.OrdinalIgnoreCase))
                        preview = reader.TokenType == JsonTokenType.String ? reader.GetString() : null;
                    else
                        reader.Skip();
                }
                return new OptionSpec(title, description, preview);
            }
            case JsonTokenType.Null:
                return new OptionSpec("");
            default:
                reader.Skip();
                return new OptionSpec("");
        }
    }

    public override void Write(Utf8JsonWriter writer, OptionSpec value, JsonSerializerOptions options)
    {
        writer.WriteStartObject();
        writer.WriteString("title", value.Title);
        if (!string.IsNullOrEmpty(value.Description))
            writer.WriteString("description", value.Description);
        if (!string.IsNullOrEmpty(value.Preview))
            writer.WriteString("preview", value.Preview);
        writer.WriteEndObject();
    }
}

/// <summary>
/// 一道选择题的完整描述（多问题模态用）：
///  - Prompt：题目文本；
///  - Title：短标题（多问题题头与取消/讨论回执使用，空则回退整句 Prompt）；
///  - Options：候选（至少给一个，否则无法作答）；
///  - MultiSelect：该题是否多选（空格/数字切换勾选，Enter 提交）；
///  - DefaultIndex：默认高亮下标（0 基）；
///  - AddDiscuss：该题末尾是否追加「沟通讨论」选项；
///  - AddCustom：该题末尾是否追加「输入自定义回答」选项（用户可自己敲一句）。
/// 由 <see cref="Plugins.Prompt.AskQuestions"/> 与 <see cref="TerminalUi.AskQuestions"/> 共用。
/// </summary>
internal sealed class ChoiceQuestion
{
    public string Prompt { get; }
    /// <summary>短标题：多问题题头（i/n  标题）与取消/讨论回执使用；空则回退为整句 Prompt。</summary>
    public string Title { get; }
    public IReadOnlyList<OptionSpec> Options { get; }
    public bool MultiSelect { get; }
    public int DefaultIndex { get; }
    public bool AddDiscuss { get; }

    /// <summary>
    /// 末尾是否追加「输入自定义回答」。默认跟随 <see cref="MultiSelect"/>；
    /// 单选场景（clarify 这类意图确认）由调用方显式传 true——候选都不是用户想说的那句话时，
    /// 用户需要能直接敲一句自己的答案。
    /// </summary>
    public bool AddCustom { get; }

    public ChoiceQuestion(string prompt, IReadOnlyList<OptionSpec> options, bool multiSelect = false, int defaultIndex = 0, bool addDiscuss = false, string? title = null, bool? addCustom = null)
    {
        Prompt = prompt ?? "";
        Title = string.IsNullOrWhiteSpace(title) ? Prompt : title!.Trim();
        Options = options ?? Array.Empty<OptionSpec>();
        MultiSelect = multiSelect;
        DefaultIndex = defaultIndex;
        AddDiscuss = addDiscuss;
        AddCustom = addCustom ?? multiSelect;
    }

    /// <summary>兼容旧调用点：字符串候选按只含标题的选项处理。</summary>
    public ChoiceQuestion(string prompt, IReadOnlyList<string> options, bool multiSelect = false, int defaultIndex = 0, bool addDiscuss = false, string? title = null, bool? addCustom = null)
        : this(prompt, options?.Select(o => new OptionSpec(o)).ToList() ?? new List<OptionSpec>(), multiSelect, defaultIndex, addDiscuss, title, addCustom)
    {
    }

    /// <summary>把空候选规范成一句可确认的占位，避免模态开了却无从作答（Esc 之外没有出口）。</summary>
    internal ChoiceQuestion Normalize()
        => Options.Count > 0
            ? this
            : new ChoiceQuestion(Prompt, new[] { new OptionSpec("（无候选，按 Enter 继续）") }, false, 0, AddDiscuss, Title, AddCustom);
}

/// <summary>
/// 多个问题的作答结果：
///  - Answers：按题目顺序的每题结果（取消/沟通讨论时只含此前已作答的题）；
///  - IsCancel / CancelIndex：用户在哪一题按了 Esc（CancelIndex 为 -1 表示未取消）；
///  - IsDiscuss / DiscussIndex：用户在哪一题选了「沟通讨论」（DiscussIndex 为 -1 表示未选）；
///  - Count：已作答的题数；索引器取单题结果（越界返回取消）。
/// 单题作答用 <see cref="Single"/> 包裹，使 AskChoice 与 AskQuestions 共用同一返回形状。
/// </summary>
internal readonly struct ChoiceAnswers
{
    public IReadOnlyList<ChoiceResult> Answers { get; }
    public bool IsCancel { get; }
    public bool IsDiscuss { get; }
    public int CancelIndex { get; }
    public int DiscussIndex { get; }

    public int Count => Answers.Count;

    private ChoiceAnswers(IReadOnlyList<ChoiceResult> answers, bool isCancel, bool isDiscuss, int cancelIndex, int discussIndex)
    {
        Answers = answers ?? Array.Empty<ChoiceResult>();
        IsCancel = isCancel;
        IsDiscuss = isDiscuss;
        CancelIndex = cancelIndex;
        DiscussIndex = discussIndex;
    }

    public ChoiceResult this[int questionIndex]
        => questionIndex >= 0 && questionIndex < Answers.Count ? Answers[questionIndex] : ChoiceResult.Cancel();

    public static ChoiceAnswers Empty => new(Array.Empty<ChoiceResult>(), false, false, -1, -1);

    /// <summary>单题作答结果（AskChoice 的返回）。</summary>
    public static ChoiceAnswers Single(ChoiceResult result)
        => new(new[] { result }, result.IsCancel, result.IsDiscuss,
               result.IsCancel ? 0 : -1, result.IsDiscuss ? 0 : -1);

    /// <summary>全部作答完毕。</summary>
    public static ChoiceAnswers From(IEnumerable<ChoiceResult> answers)
        => new(answers?.ToList() ?? new List<ChoiceResult>(), false, false, -1, -1);

    /// <summary>在第 questionIndex 题取消（answers 为此前已作答的题）。</summary>
    public static ChoiceAnswers Cancelled(IEnumerable<ChoiceResult> answers, int questionIndex)
        => new(answers?.ToList() ?? new List<ChoiceResult>(), true, false, questionIndex, -1);

    /// <summary>在第 questionIndex 题选择「沟通讨论」（answers 为此前已作答的题）。</summary>
    public static ChoiceAnswers DiscussAt(IEnumerable<ChoiceResult> answers, int questionIndex)
        => new(answers?.ToList() ?? new List<ChoiceResult>(), false, true, -1, questionIndex);
}
