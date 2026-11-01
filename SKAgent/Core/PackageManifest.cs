using System.Text.Encodings.Web;
using System.Text.Json;
using System.Text.Json.Nodes;
using System.Text.RegularExpressions;
using SKAgent.Plugins;

namespace SKAgent.Core;

/// <summary>
/// 包类型：决定 <c>pm install</c> 时「下载什么、落到哪里」。
/// <para>
/// 前三类是<strong>制品</strong>（要下载、要校验哈希、要落盘）；后两类是<strong>配置</strong>
/// ——MCP 服务器通常由 <c>npx</c>/<c>uvx</c> 自己拉取，安装动作只是往状态目录的 <c>mcp/mcp.json</c>
/// 写一条记录，不产生任何下载。这个区分是这个模块最容易做错的地方。
/// </para>
/// </summary>
public enum PackageType
{
    /// <summary>技能：压缩包解压到 <c>Skills/&lt;name&gt;/</c>（必须含 SKILL.md）。</summary>
    Skill,

    /// <summary>Claude Code 兼容插件：解压到插件目录并登记到 plugins.json。</summary>
    Plugin,

    /// <summary>外部工具：解压到 <c>Tool/&lt;name&gt;/</c>，随后提示用 /register-tool 登记。</summary>
    Tool,

    /// <summary>本地 MCP（stdio）：不下载，只写一条命令。</summary>
    McpStdio,

    /// <summary>远程 MCP（http / sse）：不下载，只写一条 URL。</summary>
    McpHttp,
}

/// <summary>一条包登记（来自本地 pm.json 或某个远程索引，两者结构完全一致）。</summary>
public sealed record PackageEntry(
    string Name,
    PackageType Type,
    string Version,
    string Url,
    string Sha256,
    string Description,
    IReadOnlyList<string> Tags,
    string Source,
    string? Command,
    IReadOnlyList<string> Args,
    string? Endpoint,
    IReadOnlyDictionary<string, string> Headers,
    string? FileName)
{
    /// <summary>类型的中文短名（清单里展示）。</summary>
    public string TypeText => PackageManifest.TypeText(Type);

    /// <summary>带来源的完整引用 <c>name@source</c>；同名遮蔽时用它消歧。</summary>
    public string Ref => string.IsNullOrWhiteSpace(Source) ? Name : $"{Name}@{Source}";

    /// <summary>MCP 类包不需要下载制品。</summary>
    public bool IsMcp => Type is PackageType.McpStdio or PackageType.McpHttp;
}

/// <summary>一个索引来源（只有本地 pm.json 的 <c>sources</c> 里能出现，远程索引不得嵌套）。</summary>
public sealed record PackageSource(string Name, string Url, string Description);

/// <summary>
/// <c>pm.json</c> 模型与解析器。
/// <para>
/// 刻意与远程索引共用同一份结构：本地文件 = 你要的东西 + 几个来源地址，远程索引 = 一堆包。
/// 两个格式会长出两个解析器和一层适配，是长期维护的坑，所以这里只有一条解析路径，
/// 差别仅在 <c>allowSources</c>（远程索引不允许再嵌套 sources，否则会无限递归）。
/// </para>
/// </summary>
public static class PackageManifest
{
    public const int CurrentVersion = 1;

    /// <summary>包名规则：与技能/工具/插件目录名保持同一套（小写字母/数字/连字符/下划线）。</summary>
    private static readonly Regex NamePattern = new("^[a-z0-9][a-z0-9_\\-]{0,63}$", RegexOptions.Compiled);

    private static readonly JsonDocumentOptions DocOptions = new()
    {
        AllowTrailingCommas = true,
        CommentHandling = JsonCommentHandling.Skip,
    };

    private static readonly JsonSerializerOptions WriteOptions = new()
    {
        WriteIndented = true,
        Encoder = JavaScriptEncoder.UnsafeRelaxedJsonEscaping,
    };

    // ------------------------------------------------------------------
    // 类型
    // ------------------------------------------------------------------

    /// <summary>类型的展示名。</summary>
    public static string TypeText(PackageType type) => type switch
    {
        PackageType.Skill => "技能",
        PackageType.Plugin => "插件",
        PackageType.Tool => "外部工具",
        PackageType.McpStdio => "MCP(stdio)",
        PackageType.McpHttp => "MCP(http)",
        _ => "未知",
    };

    /// <summary>解析类型字段（大小写不敏感，接受几种常见别名）。</summary>
    public static bool TryParseType(string? raw, out PackageType type)
    {
        type = PackageType.Skill;
        var text = (raw ?? "").Trim().ToLowerInvariant().Replace('_', '-').Replace(' ', '-');
        switch (text)
        {
            case "skill":
            case "skills":
                type = PackageType.Skill;
                return true;
            case "plugin":
            case "plugins":
                type = PackageType.Plugin;
                return true;
            case "tool":
            case "tools":
            case "exe":
                type = PackageType.Tool;
                return true;
            case "mcp-stdio":
            case "mcp-stdio-server":
            case "stdio":
                type = PackageType.McpStdio;
                return true;
            case "mcp-http":
            case "mcp":
            case "http":
            case "sse":
            case "streamable-http":
                type = PackageType.McpHttp;
                return true;
            default:
                return false;
        }
    }

    /// <summary>类型是否必须提供制品地址。</summary>
    public static bool RequiresUrl(PackageType type) => type is PackageType.Skill or PackageType.Plugin or PackageType.Tool;

    // ------------------------------------------------------------------
    // 解析
    // ------------------------------------------------------------------

    /// <summary>
    /// 解析一份 pm.json / 索引文本。**任何情况都不抛异常**——坏条目收集进 <paramref name="errors"/>，
    /// 其余条目照常可用（一个来源写坏了不该让整份清单失效）。
    /// </summary>
    /// <param name="json">JSON 文本。</param>
    /// <param name="source">这份文件本身的来源名（写入每个包的 Source）。</param>
    /// <param name="allowSources">是否允许 <c>sources</c> 字段（只有本地文件为 true）。</param>
    public static bool TryParse(
        string? json,
        string source,
        bool allowSources,
        out List<PackageEntry> packages,
        out List<PackageSource> sources,
        out List<string> errors)
    {
        packages = [];
        sources = [];
        errors = [];

        if (string.IsNullOrWhiteSpace(json))
        {
            errors.Add("文件内容为空");
            return false;
        }

        JsonNode? root;
        try
        {
            root = JsonNode.Parse(json, documentOptions: DocOptions);
        }
        catch (Exception ex)
        {
            errors.Add($"JSON 解析失败: {ex.Message}");
            return false;
        }

        if (root is null)
        {
            errors.Add("JSON 内容为空");
            return false;
        }

        // 顶层允许三种形状：{"packages":[…]} / 裸数组 / 单个包对象
        JsonArray? array = root switch
        {
            JsonArray a => a,
            JsonObject o when o["packages"] is JsonArray inner => inner,
            JsonObject o when o.ContainsKey("name") => new JsonArray(o.DeepClone()),
            _ => null,
        };

        if (array is null)
        {
            errors.Add("顶层既不是数组，也没有 packages 数组");
            return false;
        }

        if (root is JsonObject obj)
        {
            if (!allowSources && obj.ContainsKey("sources"))
                errors.Add("远程索引不允许包含 sources（拒绝嵌套，避免无限递归）；该字段已忽略");
            if (allowSources && obj["sources"] is JsonArray srcArray)
            {
                var index = 0;
                foreach (var node in srcArray)
                {
                    index++;
                    if (node is not JsonObject so)
                    {
                        errors.Add($"sources[{index}] 不是对象");
                        continue;
                    }
                    var name = Str(so, "name");
                    var url = Str(so, "url");
                    if (string.IsNullOrWhiteSpace(name))
                    {
                        errors.Add($"sources[{index}] 缺少 name");
                        continue;
                    }
                    if (!NamePattern.IsMatch(name))
                    {
                        errors.Add($"来源名 “{name}” 不合法（小写字母/数字/-/_）");
                        continue;
                    }
                    if (string.IsNullOrWhiteSpace(url))
                    {
                        errors.Add($"来源 {name} 缺少 url");
                        continue;
                    }
                    if (sources.Any(s => string.Equals(s.Name, name, StringComparison.OrdinalIgnoreCase)))
                    {
                        errors.Add($"来源名重复: {name}（后者已忽略）");
                        continue;
                    }
                    sources.Add(new PackageSource(name, url!, Str(so, "description")));
                }
            }
        }

        var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        var indexNumber = 0;
        foreach (var node in array)
        {
            indexNumber++;
            if (node is not JsonObject o)
            {
                errors.Add($"packages[{indexNumber}] 不是对象");
                continue;
            }

            var name = Str(o, "name").Trim();
            if (string.IsNullOrWhiteSpace(name))
            {
                errors.Add($"packages[{indexNumber}] 缺少 name");
                continue;
            }
            if (!NamePattern.IsMatch(name))
            {
                errors.Add($"包名 “{name}” 不合法（小写字母/数字/-/_，最长 64）");
                continue;
            }

            var typeText = Str(o, "type");
            if (!TryParseType(typeText, out var type))
            {
                errors.Add($"{name}: 类型 “{typeText}” 无法识别（skill / plugin / tool / mcp-stdio / mcp-http）");
                continue;
            }

            var url = Str(o, "url");
            if (RequiresUrl(type) && string.IsNullOrWhiteSpace(url))
            {
                errors.Add($"{name}: 类型 {TypeText(type)} 必须提供 url（制品下载地址）");
                continue;
            }

            var sha = Str(o, "sha256").Trim();
            if (sha.StartsWith("sha256:", StringComparison.OrdinalIgnoreCase))
                sha = sha["sha256:".Length..].Trim();
            sha = sha.Replace(" ", "").ToLowerInvariant();
            if (sha.Length > 0 && (sha.Length != 64 || !sha.All(IsHex)))
            {
                errors.Add($"{name}: sha256 格式不对（应为 64 位十六进制）");
                continue;
            }

            var pkgSource = Str(o, "source").Trim();
            if (pkgSource.Length == 0) pkgSource = source;
            if (!seen.Add(pkgSource + "\u0000" + name))
            {
                errors.Add($"来源 {pkgSource} 下包名重复: {name}（后者已忽略）");
                continue;
            }

            packages.Add(new PackageEntry(
                Name: name,
                Type: type,
                Version: NonEmpty(Str(o, "version"), "0.0.0"),
                Url: (url ?? "").Trim(),
                Sha256: sha,
                Description: Str(o, "description").Trim(),
                Tags: StringList(o["tags"]),
                Source: pkgSource,
                Command: NullIfBlank(Str(o, "command")),
                Args: StringList(o["args"]),
                Endpoint: NullIfBlank(Str(o, "endpoint")),
                Headers: StringMap(o["headers"]),
                FileName: NullIfBlank(Str(o, "file"))));
        }

        return packages.Count > 0 || errors.Count == 0;
    }

    /// <summary>从文件加载（UTF-8 / GBK 自动识别）。文件不存在返回 false 且不报错。</summary>
    public static bool TryLoadFile(
        string path,
        string sourceName,
        bool allowSources,
        out List<PackageEntry> packages,
        out List<PackageSource> sources,
        out List<string> errors)
    {
        packages = [];
        sources = [];
        errors = [];
        try
        {
            if (!File.Exists(path)) return false;
            var text = FileSystemPlugin.DecodeWithEncoding(File.ReadAllBytes(path)).Text;
            return TryParse(text, sourceName, allowSources, out packages, out sources, out errors);
        }
        catch (Exception ex)
        {
            errors.Add($"读取失败: {ex.Message}");
            return false;
        }
    }

    // ------------------------------------------------------------------
    // 渲染
    // ------------------------------------------------------------------

    /// <summary>清单渲染（/pm list、/pm search）。</summary>
    public static string FormatList(IReadOnlyList<PackageEntry> packages, string? header = null)
    {
        if (packages.Count == 0) return header is null ? "（没有可用的包）" : $"{header}\n（没有可用的包）";

        var nameWidth = Math.Min(28, packages.Max(p => p.Name.Length) + 2);
        var typeWidth = Math.Min(14, packages.Max(p => p.TypeText.Length) + 2);

        var sb = new System.Text.StringBuilder();
        if (header is not null) sb.Append(header).Append('\n');
        foreach (var p in packages.OrderBy(p => p.Name, StringComparer.OrdinalIgnoreCase))
        {
            var ver = p.Version.Length > 0 ? p.Version : "0.0.0";
            sb.Append("  ")
              .Append(PadDisplay(p.Name, nameWidth))
              .Append(PadDisplay(p.TypeText, typeWidth))
              .Append(PadDisplay(ver, 12))
              .Append(p.Description.Length > 0 ? p.Description : "（无描述）");
            if (!string.Equals(p.Source, "内置", StringComparison.Ordinal))
                sb.Append("  [").Append(p.Source).Append(']');
            sb.Append('\n');
        }
        return sb.ToString().TrimEnd('\n');
    }

    /// <summary>详情渲染（/pm info）：必须把「会执行什么」讲清楚。</summary>
    public static string FormatDetail(PackageEntry p, bool installed, string? installedPath)
    {
        var sb = new System.Text.StringBuilder();
        sb.Append(p.Name).Append('　').Append(p.TypeText);
        if (p.Version.Length > 0) sb.Append("　v").Append(p.Version);
        if (!string.Equals(p.Source, "内置", StringComparison.Ordinal)) sb.Append("　来源 ").Append(p.Source);
        sb.Append('\n');
        if (p.Description.Length > 0) sb.Append("  ").Append(p.Description).Append('\n');
        if (p.Tags.Count > 0) sb.Append("  标签: ").Append(string.Join(", ", p.Tags)).Append('\n');

        sb.Append("  将执行: ");
        sb.Append(p.Type switch
        {
            PackageType.McpStdio => $"写入 mcp.json，连接时启动 `{p.Command} {string.Join(" ", p.Args)}`".Trim(),
            PackageType.McpHttp => $"写入 mcp.json，连接 {p.Endpoint}",
            PackageType.Skill => $"下载 {p.Url} 并解压到 Skills/{p.Name}/",
            PackageType.Plugin => $"下载 {p.Url} 并解压到插件目录（含技能/命令/子代理/钩子/MCP）",
            PackageType.Tool => $"下载 {p.Url} 并解压到 Tool/{p.Name}/（之后需 /register-tool 登记）",
            _ => "未知",
        });
        sb.Append('\n');

        if (!p.IsMcp && p.Url.Length > 0) sb.Append("  制品: ").Append(p.Url).Append('\n');
        sb.Append("  校验: ").Append(p.Sha256.Length > 0 ? "sha256 " + p.Sha256[..Math.Min(12, p.Sha256.Length)] + "…" : "未提供哈希（首次安装会记录，之后变化会告警）").Append('\n');
        sb.Append("  状态: ").Append(installed ? $"已安装（{installedPath}）" : "未安装");
        return sb.ToString();
    }

    // ------------------------------------------------------------------
    // 命令行参数
    // ------------------------------------------------------------------

    /// <summary>解析后的 /pm 参数。</summary>
    public sealed record PmArgs(
        string Action,
        IReadOnlyList<string> Positional,
        IReadOnlyDictionary<string, string?> Flags);

    private static readonly HashSet<string> ValueFlags = new(StringComparer.OrdinalIgnoreCase)
    {
        "--version", "--source", "--target",
    };

    private static readonly HashSet<string> BooleanFlags = new(StringComparer.OrdinalIgnoreCase)
    {
        "--offline", "--yes", "--json", "--all", "--force", "--remove", "--help",
    };

    /// <summary>
    /// 解析 <c>/pm</c> 后面的参数（纯函数，供离线测试）。
    /// 未知选项直接报错——不要静默忽略，否则 <c>--ofline</c> 这类笔误会让用户以为已经在离线模式。
    /// </summary>
    public static bool TryParseArgs(string? raw, out PmArgs args, out string? error)
    {
        args = new PmArgs("list", [], new Dictionary<string, string?>(StringComparer.OrdinalIgnoreCase));
        error = null;

        var tokens = SplitTokens(raw);
        var positional = new List<string>();
        var flags = new Dictionary<string, string?>(StringComparer.OrdinalIgnoreCase);

        for (var i = 0; i < tokens.Count; i++)
        {
            var token = tokens[i];
            if (!token.StartsWith("--", StringComparison.Ordinal) || token.Length == 2)
            {
                positional.Add(token);
                continue;
            }

            string key = token;
            string? value = null;
            var eq = token.IndexOf('=');
            if (eq > 0)
            {
                key = token[..eq];
                value = token[(eq + 1)..];
            }

            if (ValueFlags.Contains(key))
            {
                if (value is null)
                {
                    if (i + 1 >= tokens.Count)
                    {
                        error = $"{key} 缺少取值";
                        return false;
                    }
                    value = tokens[++i];
                }
                flags[key] = value;
                continue;
            }

            if (BooleanFlags.Contains(key))
            {
                if (value is not null)
                {
                    error = $"{key} 不接受取值";
                    return false;
                }
                flags[key] = null;
                continue;
            }

            error = $"未知选项: {key}（可用: --offline --yes --json --all --force --remove --version <v> --source <名>）";
            return false;
        }

        var action = positional.Count > 0 ? positional[0].ToLowerInvariant() : "list";
        if (positional.Count > 0) positional.RemoveAt(0);
        args = new PmArgs(action, positional, flags);
        return true;
    }

    /// <summary>按空白切分，支持双引号包裹的整段（路径常带空格）。</summary>
    public static List<string> SplitTokens(string? raw)
    {
        var tokens = new List<string>();
        var text = raw ?? "";
        var sb = new System.Text.StringBuilder();
        var inQuote = false;
        foreach (var ch in text)
        {
            if (ch == '"')
            {
                inQuote = !inQuote;
                continue;
            }
            if (!inQuote && char.IsWhiteSpace(ch))
            {
                if (sb.Length > 0) { tokens.Add(sb.ToString()); sb.Clear(); }
                continue;
            }
            sb.Append(ch);
        }
        if (sb.Length > 0) tokens.Add(sb.ToString());
        return tokens;
    }

    // ------------------------------------------------------------------
    // 小工具
    // ------------------------------------------------------------------

    /// <summary>序列化一份本地 pm.json（供 /pm source 写回时保持格式）。</summary>
    public static string SerializeLocal(IReadOnlyList<PackageSource> sources, IReadOnlyList<PackageEntry> packages)
    {
        var root = new JsonObject
        {
            ["version"] = CurrentVersion,
        };

        var srcArray = new JsonArray();
        foreach (var s in sources)
        {
            srcArray.Add(new JsonObject
            {
                ["name"] = s.Name,
                ["url"] = s.Url,
                ["description"] = s.Description,
            });
        }
        root["sources"] = srcArray;

        var pkgArray = new JsonArray();
        foreach (var p in packages)
        {
            var o = new JsonObject
            {
                ["name"] = p.Name,
                ["type"] = TypeKey(p.Type),
                ["version"] = p.Version,
                ["description"] = p.Description,
            };
            if (p.Source.Length > 0) o["source"] = p.Source;
            if (p.Url.Length > 0) o["url"] = p.Url;
            if (p.Sha256.Length > 0) o["sha256"] = p.Sha256;
            if (p.Tags.Count > 0) o["tags"] = new JsonArray(p.Tags.Select(t => (JsonNode)JsonValue.Create(t)!).ToArray());
            if (p.Command is not null) o["command"] = p.Command;
            if (p.Args.Count > 0) o["args"] = new JsonArray(p.Args.Select(a => (JsonNode)JsonValue.Create(a)!).ToArray());
            if (p.Endpoint is not null) o["endpoint"] = p.Endpoint;
            if (p.Headers.Count > 0)
            {
                var h = new JsonObject();
                foreach (var (k, v) in p.Headers) h[k] = v;
                o["headers"] = h;
            }
            if (p.FileName is not null) o["file"] = p.FileName;
            pkgArray.Add(o);
        }
        root["packages"] = pkgArray;

        return root.ToJsonString(WriteOptions);
    }

    /// <summary>写回本地 pm.json（UTF-8 无 BOM）。</summary>
    public static bool SaveLocal(string path, IReadOnlyList<PackageSource> sources, IReadOnlyList<PackageEntry> packages, out string? error)
    {
        error = null;
        try
        {
            var dir = Path.GetDirectoryName(path);
            if (!string.IsNullOrEmpty(dir)) Directory.CreateDirectory(dir);
            File.WriteAllText(path, SerializeLocal(sources, packages), new System.Text.UTF8Encoding(false));
            return true;
        }
        catch (Exception ex)
        {
            error = $"写入失败: {ex.Message}";
            return false;
        }
    }

    /// <summary>类型的存储/展示短键。</summary>
    public static string TypeKey(PackageType type) => type switch
    {
        PackageType.Skill => "skill",
        PackageType.Plugin => "plugin",
        PackageType.Tool => "tool",
        PackageType.McpStdio => "mcp-stdio",
        PackageType.McpHttp => "mcp-http",
        _ => "skill",
    };

    private static bool IsHex(char c) => c is >= '0' and <= '9' or >= 'a' and <= 'f';

    private static string Str(JsonObject o, string key)
    {
        var node = o[key];
        if (node is null) return "";
        try { return node.GetValue<string>() ?? ""; }
        catch { return node.ToString(); }
    }

    private static string NonEmpty(string value, string fallback) => string.IsNullOrWhiteSpace(value) ? fallback : value.Trim();

    private static string? NullIfBlank(string value) => string.IsNullOrWhiteSpace(value) ? null : value.Trim();

    private static List<string> StringList(JsonNode? node)
    {
        var result = new List<string>();
        switch (node)
        {
            case JsonArray array:
                foreach (var item in array)
                {
                    var text = item?.ToString()?.Trim();
                    if (!string.IsNullOrEmpty(text)) result.Add(text);
                }
                break;
            case JsonValue value:
                var single = value.ToString();
                if (!string.IsNullOrWhiteSpace(single))
                {
                    result.AddRange(single.Split([',', ';'], StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries));
                }
                break;
        }
        return result;
    }

    private static Dictionary<string, string> StringMap(JsonNode? node)
    {
        var result = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        if (node is not JsonObject obj) return result;
        foreach (var (key, value) in obj)
        {
            if (string.IsNullOrWhiteSpace(key)) continue;
            result[key] = value?.ToString() ?? "";
        }
        return result;
    }

    /// <summary>按**显示宽度**（CJK 记 2 列）右补空格，中英混排才不会错位。</summary>
    private static string PadDisplay(string text, int width)
    {
        var w = DisplayWidth(text);
        return w >= width ? text + " " : text + new string(' ', width - w);
    }

    private static int DisplayWidth(string text)
    {
        var width = 0;
        foreach (var ch in text) width += IsWide(ch) ? 2 : 1;
        return width;
    }

    private static bool IsWide(char ch) =>
        ch is >= '\u1100' and <= '\u115F'
            or >= '\u2E80' and <= '\uA4CF'
            or >= '\uAC00' and <= '\uD7A3'
            or >= '\uF900' and <= '\uFAFF'
            or >= '\uFE30' and <= '\uFE6F'
            or >= '\uFF00' and <= '\uFF60'
            or >= '\uFFE0' and <= '\uFFE6';
}
