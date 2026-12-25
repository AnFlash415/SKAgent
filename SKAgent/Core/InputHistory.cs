using System.Text.Json;

namespace SKAgent.Core;

/// <summary>
/// 输入历史（↑/↓ 回看）。纯逻辑，无 Console 依赖，可测试：
///   - <see cref="Add"/> 记录一次提交（去空、裁剪首尾空白、相邻重复不入库、超出上限丢最旧）；
///   - <see cref="Previous"/> / <see cref="Next"/> 在历史里上下翻，首次翻动时保存当前草稿，
///     翻到最新一条再往下就恢复草稿；
///   - <see cref="Save"/> / <see cref="Load"/> 用 JSON Lines 持久化（每行一个 JSON 字符串），
///     多行输入（粘贴/Shift+Enter）也能原样存回。
/// 唯一生产使用者是 <see cref="TerminalUi"/>；E2ETest 直接编译本文件验证生产逻辑。
/// </summary>
internal sealed class InputHistory
{
    /// <summary>默认保留条数（超出丢最旧）。</summary>
    public const int DefaultMaxEntries = 200;

    private readonly List<string> _entries = new();
    private readonly int _maxEntries;
    private int _index = -1;   // -1 = 未在浏览；否则指向当前显示的历史条目
    private string _draft = ""; // 开始浏览前输入框里的内容，翻回最底部时恢复

    public InputHistory(int maxEntries = DefaultMaxEntries)
        => _maxEntries = Math.Max(1, maxEntries);

    /// <summary>已记录的历史（旧 → 新）。</summary>
    public IReadOnlyList<string> Entries => _entries;

    /// <summary>是否正在历史浏览中（此时输入框内容来自历史而非用户实时输入）。</summary>
    public bool IsBrowsing => _index >= 0;

    /// <summary>
    /// 记录一次提交。返回是否真正入历史（空白、与上一条相同则不入）。
    /// 提交后退出浏览状态。
    /// </summary>
    public bool Add(string? text)
    {
        var t = (text ?? "").Trim();
        Reset();
        if (t.Length == 0) return false;
        if (_entries.Count > 0 && _entries[^1] == t) return false;
        _entries.Add(t);
        if (_entries.Count > _maxEntries)
            _entries.RemoveRange(0, _entries.Count - _maxEntries);
        return true;
    }

    /// <summary>
    /// ↑：取上一条历史。currentInput 是调用时输入框里的内容——首次翻动时作为草稿保存。
    /// 没有更早的历史时返回 null（调用方保持输入不变）。
    /// </summary>
    public string? Previous(string? currentInput)
    {
        if (_entries.Count == 0) return null;
        if (_index < 0)
        {
            _draft = currentInput ?? "";
            _index = _entries.Count;
        }
        if (_index == 0) return null;
        _index--;
        return _entries[_index];
    }

    /// <summary>
    /// ↓：取下一条历史；已在最新一条时恢复到开始浏览前的草稿并结束浏览。
    /// 未在浏览时返回 null。
    /// </summary>
    public string? Next()
    {
        if (_index < 0) return null;
        if (_index >= _entries.Count - 1)
        {
            var draft = _draft;
            Reset();
            return draft;
        }
        _index++;
        return _entries[_index];
    }

    /// <summary>退出浏览状态（提交 / 编辑 / 重新开始输入时调用）。</summary>
    public void Reset()
    {
        _index = -1;
        _draft = "";
    }

    // ------------------------------------------------------------------
    // 持久化（JSON Lines）
    // ------------------------------------------------------------------

    /// <summary>把全部历史写到文件（UTF-8 无 BOM，每行一个 JSON 字符串）。失败静默忽略——历史不该影响主流程。</summary>
    public void Save(string? path)
    {
        if (string.IsNullOrWhiteSpace(path)) return;
        try
        {
            var dir = Path.GetDirectoryName(path);
            if (!string.IsNullOrEmpty(dir)) Directory.CreateDirectory(dir);
            var lines = new List<string>(_entries.Count);
            foreach (var e in _entries) lines.Add(JsonSerializer.Serialize(e, AppJsonContext.Default.String));
            File.WriteAllLines(path, lines, new System.Text.UTF8Encoding(false));
        }
        catch
        {
            // 落盘失败不影响输入
        }
    }

    /// <summary>从文件加载历史（文件不存在/损坏/某行不是合法 JSON 均跳过，不抛异常）。</summary>
    public static InputHistory Load(string? path, int maxEntries = DefaultMaxEntries)
    {
        var history = new InputHistory(maxEntries);
        if (string.IsNullOrWhiteSpace(path) || !File.Exists(path)) return history;
        try
        {
            foreach (var line in File.ReadLines(path))
            {
                if (string.IsNullOrWhiteSpace(line)) continue;
                string? text;
                try { text = JsonSerializer.Deserialize(line, AppJsonContext.Default.String); }
                catch { continue; } // 损坏行跳过
                if (string.IsNullOrWhiteSpace(text)) continue;
                history._entries.Add(text);
            }
            if (history._entries.Count > history._maxEntries)
                history._entries.RemoveRange(0, history._entries.Count - history._maxEntries);
        }
        catch
        {
            // 读取失败按空历史处理
        }
        return history;
    }
}
