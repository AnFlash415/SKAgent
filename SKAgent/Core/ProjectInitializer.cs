using System.Text;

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
        if (manifests.Count == 0)
            sb.AppendLine("(未发现)");
        else
            foreach (var m in manifests.Distinct(StringComparer.OrdinalIgnoreCase).Take(40))
                sb.AppendLine(m);

        sb.AppendLine();
        sb.AppendLine("【文件类型统计】");
        if (extensionCounts.Count == 0)
            sb.AppendLine("(无)");
        else
            foreach (var kv in extensionCounts.OrderByDescending(k => k.Value).ThenBy(k => k.Key, StringComparer.Ordinal).Take(12))
                sb.AppendLine($"{kv.Key}: {kv.Value}");

        return sb.ToString().Trim();
    }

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
        "你是项目文档生成助手。根据给定的目录结构、清单与文件类型统计，为这个代码仓库写一份 CLAUDE.md" +
        "（给 AI 编码助手看的项目约定/说明）。要求：\n" +
        "- 只写能从探测结果确定的内容，绝不编造不存在的命令、依赖版本或业务规则；\n" +
        "- 结构固定为：## 项目概览 / ## 常用命令 / ## 架构要点 / ## 注意事项；\n" +
        "- 常用命令无法确定时写「（待补充）」，不要猜；\n" +
        "- 中文、Markdown 正文、控制在 120 行以内；\n" +
        "- 只输出 Markdown 正文，不要代码块包裹整篇文档，也不要额外解释。";
}
