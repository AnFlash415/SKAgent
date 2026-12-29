using System.Text;
using System.Text.Json;
using System.Text.RegularExpressions;
using SKAgent.Plugins;

namespace SKAgent.Core;

/// <summary><c>/init</c> 的目标文件与是否已存在。</summary>
public sealed record InitTarget(string Path, bool Exists);

/// <summary>
/// 项目约定生成（对标 Claude Code 的 <c>/init</c>）：扫描 WorkingRoot 的目录结构与清单文件，
/// 交给模型写一份 <c>CLAUDE.md</c>；模型不可用时退回基于探测结果的结构化骨架。
/// 纯逻辑（只读文件系统 + 纯函数），供 E2ETest 验证；写文件与模型调用在 AgentService 里。
/// </summary>
public static class ProjectInitializer
{
    /// <summary>目录树最多列出的条目数。</summary>
    public const int DefaultMaxTreeEntries = 200;

    /// <summary>目录树最大深度。</summary>
    public const int DefaultMaxDepth = 4;

    /// <summary>扫描时跳过的目录（构建产物/依赖/版本控制）。</summary>
    private static readonly HashSet<string> IgnoredDirNames = new(StringComparer.OrdinalIgnoreCase)
    {
        "bin", "obj", ".git", ".svn", ".vs", ".idea", "node_modules",
        ".agent-tmp", "dist", "build", "packages", "TestResults",
    };

    /// <summary>视为「项目清单」的扩展名。</summary>
    private static readonly HashSet<string> ManifestExtensions = new(StringComparer.OrdinalIgnoreCase)
    {
        ".sln", ".slnx", ".csproj", ".fsproj", ".vbproj",
    };

    /// <summary>视为「项目清单」的文件名。</summary>
    private static readonly HashSet<string> ManifestNames = new(StringComparer.OrdinalIgnoreCase)
    {
        "package.json", "pyproject.toml", "requirements.txt", "go.mod", "Cargo.toml",
        "pom.xml", "build.gradle", "composer.json", "Gemfile", "CMakeLists.txt",
        "Makefile", "Dockerfile", "README.md", "readme.md",
    };

    /// <summary>清单要点：单个清单最多读取的字节数（只看头部字段，防大文件/生成锁文件）。</summary>
    public const int ManifestHeadBytes = 16 * 1024;

    /// <summary>清单要点：最多解析多少个清单文件。</summary>
    public const int ManifestDetailMaxFiles = 12;

    private static readonly Regex RxCsprojValue = new(
        @"<(?<tag>TargetFrameworks?|OutputType|UseWindowsForms|UseWPF|Nullable|LangVersion|AssemblyName)\b[^>]*>(?<v>[^<]*)</\k<tag>>",
        RegexOptions.IgnoreCase | RegexOptions.CultureInvariant);

    private static readonly Regex RxProjectSdk = new(
        @"<Project\b[^>]*\bSdk\s*=\s*""(?<sdk>[^""]+)""",
        RegexOptions.IgnoreCase | RegexOptions.CultureInvariant);

    private static readonly Regex RxPackageRef = new(
        @"<PackageReference\b(?<attrs>[^>]*?)/?>",
        RegexOptions.IgnoreCase | RegexOptions.CultureInvariant);

    private static readonly Regex RxXmlAttr = new(
        @"\b(?<name>[A-Za-z]+)\s*=\s*""(?<v>[^""]*)""",
        RegexOptions.CultureInvariant);

    /// <summary>
    /// 决定写到哪个文件：已有 <c>CLAUDE.md</c> 用它，其次 <c>AGENTS.md</c>，都没有则新建 <c>CLAUDE.md</c>。
    /// </summary>
    public static InitTarget ResolveTarget(string workingRoot)
    {
        var claude = Path.Combine(workingRoot, "CLAUDE.md");
        if (File.Exists(claude)) return new InitTarget(claude, true);

        var agents = Path.Combine(workingRoot, "AGENTS.md");
        if (File.Exists(agents)) return new InitTarget(agents, true);

        return new InitTarget(claude, false);
    }

    /// <summary>
    /// 扫描目录生成探测上下文：目录树（跳过构建产物/依赖）+ 清单文件 + 文件类型统计。
    /// 达到条目上限时截断并标注，避免大仓库把上下文撑爆。
    /// </summary>
    public static string BuildProbe(
        string workingRoot,
        int maxEntries = DefaultMaxTreeEntries,
        int maxDepth = DefaultMaxDepth)
    {
        if (!Directory.Exists(workingRoot))
            return "";

        var tree = new StringBuilder();
        var extensionCounts = new Dictionary<string, int>(StringComparer.OrdinalIgnoreCase);
        var manifests = new List<string>();
        var written = 0;
        var truncated = false;

        void Walk(DirectoryInfo dir, int depth)
        {
            if (truncated) return;
            FileSystemInfo[] entries;
            try { entries = dir.GetFileSystemInfos(); }
            catch { return; }

            Array.Sort(entries, (a, b) => string.Compare(a.Name, b.Name, StringComparison.OrdinalIgnoreCase));
            var indent = new string(' ', depth * 2);

            foreach (var entry in entries)
            {
                if (written >= maxEntries)
                {
                    truncated = true;
                    return;
                }

                switch (entry)
                {
                    case DirectoryInfo di:
                    {
                        if (IgnoredDirNames.Contains(di.Name)
                            || di.Attributes.HasFlag(FileAttributes.ReparsePoint))
                            continue;
                        tree.AppendLine($"{indent}{di.Name}/");
                        written++;
                        if (depth + 1 < maxDepth)
                            Walk(di, depth + 1);
                        break;
                    }
                    case FileInfo fi:
                    {
                        tree.AppendLine($"{indent}{fi.Name}");
                        written++;
                        if (fi.Extension.Length > 0)
                            extensionCounts[fi.Extension] = extensionCounts.GetValueOrDefault(fi.Extension) + 1;
                        if (ManifestExtensions.Contains(fi.Extension) || ManifestNames.Contains(fi.Name))
                            manifests.Add(Path.GetRelativePath(workingRoot, fi.FullName).Replace('\\', '/'));
                        break;
                    }
                }
            }
        }

        Walk(new DirectoryInfo(workingRoot), 0);

        var sb = new StringBuilder();
        sb.AppendLine("【目录结构】");
        sb.Append(tree);
        if (truncated)
            sb.AppendLine($"[... 已截断：仅显示前 {written} 个条目]");

        sb.AppendLine();
        sb.AppendLine("【清单与文档】");
        var manifestList = manifests.Distinct(StringComparer.OrdinalIgnoreCase).ToList();
        if (manifestList.Count == 0)
            sb.AppendLine("(未发现)");
        else
            foreach (var m in manifestList.Take(40))
                sb.AppendLine(m);

        sb.AppendLine();
        sb.AppendLine("【清单要点】");
        var details = ExtractManifestDetails(workingRoot, manifestList);
        if (details.Count == 0)
            sb.AppendLine("(无可解析字段)");
        else
            foreach (var d in details)
                sb.AppendLine(d);

        sb.AppendLine();
        sb.AppendLine("【文件类型统计】");
        if (extensionCounts.Count == 0)
            sb.AppendLine("(无)");
        else
            foreach (var kv in extensionCounts.OrderByDescending(k => k.Value).ThenBy(k => k.Key, StringComparer.Ordinal).Take(12))
                sb.AppendLine($"{kv.Key}: {kv.Value}");

        return sb.ToString().Trim();
    }

    /// <summary>
    /// 读取清单文件的关键字段（限量读头部、全部异常吞掉）：只列能从文件里**确定**的
    /// 目标框架 / 项目风格 / 依赖 / 脚本 —— 否则「/init」生成的常用命令只能是「（待补充）」
    /// （会话 20261226-151148：探测只列文件名不读内容）。
    /// </summary>
    internal static List<string> ExtractManifestDetails(string workingRoot, IReadOnlyList<string> manifests)
    {
        const int perFileMaxChars = 600;
        const int depsMax = 8;
        const int scriptsMax = 12;
        var result = new List<string>();
        var taken = 0;
        foreach (var rel in manifests)
        {
            if (taken >= ManifestDetailMaxFiles) break;
            var fileName = Path.GetFileName(rel);
            var ext = Path.GetExtension(rel).ToLowerInvariant();
            var isManifest = ManifestExtensions.Contains(ext) || ManifestNames.Contains(fileName);
            if (!isManifest) continue;
            taken++;

            string text;
            try
            {
                var full = Path.Combine(workingRoot, rel.Replace('/', Path.DirectorySeparatorChar));
                if (!File.Exists(full)) continue;
                if (new FileInfo(full).Length == 0) continue;
                using var fs = new FileStream(full, FileMode.Open, FileAccess.Read, FileShare.ReadWrite);
                var buf = new byte[(int)Math.Min(ManifestHeadBytes, Math.Max(fs.Length, 1))];
                var read = fs.ReadAtLeast(buf, buf.Length, throwOnEndOfStream: false);
                if (read <= 0) continue;
                // 头部出现 NUL 字节（截断在多字节字符中间除外）不猜编码：非文本清单直接跳过
                text = FileSystemPlugin.DecodeWithEncoding(buf.AsSpan(0, read)).Text;
            }
            catch { continue; }
            if (string.IsNullOrWhiteSpace(text)) continue;

            var fields = new List<string>();
            try
            {
                if (ext is ".csproj" or ".fsproj" or ".vbproj")
                {
                    if (RxProjectSdk.Match(text) is { Success: true } sdk)
                        fields.Add($"SDK 风格(Sdk={sdk.Groups["sdk"].Value})");
                    else
                        fields.Add("旧式项目格式(无 Sdk 属性)");
                    foreach (Match m in RxCsprojValue.Matches(text))
                    {
                        var v = m.Groups["v"].Value.Trim();
                        if (v.Length > 0) fields.Add($"{m.Groups["tag"].Value}={v}");
                    }
                    var deps = new List<string>();
                    foreach (Match m in RxPackageRef.Matches(text))
                    {
                        string? id = null, ver = null;
                        foreach (Match a in RxXmlAttr.Matches(m.Groups["attrs"].Value))
                        {
                            var name = a.Groups["name"].Value;
                            if (name.Equals("Include", StringComparison.OrdinalIgnoreCase)) id = a.Groups["v"].Value.Trim();
                            else if (name.Equals("Version", StringComparison.OrdinalIgnoreCase)) ver = a.Groups["v"].Value.Trim();
                        }
                        if (!string.IsNullOrEmpty(id))
                            deps.Add(string.IsNullOrEmpty(ver) ? id : $"{id} {ver}");
                    }
                    if (deps.Count > 0)
                        fields.Add("PackageReference: " + string.Join(", ", deps.Take(depsMax))
                            + (deps.Count > depsMax ? $" 等 {deps.Count} 个" : ""));
                }
                else if (fileName.Equals("package.json", StringComparison.OrdinalIgnoreCase))
                {
                    using var doc = JsonDocument.Parse(text);
                    var root = doc.RootElement;
                    if (root.ValueKind == JsonValueKind.Object)
                    {
                        if (root.TryGetProperty("name", out var n) && n.ValueKind == JsonValueKind.String)
                            fields.Add($"name={n.GetString()}");
                        if (root.TryGetProperty("scripts", out var scripts) && scripts.ValueKind == JsonValueKind.Object)
                        {
                            var items = new List<string>();
                            foreach (var p in scripts.EnumerateObject())
                                items.Add($"{p.Name}={Shorten(p.Value.ValueKind == JsonValueKind.String ? p.Value.GetString() ?? "" : p.Value.ToString(), 80)}");
                            if (items.Count > 0)
                                fields.Add("scripts: " + string.Join("; ", items.Take(scriptsMax))
                                    + (items.Count > scriptsMax ? $" 等 {items.Count} 个" : ""));
                        }
                        if (root.TryGetProperty("dependencies", out var depsEl) && depsEl.ValueKind == JsonValueKind.Object)
                            fields.Add($"dependencies={depsEl.EnumerateObject().Count()} 个");
                        if (root.TryGetProperty("devDependencies", out var devEl) && devEl.ValueKind == JsonValueKind.Object)
                            fields.Add($"devDependencies={devEl.EnumerateObject().Count()} 个");
                    }
                }
                else if (fileName.Equals("go.mod", StringComparison.OrdinalIgnoreCase))
                {
                    var lines = SplitLines(text);
                    foreach (var l in lines)
                    {
                        var t = l.Trim();
                        if (t.StartsWith("module ", StringComparison.Ordinal)) { fields.Add("module=" + t["module ".Length..].Trim()); break; }
                    }
                    foreach (var l in lines)
                    {
                        var t = l.Trim();
                        if (t.StartsWith("go ", StringComparison.Ordinal)) { fields.Add("go=" + t[3..].Trim()); break; }
                    }
                    var reqs = new List<string>();
                    var inBlock = false;
                    foreach (var l in lines)
                    {
                        var t = l.Trim();
                        if (t.StartsWith("require (", StringComparison.Ordinal)) { inBlock = true; continue; }
                        if (inBlock && t == ")") { inBlock = false; continue; }
                        if (inBlock && t.Length > 0 && !t.StartsWith("//", StringComparison.Ordinal)) reqs.Add(Shorten(t, 80));
                        else if (t.StartsWith("require ", StringComparison.Ordinal) && !t.Contains('('))
                            reqs.Add(Shorten(t["require ".Length..].Trim(), 80));
                    }
                    if (reqs.Count > 0)
                        fields.Add("require: " + string.Join(", ", reqs.Take(depsMax)) + (reqs.Count > depsMax ? $" 等 {reqs.Count} 个" : ""));
                }
                else if (fileName.Equals("pyproject.toml", StringComparison.OrdinalIgnoreCase))
                {
                    foreach (var l in SplitLines(text))
                    {
                        var t = l.Trim();
                        if (t.StartsWith("name =", StringComparison.Ordinal)) { fields.Add("name=" + t[6..].Trim().Trim('"')); break; }
                    }
                    foreach (var l in SplitLines(text))
                    {
                        var t = l.Trim();
                        if (t.StartsWith("requires-python", StringComparison.Ordinal))
                        {
                            var rest = t["requires-python".Length..].Trim();
                            if (rest.StartsWith('=')) rest = rest[1..].Trim();
                            rest = rest.Trim('"', '\'');
                            fields.Add("requires-python" + rest);
                            break;
                        }
                    }
                    var deps = new List<string>();
                    var inDeps = false;
                    foreach (var l in SplitLines(text))
                    {
                        var t = l.Trim();
                        if (t.StartsWith("dependencies = [", StringComparison.Ordinal)) { inDeps = true; continue; }
                        if (inDeps && t.StartsWith(']')) { inDeps = false; continue; }
                        if (inDeps && t.Length > 0) deps.Add(t.Trim(',').Trim('"', '\''));
                    }
                    if (deps.Count > 0)
                        fields.Add("dependencies: " + string.Join(", ", deps.Take(depsMax)) + (deps.Count > depsMax ? $" 等 {deps.Count} 个" : ""));
                }
                else if (fileName.Equals("requirements.txt", StringComparison.OrdinalIgnoreCase))
                {
                    var deps = SplitLines(text).Select(l => l.Trim())
                        .Where(l => l.Length > 0 && !l.StartsWith('#')).Take(depsMax + 1).ToList();
                    if (deps.Count > 0)
                        fields.Add("依赖: " + string.Join(", ", deps.Take(depsMax)) + (deps.Count > depsMax ? " 等" : ""));
                }
                else if (fileName.Equals("README.md", StringComparison.OrdinalIgnoreCase)
                         || fileName.Equals("readme.md", StringComparison.OrdinalIgnoreCase))
                {
                    var head = SplitLines(text).Select(l => l.Trim()).Where(l => l.Length > 0).Take(3)
                        .Select(l => Shorten(l, 120)).ToList();
                    if (head.Count > 0) fields.Add("摘要: " + string.Join(" / ", head));
                }
            }
            catch
            {
                // 清单损坏/非文本/解析失败：跳过该文件，不影响其它探测项
                continue;
            }

            if (fields.Count == 0) continue;
            var line = $"{rel}: {string.Join("; ", fields)}";
            if (line.Length > perFileMaxChars) line = line[..perFileMaxChars] + "…";
            result.Add(line);
        }
        return result;
    }

    private static string[] SplitLines(string text)
        => text.Replace("\r\n", "\n").Replace('\r', '\n').Split('\n');

    private static string Shorten(string s, int max)
        => s.Length <= max ? s : s[..max] + "…";

    /// <summary>模型不可用时的兜底约定文件：只陈述探测到的事实，不编造命令与技术栈。</summary>
    public static string BuildFallback(string title, string probe)
        => $"""
            # {title}

            > 本文件由 `/init` 基于目录结构自动生成（模型不可用时的兜底版本），请按需补充。

            ## 项目概览

            ```text
            {probe}
            ```

            ## 常用命令

            （待补充：构建 / 测试 / 运行命令）

            ## 架构要点

            （待补充：模块划分、关键入口、数据流）

            ## 注意事项

            - 修改已有文件优先局部替换，不要整篇重写。
            - 交付前做客观验证（构建 / 测试 / 命令输出），不凭感觉。
            - 临时脚本与中间产物放到 `.agent-tmp/`，不要污染源码目录。
            """;

    /// <summary>让模型写 CLAUDE.md 的系统提示：强调只写探测结果能确认的事实，不编造。</summary>
    public const string GeneratorSystemPrompt =
        "你是项目文档生成助手。根据给定的目录结构、清单与清单要点（文件类型统计），为这个代码仓库写一份 CLAUDE.md" +
        "（给 AI 编码助手看的项目约定/说明）。要求：\n" +
        "- 只写能从探测结果确定的内容，绝不编造不存在的命令、依赖版本或业务规则；\n" +
        "- 结构固定为：## 项目概览 / ## 常用命令 / ## 架构要点 / ## 注意事项；\n" +
        "- 常用命令优先依据【清单要点】里的目标框架 / 脚本 / 项目格式确定（如 TargetFramework → dotnet build/test，package.json scripts → npm run <脚本名>）；\n" +
        "- 常用命令无法确定时写「（待补充）」，不要猜；\n" +
        "- 中文、Markdown 正文、控制在 120 行以内；\n" +
        "- 只输出 Markdown 正文，不要代码块包裹整篇文档，也不要额外解释。";
}
