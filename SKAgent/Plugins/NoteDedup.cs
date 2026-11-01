using System.Text;

namespace SKAgent.Plugins;

/// <summary>
/// 经验/知识笔记去重公共实现（ToolRegistryPlugin 的 NOTES.md 与 KnowledgePlugin 的知识库共用）。
/// 判定顺序：剥离时间戳前缀 → 归一化（trim/小写/折叠空白与标点）：
///   ① 精确行匹配；② 包含关系（新旧互相包含）；③ 归一化后按 token 交集占比 &gt;0.6。
/// </summary>
internal static class NoteDedup
{
    /// <summary>
    /// 判断一条新笔记是否与既有内容重复。
    /// </summary>
    public static bool IsDuplicateNote(string existingContent, string newNote)
    {
        if (string.IsNullOrWhiteSpace(newNote)) return true;      // 空经验视为重复
        if (string.IsNullOrWhiteSpace(existingContent)) return false; // 无既有内容必然不重复

        var normNew = NormalizeNote(newNote);
        if (normNew.Length == 0) return true;

        foreach (var rawLine in existingContent.Split('\n'))
        {
            var content = StripTimestamp(rawLine);
            if (string.IsNullOrWhiteSpace(content)) continue;

            var normOld = NormalizeNote(content);
            if (normOld.Length == 0) continue;

            // ① 精确匹配
            if (string.Equals(normOld, normNew, StringComparison.Ordinal))
                return true;

            // ② 包含关系（新含旧 or 旧含新）
            if (normNew.Contains(normOld) || normOld.Contains(normNew))
                return true;

            // ③ token 交集占比（CJK 逐字 + 英文按词）
            var overlap = TokenIntersectionRatio(normNew, normOld);
            if (overlap > 0.6)
                return true;
        }
        return false;
    }

    /// <summary>剥离记录行首的时间戳前缀，例如 "- [2026-09-17 10:00] xxx" → "xxx"。也兼容知识库的 "## <日期时间>" 标题。</summary>
    public static string StripTimestamp(string line)
    {
        var s = line.Trim();
        if (s.StartsWith("## ", StringComparison.Ordinal))
            s = s[3..].TrimStart('-', ' ', '>').Trim();
        int start = s.IndexOf('[');
        int end = s.IndexOf(']');
        if (start >= 0 && end > start)
        {
            var after = s[(end + 1)..].TrimStart(' ', ':', '-', '>').Trim();
            if (after.Length > 0) return after;
        }
        return s;
    }

    /// <summary>归一化：小写、折叠空白、转换中文标点为半角、剔除标点。</summary>
    public static string NormalizeNote(string s)
    {
        if (string.IsNullOrEmpty(s)) return "";
        var sb = new StringBuilder(s.Length);
        foreach (var ch in s.ToLowerInvariant())
        {
            // 中文字符直接保留（按字）
            if (ch >= 0x4E00 && ch <= 0x9FFF)
            {
                sb.Append(ch);
                continue;
            }
            // ASCII 字母数字保留
            if ((ch >= 'a' && ch <= 'z') || (ch >= '0' && ch <= '9'))
            {
                sb.Append(ch);
                continue;
            }
            // 其余一律视为“分隔/忽略” → 折叠为一个空格（供英文按词拆分）
            if (sb.Length > 0 && sb[^1] != ' ')
                sb.Append(' ');
        }
        return sb.ToString().Trim();
    }

    /// <summary>
    /// 将归一化文本切为 token：CJK 逐字、ASCII 字母/数字按连续词。
    /// 混合片段（如 "转码用libx264参数"）也正确拆分：CJK 字 + ASCII 词分开，避免整段糊成一个 token。
    /// </summary>
    public static HashSet<string> Tokenize(string s)
    {
        var tokens = new HashSet<string>(StringComparer.Ordinal);
        var cjk = new StringBuilder();
        var word = new StringBuilder();

        void Flush()
        {
            if (cjk.Length > 0)
            {
                foreach (var ch in cjk.ToString())
                    tokens.Add(ch.ToString());
                cjk.Clear();
            }
            if (word.Length > 0)
            {
                tokens.Add(word.ToString());
                word.Clear();
            }
        }

        foreach (var ch in s)
        {
            if (ch >= 0x4E00 && ch <= 0x9FFF)
            {
                if (word.Length > 0) Flush();
                cjk.Append(ch);
            }
            else
            {
                if (cjk.Length > 0) Flush();
                word.Append(ch);
            }
        }
        Flush();
        return tokens;
    }

    public static double TokenIntersectionRatio(string a, string b)
    {
        var ta = Tokenize(a);
        var tb = Tokenize(b);
        if (ta.Count == 0 || tb.Count == 0) return 0;
        var union = new HashSet<string>(ta);
        foreach (var t in tb) union.Add(t);
        var inter = ta.Intersect(tb).Count();
        return (double)inter / union.Count;
    }
}
