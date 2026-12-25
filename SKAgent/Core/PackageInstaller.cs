using System.IO.Compression;
using System.Security.Cryptography;
using System.Text;
using System.Text.Encodings.Web;
using System.Text.Json;
using System.Text.Json.Nodes;
using SKAgent.Plugins;

namespace SKAgent.Core;

/// <summary>
/// 安装落地所需的目录集合。命令层负责把配置解析成绝对路径，
/// 安装器只管「往里放」，不再到处猜位置（猜错一次就是往项目源码树里扔垃圾）。
/// </summary>
public sealed record InstallPaths(
    string WorkingRoot,
    string SkillsRoot,
    string PluginsRoot,
    string PluginsStorePath,
    string ToolsRoot,
    string McpRegistryRoot,
    string LockPath);

/// <summary>安装计划的一步（动作 + 细节），拼成「将执行」文本。</summary>
public sealed record InstallStep(string Action, string Detail);

/// <summary>
/// 一条安装计划：**动手之前**先把要做什么摆给用户看。
/// <para>
/// 安装会往项目里写文件、往 mcp.json 里加一行、往 plugins.json 里登记，
/// 这些动作的后果都超过一次工具调用——所以必须先展示、再确认，不能静默执行。
/// </para>
/// </summary>
public sealed record InstallPlan(
    PackageEntry Package,
    string Target,
    bool NeedsDownload,
    IReadOnlyList<InstallStep> Steps,
    IReadOnlyList<string> Warnings)
{
    public string Format()
    {
        var sb = new StringBuilder();
        sb.Append("将执行：安装 ").Append(Package.Name)
          .Append("（").Append(PackageManifest.TypeText(Package.Type)).Append('）');
        if (Package.Version.Length > 0) sb.Append(' ').Append(Package.Version);
        if (Package.Source.Length > 0) sb.Append("  来源: ").Append(Package.Source);
        sb.Append('\n');

        foreach (var step in Steps)
            sb.Append("  · ").Append(step.Action);
        return sb.ToString();
    }
}

/// <summary>安装结果。<see cref="Ok"/> 为假时 <see cref="Message"/> 是可读原因。</summary>
public sealed record InstallResult(bool Ok, string Message, LockEntry? Lock, IReadOnlyList<string> Warnings)
{
    public static InstallResult Fail(string message) => new(false, message, null, []);
}

/// <summary>
/// 包安装：解析 → 计划 → 校验 → 落地 → 记账。
/// <para>
/// 三类制品（技能 / 插件 / 外部工具）走同一条路径：下载字节 → SHA-256 校验 →
/// 解压到同盘的暂存目录 → 检查内容形状 → 整体移入目标目录 → 写 <c>components.lock</c>。
/// 暂存目录**必须与目标同盘**，否则 <see cref="Directory.Move"/> 会退化成逐文件复制，
/// 中途失败就会留下半个装好的组件。MCP 两类完全不下载，只往 <c>mcp.json</c> 写一行。
/// </para>
/// </summary>
public static class PackageInstaller
{
    /// <summary>压缩包单项解压上限（防 zip 炸弹写满磁盘）。</summary>
    public const long MaxEntryBytes = 64L * 1024 * 1024;

    /// <summary>压缩包解压后总上限。</summary>
    public const long MaxTotalBytes = 512L * 1024 * 1024;

    private static readonly JsonSerializerOptions WriteOptions = new()
    {
        WriteIndented = true,
        Encoder = JavaScriptEncoder.UnsafeRelaxedJsonEscaping,
    };

    // ------------------------------------------------------------------
    // 解析
    // ------------------------------------------------------------------

    /// <summary>
    /// 从目录里挑出唯一的包。
    /// <para>
    /// **同名不同源绝不替用户猜**——两个来源提供了同名包，它们的 url / 哈希可能完全不同，
    /// 随便挑一个就是「遮蔽」事故。这里明确要求用 <c>名字@来源</c> 或 <c>--source</c> 指定。
    /// </para>
    /// </summary>
    public static bool TryResolve(Catalog catalog, string name, string? source, out PackageEntry package, out string error)
    {
        package = null!;
        error = "";

        var wanted = (name ?? "").Trim();
        if (wanted.Length == 0)
        {
            error = "包名为空。用法: /pm install <名字>[@来源]";
            return false;
        }

        // 支持 name@source 内联写法
        var wantedSource = (source ?? "").Trim();
        var at = wanted.LastIndexOf('@');
        if (at > 0 && at < wanted.Length - 1)
        {
            wantedSource = wanted[(at + 1)..].Trim();
            wanted = wanted[..at].Trim();
        }

        var matches = catalog.Packages
            .Where(p => string.Equals(p.Name, wanted, StringComparison.OrdinalIgnoreCase))
            .Where(p => wantedSource.Length == 0 || string.Equals(p.Source, wantedSource, StringComparison.OrdinalIgnoreCase))
            .ToList();

        if (matches.Count == 1)
        {
            package = matches[0];
            return true;
        }

        if (matches.Count == 0)
        {
            var hints = catalog.Packages
                .Where(p => p.Name.Contains(wanted, StringComparison.OrdinalIgnoreCase))
                .Select(p => p.Ref)
                .Distinct(StringComparer.OrdinalIgnoreCase)
                .Take(8)
                .ToList();
            error = wantedSource.Length == 0
                ? $"没有找到包: {wanted}（目录里共 {catalog.Packages.Count} 个包）"
                : $"没有找到包: {wanted}@{wantedSource}";
            if (hints.Count > 0) error += "\n相近的包: " + string.Join("、", hints);
            error += "\n可先用 /pm search <关键词> 查看可用包。";
            return false;
        }

        var refs = matches.Select(p => p.Ref).Distinct(StringComparer.OrdinalIgnoreCase).ToList();
        error = $"包名有歧义: {wanted} 在 {matches.Count} 个来源里都存在 → {string.Join("、", refs)}" +
                "\n不同来源的包内容可能完全不同，请用 /pm install " + refs[0] + " 指定来源。";
        return false;
    }

    // ------------------------------------------------------------------
    // 计划
    // ------------------------------------------------------------------

    /// <summary>生成安装计划（纯逻辑，不做任何 IO）。</summary>
    public static InstallPlan BuildPlan(PackageEntry pkg, InstallPaths paths)
    {
        var steps = new List<InstallStep>();
        var warnings = new List<string>();

        if (!PackageManifest.RequiresUrl(pkg.Type))
        {
            var mcpPath = Path.Combine(paths.McpRegistryRoot, McpRegistryPlugin.RegistryFile);
            steps.Add(new InstallStep("不下载任何文件", "MCP 服务器由本机命令或远程端点提供，安装 = 写一条登记"));
            steps.Add(new InstallStep("写入 " + Rel(paths, mcpPath), DescribeMcp(pkg)));
            steps.Add(new InstallStep("记账 " + Rel(paths, paths.LockPath), "记下来源与版本，便于日后核对"));

            if (pkg.Type == PackageType.McpStdio && string.IsNullOrWhiteSpace(pkg.Command))
                warnings.Add("缺少 command 字段，这样的 stdio 服务器连不上；安装会失败。");
            if (pkg.Type == PackageType.McpHttp && string.IsNullOrWhiteSpace(pkg.Endpoint))
                warnings.Add("缺少 endpoint 字段，这样的 http 服务器连不上；安装会失败。");
            if (!string.IsNullOrWhiteSpace(pkg.Url))
                warnings.Add("该条目带了 url，但 MCP 类型不需要制品地址，url 会被忽略。");

            return new InstallPlan(pkg, mcpPath, false, steps, warnings);
        }

        var target = TargetPath(pkg, paths);
        steps.Add(new InstallStep(string.IsNullOrWhiteSpace(pkg.Url) ? "下载" : "下载 " + pkg.Url, "限制 128MB，超时即中止"));
        steps.Add(pkg.Sha256.Length > 0
            ? new InstallStep("校验 SHA-256", pkg.Sha256[..Math.Min(12, pkg.Sha256.Length)] + "…（不匹配则拒绝安装）")
            : new InstallStep("跳过内容校验", "清单没提供 sha256，本次按「首次信任」处理并记录实际哈希"));

        steps.Add(new InstallStep("解压到 " + Rel(paths, target), "先解压到同盘暂存目录，校验通过后整体移入"));
        steps.Add(pkg.Type switch
        {
            PackageType.Skill => new InstallStep("检查内容", "必须含 SKILL.md，否则不是合法的技能包"),
            PackageType.Plugin => new InstallStep("检查内容", "必须含 .claude-plugin/plugin.json，否则不是合法的插件包"),
            _ => new InstallStep("检查内容", "解压结果不能为空目录"),
        });

        if (pkg.Type == PackageType.Plugin)
            steps.Add(new InstallStep("登记 " + Rel(paths, paths.PluginsStorePath), "写入插件清单并启用"));
        if (pkg.Type == PackageType.Tool)
            steps.Add(new InstallStep("提示后续操作", "外部工具需要在会话内执行 /register-tool 登记后才能 run_tool"));
        steps.Add(new InstallStep("记账 " + Rel(paths, paths.LockPath), "记下名字、类型、版本、来源、url、内容哈希"));

        if (Directory.Exists(target))
            warnings.Add("目标目录已存在: " + Rel(paths, target) + "（需要 --force 才会覆盖）");
        if (pkg.Sha256.Length == 0)
            warnings.Add("清单没有 sha256 —— 无法证明拿到的内容就是作者发布的那份。");

        return new InstallPlan(pkg, target, true, steps, warnings);
    }

    /// <summary>制品类型对应的落地目录。</summary>
    public static string TargetPath(PackageEntry pkg, InstallPaths paths) => pkg.Type switch
    {
        PackageType.Skill => Path.Combine(paths.SkillsRoot, pkg.Name),
        PackageType.Plugin => Path.Combine(paths.PluginsRoot, pkg.Name),
        PackageType.Tool => Path.Combine(paths.ToolsRoot, pkg.Name),
        _ => Path.Combine(paths.McpRegistryRoot, McpRegistryPlugin.RegistryFile),
    };

    private static string DescribeMcp(PackageEntry pkg) => pkg.Type switch
    {
        PackageType.McpStdio => $"stdio: {pkg.Command}{(pkg.Args.Count > 0 ? " " + string.Join(' ', pkg.Args) : "")}",
        _ => "http: " + pkg.Endpoint,
    };

    // ------------------------------------------------------------------
    // 哈希
    // ------------------------------------------------------------------

    /// <summary>SHA-256（小写十六进制）。</summary>
    public static string Hash(byte[] bytes) => Convert.ToHexString(SHA256.HashData(bytes)).ToLowerInvariant();

    // ------------------------------------------------------------------
    // 安装
    // ------------------------------------------------------------------

    /// <summary>
    /// 执行安装。<paramref name="bytes"/> 对 MCP 类型忽略（不需要制品）。
    /// 任何失败都返回可读原因，**不抛异常**——安装失败不该把命令行打崩。
    /// </summary>
    public static InstallResult Install(
        PackageEntry pkg, byte[]? bytes, InstallPaths paths, bool force, string installedAt)
    {
        try
        {
            var result = PackageManifest.RequiresUrl(pkg.Type)
                ? InstallArchive(pkg, bytes, paths, force, installedAt)
                : InstallMcp(pkg, paths, installedAt);

            // 记账必须真正落盘：components.lock 是「装了什么、从哪来、内容哈希」的唯一凭据。
            // 早先只是把 LockEntry 放进返回值，调用方据此打印「已记账」，磁盘上却一个字节都没有——
            // 装完再 /pm lock 只会说「为空或不存在」。
            if (result.Ok && result.Lock is not null)
            {
                if (SaveLock(paths, result.Lock, out var lockError))
                    return result;

                var warnings = new List<string>(result.Warnings)
                {
                    $"记账失败（{lockError}）：组件已落地，但 components.lock 没有更新。",
                };
                // Lock 置空让调用方不再打印「已记账」，免得和上面的告警自相矛盾。
                return result with { Lock = null, Warnings = warnings };
            }
            return result;
        }
        catch (Exception ex)
        {
            return InstallResult.Fail($"安装失败: {ex.Message}");
        }
    }

    private static InstallResult InstallArchive(
        PackageEntry pkg, byte[]? bytes, InstallPaths paths, bool force, string installedAt)
    {
        if (bytes is null || bytes.Length == 0)
            return InstallResult.Fail("没有拿到制品内容（下载结果为空）。");

        var hash = Hash(bytes);
        if (pkg.Sha256.Length > 0 &&
            !string.Equals(hash, pkg.Sha256.Trim(), StringComparison.OrdinalIgnoreCase))
        {
            return InstallResult.Fail(
                "内容校验失败，已拒绝安装。\n" +
                $"  清单 sha256: {pkg.Sha256}\n" +
                $"  实际 sha256: {hash}\n" +
                "包可能已被替换或清单写错；确认无误后再更新清单里的 sha256。");
        }

        var target = TargetPath(pkg, paths);
        if (Directory.Exists(target) && !force)
            return InstallResult.Fail($"目标目录已存在: {Rel(paths, target)}（确认要覆盖请加 --force）");
        if (File.Exists(target))
            return InstallResult.Fail($"目标路径是一个文件，无法作为目录安装: {Rel(paths, target)}");

        var parent = Path.GetDirectoryName(target) ?? paths.WorkingRoot;
        Directory.CreateDirectory(parent);

        // 暂存目录放在目标同级：同盘才能用 Directory.Move 原子改名
        var staging = Path.Combine(parent, "." + pkg.Name + ".pm-" + Guid.NewGuid().ToString("N")[..8]);
        var payload = staging;

        try
        {
            if (!TryExtract(bytes, staging, out var files, out var extractError))
                return InstallResult.Fail(extractError ?? "解压失败。");

            payload = FindPayloadRoot(staging);

            var shapeError = ValidateShape(pkg, payload);
            if (shapeError is not null)
                return InstallResult.Fail(shapeError);

            var warnings = new List<string>();
            if (Directory.Exists(target))
            {
                Directory.Delete(target, true);
                warnings.Add($"已覆盖原有目录: {Rel(paths, target)}");
            }
            Directory.Move(payload, target);
            if (!string.Equals(payload, staging, StringComparison.OrdinalIgnoreCase) && Directory.Exists(staging))
                TryDeleteDir(staging);

            if (pkg.Type == PackageType.Plugin)
            {
                var entries = PluginStore.Load(paths.PluginsStorePath);
                if (!PluginStore.Add(entries, target, paths.WorkingRoot, "pm", out var addError))
                {
                    // 文件已落地但登记失败：明确说明，别让人以为装好了
                    return new InstallResult(false,
                        $"插件文件已解压到 {Rel(paths, target)}，但登记失败: {addError}\n" +
                        "可用 /plugin add 手动登记该目录。", null, warnings);
                }
                if (!PluginStore.Save(paths.PluginsStorePath, entries, out var saveError))
                {
                    return new InstallResult(false,
                        $"插件文件已解压到 {Rel(paths, target)}，但写入插件清单失败: {saveError}", null, warnings);
                }
            }

            var lockEntry = new LockEntry(
                Name: pkg.Name,
                Type: PackageManifest.TypeKey(pkg.Type),
                Version: pkg.Version,
                Source: pkg.Source,
                Url: pkg.Url,
                Sha256: hash,
                Path: Rel(paths, target),
                InstalledAt: installedAt);

            var message = pkg.Type switch
            {
                PackageType.Skill => $"已安装技能 {pkg.Name} → {Rel(paths, target)}",
                PackageType.Plugin => $"已安装插件 {pkg.Name} → {Rel(paths, target)}（已登记并启用）",
                PackageType.Tool => $"已安装外部工具 {pkg.Name} → {Rel(paths, target)}\n" +
                                    "下一步：在会话内执行 /register-tool（或让我帮你登记），登记后才能用 run_tool 调用。",
                _ => $"已安装 {pkg.Name} → {Rel(paths, target)}",
            };

            return new InstallResult(true, message, lockEntry, warnings);
        }
        finally
        {
            if (Directory.Exists(staging)) TryDeleteDir(staging);
        }
    }

    private static InstallResult InstallMcp(PackageEntry pkg, InstallPaths paths, string installedAt)
    {
        if (pkg.Type == PackageType.McpStdio && string.IsNullOrWhiteSpace(pkg.Command))
            return InstallResult.Fail("mcp-stdio 包缺少 command 字段，装上也连不上。");
        if (pkg.Type == PackageType.McpHttp && string.IsNullOrWhiteSpace(pkg.Endpoint))
            return InstallResult.Fail("mcp-http 包缺少 endpoint 字段，装上也连不上。");

        var path = Path.Combine(paths.McpRegistryRoot, McpRegistryPlugin.RegistryFile);
        if (!TryWriteMcpEntry(path, pkg, out var error))
            return InstallResult.Fail(error);

        var lockEntry = new LockEntry(
            Name: pkg.Name,
            Type: PackageManifest.TypeKey(pkg.Type),
            Version: pkg.Version,
            Source: pkg.Source,
            Url: pkg.Url,
            Sha256: "",
            Path: Rel(paths, path),
            InstalledAt: installedAt);

        return new InstallResult(true,
            $"已登记 MCP 服务器 {pkg.Name} → {Rel(paths, path)}（重启会话或 /mcp 后生效）",
            lockEntry, []);
    }

    // ------------------------------------------------------------------
    // 解压
    // ------------------------------------------------------------------

    /// <summary>
    /// 解压到 <paramref name="targetDir"/>。逐项校验落点（防 zip-slip）与体积上限。
    /// </summary>
    public static bool TryExtract(byte[] zipBytes, string targetDir, out List<string> files, out string? error)
    {
        files = [];
        error = null;

        ZipArchive archive;
        try
        {
            archive = new ZipArchive(new MemoryStream(zipBytes), ZipArchiveMode.Read);
        }
        catch (Exception ex)
        {
            error = $"文件不是有效的 zip 压缩包: {ex.Message}";
            return false;
        }

        using (archive)
        {
            var root = Path.GetFullPath(targetDir);
            var rootWithSep = root.EndsWith(Path.DirectorySeparatorChar)
                ? root
                : root + Path.DirectorySeparatorChar;
            long total = 0;

            foreach (var entry in archive.Entries)
            {
                if (string.IsNullOrEmpty(entry.Name)) continue; // 目录项

                if (entry.Length < 0 || entry.Length > MaxEntryBytes)
                {
                    error = $"压缩包内单个文件过大: {entry.FullName}（{entry.Length} 字节，上限 {MaxEntryBytes}）";
                    return false;
                }
                total += entry.Length;
                if (total > MaxTotalBytes)
                {
                    error = $"压缩包解压后超过上限 {MaxTotalBytes} 字节，已中止。";
                    return false;
                }

                var relative = entry.FullName.Replace('\\', '/');
                var dest = Path.GetFullPath(Path.Combine(root, relative));
                if (!dest.StartsWith(rootWithSep, StringComparison.OrdinalIgnoreCase))
                {
                    error = $"压缩包内含越界路径，已中止: {entry.FullName}";
                    return false;
                }

                try
                {
                    var dir = Path.GetDirectoryName(dest);
                    if (!string.IsNullOrEmpty(dir)) Directory.CreateDirectory(dir);
                    entry.ExtractToFile(dest, overwrite: true);
                    files.Add(relative);
                }
                catch (Exception ex)
                {
                    error = $"解压失败: {entry.FullName}（{ex.Message}）";
                    return false;
                }
            }
        }

        if (files.Count == 0)
        {
            error = "压缩包里没有任何文件。";
            return false;
        }
        return true;
    }

    /// <summary>
    /// 压缩包常见的「多套了一层目录」：若根下只有一个子目录、没有散落文件，
    /// 就把那个子目录当作负载根。否则用暂存目录本身。
    /// </summary>
    public static string FindPayloadRoot(string stagingDir)
    {
        try
        {
            var files = Directory.GetFiles(stagingDir);
            var dirs = Directory.GetDirectories(stagingDir);
            if (files.Length == 0 && dirs.Length == 1)
                return dirs[0];
        }
        catch
        {
            // 读不了就用原目录，后续校验会给出可读失败
        }
        return stagingDir;
    }

    private static string? ValidateShape(PackageEntry pkg, string payloadRoot)
    {
        if (!Directory.Exists(payloadRoot)) return "解压结果不是目录。";

        switch (pkg.Type)
        {
            case PackageType.Skill:
                if (!File.Exists(Path.Combine(payloadRoot, "SKILL.md")))
                    return "压缩包里没有 SKILL.md，不是合法的技能包（技能目录必须有 SKILL.md 才会被加载）。";
                break;
            case PackageType.Plugin:
                if (!File.Exists(Path.Combine(payloadRoot, ".claude-plugin", "plugin.json")))
                    return "压缩包里没有 .claude-plugin/plugin.json，不是合法的插件包。";
                break;
        }

        try
        {
            if (!Directory.EnumerateFiles(payloadRoot, "*", SearchOption.AllDirectories).Any())
                return "解压结果是空目录。";
        }
        catch (Exception ex)
        {
            return $"解压结果无法读取: {ex.Message}";
        }
        return null;
    }

    private static void TryDeleteDir(string dir)
    {
        try { Directory.Delete(dir, true); } catch { /* 清不掉就留给临时目录清理 */ }
    }

    // ------------------------------------------------------------------
    // mcp.json
    // ------------------------------------------------------------------

    /// <summary>把包写成 <c>mcp.json</c> 里的一条服务器登记（同名覆盖）。</summary>
    public static bool TryWriteMcpEntry(string path, PackageEntry pkg, out string error)
    {
        error = "";
        try
        {
            var dir = Path.GetDirectoryName(path);
            if (!string.IsNullOrEmpty(dir)) Directory.CreateDirectory(dir);

            JsonObject root;
            if (File.Exists(path))
            {
                try
                {
                    var text = Plugins.FileSystemPlugin.DecodeWithEncoding(File.ReadAllBytes(path)).Text;
                    root = JsonNode.Parse(text) as JsonObject ?? new JsonObject();
                }
                catch (Exception ex)
                {
                    error = $"现有 mcp.json 无法解析，拒绝覆盖（{ex.Message}）：{path}";
                    return false;
                }
            }
            else
            {
                root = new JsonObject { ["version"] = 1 };
            }

            if (root["servers"] is not JsonArray servers)
            {
                servers = new JsonArray();
                root["servers"] = servers;
            }

            for (var i = servers.Count - 1; i >= 0; i--)
            {
                if (servers[i] is JsonObject o &&
                    string.Equals((o["name"] as JsonValue)?.GetValue<string>(), pkg.Name, StringComparison.OrdinalIgnoreCase))
                {
                    servers.RemoveAt(i);
                }
            }

            var entry = new JsonObject
            {
                ["name"] = pkg.Name,
                ["transport"] = pkg.Type == PackageType.McpStdio ? "stdio" : "http",
            };
            if (!string.IsNullOrWhiteSpace(pkg.Command)) entry["command"] = pkg.Command;
            if (pkg.Args.Count > 0)
                entry["arguments"] = new JsonArray(pkg.Args.Select(a => (JsonNode)JsonValue.Create(a)!).ToArray());
            if (!string.IsNullOrWhiteSpace(pkg.Endpoint)) entry["endpoint"] = pkg.Endpoint;
            if (pkg.Headers.Count > 0)
            {
                var headers = new JsonObject();
                foreach (var (k, v) in pkg.Headers) headers[k] = v;
                entry["headers"] = headers;
            }
            servers.Add((JsonNode)entry);

            AtomicFile.WriteAllText(path, root.ToJsonString(WriteOptions), new UTF8Encoding(false));
            return true;
        }
        catch (Exception ex)
        {
            error = $"写入 mcp.json 失败: {ex.Message}";
            return false;
        }
    }

    // ------------------------------------------------------------------
    // 记账
    // ------------------------------------------------------------------

    /// <summary>把安装结果写进 components.lock（同名同类型覆盖）。</summary>
    public static bool SaveLock(InstallPaths paths, LockEntry entry, out string? error)
    {
        var entries = ComponentLock.Load(paths.LockPath);
        var updated = ComponentLock.Upsert(entries, entry);
        return ComponentLock.Save(paths.LockPath, updated, out error);
    }

    /// <summary>相对工作目录的展示路径（相对不了就返回绝对路径）。</summary>
    public static string Rel(InstallPaths paths, string full)
    {
        try
        {
            var rel = Path.GetRelativePath(paths.WorkingRoot, full);
            var normal = rel.Replace('\\', '/');
            return normal.StartsWith("..", StringComparison.Ordinal) ? full.Replace('\\', '/') : normal;
        }
        catch
        {
            return (full ?? "").Replace('\\', '/');
        }
    }
}
