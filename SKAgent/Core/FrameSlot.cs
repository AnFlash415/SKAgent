namespace SKAgent.Core;

/// <summary>
/// 命名锚定区（第 2 步）：屏幕上一块**预留**出来的固定高度区域，内容可以原地换页而不改变位置。
/// <para>
/// 存在的理由只有一个：全屏栏模式下滚动区高度会随输入行数变化，而「答完一题换下一题」必须
/// 落在同一块屏幕位置，否则用户看到的是问题在往上跑。把这个记账（顶行/底行/预留高度、
/// 换页放不下时怎么办）收进一个类型，第二个需要固定块的模态就不必重新推导一遍。
/// </para>
/// <para>
/// 坐标一律是**视口相对的 1 基屏幕行**（与 ANSI CUP、DECSTBM 同一口径）。
/// <see cref="Top"/> 为 0 表示未启用（放不下 / 已被作废），此时渲染退回底部兜底路径。
/// </para>
/// <para>
/// 这个类型只管记账，不碰终端：绘制由调用方经 <see cref="PaintBlock"/> 完成，
/// 预留区失效的判断（滚动区变矮、期间有别的输出）也由调用方在合适的时机调用
/// <see cref="Shift"/> / <see cref="Drop"/>。
/// </para>
/// </summary>
internal struct FrameSlot
{
    private int _top;
    private int _bottom;
    private int _height;
    /// <summary>换成滚动区绝对行号之前的「块底行」，用于把普通输出打印的位置记回来。</summary>
    private int _reportBottom;

    public FrameSlot() { }

    /// <summary>预留区首行（1 基）；0 表示未启用。</summary>
    public readonly int Top => _top;

    /// <summary>预留区末行（1 基）。</summary>
    public readonly int Bottom => _bottom;

    /// <summary>预留高度（行）。当前页可以比它矮，不能比它高。</summary>
    public readonly int Height => _height;

    /// <summary>
    /// 最近一次「按普通输出打印」的那块内容的末行（1 基，0=未知）。
    /// 没启用锚点时也有效——单题提问靠它把重绘画回打印位置，而不是画到区域底部。
    /// </summary>
    public int ReportBottom
    {
        readonly get => _reportBottom;
        set => _reportBottom = value;
    }

    public readonly bool IsActive => _top > 0;

    /// <summary>当前页能否原地重绘：启用中、且页高不超过预留高度。</summary>
    public readonly bool Fits(int pageHeight) => _top > 0 && pageHeight <= _height;

    /// <summary>预留区是否仍完整落在滚动区内（滚动区变矮后可能露到栏体里）。</summary>
    public readonly bool WithinRegion(int regionBottom) => _top > 0 && _top >= 1 && _bottom <= regionBottom;

    /// <summary>
    /// 预留一块固定区域：已知块**末行**与所需高度时调用（顶对齐，因此顶行由末行反推）。
    /// height 小于 1 时视为不预留。
    /// </summary>
    public void Reserve(int bottomRow, int height)
    {
        if (bottomRow <= 0 || height <= 0) { Clear(); return; }
        _bottom = bottomRow;
        _height = height;
        _top = Math.Max(1, bottomRow - height + 1);
    }

    /// <summary>
    /// 把刚按普通输出打印完的一块**采纳**为锚点：只有整块完整落在滚动区内、且不超过可视行数才采纳。
    /// 超高的块一旦锚定，渲染侧会强制顶对齐、不跟着高亮滚窗口，末尾几行会被裁掉
    /// （正是「选项凭空消失」）。返回是否采纳。
    /// </summary>
    public bool Adopt(int reportBottom, int pageHeight, int regionBottom)
    {
        var visible = Math.Max(1, regionBottom - 1);
        var top = reportBottom - pageHeight + 1;
        if (reportBottom <= 0 || pageHeight <= 0 || top < 1
            || reportBottom > Math.Max(1, regionBottom) || pageHeight > visible)
        {
            // 只作废锚点，**保留** ReportBottom：调用方之后还要用它把光标带出这一块。
            Invalidate();
            return false;
        }
        _top = top;
        _bottom = reportBottom;
        _height = pageHeight;
        _reportBottom = reportBottom;
        return true;
    }

    /// <summary>
    /// 滚动区高度变化时按差值整体平移（块内相对位置不变）。
    /// 平移后若顶部被挤出滚动区或底部越过新的区域末行，作废锚点（退回底部兜底，宁可块下移也不截内容）。
    /// 返回是否仍然有效。
    /// </summary>
    public bool Shift(int delta, int regionBottom)
    {
        if (_top <= 0) return false;
        if (delta == 0) return true;
        _top -= delta;
        _bottom -= delta;
        _reportBottom = Math.Max(1, _reportBottom - delta);
        if (_top < 1 || _bottom > regionBottom) { Clear(); return false; }
        return true;
    }

    /// <summary>
    /// 想在这一页放不下（页比预留高）、且已经决定「抹掉预留区、在底部重新打印一次」之前调用。
    /// 返回原块末行（0 表示本来就没预留），让调用方把光标从这里往下带一行。
    /// </summary>
    public int Drop()
    {
        var bottom = _bottom;
        Clear();
        _reportBottom = bottom;
        return bottom;
    }

    /// <summary>作废（期间有别的输出写进了滚动区，行号已不可信）。</summary>
    public void Invalidate()
    {
        _top = 0;
        _bottom = 0;
        _height = 0;
    }

    /// <summary>彻底清空（含块底记录）。</summary>
    public void Clear()
    {
        _top = 0;
        _bottom = 0;
        _height = 0;
        _reportBottom = 0;
    }
}
