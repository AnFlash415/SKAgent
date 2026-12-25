namespace SKAgent.Core;

/// <summary>
/// 选项选择结果（单/多选，含「沟通讨论」、自定义回答与取消）：
///  - Selections：确认时选中的选项下标（0 基，升序去重；不含「输入自定义回答」「沟通讨论」项）；
///  - CustomText：用户在「输入自定义回答」里自己敲的文字（未输入为 null）；
///  - IsDiscuss：用户选择了「沟通讨论」（Claude Code 式转人工讨论）；
///  - IsCancel：用户按 Escape 取消；
///  - SingleIndex：单选速取（无真实选择时按 IsDiscuss/IsCancel 映射到 <see cref="DiscussIndex"/>/<see cref="CancelIndex"/>）。
/// 由 <see cref="Plugins.Prompt"/>（统一入口）与 <see cref="TerminalUi"/>（栏模式模态）共用。
/// </summary>
internal readonly struct ChoiceResult
{
    /// <summary>「取消」哨兵（单选返回码）。</summary>
    public const int CancelIndex = -1;
    /// <summary>「沟通讨论」哨兵（单选返回码）。</summary>
    public const int DiscussIndex = -2;
    /// <summary>选项末尾追加的「沟通讨论」标签。</summary>
    public const string DiscussLabel = "沟通讨论";
    /// <summary>追加的「输入自定义回答」标签（Claude Code 的 Type something）；多选题默认开启。</summary>
    public const string CustomLabel = "输入自定义回答";

    public IReadOnlyList<int> Selections { get; }
    public bool IsDiscuss { get; }
    public bool IsCancel { get; }
    /// <summary>用户在「输入自定义回答」里敲的文字；没输入过为 null。</summary>
    public string? CustomText { get; }

    public ChoiceResult(IReadOnlyList<int> selections, bool isDiscuss, bool isCancel, string? customText = null)
    {
        Selections = selections ?? Array.Empty<int>();
        IsDiscuss = isDiscuss;
        IsCancel = isCancel;
        CustomText = string.IsNullOrWhiteSpace(customText) ? null : customText!.Trim();
    }

    public static ChoiceResult Ok(IEnumerable<int> selections, string? customText = null)
        => new(selections.Distinct().OrderBy(x => x).ToList(), false, false, customText);
    public static ChoiceResult Cancel() => new(Array.Empty<int>(), false, true);
    public static ChoiceResult Discuss() => new(Array.Empty<int>(), true, false);

    /// <summary>单选速取：有真实选择返回首个下标；否则按取消/沟通讨论映射到 -1 / -2。</summary>
    public int SingleIndex => Selections.Count > 0 ? Selections[0] : (IsDiscuss ? DiscussIndex : CancelIndex);

    /// <summary>是否什么都没选（既没勾选、也没自定义文字、也不是讨论/取消）。</summary>
    public bool IsEmpty => Selections.Count == 0 && CustomText is null && !IsDiscuss && !IsCancel;
}
