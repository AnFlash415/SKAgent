using System.Security.Cryptography;
using System.Text;
using System.Text.Encodings.Web;
using System.Text.Json;
using System.Text.Json.Nodes;

namespace SKAgent.Core;

/// <summary>
/// <c>components.lock</c> 的一条记录：这个组件**从哪来、是什么版本、内容是什么**。
/// <para>
/// 没有这份账本，<c>pm install</c> 只是一个「装完不知道装了什么」的下载器——
/// 下次想复现、想升级、想确认线上包有没有被换掉，都无从下手。
/// 所以它排在 <c>pm.json</c> 之前做，是后面一切的地基。
/// </para>
/// </summary>
public sealed record LockEntry(
    string Name,
    string Type,
    string Version,
    string Source,
    string Url,
    string Sha256,
    string Path,
    string InstalledAt)
{
    /// <summary>带来源的完整引用。</summary>
    public string Ref => string.IsNullOrWhiteSpace(Source) ? Name : $"{Name}@{Source}";
}

/// <summary>
/// <c>components.lock</c> 读写与内容哈希。
/// <para>
/// 与 <see cref="PluginStore"/> 同一套风格：容错读取（坏行跳过）、UTF-8 无 BOM 缩进写回、
/// 按「名字 + 类型」去重。文件默认落在项目层 <c>.skagent/components.lock</c>——它是应该进版本库的，
/// 不像会话/权限那样属于本机私有数据。
/// </para>
/// </summary>
public static class ComponentLock
{
    public const int CurrentVersion = 1;

    /// <summary>默认文件名（放在 <c>&lt;WorkingRoot&gt;/.skagent/</c> 下）。</summary>
    public const string FileName = "components.lock";

    private static readonly JsonSerializerOptions WriteOptions = new()
    {
        WriteIndented = true,
        Encoder = JavaScriptEncoder.UnsafeRelaxedJsonEscaping,
    };

    /// <summary>读取锁文件；不存在/损坏/字段异常一律退化为空清单，绝不抛异常。</summary>
    public static List<LockEntry> Load(string path)
    {
        var result = new List<LockEntry>();
        try
        {
            if (!File.Exists(path)) return result;
            var text = Plugins.FileSystemPlugin.DecodeWithEncoding(File.ReadAllBytes(path)).Text;
            var root = JsonNode.Parse(text);
            var array = root switch
            {
                JsonArray a => a,
                JsonObject o when o["components"] is JsonArray inner => inner,
                _ => null,
            };
            if (array is null) return result;

            var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            foreach (var node in array)
            {
                if (node is not JsonObject o) continue;
                var name = Str(o, "name").Trim();
                var type = Str(o, "type").Trim();
                if (string.IsNullOrWhiteSpace(name)) continue;
                if (!seen.Add(type + "\u0000" + name)) continue;
                result.Add(new LockEntry(
                    Name: name,
                    Type: type,
                    Version: Str(o, "version").Trim(),
                    Source: Str(o, "source").Trim(),
                    Url: Str(o, "url").Trim(),
                    Sha256: Str(o, "sha256").Trim(),
                    Path: Str(o, "path").Trim(),
                    InstalledAt: Str(o, "installedAt").Trim()));
            }
        }
        catch
        {
            // 坏文件退化为空：锁文件损坏不该影响启动或安装
        }
        return result;
    }

    /// <summary>写回锁文件（UTF-8 无 BOM、缩进、中文不转义）。</summary>
    public static bool Save(string path, IReadOnlyList<LockEntry> entries, out string? error)
    {
        error = null;
        try
        {
            var dir = Path.GetDirectoryName(path);
            if (!string.IsNullOrEmpty(dir)) Directory.CreateDirectory(dir);

            var array = new JsonArray();
            foreach (var e in entries.OrderBy(e => e.Type, StringComparer.Ordinal).ThenBy(e => e.Name, StringComparer.OrdinalIgnoreCase))
            {
                array.Add((JsonNode)new JsonObject
                {
                    ["name"] = e.Name,
                    ["type"] = e.Type,
                    ["version"] = e.Version,
                    ["source"] = e.Source,
                    ["url"] = e.Url,
                    ["sha256"] = e.Sha256,
                    ["path"] = e.Path,
                    ["installedAt"] = e.InstalledAt,
                });
            }

            var root = new JsonObject
            {
                ["version"] = CurrentVersion,
                ["components"] = array,
            };
            AtomicFile.WriteAllText(path, root.ToJsonString(WriteOptions), new UTF8Encoding(false));
            return true;
        }
        catch (Exception ex)
        {
            error = $"写入锁文件失败: {ex.Message}";
            return false;
        }
    }

    /// <summary>按名字 + 类型查找（类型为空表示不限定）。</summary>
    public static LockEntry? Find(IReadOnlyList<LockEntry> entries, string name, string? type = null)
    {
        if (string.IsNullOrWhiteSpace(name)) return null;
        foreach (var e in entries)
        {
            if (!string.Equals(e.Name, name.Trim(), StringComparison.OrdinalIgnoreCase)) continue;
            if (!string.IsNullOrWhiteSpace(type) && !string.Equals(e.Type, type.Trim(), StringComparison.OrdinalIgnoreCase)) continue;
            return e;
        }
        return null;
    }

    /// <summary>同名同类型覆盖，其余保持原顺序（安装/重装都走它）。</summary>
    public static List<LockEntry> Upsert(IReadOnlyList<LockEntry> entries, LockEntry entry)
    {
        var result = entries.Where(e => !(string.Equals(e.Name, entry.Name, StringComparison.OrdinalIgnoreCase)
                                         && string.Equals(e.Type, entry.Type, StringComparison.OrdinalIgnoreCase))).ToList();
        result.Add(entry);
        return result;
    }

    /// <summary>移除某条记录。</summary>
    public static List<LockEntry> Remove(IReadOnlyList<LockEntry> entries, string name, string? type = null)
        => entries.Where(e => !(string.Equals(e.Name, name, StringComparison.OrdinalIgnoreCase)
                                && (string.IsNullOrWhiteSpace(type) || string.Equals(e.Type, type, StringComparison.OrdinalIgnoreCase)))).ToList();

    // ------------------------------------------------------------------
    // 内容哈希
    // ------------------------------------------------------------------

    /// <summary>单文件 SHA-256（小写十六进制）。读不了返回空串。</summary>
    public static string ComputeFileHash(string path)
    {
        try
        {
            using var stream = File.OpenRead(path);
            return Convert.ToHexString(SHA256.HashData(stream)).ToLowerInvariant();
        }
        catch
        {
            return "";
        }
    }

    /// <summary>
    /// 目录内容哈希：按相对路径排序后，把「相对路径 + 长度 + 内容」依次喂给 SHA-256。
    /// 排序是必须的——文件系统枚举顺序不稳定，不排序会让同一份内容算出不同的哈希。
    /// </summary>
    public static string ComputeDirectoryHash(string path)
    {
        try
        {
            if (!Directory.Exists(path)) return "";
            var files = Directory.EnumerateFiles(path, "*", SearchOption.AllDirectories)
                .Select(f => (Full: f, Rel: Path.GetRelativePath(path, f).Replace('\\', '/')))
                .OrderBy(x => x.Rel, StringComparer.Ordinal)
                .ToList();

            using var hash = IncrementalHash.CreateHash(HashAlgorithmName.SHA256);
            var buffer = new byte[81920];
            foreach (var (full, rel) in files)
            {
                var relBytes = Encoding.UTF8.GetBytes(rel);
                hash.AppendData(BitConverter.GetBytes(relBytes.Length));
                hash.AppendData(relBytes);

                using var stream = File.OpenRead(full);
                hash.AppendData(BitConverter.GetBytes(stream.Length));
                int read;
                while ((read = stream.Read(buffer, 0, buffer.Length)) > 0)
                    hash.AppendData(buffer, 0, read);
            }
            return Convert.ToHexString(hash.GetHashAndReset()).ToLowerInvariant();
        }
        catch
        {
            return "";
        }
    }

    /// <summary>路径是目录就按目录算，否则按文件算。</summary>
    public static string ComputePathHash(string path)
        => Directory.Exists(path) ? ComputeDirectoryHash(path) : ComputeFileHash(path);

    // ------------------------------------------------------------------
    // 展示
    // ------------------------------------------------------------------

    /// <summary>
    /// 锁文件清单（/pm lock list）。**每行自带状态槽**，调用方原样 WriteLine 即可：
    /// 分类标题 <c>* </c>、组件 <c>  - </c>、安装时间作为组件行的续行（4 列）。
    ///
    /// 旧版返回的是「分类裸文本 / 2 空格组件 / 6 空格安装于」，调用方再对每行 TrimStart
    /// 统一套明细槽——三级层级被压平成一级，分类标题和组件长得一模一样，分不清谁属于谁。
    /// </summary>
    public static string FormatList(IReadOnlyList<LockEntry> entries)
    {
        if (entries.Count == 0) return "锁文件为空（还没有通过 pm install 安装过组件）。";

        var sb = new StringBuilder();
        foreach (var group in entries.GroupBy(e => e.Type, StringComparer.OrdinalIgnoreCase)
                                     .OrderBy(g => g.Key, StringComparer.OrdinalIgnoreCase))
        {
            var items = group.OrderBy(e => e.Name, StringComparer.OrdinalIgnoreCase).ToList();
            var title = group.Key switch
            {
                "skill" => "技能",
                "plugin" => "插件",
                "tool" => "外部工具",
                "mcp-stdio" or "mcp-http" => "MCP",
                _ => group.Key,
            };
            sb.Append(CommandOutput.Head($"{title}（{items.Count} 个）")).Append('\n');

            foreach (var e in items)
            {
                sb.Append("  - ").Append(e.Name);
                if (e.Version.Length > 0) sb.Append(' ').Append(e.Version);
                if (e.Source.Length > 0) sb.Append("  [").Append(e.Source).Append(']');
                if (e.Sha256.Length > 0) sb.Append("  ").Append(e.Sha256[..Math.Min(12, e.Sha256.Length)]).Append('…');
                sb.Append('\n');
                if (e.InstalledAt.Length > 0)
                    sb.Append(CommandOutput.Detail($"  安装于：{e.InstalledAt}")).Append('\n');
            }
        }
        return sb.ToString().TrimEnd('\n');
    }

    private static string Str(JsonObject o, string key)
    {
        var node = o[key];
        if (node is null) return "";
        try { return node.GetValue<string>() ?? ""; }
        catch { return node.ToString(); }
    }
}
