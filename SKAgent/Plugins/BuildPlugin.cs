using System.ComponentModel;
using System.Diagnostics;
using System.Text;
using System.Text.Json;
using System.Text.RegularExpressions;
using SKAgent.Llm;
using SKAgent.Core;

namespace SKAgent.Plugins;

/// <summary>
/// 构建与测试插件：让 Agent 在交付前**自己验证**，而不是交付后靠用户发现问题。
///
/// 分两层：
///   - <b>探测层</b>（纯逻辑，E2E 直接验证）：从目录向上找项目标记文件（.slnx/.sln/.csproj、
///     package.json、Cargo.toml、go.mod、pubspec.yaml、pyproject.toml），产出「可执行命令计划」；
///   - <b>执行层</b>：统一用 <see cref="ProcessStartInfo.ArgumentList"/>（不经 shell，无命令注入），
///     输出按原始字节读回再用 <see cref="FileSystemPlugin.DecodeWithEncoding"/> 解码（UTF-8/GBK 都正确）。
///
/// 回给模型的内容经过压缩：只保留错误/警告的 <c>文件:行: 错误码: 消息</c> 与失败用例名，
/// 完整日志落盘到临时目录供 <c>read_file</c> 分段读取——避免一次构建输出撑爆上下文。
/// </summary>
public sealed partial class BuildPlugin
{
    /// <summary>回给模型的字符上限（错误优先，超出落盘）。</summary>
    private const int MaxReplyChars = 12000;

    /// <summary>单次最多列出的诊断条数。</summary>
    private const int MaxDiagnostics = 30;

    /// <summary>单次最多列出的失败用例数。</summary>
    private const int MaxFailedTests = 15;

    /// <summary>向上探测项目的最大层数。</summary>
    private const int MaxDetectDepth = 3;

    private readonly string _workingRoot;
    private readonly string _spillDirectory;

    /// <summary>
    /// 本机 JDK / Android SDK 位置（懒探测一次）。只用于给构建子进程补 <c>JAVA_HOME</c> 等变量；
    /// 探测与系统提示里那份（<see cref="AgentService.ToolchainFactsText"/>）用同一套规则。
    /// </summary>
    private static readonly Lazy<ToolchainFacts.Facts> Probed =
        new(() => ToolchainFacts.Build(ToolchainFacts.CurrentEnvironment()));

    /// <param name="workingRoot">工作目录（相对路径与安全边界都基于它）。</param>
    /// <param name="tempDirectory">完整日志的落盘目录（通常是临时脚本目录）。</param>
    public BuildPlugin(string workingRoot, string? tempDirectory = null)
    {
        _workingRoot = Path.GetFullPath(workingRoot ?? ".");
        _spillDirectory = string.IsNullOrWhiteSpace(tempDirectory)
            ? Path.GetTempPath()
            : Path.GetFullPath(tempDirectory);
    }

    // ---------------------------------------------------------------
    // 探测层（纯逻辑）
    // ---------------------------------------------------------------

    internal enum BuildKind { DotNet, Npm, Cargo, Go, Python, Flutter }

    internal enum VerificationGoal { Build, Test, Lint }

    /// <summary>探测到的项目。<see cref="Error"/> 非空表示「找到了但没有可用命令」，要原样告诉模型。</summary>
    /// <param name="NpmScript">
    /// Node 项目实际要跑的 package.json 脚本名（默认 build / test / lint）。
    /// 有些项目真正的构建是 <c>build:prod</c>、而 <c>build</c> 只是类型检查——重定向时把脚本名带过来，
    /// 否则 run_build 只会跑那个「看着成功但其实没产物」的 build。
    /// </param>
    /// <param name="PackageManager">
    /// Node 项目该用哪个包管理器跑脚本（npm / pnpm / yarn / bun）。
    /// pnpm 项目里 <c>npm run x</c> 是另一条命令：它不读 <c>pnpm-workspace.yaml</c> 的 workspace 布局，
    /// 也不认 <c>workspace:*</c> 依赖，跑出来的结果和用户平时验证的那个不是一回事。
    /// </param>
    internal sealed record BuildProject(
        BuildKind Kind, string Root, string Target, string Display, string? Error = null,
        string? NpmScript = null, string PackageManager = "npm");

    /// <summary>一条可执行的命令计划（不含 shell）。</summary>
    internal sealed record CommandPlan(
        string FileName, IReadOnlyList<string> Arguments, string WorkingDirectory, string Display);

    /// <summary>
    /// 从 <paramref name="startDir"/> 开始向上最多 <see cref="MaxDetectDepth"/> 层找项目标记。
    /// 找不到返回 null（调用方给出「未检测到项目」提示）。
    /// </summary>
    internal static BuildProject? Detect(string startDir, VerificationGoal goal, string? npmScript = null)
    {
        if (string.IsNullOrWhiteSpace(startDir) || !Directory.Exists(startDir))
            return null;

        var dir = Path.GetFullPath(startDir);
        for (var depth = 0; depth <= MaxDetectDepth; depth++)
        {
            if (TryDetectIn(dir, goal, npmScript) is { } found)
                return found;
            var parent = Path.GetDirectoryName(dir);
            if (string.IsNullOrEmpty(parent) || parent == dir)
                break;
            dir = parent;
        }
        return null;
    }

    /// <summary>
    /// 本目录**确实能跑**一次构建 / 测试 / 静态检查吗（三种目标有任一探测到、且没有 Error）。
    ///
    /// 供「只开放验证类工具一轮」的强制收紧做前置判断：找不到可跑的项目时，那一轮的工具表是
    /// **空的**（只剩一个不可调用的占位工具 + <c>tool_choice:"none"</c>），模型除了干等什么也做不了，
    /// 而计数不会因此清零——跨过硬阈值时再开一次，如此循环。
    /// 实测会话 20261124-161754：目录里只有 PDF 与 `.agent-tmp`，却被强制开了一轮空表。
    ///
    /// 注意 <see cref="BuildProject.Error"/> 非空也算「不能跑」：那是「找到了标记但没有对应命令」
    /// （package.json 里没有 build 脚本、多项目没指定 target、Python 的 lint 没装 ruff），
    /// 强制执行只会把这条错误原样回给模型，问题不在它有没有听话。
    /// </summary>
    internal static bool HasRunnableVerification(string? startDir)
    {
        if (string.IsNullOrWhiteSpace(startDir)) return false;
        foreach (var goal in new[] { VerificationGoal.Build, VerificationGoal.Test, VerificationGoal.Lint })
            if (Detect(startDir, goal) is { Error: null })
                return true;
        return false;
    }

    private static BuildProject? TryDetectIn(string dir, VerificationGoal goal, string? npmScript)
    {
        // .NET：解决方案优先，其次唯一项目文件（多个项目必须显式指定，避免编错目标）
        var slnx = FirstFile(dir, "*.slnx");
        var sln = FirstFile(dir, "*.sln");
        if (slnx is not null || sln is not null)
        {
            var name = Path.GetFileName(slnx ?? sln)!;
            return new BuildProject(BuildKind.DotNet, dir, name, $".NET / {name}");
        }
        var projects = Directory.GetFiles(dir, "*.csproj");
        if (projects.Length == 1)
        {
            var name = Path.GetFileName(projects[0]);
            return new BuildProject(BuildKind.DotNet, dir, name, $".NET / {name}");
        }
        if (projects.Length > 1)
        {
            var names = string.Join("、", projects.Select(p => Path.GetFileName(p)).OrderBy(n => n, StringComparer.Ordinal));
            return new BuildProject(BuildKind.DotNet, dir, "", $".NET / 多项目",
                $"目录下有多个项目文件（{names}），请用 target 指定具体的 .slnx/.sln/.csproj。");
        }

        var pkg = Path.Combine(dir, "package.json");
        if (File.Exists(pkg))
        {
            // 显式脚本优先（重定向过来的 npm run build:prod 等），否则按目标用默认脚本名
            var script = string.IsNullOrWhiteSpace(npmScript)
                ? goal switch
                {
                    VerificationGoal.Build => "build",
                    VerificationGoal.Test => "test",
                    _ => "lint",
                }
                : npmScript.Trim();
            var has = HasNpmScript(pkg, script, out var broken);
            var pm = DetectPackageManager(dir);
            // 非 npm 的项目把包管理器写进 Display：结果里一眼能看到跑的是 pnpm 还是 npm，
            // 免得「为什么和我本地跑的不一样」要回去翻命令行
            var display = pm == "npm" ? "Node / package.json" : $"Node / package.json（{pm}）";
            if (broken is not null)
                return new BuildProject(BuildKind.Npm, dir, "package.json", display, broken, PackageManager: pm);
            if (!has)
                return new BuildProject(BuildKind.Npm, dir, "package.json", display,
                    $"package.json 里没有 \"{script}\" 脚本，无法执行{(goal == VerificationGoal.Build ? "构建" : goal == VerificationGoal.Test ? "测试" : "静态检查")}。",
                    PackageManager: pm);
            return new BuildProject(BuildKind.Npm, dir, "package.json", display,
                NpmScript: script, PackageManager: pm);
        }

        if (File.Exists(Path.Combine(dir, "Cargo.toml")))
            return new BuildProject(BuildKind.Cargo, dir, "Cargo.toml", "Rust / Cargo.toml");

        if (File.Exists(Path.Combine(dir, "go.mod")))
            return new BuildProject(BuildKind.Go, dir, "go.mod", "Go / go.mod");

        // Flutter / Dart：pubspec.yaml 是项目根标记
        if (File.Exists(Path.Combine(dir, "pubspec.yaml")))
            return new BuildProject(BuildKind.Flutter, dir, "pubspec.yaml", "Flutter / pubspec.yaml");

        var pyMarkers = new[] { "pyproject.toml", "pytest.ini", "setup.cfg", "tox.ini" }
            .Select(m => Path.Combine(dir, m))
            .FirstOrDefault(File.Exists);
        var pyTests = Directory.Exists(Path.Combine(dir, "tests"));
        if (pyMarkers is not null || pyTests)
        {
            var marker = pyMarkers is null ? "tests/" : Path.GetFileName(pyMarkers);
            if (goal == VerificationGoal.Build)
                return new BuildProject(BuildKind.Python, dir, marker, $"Python / {marker}",
                    "Python 项目没有构建步骤，请直接用 run_tests 验证。");
            if (goal == VerificationGoal.Lint && !HasRuff(dir, pyMarkers))
                return new BuildProject(BuildKind.Python, dir, marker, $"Python / {marker}",
                    "未检测到静态检查器：需要 ruff（pyproject.toml 配置 [tool.ruff] 或放置 ruff.toml）。");
            return new BuildProject(BuildKind.Python, dir, marker, $"Python / {marker}");
        }

        return null;
    }

    private static string? FirstFile(string dir, string pattern)
    {
        var files = Directory.GetFiles(dir, pattern);
        if (files.Length == 0)
            return null;
        Array.Sort(files, StringComparer.OrdinalIgnoreCase);
        return files[0];
    }

    private static bool HasNpmScript(string packageJsonPath, string script, out string? error)
    {
        error = null;
        try
        {
            using var doc = JsonDocument.Parse(File.ReadAllText(packageJsonPath));
            if (doc.RootElement.ValueKind != JsonValueKind.Object
                || !doc.RootElement.TryGetProperty("scripts", out var scripts)
                || scripts.ValueKind != JsonValueKind.Object)
                return false;
            return scripts.TryGetProperty(script, out var value) && value.ValueKind == JsonValueKind.String;
        }
        catch (Exception ex) when (ex is JsonException or IOException or UnauthorizedAccessException)
        {
            error = $"package.json 解析失败: {ex.Message}";
            return false;
        }
    }

    /// <summary>
    /// 判断 Node 项目该用哪个包管理器。顺序：<c>package.json</c> 的 <c>packageManager</c> 字段（最权威，
    /// Corepack 就是按它分配）→ 锁文件（<c>pnpm-lock.yaml</c> / <c>yarn.lock</c> / <c>bun.lockb·bun.lock</c>）
    /// → 默认 npm。
    ///
    /// 为什么值得判：<c>npm run x</c> 在 pnpm/yarn 项目里不是等价物——它不读
    /// <c>pnpm-workspace.yaml</c> 的 workspace 布局，也不认 <c>workspace:*</c> 依赖，
    /// 「验证通过」可能只是验证了一个用户根本不用的执行路径。
    /// 纯函数（只读目录里的文件名），供 E2E 直接断言。
    /// </summary>
    internal static string DetectPackageManager(string dir)
    {
        // packageManager 字段形如 "pnpm@9.1.0" / "yarn@4.0.0"，取 @ 前那段
        try
        {
            var pkg = Path.Combine(dir, "package.json");
            if (File.Exists(pkg))
            {
                using var doc = JsonDocument.Parse(File.ReadAllText(pkg));
                if (doc.RootElement.ValueKind == JsonValueKind.Object
                    && doc.RootElement.TryGetProperty("packageManager", out var declared)
                    && declared.ValueKind == JsonValueKind.String)
                {
                    var text = declared.GetString() ?? "";
                    var at = text.IndexOf('@');
                    var name = (at > 0 ? text[..at] : text).Trim().ToLowerInvariant();
                    if (name is "npm" or "pnpm" or "yarn" or "bun")
                        return name;
                }
            }
        }
        catch (Exception ex) when (ex is JsonException or IOException or UnauthorizedAccessException)
        {
            // 坏 JSON 由 HasNpmScript 报错；这里安静回退到锁文件判定
        }

        if (File.Exists(Path.Combine(dir, "pnpm-lock.yaml")))
            return "pnpm";
        if (File.Exists(Path.Combine(dir, "yarn.lock")))
            return "yarn";
        if (File.Exists(Path.Combine(dir, "bun.lockb")) || File.Exists(Path.Combine(dir, "bun.lock")))
            return "bun";
        return "npm";
    }

    private static bool HasRuff(string dir, string? pyMarker)
    {
        if (File.Exists(Path.Combine(dir, "ruff.toml")) || File.Exists(Path.Combine(dir, ".ruff.toml")))
            return true;
        if (pyMarker is null || !Path.GetFileName(pyMarker).Equals("pyproject.toml", StringComparison.OrdinalIgnoreCase))
            return false;
        try { return File.ReadAllText(pyMarker).Contains("[tool.ruff", StringComparison.OrdinalIgnoreCase); }
        catch (IOException) { return false; }
    }

    /// <summary>
    /// 校验显式指定的 npm 脚本名。只允许 <c>名称</c> 字符——Windows 上 npm 经 <c>cmd.exe /c</c> 执行，
    /// 脚本名会被拼进命令行，放任任意字符等于开一个命令注入口子。
    /// 纯函数，E2E 直接断言。
    /// </summary>
    internal static (string? Script, string? Error) ResolveNpmScript(string? script)
    {
        if (string.IsNullOrWhiteSpace(script))
            return (null, null);
        var value = script.Trim();
        if (value.Length > 64)
            return (null, $"script 过长（最多 64 字符）: {value[..64]}…");
        foreach (var ch in value)
        {
            if (!(char.IsAsciiLetterOrDigit(ch) || ch is ':' or '.' or '-' or '_'))
                return (null, $"script 含非法字符 '{ch}'：只允许字母、数字与 : . - _（例如 build:prod）。");
        }
        if (!char.IsAsciiLetterOrDigit(value[0]))
            return (null, $"script 必须以字母或数字开头: {value}");
        return (value, null);
    }

    /// <summary>
    /// 校验 Node 项目的 <c>filter</c>：它会以 <c>npm run test -- &lt;filter&gt;</c> 的形式
    /// 原样拼进 <c>cmd.exe /c</c> 的命令行，所以只放行不会被 shell 解释的字符。
    ///
    /// 为什么不再「Node 忽略 filter」：静默丢掉参数是最坏的一种——模型以为只跑了 Login 相关用例，
    /// 实际跑了全量，失败用例清单里混进一堆与本次改动无关的红色，它要么去修无关代码，
    /// 要么不信测试结果。宁可明确拒绝并给出替代做法，也不要假装过滤了。
    ///
    /// 非 Node 项目走 <see cref="ProcessStartInfo.ArgumentList"/>（不经 shell），不需要校验——
    /// <c>dotnet --filter Login|Auth</c> 是合法且常用的写法。
    /// 纯函数，E2E 直接断言。
    /// </summary>
    internal static (string? Filter, string? Error) ResolveTestFilter(string? filter, BuildKind kind)
    {
        if (string.IsNullOrWhiteSpace(filter))
            return (null, null);
        var value = filter.Trim();
        if (kind != BuildKind.Npm)
            return (value, null);

        if (value.Length > MaxNodeFilterChars)
            return (null, $"filter 过长（最多 {MaxNodeFilterChars} 字符）: {value[..MaxNodeFilterChars]}…");
        foreach (var ch in value)
        {
            if (char.IsAsciiLetterOrDigit(ch) || ch is ' ' or '.' or '_' or '-' or '*' or '/'
                or ':' or '@' or '+' or ',' or '=' or '[' or ']' or '\\')
                continue;
            return (null, $"filter 含会被 shell 解释的字符 '{ch}'。Node 项目的 filter 要原样转发给测试脚本"
                + "（npm run <script> -- <filter>），| & < > ^ % ! ( ) \" 等会被 cmd 当成语法而不是参数，"
                + "所以这里直接拒绝，避免拼出一条与预期不同的命令。"
                + "请改用不含这些字符的用例名（例如 Login），需要复杂匹配时直接用 run_command 跑精确命令。");
        }
        return (value, null);
    }

    /// <summary>Node 项目 filter 的长度上限（转发到命令行的参数，防止拼出超长命令行）。</summary>
    private const int MaxNodeFilterChars = 200;

    /// <summary>Flutter 可构建的平台（即 flutter build 的子命令）。</summary>
    internal static readonly string[] FlutterPlatforms =
        ["apk", "appbundle", "web", "windows", "ios", "macos", "linux", "aar"];

    /// <summary>
    /// 校验 Flutter 构建平台：空 → apk（Android 最常见）；非法值返回错误文案。
    /// 纯函数，供 E2E 直接断言。
    /// </summary>
    internal static (string Platform, string? Error) ResolveFlutterPlatform(string? platform)
    {
        if (string.IsNullOrWhiteSpace(platform))
            return ("apk", null);
        var p = platform.Trim().ToLowerInvariant();
        return FlutterPlatforms.Contains(p)
            ? (p, null)
            : ("apk", $"不支持的 Flutter 构建平台: {platform}（可选: {string.Join(" / ", FlutterPlatforms)}）。");
    }

    /// <summary>
    /// 校验用户（模型）传入的额外构建参数。每个参数必须以 <c>-</c> 开头，值里不得出现会被
    /// shell / cmd 解释的字符——Flutter / npm / Gradle 在 Windows 上都经 <c>cmd.exe /c</c> 执行，
    /// 放任任意文本等于开一个命令注入口子。
    ///
    /// 为什么要有这个口子（会话 20261203-105945）：<c>flutter build apk --release --no-tree-shake-icons</c>
    /// 被重定向到 <c>run_build</c>，而 <c>run_build</c> 只认 platform/configuration，开关无处可传；
    /// 模型只好去改 <c>android/app/build.gradle</c>（还把 Gradle 的 verbose 调试开关留在了里面）。
    /// 「工具没有正规出口」比「开放一个受控出口」危险得多。
    /// </summary>
    internal static (IReadOnlyList<string> Args, string? Error) ResolveExtraArgs(string? extraArgs)
    {
        if (string.IsNullOrWhiteSpace(extraArgs))
            return ([], null);

        var raw = extraArgs.Trim();
        if (raw.Length > 500)
            return ([], "extraArgs 过长（最多 500 字符）。");

        var tokens = SplitExtraArgs(raw);
        if (tokens.Count == 0)
            return ([], null);
        if (tokens.Count > 20)
            return ([], $"extraArgs 参数过多（{tokens.Count} 个，最多 20 个）。");

        foreach (var token in tokens)
        {
            if (!token.StartsWith('-'))
                return ([], $"extraArgs 里每一项都必须是以 - 开头的开关（收到 \"{Short(token)}\"）。"
                    + "需要给命令传位置参数时，请直接用 run_command 跑精确命令。");
            foreach (var ch in token)
            {
                if (char.IsLetterOrDigit(ch) || ch is '-' or '_' or '.' or '=' or ':' or ',' or '/' or '@' or '+')
                    continue;
                return ([], $"extraArgs 含会被 shell 解释的字符 '{ch}'（在 \"{Short(token)}\" 里）："
                    + "| & < > ^ % ! ( ) \" ' ` 空格 等一律不允许。");
            }
        }
        return (tokens, null);

        static string Short(string s) => s.Length > 60 ? s[..60] + "…" : s;
    }

    /// <summary>
    /// 把 extraArgs 字符串切成参数列表：双引号包裹的一段算一个参数（引号本身去掉），
    /// 其余按空白切。纯函数，供 <see cref="ResolveExtraArgs"/> 与 E2E 共用。
    /// </summary>
    internal static IReadOnlyList<string> SplitExtraArgs(string raw)
    {
        var result = new List<string>();
        var sb = new StringBuilder();
        var quoted = false;
        foreach (var ch in raw)
        {
            if (ch == '"') { quoted = !quoted; continue; }
            if (!quoted && char.IsWhiteSpace(ch))
            {
                if (sb.Length > 0) { result.Add(sb.ToString()); sb.Clear(); }
                continue;
            }
            sb.Append(ch);
        }
        if (sb.Length > 0) result.Add(sb.ToString());
        return result;
    }

    /// <summary>按项目类型与目标生成命令计划（纯函数，E2E 直接断言）。</summary>
    internal static CommandPlan BuildPlan(BuildProject p, string configuration, string? platform = null,
        IReadOnlyList<string>? extraArgs = null)
    {
        var cfg = NormalizeConfiguration(configuration);
        var extra = extraArgs ?? [];
        var shown = extra.Count == 0 ? "" : " " + string.Join(" ", extra);
        return p.Kind switch
        {
            BuildKind.DotNet => new CommandPlan("dotnet",
                ["build", p.Target, "-c", cfg, "--nologo", "-v", "minimal", .. extra], p.Root,
                $"dotnet build {p.Target} -c {cfg}{shown}"),
            BuildKind.Npm => NpmPlan(p.Root, p.NpmScript ?? "build", p.PackageManager, forwardMany: extra),
            BuildKind.Cargo => new CommandPlan("cargo",
                cfg.Equals("Release", StringComparison.OrdinalIgnoreCase) ? ["build", "--release", .. extra] : ["build", .. extra],
                p.Root,
                (cfg.Equals("Release", StringComparison.OrdinalIgnoreCase) ? "cargo build --release" : "cargo build") + shown),
            BuildKind.Go => new CommandPlan("go", ["build", "./...", .. extra], p.Root, "go build ./..." + shown),
            BuildKind.Flutter => FlutterPlan(p.Root,
                ["build", ResolveFlutterPlatform(platform).Platform, FlutterModeFlag(cfg), .. extra]),
            _ => new CommandPlan("python", ["-m", "pytest", "-q", .. extra], p.Root, "python -m pytest -q" + shown),
        };
    }

    internal static CommandPlan TestPlan(BuildProject p, string configuration, string? filter)
    {
        var cfg = NormalizeConfiguration(configuration);
        var f = string.IsNullOrWhiteSpace(filter) ? null : filter.Trim();
        return p.Kind switch
        {
            BuildKind.DotNet => new CommandPlan("dotnet",
                f is null
                    ? ["test", p.Target, "-c", cfg, "--nologo"]
                    : ["test", p.Target, "-c", cfg, "--nologo", "--filter", f], p.Root,
                f is null ? $"dotnet test {p.Target} -c {cfg}" : $"dotnet test {p.Target} -c {cfg} --filter {f}"),
            // Node 的 filter 以 `-- <filter>` 转发给 package.json 里的测试脚本
            // （vitest/jest 会把它当用例名模式）；值必须已经过 ResolveTestFilter 校验。
            BuildKind.Npm => NpmPlan(p.Root, p.NpmScript ?? "test", p.PackageManager, f),
            // cargo test 的过滤是位置参数（cargo test login 只跑名字含 login 的用例）
            BuildKind.Cargo => f is null
                ? new CommandPlan("cargo", ["test"], p.Root, "cargo test")
                : new CommandPlan("cargo", ["test", f], p.Root, $"cargo test {f}"),
            BuildKind.Go => new CommandPlan("go",
                f is null ? ["test", "./..."] : ["test", "./...", "-run", f], p.Root,
                f is null ? "go test ./..." : $"go test ./... -run {f}"),
            BuildKind.Flutter => f is null
                ? FlutterPlan(p.Root, ["test"])
                : FlutterPlan(p.Root, ["test", "--name", f]),
            _ => new CommandPlan("python",
                f is null ? ["-m", "pytest", "-q"] : ["-m", "pytest", "-q", "-k", f], p.Root,
                f is null ? "python -m pytest -q" : $"python -m pytest -q -k {f}"),
        };
    }

    internal static CommandPlan LintPlan(BuildProject p, string configuration)
    {
        var cfg = NormalizeConfiguration(configuration);
        return p.Kind switch
        {
            BuildKind.DotNet => new CommandPlan("dotnet",
                ["format", p.Target, "--verify-no-changes", "--severity", "warn"], p.Root,
                $"dotnet format {p.Target} --verify-no-changes"),
            BuildKind.Npm => NpmPlan(p.Root, p.NpmScript ?? "lint", p.PackageManager),
            BuildKind.Cargo => new CommandPlan("cargo", ["clippy", "--all-targets"], p.Root, "cargo clippy --all-targets"),
            BuildKind.Go => new CommandPlan("go", ["vet", "./..."], p.Root, "go vet ./..."),
            BuildKind.Flutter => FlutterPlan(p.Root, ["analyze"]),
            _ => new CommandPlan("python", ["-m", "ruff", "check", "."], p.Root, "python -m ruff check ."),
        };
    }

    /// <summary>
    /// 拼一条 Node 命令。非空 <paramref name="forward"/> 会以 <c>--</c> 之后的位置参数
    /// 转发给 package.json 里的脚本（<c>npm run test -- Login</c>）。
    /// </summary>
    private static CommandPlan NpmPlan(string root, string script, string packageManager = "npm",
        string? forward = null, IReadOnlyList<string>? forwardMany = null)
    {
        var pm = packageManager is "pnpm" or "yarn" or "bun" ? packageManager : "npm";
        var extras = forwardMany ?? [];
        // 显示用文本带引号，执行用的参数分开传：Windows 下 .NET 会按 CRT 规则给参数加引号，
        // 而 cmd 不认 \" 转义——把带空格的 filter 拼进一个字符串反而会被拆成多个参数。
        var shown = forward is null ? "" : " " + (forward.Contains(' ') ? $"\"{forward}\"" : forward);
        var extraShown = extras.Count == 0 ? "" : " " + string.Join(" ", extras);
        var hasForward = forward is not null || extras.Count > 0;
        var display = $"{pm} run {script}{(hasForward ? " --" : "")}{shown}{extraShown}";
        // npm/pnpm/yarn 在 Windows 上都是 .cmd 批处理，UseShellExecute=false 无法直接执行；
        // 经 cmd 调用，参数是我们的常量（packageManager 已按白名单收敛、script 由 ResolveNpmScript 校验、
        // forward 由 ResolveTestFilter 校验、extraArgs 由 ResolveExtraArgs 校验），无注入风险。
        if (OperatingSystem.IsWindows())
        {
            List<string> cmdArgs = ["/c", pm, "run", script];
            if (hasForward)
            {
                cmdArgs.Add("--");
                if (forward is not null) cmdArgs.Add(forward);
                cmdArgs.AddRange(extras);
            }
            return new CommandPlan("cmd.exe", cmdArgs, root, display);
        }
        List<string> args = ["run", script];
        if (hasForward)
        {
            args.Add("--");
            if (forward is not null) args.Add(forward);
            args.AddRange(extras);
        }
        return new CommandPlan(pm, args, root, display);
    }

    /// <summary>Flutter 构建模式标志：Release 显式 --release，Debug / Profile 对应切换。</summary>
    private static string FlutterModeFlag(string configuration)
        => configuration.Equals("Debug", StringComparison.OrdinalIgnoreCase) ? "--debug"
         : configuration.Equals("Profile", StringComparison.OrdinalIgnoreCase) ? "--profile"
         : "--release";

    private static CommandPlan FlutterPlan(string root, IReadOnlyList<string> args)
    {
        var display = "flutter " + string.Join(" ", args);
        // flutter 在 Windows 上是 flutter.bat 批处理，UseShellExecute=false 无法直接执行；
        // 经 cmd 调用，参数来自平台白名单/常量（filter 由 ArgumentList 自动加引号），无注入风险。
        return OperatingSystem.IsWindows()
            ? new CommandPlan("cmd.exe", ["/c", "flutter", .. args], root, display)
            : new CommandPlan("flutter", args, root, display);
    }

    private static string NormalizeConfiguration(string? configuration)
    {
        var cfg = string.IsNullOrWhiteSpace(configuration) ? "Release" : configuration.Trim();
        return cfg.Length > 32 ? cfg[..32] : cfg;
    }

    // ---------------------------------------------------------------
    // 解析层（纯逻辑）
    // ---------------------------------------------------------------

    /// <summary>一条编译诊断（file 为空表示没有位置信息）。</summary>
    internal sealed record Diagnostic(string Severity, string Code, string Message, string File, int Line, int Column);

    // 错误码不要求含数字：dotnet format 给的是 `error WHITESPACE:` / `error IDE0055:` 这类形态
    // （会话 20261226-151148：`AsdaE3.cs(206,72): error WHITESPACE: 修复空格格式。 删除 1 字符。 [*.csproj]`
    //  两条正则都不认，run_lint 误报「未能解析出诊断」）。这里已由「文件(行,列):」锚定，放宽无假阳性风险。
    [GeneratedRegex(
        @"^(?<file>[^()\r\n]+)\((?<line>\d+),(?<col>\d+)\)\s*:\s*(?<sev>error|warning)\s+(?<code>[A-Za-z][A-Za-z0-9]*)\s*:\s*(?<msg>.+?)\s*(?:\[[^\]]*\])?\s*$",
        RegexOptions.IgnoreCase)]
    private static partial Regex RxMsBuildDiag { get; }

    // 文件段必须容得下 Windows 盘符（C:\…），用惰性 .+? 而不是排除冒号
    [GeneratedRegex(
        @"^(?<file>.+?):(?<line>\d+):(?<col>\d+):\s*(?<sev>error|warning)\s*:\s*(?<msg>.+?)\s*(?:\[[^\]]*\])?\s*$",
        RegexOptions.IgnoreCase)]
    private static partial Regex RxColonDiag { get; }

    // vuedx-typecheck / vue-tsc 的「横杠式」：`file:line:col - error 2741: msg`
    // （会话 20261202-095642：`npm run build` 38 个错误全是这种写法，旧解析器一条都不认，
    //   失败构建只回了一堆 suggestion 的尾部噪声）。文件段同样要容得下盘符。
    [GeneratedRegex(
        // 错误码在 TS 里是纯数字（2741 / 2322），也兼容 CS1234 / WHITESPACE 这类带字母的写法。
        @"^(?<file>.+?):(?<line>\d+):(?<col>\d+)\s+-\s+(?<sev>error|warning)\s+(?<code>[A-Za-z][A-Za-z0-9]*|\d+)?\s*:\s*(?<msg>.+?)\s*$",
        RegexOptions.IgnoreCase)]
    private static partial Regex RxDashDiag { get; }

    // 同一种横杠式里的“建议”行（suggestion 6387 废弃 API、suggestion 6133 未使用变量…）：
    // 不影响构建结果，只用于计数展示，不放进 Diagnostic 列表（避免把告警/信号机制带偏）。
    [GeneratedRegex(
        @"^\s*.+?:\d+:\d+\s+-\s+(?:suggestion|info)\s+[A-Za-z]*\d*\s*:",
        RegexOptions.IgnoreCase)]
    private static partial Regex RxDashSuggestion { get; }

    // vuedx 结尾统计行：`Found 38 errors.Running for E:\…`（无空格，句号直接连下句）。
    // 解析到条数少于统计数时告诉模型「还有可定位之外的问题」，别以为修完列出的就完事。
    [GeneratedRegex(@"Found\s+(?<n>\d+)\s+errors?", RegexOptions.IgnoreCase)]
    private static partial Regex RxFoundErrors { get; }

    // 两种无行列号形式：
    //   "C:\…\A.csproj : error NETSDK1004: …"（项目级，前缀可含盘符）
    //   "C:\…\ReconnectModal.razor.js : error BLAZOR106: …"（文件级，前缀是任意文件路径）
    //   "error NU1101: …"（裸错误码，没有前缀）
    // 错误码同样放宽为「字母开头、可含数字」（`error WHITESPACE: …`、`warning IDE0005: …`）；
    // 防误判仍靠下面 ParseDiagnostics 里的 LooksLikeFilePathPrefix（前缀必须是文件路径或空）
    // 与 `: warning:` 排除——`中文提示: error ABC123:`、`Error: something happened` 照旧不收（3.87 / 3.379）。
    [GeneratedRegex(
        @"^(?:(?<prefix>.*?)\s*:\s*)?(?<sev>error|warning)\s+(?<code>[A-Za-z][A-Za-z0-9]*)\s*:\s*(?<msg>.+?)\s*(?:\[[^\]]*\])?\s*$",
        RegexOptions.IgnoreCase)]
    private static partial Regex RxBareDiag { get; }

    // 中文 / 本地化 MSBuild 摘要行：英文 `1 Error(s)` → 中文 `1 个错误`；也兼容 `错误: 1`。
    // 会话 20261215-173934：Blazor 发布失败，输出里是本地化的错误计数，旧 CountStatedErrors 只认
    // `Found N errors`（vuedx），自报条数认不出来。
    [GeneratedRegex(@"(?<n>\d+)\s*个错误|错误\s*[:：]\s*(?<n>\d+)|(?<n>\d+)\s+Error\(s\)", RegexOptions.IgnoreCase)]
    private static partial Regex RxLocalizedStatedErrors { get; }

    // Dart / Flutter analyze，md 风格（官方默认的人读格式）：
    //   "  error • message • lib/main.dart:10:5 • avoid_print"
    [GeneratedRegex(
        @"^\s*(?<sev>error|warning|info)\s+•\s+(?<msg>.+?)\s+•\s+(?<file>[^•]+?):(?<line>\d+):(?<col>\d+)\s+•\s*(?<code>\S*)\s*$",
        RegexOptions.IgnoreCase)]
    private static partial Regex RxDartAnalyze { get; }

    // Dart / Flutter analyze，Dart SDK ≥ 2.15 的**紧凑横杠式**（--format=machine 之外的默认输出）：
    //   "error - The name 'MyApp' isn't a class - test\widget_test.dart:16:35 - creation_with_non_type"
    //   "   info - Use 'const' with the constructor to improve performance - lib\pages\a.dart:14:13 - prefer_const_constructors"
    // 实测会话 20261207-143528：这一形态**一条都解析不出**，于是 IsAdvisoryOnly 永远不成立
    // （它要求解析出至少一条诊断）→ 只有 info 的检查被记成「发现问题（退出码 1）」→ 记成工具失败
    // → 第 3 次同签名失败后 run_lint 被护栏整个拦死，验证工具在最需要时不可用。
    // 文件段可能吞掉单个 "-"（文件名里带横杠也常见），所以按「行尾 文件:行:列 - code」从右往左锚定。
    [GeneratedRegex(
        @"^\s*(?<sev>error|warning|info|hint)\s+-\s+(?<msg>.+?)\s+-\s+(?<file>[^\r\n]+?):(?<line>\d+):(?<col>\d+)\s+-\s+(?<code>\S+)\s*$",
        RegexOptions.IgnoreCase)]
    private static partial Regex RxDartDash { get; }

    /// <summary>
    /// 这条命令看起来是否会产出编译/测试诊断。用于三处：压缩摘要收集构建状态（主 Agent）、
    /// <see cref="CommandPlugin"/> 判断要不要把输出整理成「诊断在前、原始输出在后」、
    /// 以及 <see cref="VerifyStaleness"/> 判断一次 run_command 是否算「验证成功」。
    ///
    /// 三处共用一个判据：**漏判**会让「验证过期」提醒失效、构建状态在压缩后丢失；
    /// **误判**会让普通命令被当成验证（读一个配置文件就把「已过期」清掉）。因此分三层：
    /// ① Node 包管理器按**脚本名**判——<c>npm run test:unit</c> 里没有 "build" 字样，
    ///    也不是 "npm test" 写法，子串规则必漏；而这类命令正是 CommandRedirect 放行给 shell 的形态
    ///    （带转发参数或 workspace 选择器时 run_build 表达不了），所以必须在这里认出来；
    /// ② 没有 build/test 字样的验证命令按**词**判（clippy / vet / ruff check / tsc …），
    ///    按词而不是子串，避免 <c>tsconfig.json</c> 被 "tsc" 误伤；
    /// ③ 其余沿用子串规则，兜住 <c>echo build …</c> 这类合成的构建输出与未知构建工具；
    ///    但裸 "build" 不能出现在**开关值**的位置——<c>git log --grep build</c> 里的 build
    ///    是搜索模式，把它当构建会让一次普通查询「验证成功」，把已经过期的验证状态清掉。
    /// </summary>
    internal static bool LooksLikeBuildCommand(string? command)
    {
        var text = (command ?? "").Trim();
        if (text.Length == 0) return false;

        if (LooksLikeNodeVerification(text) || LooksLikeVerificationVerb(text))
            return true;

        var c = text.ToLowerInvariant();
        return ContainsBuildWord(text) || RunsPytest(text)
            || c.Contains("pub get") || c.Contains("flutter analyze")
            || c.Contains("dotnet test") || c.Contains("npm test") || c.Contains("cargo test")
            || c.Contains("go test");
    }

    /// <summary>
    /// 这条命令是否真的在跑 pytest：<c>pytest …</c> 或 <c>python -m pytest …</c>。
    /// 不能只做子串匹配——<c>pip install pytest</c> / <c>pip install -r req.txt # pytest</c>
    /// 里也有 "pytest"，那是装依赖，判成验证同样会把已经过期的验证状态清掉。
    /// </summary>
    private static bool RunsPytest(string text)
    {
        foreach (var segment in CommandRedirect.SplitSegments(text))
        {
            foreach (var piece in segment.Split('|'))
            {
                var tokens = CommandRedirect.Tokenize(piece);
                if (tokens.Count == 0) continue;
                if (CommandRedirect.CommandName(tokens[0]) == "pytest")
                    return true;
                for (var i = 1; i + 1 < tokens.Count; i++)
                {
                    if (tokens[i].Equals("-m", StringComparison.OrdinalIgnoreCase)
                        && CommandRedirect.CommandName(tokens[i + 1]) == "pytest")
                        return true;
                }
            }
        }
        return false;
    }

    /// <summary>检索类命令：它们的主参数就是被搜的词，搜到 "build" 不代表在构建。</summary>
    private static readonly HashSet<string> SearchCommands = new(StringComparer.OrdinalIgnoreCase)
    {
        "grep", "egrep", "fgrep", "rg", "findstr", "select-string", "find", "where", "ack", "ag",
    };

    /// <summary>文件读取 / 目录列举类命令：末尾位置参数是路径，`build` 出现在那里是目录名。</summary>
    private static readonly HashSet<string> PathCommands = new(StringComparer.OrdinalIgnoreCase)
    {
        "type", "cat", "more", "less", "head", "tail", "dir", "ls", "get-childitem", "gci",
        "cd", "chdir", "set-location", "pushd", "popd", "tree", "read_file", "list_files",
    };

    /// <summary>
    /// 命令里是否有一个「在命令位置」的 build 字样（<c>dotnet build</c>、<c>msbuild</c>、
    /// <c>echo build …</c>）。以下情况不算，因为它们都只是**把 build 当字符串用**：
    ///   · 紧跟在开关后面的（<c>git log --grep build</c>、<c>git log -S build</c>）；
    ///   · 以 <c>-</c> 开头的连写形式（<c>--grep=build</c>）；
    ///   · 检索命令的主参数（<c>grep -r build src/</c>）；
    ///   · 路径命令的位置参数（<c>cat build.log</c>、<c>dir build</c>、<c>cd build</c>）。
    ///
    /// 判成构建的代价不是「多列几条诊断」，而是一次普通查询被记成「验证成功」，
    /// 把已经过期的验证状态清掉——护栏从此失效且毫无提示。
    /// </summary>
    private static bool ContainsBuildWord(string text)
    {
        // SplitSegments 特意不切单个 `|`（重定向要靠整段判断管道过滤器），这里要切：
        // `tasklist | findstr build` 里 build 是 findstr 搜的词，不是构建。
        foreach (var segment in CommandRedirect.SplitSegments(text))
        {
            foreach (var piece in segment.Split('|'))
            {
                var tokens = CommandRedirect.Tokenize(piece);
                if (tokens.Count == 0) continue;
                var head = CommandRedirect.CommandName(tokens[0]);
                // `grep build` / `findstr build` 搜的是那个词
                if (SearchCommands.Contains(head))
                    continue;
                // `cat build.log` / `dir build` / `cd build`：build 是路径或目录名，不是构建
                if (PathCommands.Contains(head))
                    continue;

                for (var i = 0; i < tokens.Count; i++)
                {
                    if (!tokens[i].Contains("build", StringComparison.OrdinalIgnoreCase))
                        continue;
                    // `cmake --build .`：这个开关本身就是构建动作（其它 --xxx=build 仍是参数值）
                    if (tokens[i].Equals("--build", StringComparison.OrdinalIgnoreCase))
                        return true;
                    if (tokens[i].StartsWith('-'))          // --grep=build 这种连写形式
                        continue;
                    if (i > 0 && tokens[i - 1].StartsWith('-'))
                        continue;
                    return true;
                }
            }
        }
        return false;
    }

    /// <summary>脚本名以这些词开头（含 <c>:</c> <c>-</c> <c>.</c> 变体）就是一次验证。</summary>
    private static readonly string[] VerificationScriptPrefixes = ["build", "test", "lint"];

    /// <summary>
    /// Node 包管理器命令的脚本名是否是一次验证：<c>npm run test:unit</c>、
    /// <c>pnpm -F web run build</c>、<c>yarn lint</c>、<c>bun test</c>。
    ///
    /// 拆段与分词复用 <see cref="CommandRedirect"/> 的同一套实现（那边解析重定向用的也是它），
    /// 不在这里另写第三份 tokenizer——两处口径一旦分叉，就会出现「命令被拦下改成 run_build」
    /// 与「同样的命令走 shell 却不算验证」并存。
    /// </summary>
    internal static bool LooksLikeNodeVerification(string? command)
    {
        if (string.IsNullOrWhiteSpace(command)) return false;

        foreach (var segment in CommandRedirect.SplitSegments(command))
        {
            if (SegmentIsNodeVerification(CommandRedirect.Tokenize(segment)))
                return true;
        }
        return false;
    }

    private static bool SegmentIsNodeVerification(List<string> tokens)
    {
        var start = tokens.FindIndex(t => CommandRedirect.NodePackageManagers.Contains(CommandRedirect.CommandName(t)));
        if (start < 0 || start + 1 >= tokens.Count || !IsWrapperPrefix(tokens, start)) return false;

        var pm = CommandRedirect.CommandName(tokens[start]);
        var hasRun = false;
        for (var i = start + 1; i < tokens.Count; i++)
        {
            var t = tokens[i];
            if (t.StartsWith('-'))
            {
                // `--filter web` / `-F web` 的值是包名、不是脚本名；`--filter=web` 自带值，不跳
                if (!t.Contains('=') && CommandRedirect.NodeValueFlags.Contains(t)) i++;
                continue;
            }
            if (t.Equals("run", StringComparison.OrdinalIgnoreCase)
                || t.Equals("run-script", StringComparison.OrdinalIgnoreCase))
            {
                hasRun = true;
                continue;
            }

            // yarn / pnpm / bun 允许省掉 run 直接写脚本名；npm 只认内置的 test / t
            var script = hasRun || pm != "npm"
                ? t
                : t.Equals("test", StringComparison.OrdinalIgnoreCase) || t.Equals("t", StringComparison.OrdinalIgnoreCase)
                    ? "test"
                    : null;
            return script is not null && IsVerificationScript(script);
        }
        return false;
    }

    /// <summary>
    /// 包管理器前面只允许是包装器（<c>cmd /c</c>、<c>npx</c>、<c>pnpm exec</c>）、赋值前缀
    /// （<c>CI=1</c>）或普通开关。否则说明包管理器只是**某个更外层命令的参数**
    /// （<c>start npm run build</c>、<c>svc yarn test</c>），那不是一次验证。
    /// </summary>
    private static bool IsWrapperPrefix(List<string> tokens, int index)
    {
        for (var i = 0; i < index; i++)
        {
            var word = CommandRedirect.CommandName(tokens[i]);
            if (word is "cmd" or "npx" or "exec" or "bunx" or "env" or "sudo" or "time" or "nice")
                continue;
            if (tokens[i].StartsWith('-') || tokens[i].StartsWith('/') || tokens[i].Contains('='))
                continue;
            return false;
        }
        return true;
    }

    /// <summary>
    /// 脚本名是不是一次验证：build / test / lint 及其变体（<c>build:prod</c>、<c>test:unit</c>、<c>lint:ci</c>）。
    /// <c>dev</c> / <c>start</c> / <c>watch</c> / <c>install</c> 都不是。
    /// </summary>
    private static bool IsVerificationScript(string script)
    {
        var s = script.ToLowerInvariant();
        foreach (var prefix in VerificationScriptPrefixes)
        {
            if (s.StartsWith(prefix + ":", StringComparison.Ordinal)
                || s.StartsWith(prefix + "-", StringComparison.Ordinal)
                || s.StartsWith(prefix + ".", StringComparison.Ordinal))
                return true;
            if (s.Equals(prefix, StringComparison.Ordinal))
                return true;
        }
        return false;
    }

    /// <summary>按验证目标对应的脚本名前缀（build / test / lint）。</summary>
    private static string ScriptPrefixFor(VerificationGoal goal) => goal switch
    {
        VerificationGoal.Build => "build",
        VerificationGoal.Test => "test",
        _ => "lint",
    };

    /// <summary>
    /// Node 项目 package.json 里**同类**的其它验证脚本（跑 build 时列出 build:*，跑 test 时列出 test:*）。
    ///
    /// 会话 20261202-095642：<c>run_build</c> 默认跑 <c>build</c>（= typecheck + vite build），
    /// 真正的构建是 <c>build:prod</c>；模型跑完失败构建后还要额外读一次 package.json 才发现。
    /// 脚本清单探测阶段已经读进内存，直接在结果头里露出来——程序能算的就不让模型去猜。
    /// 只做只读展示，不改变默认选择，也不改变严格性。
    /// </summary>
    internal static IReadOnlyList<string> OtherVerificationScripts(BuildProject project, VerificationGoal goal)
    {
        if (project.Kind != BuildKind.Npm || project.Error is not null)
            return [];
        var current = project.NpmScript ?? ScriptPrefixFor(goal);
        var prefix = ScriptPrefixFor(goal);
        try
        {
            using var doc = JsonDocument.Parse(File.ReadAllText(Path.Combine(project.Root, "package.json")));
            if (!doc.RootElement.TryGetProperty("scripts", out var scripts)
                || scripts.ValueKind != JsonValueKind.Object)
                return [];
            return scripts.EnumerateObject()
                .Select(p => p.Name)
                .Where(n => !n.Equals(current, StringComparison.OrdinalIgnoreCase)
                    && n.StartsWith(prefix, StringComparison.OrdinalIgnoreCase)
                    && IsVerificationScript(n))
                .OrderBy(n => n, StringComparer.Ordinal)
                .ToList();
        }
        catch (Exception ex) when (ex is IOException or JsonException or UnauthorizedAccessException)
        {
            return [];
        }
    }

    /// <summary>
    /// 没有 build / test 字样、但确实是验证的命令：cargo clippy、go vet、ruff check、
    /// dotnet format --verify-no-changes、vitest / jest / tsc。一律按**词**判定。
    /// </summary>
    private static bool LooksLikeVerificationVerb(string command)
    {
        foreach (var segment in CommandRedirect.SplitSegments(command))
        {
            var tokens = CommandRedirect.Tokenize(segment);
            for (var i = 0; i < tokens.Count; i++)
            {
                var word = CommandRedirect.CommandName(tokens[i]);
                var prev = i > 0 ? CommandRedirect.CommandName(tokens[i - 1]) : "";
                switch (word)
                {
                    case "vitest" or "jest" or "tsc" when IsWrapperPrefix(tokens, i):
                        return true;
                    case "clippy" when prev == "cargo":
                    case "vet" when prev == "go":
                    // ruff check 允许多带一个开关（`ruff --config x.toml check`）或 `-m ruff check`
                    case "check" when prev == "ruff" || (i >= 2 && CommandRedirect.CommandName(tokens[i - 2]) == "ruff"):
                        return true;
                    // 裸 dotnet format 会改文件，只有 --verify-no-changes 才是「只检查」
                    case "format" when prev == "dotnet"
                        && tokens.Any(t => t.Equals("--verify-no-changes", StringComparison.OrdinalIgnoreCase)):
                        return true;
                }
            }
        }
        return false;
    }

    /// <summary>
    /// 从构建输出里提取诊断：支持 MSBuild <c>file(line,col): error CSxxxx: msg</c>（含
    /// <c>dotnet format</c> 的无数字代码如 <c>error WHITESPACE: msg</c>）、
    /// GCC/clang <c>file:line:col: error: msg</c>、Rust <c>error[E0308]: msg</c>、
    /// vuedx <c>file:line:col - error NNNN: msg</c>、Dart analyze 的两种形态
    /// （<c>sev • msg • file:line:col • code</c> 与 <c>sev - msg - file:line:col - code</c>）
    /// 以及无位置信息的 <c>error NU1101: msg</c>。按（严重级别+代码+消息+位置）去重。
    /// </summary>
    internal static List<Diagnostic> ParseDiagnostics(string? output)
    {
        var list = new List<Diagnostic>();
        if (string.IsNullOrWhiteSpace(output))
            return list;

        var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        var lines = output.Replace("\r\n", "\n").Replace('\r', '\n').Split('\n');
        foreach (var raw in lines)
        {
            var line = raw.Trim();
            if (line.Length == 0)
                continue;

            Diagnostic? d = null;
            if (RxMsBuildDiag.Match(line) is { Success: true } m1)
                d = new Diagnostic(m1.Groups["sev"].Value.ToLowerInvariant(), m1.Groups["code"].Value.ToUpperInvariant(),
                    m1.Groups["msg"].Value.Trim(), m1.Groups["file"].Value.Trim(),
                    ParseInt(m1.Groups["line"].Value), ParseInt(m1.Groups["col"].Value));
            else if (RxColonDiag.Match(line) is { Success: true } m2)
                d = new Diagnostic(m2.Groups["sev"].Value.ToLowerInvariant(), "",
                    m2.Groups["msg"].Value.Trim(), m2.Groups["file"].Value.Trim(),
                    ParseInt(m2.Groups["line"].Value), ParseInt(m2.Groups["col"].Value));
            else if (RxDashDiag.Match(line) is { Success: true } mDash)
            {
                // vuedx / vue-tsc 横杠式：文件段可能整行都像 WSL 路径（/mnt/c/…）或盘符，
                // 正则已按「行首路径」锚定；只收 error/warning，suggestion/info 不进列表。
                d = new Diagnostic(mDash.Groups["sev"].Value.ToLowerInvariant(),
                    mDash.Groups["code"].Value.ToUpperInvariant(),
                    mDash.Groups["msg"].Value.Trim(), mDash.Groups["file"].Value.Trim(),
                    ParseInt(mDash.Groups["line"].Value), ParseInt(mDash.Groups["col"].Value));
            }
            else if (RxDartAnalyze.Match(line) is { Success: true } md)
            {
                // Dart 把提示分 error/warning/info；info 也代表需要处理的问题，统一按 warning 展示
                var sev = md.Groups["sev"].Value.Equals("error", StringComparison.OrdinalIgnoreCase) ? "error" : "warning";
                d = new Diagnostic(sev, md.Groups["code"].Value.Trim(), md.Groups["msg"].Value.Trim(),
                    md.Groups["file"].Value.Trim(),
                    ParseInt(md.Groups["line"].Value), ParseInt(md.Groups["col"].Value));
            }
            else if (RxDartDash.Match(line) is { Success: true } mdd)
            {
                // Dart 横杠式（实测会话 20261207-143528 的全部形态）：与本行上面那条同一口径。
                var sev = mdd.Groups["sev"].Value.Equals("error", StringComparison.OrdinalIgnoreCase) ? "error" : "warning";
                d = new Diagnostic(sev, mdd.Groups["code"].Value.Trim(), mdd.Groups["msg"].Value.Trim(),
                    mdd.Groups["file"].Value.Trim(),
                    ParseInt(mdd.Groups["line"].Value), ParseInt(mdd.Groups["col"].Value));
            }
            else if (RxBareDiag.Match(line) is { Success: true } m3)
            {
                var prefix = m3.Groups["prefix"].Value.Trim();
                // 前缀必须是「文件路径」（带扩展名）或空，避免把正文里的 error 误当诊断（3.87 的「中文提示: error ABC123」）。
                // 旧规则只认 .csproj/.fsproj/.vbproj，而 MSBuild 也会报文件级无行列号错误：
                // `ReconnectModal.razor.js : error BLAZOR106: …`（会话 20261215-173934）——那条错误被整条丢掉，
                // 结果只剩两条警告、反报「错误 0 个」，模型要再翻日志才知道为什么失败。
                if (LooksLikeFilePathPrefix(prefix) && !line.Contains(": warning:", StringComparison.OrdinalIgnoreCase))
                {
                    var isProjectPrefix = prefix.EndsWith(".csproj", StringComparison.OrdinalIgnoreCase)
                        || prefix.EndsWith(".fsproj", StringComparison.OrdinalIgnoreCase)
                        || prefix.EndsWith(".vbproj", StringComparison.OrdinalIgnoreCase);
                    d = new Diagnostic(m3.Groups["sev"].Value.ToLowerInvariant(), m3.Groups["code"].Value.ToUpperInvariant(),
                        m3.Groups["msg"].Value.Trim(), isProjectPrefix ? "" : prefix, 0, 0);
                }
            }

            if (d is null)
                continue;
            var key = $"{d.Severity}|{d.Code}|{d.Message}|{d.File}|{d.Line}";
            if (seen.Add(key))
                list.Add(d);
        }
        return list;
    }

    private static int ParseInt(string value)
        => int.TryParse(value, out var n) ? n : 0;

    /// <summary>
    /// 无位置诊断的前缀是否像文件路径：空串（裸错误码）或以「.扩展名」（1~12 位字母数字）结尾；
    /// 冒号只允许作为 Windows 盘符出现在开头。用来把 `foo.cs : error CS1234:` 与正文里的
    /// `中文提示: error ABC123:` 区分开。
    /// </summary>
    private static bool LooksLikeFilePathPrefix(string prefix)
    {
        if (prefix.Length == 0)
            return true;
        var dot = prefix.LastIndexOf('.');
        if (dot < 0 || dot == prefix.Length - 1)
            return false;
        var ext = prefix[(dot + 1)..];
        if (ext.Length > 12)
            return false;
        foreach (var ch in ext)
            if (!char.IsLetterOrDigit(ch))
                return false;
        var colon = prefix.IndexOf(':', StringComparison.Ordinal);
        return colon < 0 || (colon == 1 && char.IsLetter(prefix[0]));
    }

    /// <summary>测试结果摘要。</summary>
    internal sealed record TestSummary(int Passed, int Failed, int Skipped, int Total, IReadOnlyList<string> Failures);

    /// <summary>
    /// run_tests 失败时要不要追加诊断段（纯函数，供执行路径与 E2E 共用）。
    /// <list type="bullet">
    ///   <item>汇总完全解析不出 → 要（编译失败 / 找不到测试，只有原文）；</item>
    ///   <item>汇总算出失败 0 个但退出码非 0 → 要（自相矛盾的汇总，原文才是事实）；</item>
    ///   <item>算出失败 &gt; 0 却一条失败名都没定位到 → 要。只回「通过 3 / 失败 2」而没有
    ///         任何错误上下文，模型既不知道哪两个失败、也不知道为什么失败，只能整段重跑。</item>
    /// </list>
    /// 有失败名时不再追加：完整用例名就是最有用的定位信息，再贴一遍尾部只会挤占预算。
    /// </summary>
    internal static bool NeedsTestDiagnostics(int exitCode, TestSummary? summary)
        => exitCode != 0
           && (summary is null
               || summary.Failed == 0
               || summary.Failures.Count == 0);

    [GeneratedRegex(
        @"Failed:\s*(?<failed>\d+)\s*,\s*Passed:\s*(?<passed>\d+)\s*,\s*Skipped:\s*(?<skipped>\d+)\s*,\s*Total:\s*(?<total>\d+)",
        RegexOptions.IgnoreCase)]
    private static partial Regex RxDotnetSummary { get; }

    // dotnet test 中文界面（zh-CN）：`已通过! - 失败:     0，通过:    15，已跳过:     0，总计:    15，持续时间: …`
    // 或 `失败!  - 失败:     2，通过:    13，…`。全角逗号/冒号与半角都要认（实测输出用全角逗号、
    // 半角冒号，不同 SDK 版本混用过两种）。
    [GeneratedRegex(
        @"(?:已通过|失败)!?\s*-\s*失败[:：]\s*(?<failed>\d+)\s*[，,]\s*通过[:：]\s*(?<passed>\d+)\s*[，,]\s*(?:已跳过|跳过)[:：]\s*(?<skipped>\d+)\s*[，,]\s*总计[:：]\s*(?<total>\d+)",
        RegexOptions.IgnoreCase)]
    private static partial Regex RxDotnetSummaryZh { get; }

    [GeneratedRegex(
        @"Tests:\s*(?:(?<failed>\d+)\s+failed,\s*)?(?:(?<skipped>\d+)\s+(?:skipped|todo),\s*)?(?:(?<passed>\d+)\s+passed,\s*)?(?<total>\d+)\s+total",
        RegexOptions.IgnoreCase)]
    private static partial Regex RxJestSummary { get; }

    [GeneratedRegex(
        @"test result:\s*(?:ok|FAILED)\.\s*(?<passed>\d+)\s+passed;\s*(?<failed>\d+)\s+failed;\s*(?<skipped>\d+)\s+ignored",
        RegexOptions.IgnoreCase)]
    private static partial Regex RxCargoSummary { get; }

    // Flutter test 进度行："00:05 +2 -1: Some tests failed."（+通过 -失败 ~跳过）
    [GeneratedRegex(
        @"^\d{2,}:\d{2}\s+\+(?<passed>\d+)(?:\s+-(?<failed>\d+))?(?:\s+~(?<skipped>\d+))?\s*:",
        RegexOptions.Multiline)]
    private static partial Regex RxFlutterProgress { get; }

    // Flutter test 失败用例："00:05 +1 -1: test/widget_test.dart: counter increments [E]"
    [GeneratedRegex(
        @"^\d{2,}:\d{2}\s+\+\d+(?:\s+-\d+)?(?:\s+~\d+)?\s*:\s*(?<name>.+?)\s*\[E\]\s*$",
        RegexOptions.Multiline)]
    private static partial Regex RxFlutterFailure { get; }

    [GeneratedRegex(
        @"^\s*(?:Failed|失败)\s+(?<name>.+?)\s*(?:\[|\(|$)",
        RegexOptions.IgnoreCase)]
    private static partial Regex RxDotnetFailure { get; }

    /// <summary>
    /// 解析测试输出（dotnet / jest / pytest / cargo / go / flutter）。识别不到汇总时返回 null，
    /// 调用方回退到原始输出尾部（比编造数字诚实）。
    /// </summary>
    internal static TestSummary? ParseTestSummary(string? output)
    {
        if (string.IsNullOrWhiteSpace(output))
            return null;
        var text = output.Replace("\r\n", "\n");
        var failures = new List<string>();

        void AddFailure(string name)
        {
            var n = name.Trim();
            if (n.Length == 0 || failures.Contains(n, StringComparer.Ordinal))
                return;
            failures.Add(n);
        }

        // dotnet（VSTest）：英文界面与中文界面（zh-CN）两套汇总行
        var dotnet = RxDotnetSummary.Match(text);
        if (!dotnet.Success)
            dotnet = RxDotnetSummaryZh.Match(text);
        if (dotnet.Success)
        {
            foreach (var line in text.Split('\n'))
                if (RxDotnetFailure.Match(line) is { Success: true } m)
                    AddFailure(m.Groups["name"].Value);
            return new TestSummary(
                ParseInt(dotnet.Groups["passed"].Value), ParseInt(dotnet.Groups["failed"].Value),
                ParseInt(dotnet.Groups["skipped"].Value), ParseInt(dotnet.Groups["total"].Value), failures);
        }

        // jest / vitest
        if (RxJestSummary.Match(text) is { Success: true } jest)
        {
            foreach (var line in text.Split('\n'))
            {
                var t = line.TrimStart();
                if (t.StartsWith("● ", StringComparison.Ordinal) && !t.StartsWith("● Console", StringComparison.Ordinal))
                    AddFailure(t[2..]);
            }
            return new TestSummary(
                ParseInt(jest.Groups["passed"].Value), ParseInt(jest.Groups["failed"].Value),
                ParseInt(jest.Groups["skipped"].Value), ParseInt(jest.Groups["total"].Value), failures);
        }

        // Flutter / Dart（末尾 "All tests passed!" / "Some tests failed."，计数在最后一条进度行）
        if (text.Contains("All tests passed!", StringComparison.Ordinal)
            || text.Contains("Some tests failed.", StringComparison.Ordinal))
        {
            var progress = RxFlutterProgress.Matches(text);
            if (progress.Count > 0)
            {
                var last = progress[^1];
                foreach (Match m in RxFlutterFailure.Matches(text))
                    AddFailure(m.Groups["name"].Value);
                var passed = ParseInt(last.Groups["passed"].Value);
                var failed = last.Groups["failed"].Success ? ParseInt(last.Groups["failed"].Value) : 0;
                var skipped = last.Groups["skipped"].Success ? ParseInt(last.Groups["skipped"].Value) : 0;
                return new TestSummary(passed, failed, skipped, passed + failed + skipped, failures);
            }
        }

        // pytest（汇总行：1 failed, 2 passed, 1 skipped in 0.12s）
        if (text.Contains("passed", StringComparison.OrdinalIgnoreCase)
            || text.Contains("failed", StringComparison.OrdinalIgnoreCase))
        {
            var pPassed = Regex.Match(text, @"(?<n>\d+)\s+passed", RegexOptions.IgnoreCase);
            var pFailed = Regex.Match(text, @"(?<n>\d+)\s+(?:failed|error)", RegexOptions.IgnoreCase);
            var pSkipped = Regex.Match(text, @"(?<n>\d+)\s+(?:skipped|xfailed|xpassed)", RegexOptions.IgnoreCase);
            var pIn = Regex.Match(text, @"in\s+\d+(?:\.\d+)?s");
            if (pIn.Success && (pPassed.Success || pFailed.Success))
            {
                foreach (var line in text.Split('\n'))
                    if (line.TrimStart().StartsWith("FAILED ", StringComparison.Ordinal))
                        AddFailure(line.TrimStart()[7..].Split(" - ")[0]);
                var passed = pPassed.Success ? ParseInt(pPassed.Groups["n"].Value) : 0;
                var failed = pFailed.Success ? ParseInt(pFailed.Groups["n"].Value) : 0;
                var skipped = pSkipped.Success ? ParseInt(pSkipped.Groups["n"].Value) : 0;
                return new TestSummary(passed, failed, skipped, passed + failed + skipped, failures);
            }
        }

        // cargo
        if (RxCargoSummary.Match(text) is { Success: true } cargo)
        {
            foreach (var line in text.Split('\n'))
            {
                var t = line.Trim();
                if (t.StartsWith("test ", StringComparison.Ordinal) && t.EndsWith("... FAILED", StringComparison.Ordinal))
                    AddFailure(t[5..^"... FAILED".Length]);
            }
            return new TestSummary(
                ParseInt(cargo.Groups["passed"].Value), ParseInt(cargo.Groups["failed"].Value),
                ParseInt(cargo.Groups["skipped"].Value),
                ParseInt(cargo.Groups["passed"].Value) + ParseInt(cargo.Groups["failed"].Value)
                    + ParseInt(cargo.Groups["skipped"].Value), failures);
        }

        // go（没有汇总行，按 --- FAIL: 与 ok 包计数）
        if (text.Contains("--- FAIL:", StringComparison.Ordinal) || text.Contains("--- PASS:", StringComparison.Ordinal))
        {
            var passed = 0;
            var failed = 0;
            foreach (var line in text.Split('\n'))
            {
                var t = line.Trim();
                if (t.StartsWith("--- PASS:", StringComparison.Ordinal)) passed++;
                else if (t.StartsWith("--- FAIL:", StringComparison.Ordinal))
                {
                    failed++;
                    AddFailure(t["--- FAIL:".Length..].TrimStart().Split(' ')[0]);
                }
            }
            return new TestSummary(passed, failed, 0, passed + failed, failures);
        }

        return null;
    }

    // ---------------------------------------------------------------
    // 工具函数
    // ---------------------------------------------------------------

    /// <summary>编译当前项目并提取诊断。</summary>
    [Tool("run_build")]
    [ToolContract("编译项目并提取错误位置",
        "改完代码先跑一次 run_build：直接看 文件:行: 错误码 去修，不要靠猜或整篇重读。",
        "失败时先修 error 再看 warning；不要反复重跑同一条命令。",
        "若返回「已转入后台」，说明用户在你执行期间发了消息：先处理消息——构建没有停，稍后用 wait_command(pid) 取完整结果（与前台一致，含诊断）。",
        "构建器专有开关（如 --no-tree-shake-icons、--dart-define=X=Y）用 extraArgs 传，不要为此修改 build.gradle / csproj / package.json。",
        Quiet = true)]
    [Description("编译当前项目（自动识别 .NET / Node / Rust / Go / Flutter）。返回错误与警告数量、前若干条 file:line 定位，完整日志落盘到临时目录。Flutter 项目可用 platform 指定构建平台（默认 apk）。Node 项目默认跑 package.json 的 build 脚本；真正的构建是别的脚本（如 build:prod）时用 script 指定。构建器专有开关（如 --no-tree-shake-icons、--dart-define=X=Y）用 extraArgs 原样追加，不需要改构建脚本。")]
    public async Task<string> RunBuildAsync(
        [Description("可选：目标目录/解决方案/项目文件（相对工作目录），默认自动探测")] string? target = null,
        [Description("可选：构建配置，默认 Release（.NET 的 -c；cargo 用 Release 加 --release；Flutter 支持 Release/Debug/Profile）")] string configuration = "Release",
        [Description("可选：Flutter 构建平台（apk/appbundle/web/windows/ios/macos/linux/aar），默认 apk；其它项目忽略")] string? platform = null,
        [Description("可选：Node 项目要跑的 package.json 脚本名，默认 build（例如 build:prod）；其它项目忽略")] string? script = null,
        [Description("可选：追加给构建命令的开关（空格分隔，每项以 - 开头，如 \"--no-tree-shake-icons\" 或 \"--dart-define=API=prod\"）。只接受开关，不接受位置参数；含 shell 特殊字符会被拒绝。用来传构建器专有选项，不必为此修改 build.gradle / csproj")] string? extraArgs = null,
        [Description("可选：超时毫秒数，默认 300000（5 分钟）")] int timeoutMs = 300000,
        CancellationToken cancellationToken = default)
    {
        var (npmScript, scriptError) = ResolveNpmScript(script);
        if (scriptError is not null)
            return "错误: " + scriptError;
        var (project, error) = ResolveProject(target, VerificationGoal.Build, npmScript);
        if (error is not null)
            return error;
        var (flutterPlatform, platformError) = ResolveFlutterPlatform(platform);
        if (project!.Kind == BuildKind.Flutter && platformError is not null)
            return platformError;
        var (extra, extraError) = ResolveExtraArgs(extraArgs);
        if (extraError is not null)
            return "错误: " + extraError;
        var plan = BuildPlan(project, configuration, flutterPlatform, extra);
        return await RunAsync(plan, timeoutMs, "build", cancellationToken, run =>
        {
            var sb = new StringBuilder();
            sb.AppendLine(run.Cancelled
                ? $"构建已中断（用时 {run.Elapsed.TotalSeconds:F1}s）"
                : $"构建{(run.ExitCode == 0 ? "成功" : "失败")}（退出码 {run.ExitCode}，用时 {run.Elapsed.TotalSeconds:F1}s）");
            sb.AppendLine($"项目: {project!.Display}");
            sb.AppendLine($"命令: {plan.Display}");
            AppendScriptIgnored(sb, project, npmScript);
            AppendOtherScripts(sb, project!, VerificationGoal.Build);
            AppendAbortLine(sb, run, timeoutMs);
            AppendPipesHeldLine(sb, run);

            AppendDiagnostics(sb, run.Output, run.ExitCode != 0);
            AppendLogPath(sb, run.LogPath);
            return Trim(sb.ToString());
        });
    }

    /// <summary>运行测试并解析结果。</summary>
    [Tool("run_tests")]
    [ToolContract("运行测试并解析结果",
        "改完逻辑后跑一次，直接看失败用例名去修；只跑相关用例时传 filter。",
        "测试失败先看失败用例与断言消息，不要反复全量重跑。",
        "若返回「已转入后台」，说明用户在你执行期间发了消息：先处理消息——测试没有停，稍后用 wait_command(pid) 取完整结果。",
        Quiet = true)]
    [Description("运行当前项目的测试（自动识别 dotnet test / npm test / cargo test / go test / pytest / flutter test），返回通过/失败/跳过数量与失败用例清单。可用 filter 只跑匹配的用例。Node 项目默认跑 package.json 的 test 脚本，别的测试脚本（如 test:unit）用 script 指定。")]
    public async Task<string> RunTestsAsync(
        [Description("可选：目标目录/解决方案/项目文件（相对工作目录），默认自动探测")] string? target = null,
        [Description("可选：只跑匹配的用例（dotnet --filter / pytest -k / go -run / cargo 位置参数 / Flutter --name / Node 以 `-- <filter>` 转发给测试脚本）。Node 项目的 filter 不能含 | & < > ^ % ! ( ) 等 shell 字符")] string? filter = null,
        [Description("可选：构建配置，默认 Release")] string configuration = "Release",
        [Description("可选：Node 项目要跑的 package.json 脚本名，默认 test（例如 test:unit）；其它项目忽略")] string? script = null,
        [Description("可选：超时毫秒数，默认 600000（10 分钟）")] int timeoutMs = 600000,
        CancellationToken cancellationToken = default)
    {
        var (npmScript, scriptError) = ResolveNpmScript(script);
        if (scriptError is not null)
            return "错误: " + scriptError;
        var (project, error) = ResolveProject(target, VerificationGoal.Test, npmScript);
        if (error is not null)
            return error;
        var (testFilter, filterError) = ResolveTestFilter(filter, project!.Kind);
        if (filterError is not null)
            return "错误: " + filterError;

        var plan = TestPlan(project!, configuration, testFilter);
        return await RunAsync(plan, timeoutMs, "test", cancellationToken, run =>
        {
            var sb = new StringBuilder();
            sb.AppendLine(run.Cancelled
                ? $"测试已中断（用时 {run.Elapsed.TotalSeconds:F1}s）"
                : $"测试{(run.ExitCode == 0 ? "通过" : "失败")}（退出码 {run.ExitCode}，用时 {run.Elapsed.TotalSeconds:F1}s）");
            sb.AppendLine($"项目: {project!.Display}");
            sb.AppendLine($"命令: {plan.Display}");
            AppendScriptIgnored(sb, project!, npmScript);
            AppendAbortLine(sb, run, timeoutMs);
            AppendPipesHeldLine(sb, run);

            var summary = ParseTestSummary(run.Output);
            // 失败且解析不出汇总时不在这一段重复打尾部——下面 AppendDiagnostics 会统一给出
            // 「诊断 / 未能解析 + 错误段或尾部」，两处各打一遍会把同一段日志回给模型两次。
            if (summary is null)
            {
                if (run.ExitCode == 0)
                {
                    sb.AppendLine("未能解析测试汇总，以下为输出尾部：");
                    sb.AppendLine(Tail(run.Output, 40));
                }
            }
            else
            {
                sb.AppendLine($"通过 {summary.Passed} / 失败 {summary.Failed} / 跳过 {summary.Skipped}（共 {summary.Total}）");
                if (summary.Failures.Count > 0)
                {
                    sb.AppendLine("--- 失败用例 ---");
                    foreach (var name in summary.Failures.Take(MaxFailedTests))
                        sb.AppendLine(name);
                    if (summary.Failures.Count > MaxFailedTests)
                        sb.AppendLine($"（还有 {summary.Failures.Count - MaxFailedTests} 个未列出）");
                }
            }

            // 失败但没有任何用例名时，把错误片段也带上（编译失败/找不到测试等）。
            // 汇总解析出 0 通过 0 失败的失败场景也走这里——AppendDiagnostics 会给出错误段或尾部，
            // 不再在外面另打一份尾部（旧实现两处各打一遍，同一段日志回给模型两次）。
            // 汇总**算出了** Failed>0 但一条失败名都定位不到（如 Flutter 输出里只有 `loading …`、
            // 名字为空）时同样要带诊断：只报「通过 3 / 失败 2」而没有任何错误上下文，
            // 模型既不知道哪两个失败、也不知道为什么失败，只能整段重跑。
            if (NeedsTestDiagnostics(run.ExitCode, summary))
                AppendDiagnostics(sb, run.Output, true, failureLabel: "测试失败");

            AppendLogPath(sb, run.LogPath);
            return Trim(sb.ToString());
        });
    }

    /// <summary>静态检查（格式/风格），不修改文件。</summary>
    [Tool("run_lint")]
    [ToolContract("静态检查（只报告不修改）",
        "提交前可选执行：.NET 用 dotnet format --verify-no-changes，Node 用 lint 脚本，Python 用 ruff，Rust 用 clippy，Go 用 go vet，Flutter 用 flutter analyze。",
        "它只报告问题，不会自动改文件；按提示改完再重跑。",
        "若返回「已转入后台」，说明用户在你执行期间发了消息：先处理消息——检查没有停，稍后用 wait_command(pid) 取完整结果。",
        Quiet = true)]
    [Description("对当前项目做静态检查（.NET: dotnet format --verify-no-changes；Node: npm run lint；Python: ruff；Rust: clippy；Go: go vet；Flutter: flutter analyze）。只报告不修改文件。Node 项目默认跑 package.json 的 lint 脚本，别的检查脚本（如 lint:ci）用 script 指定。")]
    public async Task<string> RunLintAsync(
        [Description("可选：目标目录/解决方案/项目文件（相对工作目录），默认自动探测")] string? target = null,
        [Description("可选：Node 项目要跑的 package.json 脚本名，默认 lint（例如 lint:ci）；其它项目忽略")] string? script = null,
        [Description("可选：超时毫秒数，默认 600000（10 分钟）")] int timeoutMs = 600000,
        CancellationToken cancellationToken = default)
    {
        var (npmScript, scriptError) = ResolveNpmScript(script);
        if (scriptError is not null)
            return "错误: " + scriptError;
        var (project, error) = ResolveProject(target, VerificationGoal.Lint, npmScript);
        if (error is not null)
            return error;
        var plan = LintPlan(project!, "Release");
        return await RunAsync(plan, timeoutMs, "lint", cancellationToken, run =>
        {
            // 退出码非 0 但只有 info/warning：flutter analyze 对 info 也返回 1，那不是失败。
            // 实测会话 20261203-105945 的「静态检查发现问题（退出码 1）」下面一条 error 都没有，
            // 模型据此以为改动引入了错误，转头去改本来没问题的代码。
            var diags = ParseDiagnostics(run.Output);
            var onlyAdvisory = IsAdvisoryOnly(run.ExitCode, run.Output, run.Cancelled);

            var sb = new StringBuilder();
            sb.AppendLine(run.Cancelled
                ? $"静态检查已中断（用时 {run.Elapsed.TotalSeconds:F1}s）"
                : onlyAdvisory
                    ? $"静态检查跑完了：0 个 error，{diags.Count} 条 info / warning 提示（不影响构建）（退出码 {run.ExitCode}，用时 {run.Elapsed.TotalSeconds:F1}s）"
                    : $"静态检查{(run.ExitCode == 0 ? "通过" : "发现问题")}（退出码 {run.ExitCode}，用时 {run.Elapsed.TotalSeconds:F1}s）");
            sb.AppendLine($"项目: {project!.Display}");
            sb.AppendLine($"命令: {plan.Display}");
            AppendScriptIgnored(sb, project!, npmScript);
            AppendAbortLine(sb, run, timeoutMs);
            AppendPipesHeldLine(sb, run);
            if (onlyAdvisory)
                sb.AppendLine("退出码非 0 是检查工具对提示项的默认返回（flutter analyze 对 info 也返回 1），不必当成失败去修；"
                              + "除非这些提示是本次改动新引入的，否则可以忽略。");

            // 失败与有诊断两种情形都交给同一个 AppendDiagnostics（此前这里复制了一份
            // 「--- 输出尾部 ---」兜底，与 run_build 分叉：会话 20261202-095642 里
            // vuedx 格式两份兜底都只吐尾部噪声，且一处修好另一处不会跟着好）。
            if (diags.Count > 0)
                AppendDiagnostics(sb, run.Output, run.ExitCode != 0 && !onlyAdvisory);
            else if (run.ExitCode != 0 || run.Output.Trim().Length > 0)
            {
                if (run.ExitCode != 0)
                    AppendDiagnostics(sb, run.Output, preferErrors: true);
                else
                {
                    sb.AppendLine("--- 输出 ---");
                    sb.AppendLine(Tail(run.Output, 20));
                }
            }

            AppendLogPath(sb, run.LogPath);
            return Trim(sb.ToString());
        });
    }

    // ---------------------------------------------------------------
    // 执行层
    // ---------------------------------------------------------------

    /// <param name="PipesHeld">
    /// 进程已退出、但输出管道仍被子进程占用（输出泵没在宽限期内收完）：
    /// 此时输出可能不完整，渲染时要说出来，不能把「一个字节都没收到」当成「没有输出」。
    /// </param>
    private sealed record RunResult(int ExitCode, string Output, bool TimedOut, TimeSpan Elapsed,
        string? LogPath, bool Cancelled = false, bool PipesHeld = false);

    private (BuildProject? Project, string? Error) ResolveProject(
        string? target, VerificationGoal goal, string? npmScript = null)
    {
        string start;
        if (string.IsNullOrWhiteSpace(target))
        {
            start = _workingRoot;
        }
        else
        {
            var raw = target.Trim().Trim('"');
            var full = Path.IsPathRooted(raw) ? raw : Path.Combine(_workingRoot, raw);
            full = Path.GetFullPath(full);
            if (!IsUnder(full, _workingRoot))
                return (null, $"目标超出工作目录: {target}（只允许 {_workingRoot} 内的项目）。");

            if (File.Exists(full))
            {
                var name = Path.GetFileName(full);
                var dir = Path.GetDirectoryName(full)!;
                if (name.EndsWith(".slnx", StringComparison.OrdinalIgnoreCase)
                    || name.EndsWith(".sln", StringComparison.OrdinalIgnoreCase))
                    return (new BuildProject(BuildKind.DotNet, dir, name, $".NET / {name}"), null);
                if (name.EndsWith(".csproj", StringComparison.OrdinalIgnoreCase))
                    return (new BuildProject(BuildKind.DotNet, dir, name, $".NET / {name}"), null);
                if (name.Equals("pubspec.yaml", StringComparison.OrdinalIgnoreCase))
                    return (new BuildProject(BuildKind.Flutter, dir, name, "Flutter / pubspec.yaml"), null);
                return (null, $"不支持的目标文件: {target}（请给目录、.slnx/.sln/.csproj 或 pubspec.yaml）。");
            }

            if (!Directory.Exists(full))
                return (null, $"目标不存在: {target}");
            start = full;
        }

        var project = Detect(start, goal, npmScript);
        if (project is null)
            return (null, $"未检测到可识别的项目（{start}）：需要 .slnx/.sln/.csproj、package.json、Cargo.toml、go.mod、pubspec.yaml 或 pyproject.toml。");
        if (!string.IsNullOrEmpty(project.Error))
            return (null, project.Error);
        return (project, null);
    }

    private static bool IsUnder(string path, string root)
    {
        var p = Path.GetFullPath(path).TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar);
        var r = Path.GetFullPath(root).TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar);
        return p.Equals(r, StringComparison.OrdinalIgnoreCase)
            || p.StartsWith(r + Path.DirectorySeparatorChar, StringComparison.OrdinalIgnoreCase);
    }

    /// <summary>
    /// 传了 <c>script</c> 但项目不是 Node 时，如实说一句「忽略」。
    /// 静默忽略会让模型以为自己跑的是 <c>build:prod</c>，实际跑的是别的东西——它往往就此收工。
    /// </summary>
    internal static void AppendScriptIgnored(StringBuilder sb, BuildProject project, string? npmScript)
    {
        if (npmScript is not null && project.Kind != BuildKind.Npm)
            sb.AppendLine($"注意: 该项目不是 Node（{project.Display}），script=\"{npmScript}\" 已忽略。");
    }

    /// <summary>Node 项目结果头露出同类其它脚本（只读提示，见 <see cref="OtherVerificationScripts"/>）。</summary>
    private static void AppendOtherScripts(StringBuilder sb, BuildProject project, VerificationGoal goal)
    {
        if (project.Kind != BuildKind.Npm || project.Error is not null)
            return;
        var others = OtherVerificationScripts(project, goal);
        if (others.Count == 0)
            return;
        var current = project.NpmScript ?? ScriptPrefixFor(goal);
        sb.AppendLine($"同类其它脚本: {string.Join(" · ", others.Take(8))}（当前跑的是 {current}，需要时用 script 指定）");
    }

    /// <summary>
    /// 「进程已退出、输出管道仍被子进程占用」的提示行（三处渲染共用同一口径）。
    /// 此时输出可能只到一半：不能让模型把「没收到更多输出」当成「构建没有输出」。
    /// </summary>
    private static void AppendPipesHeldLine(StringBuilder sb, RunResult run)
    {
        if (run.PipesHeld)
            sb.AppendLine(CommandPlugin.PipeHeldNote);
    }

    /// <summary>超时 / 用户中断的提示行（构建、测试、静态检查三处共用同一口径）。</summary>
    private static void AppendAbortLine(StringBuilder sb, RunResult run, int timeoutMs)
    {
        if (run.Cancelled)
            sb.AppendLine("⚠ 已被用户中断（Ctrl+C），已终止进程树。");
        else if (run.TimedOut)
            sb.AppendLine($"⚠ 超时（>{timeoutMs}ms），已终止进程树。");
    }

    /// <summary>
    /// 跑一条构建/测试/静态检查命令，把结果交 <paramref name="render"/> 排版。
    ///
    /// <paramref name="render"/> 是「正常路径」与「转后台后 wait_command 结算」**共用**的唯一排版入口
    /// （见 <see cref="BackgroundCommandRegistry.WaitOrAdoptAsync"/>）：用户在前台命令跑到一半开口时，
    /// 进程整体移交后台，结束时仍用同一份 <see cref="RunResult"/> 规则渲染，诊断与测试汇总不会丢。
    /// </summary>
    private async Task<string> RunAsync(CommandPlan plan, int timeoutMs, string tag,
        CancellationToken cancellationToken, Func<RunResult, string> render)
    {
        // 超时下限沿用原来的 10 秒，避免 0 / 负数被当成「立即超时」。
        var timeout = Math.Clamp(timeoutMs, 10_000, 1_800_000);
        var psi = new ProcessStartInfo
        {
            FileName = plan.FileName,
            WorkingDirectory = plan.WorkingDirectory,
            RedirectStandardOutput = true,
            RedirectStandardError = true,
            UseShellExecute = false,
            CreateNoWindow = true,
        };
        // 构建/测试前关掉 stdin：npm/flutter 首次运行可能弹「继续吗」，不能挂到超时。
        ProcessRunner.UseNonInteractiveInput(psi);
        // Gradle（flutter build / gradlew）只认 JAVA_HOME，Android 构建还需要 SDK 位置；
        // 由程序按探测结果补进子进程环境（用户自己设的不覆盖），不教模型写死路径。
        ToolchainFacts.FillBuildEnvironment(psi, Probed.Value);
        foreach (var arg in plan.Arguments)
            psi.ArgumentList.Add(arg);

        var sw = Stopwatch.StartNew();
        var startedAt = DateTime.Now;
        var stamp = $"{startedAt:yyyyMMdd-HHmmss-fff}-{Guid.NewGuid().ToString("N")[..6]}";
        CommandPlugin.OutputCapture? stdout = null;
        CommandPlugin.OutputCapture? stderr = null;
        Process? proc = null;
        // 被接管后所有权归登记表：不能再 Dispose 进程/捕获器、不能杀进程树。
        var adopted = false;
        try
        {
            stdout = new CommandPlugin.OutputCapture(Path.Combine(_spillDirectory, $"{tag}-{stamp}.out"));
            stderr = new CommandPlugin.OutputCapture(Path.Combine(_spillDirectory, $"{tag}-{stamp}.err"));
            proc = new Process { StartInfo = psi };
            proc.Start();
            ProcessRunner.CloseInput(proc);

            var exitTask = CommandPlugin.CreateExitSignal(proc);
            var outPump = CommandPlugin.PumpAsync(proc.StandardOutput.BaseStream, stdout);
            var errPump = CommandPlugin.PumpAsync(proc.StandardError.BaseStream, stderr);
            var pumps = Task.WhenAll(outPump, errPump);

            // 超时与「用户 Ctrl+C」走同一条中断路径；第三个出口是用户开口 → 转后台（不杀、不重跑）。
            var timedOut = false;
            var cancelled = false;
            using (var cts = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken))
            {
                cts.CancelAfter(timeout);
                try
                {
                    var adoptedMessage = await BackgroundCommandRegistry.WaitOrAdoptAsync(
                        new BackgroundCommandRegistry.ForegroundJob(proc, exitTask, pumps,
                            stdout, stderr, plan.Display, _spillDirectory, startedAt,
                            (code, pipesHeld) => Describe(code, pipesHeld)),
                        timeout, cts.Token).ConfigureAwait(false);
                    if (adoptedMessage is not null)
                    {
                        adopted = true;
                        return adoptedMessage;
                    }
                }
                catch (OperationCanceledException)
                {
                    cancelled = cancellationToken.IsCancellationRequested;
                    timedOut = !cancelled;
                    try { proc.Kill(entireProcessTree: true); } catch { }
                    // 被杀之后管道可能还被 MSBuild 节点 / 测试宿主占着：最多等 1 秒收尾，
                    // 拿不到就当没有输出——不能让一次中断把整轮卡死在这里。
                    await Task.WhenAny(pumps, Task.Delay(1000));
                }
                catch (TimeoutException)
                {
                    // WaitOrAdoptAsync 的切片计时与 CancelAfter 是两条独立的计时器，谁先到不确定；
                    // 超时这一路必须在**这里**接住，否则会落到外层 catch 被当成「启动失败」——
                    // 已经跑出来的编译诊断就全丢了。
                    timedOut = true;
                    try { proc.Kill(entireProcessTree: true); } catch { }
                    await Task.WhenAny(pumps, Task.Delay(1000));
                }
            }

            var timedOutOrCancelled = cancelled || timedOut;
            // 进程已退出、但输出泵可能卡着（MSBuild 节点 / 测试宿主派生进程握着管道写端）。
            // 最多再等 2 秒，超时就带着已收集到的输出返回并说明——不能无限等待（见 WaitPumpsAsync）。
            var pipesHeld = false;
            if (!timedOutOrCancelled)
                pipesHeld = !await CommandPlugin.WaitPumpsAsync(pumps);
            sw.Stop();

            // 剥掉 ANSI 颜色序列：诊断提取用行首锚定正则，`\x1b[31m` 会被吞进 file/prefix 分组
            // （项目级错误的 prefix 判定因此失败 → 漏检），消息尾部还会残留 `\x1b[0m`。
            var output = CommandPlugin.StripAnsi(stdout.ReadText() + stderr.ReadText());
            var result = new RunResult(timedOutOrCancelled ? -1 : proc.ExitCode, output, timedOut,
                sw.Elapsed, TrySpill(tag, plan.Display, output), cancelled, pipesHeld);
            return render(result);
        }
        catch (Exception ex)
        {
            sw.Stop();
            return render(new RunResult(-1, $"启动失败: {ex.Message}", false, sw.Elapsed, null));
        }
        finally
        {
            if (!adopted)
            {
                try { if (proc is { HasExited: false }) proc.Kill(entireProcessTree: true); } catch { }
                proc?.Dispose();
                stdout?.Dispose();
                stderr?.Dispose();
                stdout?.DeleteFile();
                stderr?.DeleteFile();
            }
        }

        // 被接管后的结算：与正常路径同一套「输出 → RunResult → render」。
        // 耗时取**进程寿命**（StartedAt 起算），不是这次渲染的时刻——用户看到的「用时」要是任务真实时长。
        string Describe(int exitCode, bool pipesHeld)
        {
            // 泵已结束（或宽限期内没结束）、合并日志已关闭，这里只读两个分路日志；
            // 它们此时还在，读完由前台侧收尾泵删除。
            var output = CommandPlugin.StripAnsi(stdout!.ReadText() + stderr!.ReadText());
            var elapsed = DateTime.Now - startedAt;
            var result = new RunResult(exitCode, output, false, elapsed,
                TrySpill(tag, plan.Display, output), Cancelled: false, PipesHeld: pipesHeld);
            return render(result);
        }
    }

    private string? TrySpill(string tag, string command, string output)
    {
        if (string.IsNullOrWhiteSpace(output))
            return null;
        try
        {
            Directory.CreateDirectory(_spillDirectory);
            var path = Path.Combine(_spillDirectory,
                $"{tag}-{DateTime.Now:yyyyMMdd-HHmmss-fff}.log");
            File.WriteAllText(path, $"$ {command}{Environment.NewLine}{output}", new UTF8Encoding(false));
            return path;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            return null;
        }
    }

    // ---------------------------------------------------------------
    // 输出格式化
    // ---------------------------------------------------------------

    /// <summary>诊断排版（run_build / run_tests / run_lint 共用，纯文本可直接断言）。</summary>
    internal static string RenderDiagnostics(string? output, bool preferErrors, string failureLabel = "构建失败")
    {
        var sb = new StringBuilder();
        AppendDiagnosticsCore(sb, output, preferErrors, null, failureLabel);
        return sb.ToString().TrimEnd();
    }

    private void AppendDiagnostics(StringBuilder sb, string output, bool preferErrors, string failureLabel = "构建失败")
        => AppendDiagnosticsCore(sb, output, preferErrors, FormatDiagnostic, failureLabel);

    /// <param name="format">
    /// 单条诊断的渲染：实例调用传 <see cref="FormatDiagnostic"/>（相对工作根缩短路径）；
    /// 纯函数调用（E2E / <see cref="RenderDiagnostics"/>）传 null，用原样路径。
    /// </param>
    /// <param name="failureLabel">
    /// 失败原因的称呼（默认「构建失败」）：run_tests 传「测试失败」——退出码非 0 是测试用例失败，
    /// 编译其实成功了（实测会话 20261224-114818：测试失败却打印「构建失败但只解析出警告」）。
    /// </param>
    private static void AppendDiagnosticsCore(
        StringBuilder sb, string? output, bool preferErrors, Func<Diagnostic, string>? format,
        string failureLabel = "构建失败")
    {
        format ??= d => FormatDiagnosticLine(d, d.File.Length == 0 ? "" : d.File.Replace('\\', '/'));
        var diags = ParseDiagnostics(output);
        var errors = diags.Where(d => d.Severity == "error").ToList();
        var warnings = diags.Where(d => d.Severity == "warning").ToList();

        if (diags.Count == 0)
        {
            if (preferErrors)
                AppendUnparsedFailure(sb, output, failureLabel);
            return;
        }

        sb.AppendLine($"错误 {errors.Count} 个、警告 {warnings.Count} 个");
        AppendDiagnosticAccounting(sb, output, errors.Count);
        if (errors.Count > 0)
        {
            sb.AppendLine("--- 错误 ---");
            foreach (var d in errors.Take(MaxDiagnostics))
                sb.AppendLine(format(d));
            if (errors.Count > MaxDiagnostics)
                sb.AppendLine($"（还有 {errors.Count - MaxDiagnostics} 个错误未列出，详见日志）");
        }
        if (warnings.Count > 0 && errors.Count == 0)
        {
            sb.AppendLine("--- 警告 ---");
            // 折叠同文件同代码的重复警告：实测会话 20261120-144004 里 33 次 run_build 有 15 次
            // 正文七成是警告，却只有 3 种签名（CS1573 同一个文件重复 10 次、每次 ~600 字符），
            // 真正有用的信息被淹没在重复里。折叠后保留首条消息与次数，细节仍可在完整日志里查到。
            var folded = FoldRepeatedWarnings(warnings);
            foreach (var (d, count) in folded.Take(MaxWarningGroups))
            {
                var line = format(d);
                sb.AppendLine(count > 1 ? $"{line}（同文件同类共 {count} 处）" : line);
            }
            if (folded.Count > MaxWarningGroups)
            {
                var hidden = folded.Skip(MaxWarningGroups).Sum(g => g.Count);
                sb.AppendLine($"（还有 {hidden} 个警告未列出，详见日志）");
            }

            // 构建失败却一条 error 都没解析出来（只抓到警告）：必须把错误段/尾部也带上。
            // 实测会话 20261215-173934：Blazor 发布失败，输出里 `file : error BLAZOR106:` 旧规则不认，
            // 只解析出两条 CS0618 警告 → 结果写「错误 0 个、警告 2 个」，模型只能再翻三步日志找原因。
            // 「只报零错误不给证据」比「没解析出任何诊断」更误导。
            if (preferErrors)
            {
                sb.AppendLine($"{failureLabel}但只解析出警告（其余错误可能是本工具还不认识的格式）。以下为错误段/输出尾部，也可直接读完整日志定位：");
                var section = ExtractErrorSection(output);
                if (section.Length > 0)
                    sb.AppendLine("--- 错误段 ---").AppendLine(section);
                else
                {
                    var tail = Tail(output, 40);
                    if (tail.Length > 0)
                        sb.AppendLine("--- 输出尾部 ---").AppendLine(tail);
                }
            }
        }
    }

    /// <summary>
    /// 失败但一条诊断都解析不出来时的兜底：必须**明说解析失败**，不能只回一段尾部——
    /// 否则模型会把噪声当成全部错误（会话 20261202-095642：72.4 秒的失败构建只回了
    /// suggestion 6387 的尾部，模型只得再花三步去日志里找真正的 38 条错误）。
    /// 优先给「错误段」，其次才是尾部。
    /// </summary>
    private static void AppendUnparsedFailure(StringBuilder sb, string? output, string failureLabel = "构建失败")
    {
        var stated = CountStatedErrors(output);
        var testHint = failureLabel == "测试失败"
            ? "；测试失败时失败用例与断言消息通常在下方输出尾部"
            : "";
        sb.AppendLine(stated > 0
            ? $"未能解析出诊断（输出自报 {stated} 个错误，格式可能是本工具还不认识的）。以下为错误段/输出尾部，也可直接读完整日志定位："
            : $"未能解析出诊断（可能不是编译诊断格式{testHint}）。以下为错误段/输出尾部：");

        var section = ExtractErrorSection(output);
        if (section.Length > 0)
            sb.AppendLine("--- 错误段 ---").AppendLine(section);
        else
        {
            var tail = Tail(output, 40);
            if (tail.Length > 0)
                sb.AppendLine("--- 输出尾部 ---").AppendLine(tail);
        }
    }

    /// <summary>
    /// 诊断条数和输出自报的总数对不上时解释差额（vuedx：<c>Found 38 errors</c>），
    /// 并把 suggestion 行单独计数——它们不影响构建结果，但也不该挤掉错误清单。
    /// </summary>
    private static void AppendDiagnosticAccounting(StringBuilder sb, string? output, int parsedErrors)
    {
        var stated = CountStatedErrors(output);
        if (stated > parsedErrors)
            sb.AppendLine($"（输出自报 {stated} 个错误，另有 {stated - parsedErrors} 个没有文件:行:列形态，未列入清单，详见日志）");

        var suggestions = 0;
        foreach (var line in SplitLines(output))
            if (RxDashSuggestion.IsMatch(line))
                suggestions++;
        if (suggestions > 0)
            sb.AppendLine($"另有 {suggestions} 条 suggestion（废弃 API / 未使用变量等，不影响构建）未列出。");
    }

    private static int CountStatedErrors(string? output)
    {
        if (output is null)
            return 0;
        var n = 0;
        if (RxFoundErrors.Match(output) is { Success: true } m && int.TryParse(m.Groups["n"].Value, out var found))
            n = found;
        // 本地化摘要（`1 个错误` / `1 Error(s)`）也算自报条数；与英文统计取较大值。
        if (RxLocalizedStatedErrors.Match(output) is { Success: true } ml
            && int.TryParse(ml.Groups["n"].Value, out var localized) && localized > n)
            n = localized;
        return n;
    }

    /// <summary>
    /// 从失败输出里挑「最像错误」的一段，按可信度依次尝试：
    /// <list type="number">
    ///   <item>显式分段表头（<c>--- 错误 ---</c> / <c>--- 错误输出 ---</c>）→ 取该段；</item>
    ///   <item>已知**失败锚点**（见 <see cref="IsFailureAnchor"/>）→ 取锚点及紧邻的定位清单；</item>
    ///   <item>兜底：含 error / 错误 的行（限条数）。</item>
    /// </list>
    /// </summary>
    internal static string ExtractErrorSection(string? output)
    {
        var lines = SplitLines(output);
        for (var i = 0; i < lines.Length; i++)
        {
            var t = lines[i].Trim();
            if (t is not ("--- 错误 ---" or "--- 错误输出 ---"))
                continue;
            var end = i + 1;
            while (end < lines.Length && !IsSectionHeader(lines[end]))
                end++;
            var body = lines[(i + 1)..end].Where(l => l.Trim().Length > 0).Take(60);
            return string.Join("\n", body).Trim();
        }

        // Flutter / Gradle 的失败根本不含 "error" 字样：`Target … failed:` 后面才是原因，
        // 而它前面常挂着几十行 `- file:///…` 清单。旧兜底按「含 error」取不到任何东西，
        // 退回尾部 40 行时整个预算被清单吃掉（会话 20261203-105945：真正的一句话
        // 「Avoid non-constant invocations of IconData」混在 28 行文件清单之后）。
        if (ExtractAnchoredFailure(lines) is { Length: > 0 } anchored)
            return anchored;

        // 兜底也要滤掉调用栈：Bundle 后的 JS 栈帧里常带 error 字样（`at handleError (...)`），
        // 命中「含 error」却完全不解释失败原因，40 行预算很容易被它们吃光。
        var errLines = lines
            .Where(l => !IsStackFrame(l.Trim()))
            .Where(l => l.Contains("error", StringComparison.OrdinalIgnoreCase)
                || l.Contains("错误", StringComparison.Ordinal))
            .Take(40);
        return string.Join("\n", errLines.Select(l => l.TrimEnd())).Trim();
    }

    /// <summary>
    /// 输出里有没有**明确的失败信号**（锚点行）。用于区分「退出码非 0 但只是提示」
    /// 与「真失败」——flutter analyze 对 info 也返回 1，而构建失败一定有
    /// <c>Target … failed:</c> / <c>BUILD FAILED</c> 这类锚点。
    /// </summary>
    internal static bool LooksLikeBuildFailure(string? output)
    {
        foreach (var line in SplitLines(output))
            if (IsFailureAnchor(line.Trim()))
                return true;
        return false;
    }

    /// <summary>
    /// 退出码非 0 是否只是「提示项」：解析出的诊断**一条 error 都没有**，且输出里
    /// 没有失败锚点（<see cref="LooksLikeBuildFailure"/>）。
    ///
    /// <para>flutter analyze 对 info / warning 也返回 1（`flutter analyze` 的 `--no-fatal-infos`
    /// 才关掉），而 `npm run lint` 里 eslint 同样可以配成对 warning 非 0。实测会话
    /// 20261203-105945：结果头写着「静态检查发现问题（退出码 1）」、下面一条 error 都没有，
    /// 模型转头去「修」别人本来没问题的代码，还改坏了 build.gradle。</para>
    ///
    /// <para>纯函数（不执行进程），供 E2E 直接断言。真正有 error 或失败锚点时返回 false——
    /// 「不能因为个例影响全局」：任何真失败都仍按失败渲染。</para>
    /// </summary>
    internal static bool IsAdvisoryOnly(int exitCode, string? output, bool cancelled = false)
        => exitCode != 0
            && !cancelled
            && !LooksLikeBuildFailure(output)
            && ParseDiagnostics(output) is { Count: > 0 } diags
            && diags.All(d => d.Severity != "error");

    /// <summary>
    /// 各构建器「失败原因」的固定行首。这些行本身往往就是唯一的原因说明，
    /// 且通常不含 <c>error</c> 字样，不能靠关键词碰运气。
    /// </summary>
    private static bool IsFailureAnchor(string trimmedLine)
        => (trimmedLine.StartsWith("Target ", StringComparison.Ordinal)
                && trimmedLine.Contains(" failed:", StringComparison.Ordinal))
            || trimmedLine.StartsWith("FAILURE: Build failed", StringComparison.Ordinal)
            || trimmedLine.StartsWith("BUILD FAILED", StringComparison.Ordinal)
            || trimmedLine.StartsWith("* What went wrong:", StringComparison.Ordinal)
            || trimmedLine.StartsWith("Execution failed for task ", StringComparison.Ordinal)
            || trimmedLine.StartsWith("> A failure occurred while executing ", StringComparison.Ordinal)
            || trimmedLine.StartsWith("[ERROR]", StringComparison.Ordinal)
            || trimmedLine.StartsWith("Unhandled exception", StringComparison.Ordinal)
            // Vite / Rollup：失败原因以 `error during build:` 或 `Could not resolve …` 开头，
            // 锚点行本身不含 error 关键词的形态（`✗ Build failed in 1.2s`）也要认。
            // 旧实现漏掉它们，run_build 的失败只回「未能解析出诊断 + 输出尾部」，
            // 模型得再花几步去日志里找那一行真正的原因。
            || trimmedLine.StartsWith("error during build", StringComparison.Ordinal)
            || (trimmedLine.Contains("Build failed in ", StringComparison.Ordinal)
                && trimmedLine.Length <= 80)   // 防止把正文里引用了这句话的长行当锚点
            || trimmedLine.Contains("Could not resolve", StringComparison.Ordinal)
            || trimmedLine.Contains("Failed to resolve import", StringComparison.Ordinal);

    /// <summary>
    /// 找到第一个失败锚点，返回「锚点 + 少量前置清单 + 后续原因块」。
    /// 前置清单是定位线索（哪几个文件触发的），但一次失败能列几十行，只留最后几条并注明省略数。
    /// </summary>
    private static string? ExtractAnchoredFailure(string[] lines)
    {
        const int keepListEntries = 6;
        const int maxAnchorBlock = 12;

        for (var i = 0; i < lines.Length; i++)
        {
            if (!IsFailureAnchor(lines[i].Trim()))
                continue;

            var sb = new StringBuilder();

            var start = i;
            while (start > 0 && IsListEntry(lines[start - 1]))
                start--;
            var listCount = i - start;
            if (listCount > keepListEntries)
                sb.Append("（另有 ").Append(listCount - keepListEntries).Append(" 行同类清单未列出，详见日志）\n");
            for (var k = Math.Max(start, i - keepListEntries); k < i; k++)
                sb.AppendLine(lines[k].TrimEnd());

            // 锚点之后是原因块（异常消息常换行续写）。遇到空行或 Gradle 的 `* Try:` 样板就停；
            // **不在下一个锚点处截断**：`* What went wrong:` 下面紧跟的
            // `Execution failed for task …` / `> Process …` 才是原因本体。
            // 调用栈也一样停：`    at transform (file.js:1:2)` 帧只解释「在哪炸的」，
            // 原因（`error during build:` 之后的 unresolved import / 解析错误）在锚点下方，
            // 让栈帧占掉 12 行预算等于把唯一有用的一行挤出窗口。
            var end = i;
            while (end < lines.Length && end - i < maxAnchorBlock)
            {
                if (end > i)
                {
                    var cur = lines[end].Trim();
                    if (cur.Length == 0 || IsBoilerplate(cur) || IsStackFrame(cur)) break;
                }
                sb.AppendLine(lines[end].TrimEnd());
                end++;
            }
            return sb.ToString().Trim();
        }
        return null;
    }

    /// <summary>
    /// 失败块之后一定出现的样板提示（Gradle 的 <c>* Try:</c>、<c>* Get more help</c>…），
    /// 它们不解释原因，不该占掉输出预算。
    /// </summary>
    private static bool IsBoilerplate(string trimmedLine)
        => trimmedLine.StartsWith("* Try:", StringComparison.Ordinal)
            || trimmedLine.StartsWith("* Get more help", StringComparison.Ordinal)
            || trimmedLine.StartsWith("> Run with ", StringComparison.Ordinal)
            || trimmedLine == "BUILD FAILED"
            || trimmedLine.StartsWith("BUILD FAILED in ", StringComparison.Ordinal)
            || (trimmedLine.Contains("actionable task", StringComparison.OrdinalIgnoreCase)
                && trimmedLine.Contains("executed", StringComparison.OrdinalIgnoreCase));

    /// <summary>
    /// 调用栈帧：Node/Bun 的 <c>    at fn (/a/b.js:1:2)</c>、.NET 的 <c>   at X.Y() in …</c>、
    /// Java 的 <c>\tat com.x.Y</c>。只认「at + 带行号/括号」的形态，
    /// 避免把普通英文句子（<c>at least …</c>）误判成栈帧。
    /// </summary>
    internal static bool IsStackFrame(string trimmedLine)
    {
        if (trimmedLine.Length < 6 || !trimmedLine.StartsWith("at ", StringComparison.Ordinal))
            return false;
        // :<数字> 是绝大多数语言的「文件:行[:列]」标记
        for (var i = 3; i < trimmedLine.Length - 1; i++)
        {
            if (trimmedLine[i] == ':' && char.IsAsciiDigit(trimmedLine[i + 1]))
                return true;
        }
        // 没有行号时：以右括号收尾（`at handleError (...)`) ，或 .NET 的 ` in <path>:line …`
        return trimmedLine.EndsWith(')')
            || trimmedLine.Contains(" in ", StringComparison.Ordinal);
    }

    /// <summary>锚点前置的「清单行」形态：<c>  - file:///…</c>、<c>  * …</c>。</summary>
    private static bool IsListEntry(string line)
    {
        var t = line.TrimStart();
        return t.StartsWith("- ", StringComparison.Ordinal) || t.StartsWith("* ", StringComparison.Ordinal);
    }

    private static bool IsSectionHeader(string line)
    {
        var t = line.Trim();
        return t.Length >= 8 && t.StartsWith("--- ", StringComparison.Ordinal)
            && t.EndsWith(" ---", StringComparison.Ordinal);
    }

    private static string[] SplitLines(string? output)
        => string.IsNullOrEmpty(output) ? [] : output.Replace("\r\n", "\n").Replace('\r', '\n').Split('\n');

    /// <summary>统计一段输出里含 error / 错误 的行数（grep 日志低产出提示直接用）。</summary>
    internal static int CountErrorLines(string? output)
    {
        if (string.IsNullOrEmpty(output)) return 0;
        var n = 0;
        foreach (var line in SplitLines(output))
        {
            if (line.Contains("error", StringComparison.OrdinalIgnoreCase)
                || line.Contains("错误", StringComparison.Ordinal))
                n++;
        }
        return n;
    }

    /// <summary>警告区最多列多少条（折叠后的组数，不是原始条数）。</summary>
    private const int MaxWarningGroups = 10;

    /// <summary>单条诊断消息的长度上限：源文件路径/泛型签名长的告警会写到几百字符，挤掉后面的条目。</summary>
    private const int MaxDiagnosticMessageChars = 300;

    /// <summary>
    /// 把「同文件 + 同代码」的重复警告折叠成一条（保留首条与出现次数）。纯函数，供测试。
    ///
    /// 只折叠**有错误码**的条目：没有代码就无法判断两行是不是同一个问题，
    /// 硬按文件名合并会把不同原因的警告合成一条。
    /// </summary>
    internal static IReadOnlyList<(Diagnostic Diagnostic, int Count)> FoldRepeatedWarnings(
        IReadOnlyList<Diagnostic> warnings)
    {
        var result = new List<(Diagnostic Diagnostic, int Count)>();
        var index = new Dictionary<string, int>(StringComparer.OrdinalIgnoreCase);
        foreach (var d in warnings)
        {
            if (d.Code.Length == 0)
            {
                result.Add((d, 1));
                continue;
            }
            var key = d.Code + "\0" + d.File;
            if (index.TryGetValue(key, out var at))
                result[at] = (result[at].Diagnostic, result[at].Count + 1);
            else
            {
                index[key] = result.Count;
                result.Add((d, 1));
            }
        }
        return result;
    }

    private string FormatDiagnostic(Diagnostic d)
        => FormatDiagnosticLine(d, d.File.Length == 0 ? "" : ShortenPath(d.File));

    /// <summary>渲染一条诊断（纯函数，<paramref name="displayFile"/> 由调用方给成已缩短的路径）。</summary>
    internal static string FormatDiagnosticLine(Diagnostic d, string displayFile)
    {
        var location = string.IsNullOrEmpty(displayFile)
            ? ""
            : $"{displayFile}{(d.Line > 0 ? $":{d.Line}" : "")} ";
        var code = d.Code.Length > 0 ? $"{d.Code}: " : "";
        var message = d.Message.Length > MaxDiagnosticMessageChars
            ? d.Message[..MaxDiagnosticMessageChars] + "…"
            : d.Message;
        return $"{location}{code}{message}";
    }

    private void AppendLogPath(StringBuilder sb, string? logPath)
    {
        if (logPath is not null)
            sb.AppendLine($"完整日志: {logPath}");
    }

    private string ShortenPath(string path)
    {
        try
        {
            var full = Path.GetFullPath(path);
            if (IsUnder(full, _workingRoot))
                return Path.GetRelativePath(_workingRoot, full).Replace('\\', '/');
        }
        catch { /* 非法路径原样展示 */ }
        return path.Replace('\\', '/');
    }

    private static string Tail(string? output, int lines)
    {
        if (string.IsNullOrWhiteSpace(output))
            return "";
        var all = output.Replace("\r\n", "\n").Split('\n').Where(l => l.Trim().Length > 0).ToArray();
        var tail = all.Skip(Math.Max(0, all.Length - lines));
        return string.Join("\n", tail).TrimEnd();
    }

    private static string Trim(string text)
        => text.Length <= MaxReplyChars
            ? text.TrimEnd()
            : text[..MaxReplyChars] + $"\n…（输出已截断至 {MaxReplyChars} 字符，完整内容见日志文件）";
}
