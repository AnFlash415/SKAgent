namespace SKAgent.Core;

/// <summary>
/// 选项选择结果（单/多选，含「沟通讨论」与取消）：
///  - Selections：确认时选中的选项下标（0 基，升序去重；不含「沟通讨论」项）；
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

    public IReadOnlyList<int> Selections { get; }
    public bool IsDiscuss { get; }
    public bool IsCancel { get; }

    public ChoiceResult(IReadOnlyList<int> selections, bool isDiscuss, bool isCancel)
    {
        Selections = selections ?? Array.Empty<int>();
        IsDiscuss = isDiscuss;
        IsCancel = isCancel;
    }

    public static ChoiceResult Ok(IEnumerable<int> selections)
        => new(selections.Distinct().OrderBy(x => x).ToList(), false, false);
    public static ChoiceResult Cancel() => new(Array.Empty<int>(), false, true);
    public static ChoiceResult Discuss() => new(Array.Empty<int>(), true, false);

    /// <summary>单选速取：有真实选择返回首个下标；否则按取消/沟通讨论映射到 -1 / -2。</summary>
    public int SingleIndex => Selections.Count > 0 ? Selections[0] : (IsDiscuss ? DiscussIndex : CancelIndex);
}
