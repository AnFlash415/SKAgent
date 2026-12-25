using System.Text;

namespace SKAgent.Plugins;

/// <summary>
/// 技能名 / 外部工具名 / MCP 服务器名共用同一套「目录名」规则（<c>^[a-z0-9][a-z0-9_\-]{0,63}$</c>，
/// 见各插件的 <c>IsValidName</c>）。这些名字都是模型传进来的，模型写错时若只回一句规则，
/// 它只能再发一次调用去猜——与 <see cref="KnowledgePlugin.SuggestCategory"/> 同一个毛病。
///
/// <para>
/// 这里把非法名**确定性地**折成一个合法候选：转小写、任何非 <c>[a-z0-9_]</c> 字符折成连字符
/// （连续分隔符合并）、去掉开头不是字母/数字的部分、截断到长度上限、去掉结尾连字符。
/// 修完为空（例如整个名字都是中文或符号）或本来合法时返回 null，调用方据此退回「只说规则」。
/// </para>
///
/// <para>
/// 纯函数，供各插件与 E2E 共用。**不要**拿它去修知识库分类名——那套规则允许中文，
/// 走 <see cref="KnowledgePlugin.SuggestCategory"/>。
/// </para>
/// </summary>
public static class NameSuggestion
{
    /// <summary>与 <c>IsValidName</c> 的长度上限一致。</summary>
    public const int MaxLength = 64;

    /// <summary>算出合法候选名；修不出（全中文/全符号/空）或本来就合法时返回 null。</summary>
    public static string? Suggest(string? name, int maxLength = MaxLength)
    {
        if (string.IsNullOrWhiteSpace(name) || maxLength < 2)
            return null;

        var trimmed = name.Trim();

        // 去掉首尾空白后已经合法：名字本身没毛病，只有「多了空白」这一种情况值得给回候选，
        // 其余返回 null（折叠本来也不会改动它，给个「改名」建议只会让模型困惑）。
        if (IsValid(trimmed, maxLength))
            return string.Equals(trimmed, name, StringComparison.Ordinal) ? null : trimmed;

        var sb = new StringBuilder(trimmed.Length);
        foreach (var raw in trimmed)
        {
            var ch = char.ToLowerInvariant(raw);
            if (char.IsAsciiLetterOrDigit(ch) || ch == '_')
                sb.Append(ch);
            else if (sb.Length > 0 && sb[^1] != '-')
                sb.Append('-');   // 空格/点/斜杠/括号/中文…一律当词边界
        }

        var text = sb.ToString();
        // 首字符必须是字母或数字（正则要求），`_` 与 `-` 也不行
        var start = 0;
        while (start < text.Length && !char.IsAsciiLetterOrDigit(text[start]))
            start++;
        text = text[start..];
        if (text.Length > maxLength)
            text = text[..maxLength];
        text = text.TrimEnd('-');
        if (text.Length == 0)
            return null;

        return string.Equals(text, trimmed, StringComparison.Ordinal) ? null : text;
    }

    /// <summary>与各插件 <c>IsValidName</c> 同一条正则（<c>^[a-z0-9][a-z0-9_\-]{0,63}$</c>）。</summary>
    private static bool IsValid(string name, int maxLength)
    {
        if (name.Length == 0 || name.Length > maxLength) return false;
        if (!char.IsAsciiLetterOrDigit(name[0])) return false;
        foreach (var ch in name)
            if (!char.IsAsciiLetterOrDigit(ch) && ch != '_' && ch != '-') return false;
        return true;
    }
}
