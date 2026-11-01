namespace SKAgent.Core;

/// <summary>
/// 输入历史的增量反向搜索（Ctrl+R，对标 bash / Claude Code）。纯逻辑，无 Console 依赖：
///   - <see cref="Open"/> 保存当前草稿，并把历史按「新 → 旧」快照；
///   - 查询串每变一次都从最新一条重新找（bash 语义），<see cref="Next"/> / <see cref="Previous"/>
///     在命中之间移动，移动到头就停在原处；
///   - 找不到时 <see cref="Match"/> 为 null（查询串保留，输入框不动）；
///   - <see cref="Accept"/> 返回命中文本，<see cref="Cancel"/> 返回开始搜索前的草稿。
/// 匹配大小写不敏感、支持多行条目（历史里粘贴的内容原样参与匹配）。
/// 唯一生产使用者是 <see cref="TerminalUi"/>；E2ETest 直接编译本文件验证生产逻辑。
/// </summary>
internal sealed class HistorySearch
{
    private readonly List<string> _snapshot = new();
    private string _draft = "";

    /// <summary>是否正在搜索（输入线程据此接管按键）。</summary>
    public bool Active { get; private set; }

    /// <summary>当前查询串（用户键入的内容）。</summary>
    public string Query { get; private set; } = "";

    /// <summary>当前命中条目；无命中为 null。</summary>
    public string? Match { get; private set; }

    /// <summary>当前命中在快照里的位置（0 = 最新一条，-1 = 未命中）。</summary>
    public int Position { get; private set; } = -1;

    /// <summary>开始搜索前的输入框内容（取消时恢复）。</summary>
    public string Draft => _draft;

    /// <summary>
    /// 开始搜索。<paramref name="entries"/> 为「旧 → 新」的历史，
    /// <paramref name="currentInput"/> 作为 Esc 取消时恢复的草稿。空历史返回 false。
    /// </summary>
    public bool Open(IReadOnlyList<string>? entries, string? currentInput)
    {
        if (entries is null || entries.Count == 0) return false;
        _snapshot.Clear();
        for (var i = entries.Count - 1; i >= 0; i--) // 新 → 旧
            _snapshot.Add(entries[i]);
        _draft = currentInput ?? "";
        Active = true;
        Query = "";
        Restart();
        return true;
    }

    /// <summary>追加一个查询字符（控制字符忽略），并从最新一条重新找。</summary>
    public void AppendChar(char ch)
    {
        if (!Active || char.IsControl(ch)) return;
        Query += ch;
        Restart();
    }

    /// <summary>删除查询串末尾字符，并重新找。</summary>
    public void Backspace()
    {
        if (!Active || Query.Length == 0) return;
        Query = Query[..^1];
        Restart();
    }

    /// <summary>下一条更旧的命中（Ctrl+R 再按一次）；已到最旧则保持不动。</summary>
    public void Next()
    {
        if (!Active) return;
        FindForward(Position + 1);
    }

    /// <summary>上一条更新的命中；已到最新则保持不动。</summary>
    public void Previous()
    {
        if (!Active) return;
        FindBackward(Position - 1);
    }

    /// <summary>接受搜索：返回当前命中（无命中为 null），并结束搜索。</summary>
    public string? Accept()
    {
        var match = Match;
        Close();
        return match;
    }

    /// <summary>取消搜索：返回开始搜索前的草稿，并结束搜索。</summary>
    public string Cancel()
    {
        var draft = _draft;
        Close();
        return draft;
    }

    /// <summary>条目是否匹配查询串（空查询匹配全部，大小写不敏感）。纯函数，供测试。</summary>
    public static bool Matches(string? entry, string? query)
        => string.IsNullOrEmpty(query) || (entry ?? "").Contains(query, StringComparison.OrdinalIgnoreCase);

    private void Restart()
    {
        Match = null;
        Position = -1;
        FindForward(0);
    }

    /// <summary>从 start 向「更旧」方向找第一条命中；找不到保持当前 Match/Position。</summary>
    private void FindForward(int start)
    {
        for (var i = Math.Max(0, start); i < _snapshot.Count; i++)
        {
            if (!Matches(_snapshot[i], Query)) continue;
            Position = i;
            Match = _snapshot[i];
            return;
        }
    }

    /// <summary>从 start 向「更新」方向找第一条命中；找不到保持当前 Match/Position。</summary>
    private void FindBackward(int start)
    {
        for (var i = Math.Min(start, _snapshot.Count - 1); i >= 0; i--)
        {
            if (!Matches(_snapshot[i], Query)) continue;
            Position = i;
            Match = _snapshot[i];
            return;
        }
    }

    private void Close()
    {
        Active = false;
        Query = "";
        Match = null;
        Position = -1;
        _snapshot.Clear();
        _draft = "";
    }
}
