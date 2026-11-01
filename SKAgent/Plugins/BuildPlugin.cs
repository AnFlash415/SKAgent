using System.ComponentModel;
using System.Diagnostics;
using System.Text;
using System.Text.Json;
using System.Text.RegularExpressions;
using Microsoft.SemanticKernel;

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
public sealed class BuildPlugin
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
    internal sealed record BuildProject(
        BuildKind Kind, string Root, string Target, string Display, string? Error = null);

    /// <summary>一条可执行的命令计划（不含 shell）。</summary>
    internal sealed record CommandPlan(
        string FileName, IReadOnlyList<string> Arguments, string WorkingDirectory, string Display);

    /// <summary>
    /// 从 <paramref name="startDir"/> 开始向上最多 <see cref="MaxDetectDepth"/> 层找项目标记。
    /// 找不到返回 null（调用方给出「未检测到项目」提示）。
    /// </summary>
    internal static BuildProject? Detect(string startDir, VerificationGoal goal)
    {
        if (string.IsNullOrWhiteSpace(startDir) || !Directory.Exists(startDir))
            return null;

        var dir = Path.GetFullPath(startDir);
        for (var depth = 0; depth <= MaxDetectDepth; depth++)
        {
            if (TryDetectIn(dir, goal) is { } found)
                return found;
            var parent = Path.GetDirectoryName(dir);
            if (string.IsNullOrEmpty(parent) || parent == dir)
                break;
            dir = parent;
        }
        return null;
    }

    private static BuildProject? TryDetectIn(string dir, VerificationGoal goal)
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
            var script = goal switch
            {
                VerificationGoal.Build => "build",
                VerificationGoal.Test => "test",
                _ => "lint",
            };
            var has = HasNpmScript(pkg, script, out var broken);
            if (broken is not null)
                return new BuildProject(BuildKind.Npm, dir, "package.json", "Node / package.json", broken);
            if (!has)
                return new BuildProject(BuildKind.Npm, dir, "package.json", "Node / package.json",
                    $"package.json 里没有 \"{script}\" 脚本，无法执行{(goal == VerificationGoal.Build ? "构建" : goal == VerificationGoal.Test ? "测试" : "静态检查")}。");
            return new BuildProject(BuildKind.Npm, dir, "package.json", "Node / package.json");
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

    private static bool HasRuff(string dir, string? pyMarker)
    {
        if (File.Exists(Path.Combine(dir, "ruff.toml")) || File.Exists(Path.Combine(dir, ".ruff.toml")))
            return true;
        if (pyMarker is null || !Path.GetFileName(pyMarker).Equals("pyproject.toml", StringComparison.OrdinalIgnoreCase))
            return false;
        try { return File.ReadAllText(pyMarker).Contains("[tool.ruff", StringComparison.OrdinalIgnoreCase); }
        catch (IOException) { return false; }
    }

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

    /// <summary>按项目类型与目标生成命令计划（纯函数，E2E 直接断言）。</summary>
    internal static CommandPlan BuildPlan(BuildProject p, string configuration, string? platform = null)
    {
        var cfg = NormalizeConfiguration(configuration);
        return p.Kind switch
        {
            BuildKind.DotNet => new CommandPlan("dotnet",
                ["build", p.Target, "-c", cfg, "--nologo", "-v", "minimal"], p.Root,
                $"dotnet build {p.Target} -c {cfg}"),
            BuildKind.Npm => NpmPlan(p.Root, "build"),
            BuildKind.Cargo => new CommandPlan("cargo",
                cfg.Equals("Release", StringComparison.OrdinalIgnoreCase) ? ["build", "--release"] : ["build"], p.Root,
                cfg.Equals("Release", StringComparison.OrdinalIgnoreCase) ? "cargo build --release" : "cargo build"),
            BuildKind.Go => new CommandPlan("go", ["build", "./..."], p.Root, "go build ./..."),
            BuildKind.Flutter => FlutterPlan(p.Root,
                ["build", ResolveFlutterPlatform(platform).Platform, FlutterModeFlag(cfg)]),
            _ => new CommandPlan("python", ["-m", "pytest", "-q"], p.Root, "python -m pytest -q"),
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
            BuildKind.Npm => NpmPlan(p.Root, "test"),
            BuildKind.Cargo => new CommandPlan("cargo", ["test"], p.Root, "cargo test"),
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
            BuildKind.Npm => NpmPlan(p.Root, "lint"),
            BuildKind.Cargo => new CommandPlan("cargo", ["clippy", "--all-targets"], p.Root, "cargo clippy --all-targets"),
            BuildKind.Go => new CommandPlan("go", ["vet", "./..."], p.Root, "go vet ./..."),
            BuildKind.Flutter => FlutterPlan(p.Root, ["analyze"]),
            _ => new CommandPlan("python", ["-m", "ruff", "check", "."], p.Root, "python -m ruff check ."),
        };
    }

    private static CommandPlan NpmPlan(string root, string script)
    {
        // npm 是 .cmd 批处理，UseShellExecute=false 无法直接执行；经 cmd 调用且参数是我们的常量，无注入风险。
        return OperatingSystem.IsWindows()
            ? new CommandPlan("cmd.exe", ["/c", $"npm run {script}"], root, $"npm run {script}")
            : new CommandPlan("npm", ["run", script], root, $"npm run {script}");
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

    private static readonly Regex RxMsBuildDiag = new(
        @"^(?<file>[^()\r\n]+)\((?<line>\d+),(?<col>\d+)\)\s*:\s*(?<sev>error|warning)\s+(?<code>[A-Za-z]+\d+)\s*:\s*(?<msg>.+?)\s*(?:\[[^\]]*\])?\s*$",
        RegexOptions.Compiled | RegexOptions.IgnoreCase);

    // 文件段必须容得下 Windows 盘符（C:\…），用惰性 .+? 而不是排除冒号
    private static readonly Regex RxColonDiag = new(
        @"^(?<file>.+?):(?<line>\d+):(?<col>\d+):\s*(?<sev>error|warning)\s*:\s*(?<msg>.+?)\s*(?:\[[^\]]*\])?\s*$",
        RegexOptions.Compiled | RegexOptions.IgnoreCase);

    // 两种无行列号形式：
    //   "C:\…\A.csproj : error NETSDK1004: …"（项目级，前缀可含盘符）
    //   "error NU1101: …"（裸错误码，没有前缀）
    private static readonly Regex RxBareDiag = new(
        @"^(?:(?<prefix>.*?)\s*:\s*)?(?<sev>error|warning)\s+(?<code>[A-Za-z]+\d+)\s*:\s*(?<msg>.+?)\s*(?:\[[^\]]*\])?\s*$",
        RegexOptions.Compiled | RegexOptions.IgnoreCase);

    // Dart / Flutter analyze："  error • message • lib/main.dart:10:5 • avoid_print"
    private static readonly Regex RxDartAnalyze = new(
        @"^\s*(?<sev>error|warning|info)\s+•\s+(?<msg>.+?)\s+•\s+(?<file>[^•]+?):(?<line>\d+):(?<col>\d+)\s+•\s*(?<code>\S*)\s*$",
        RegexOptions.Compiled | RegexOptions.IgnoreCase);

    /// <summary>
    /// 从构建输出里提取诊断：支持 MSBuild <c>file(line,col): error CSxxxx: msg</c>、
    /// GCC/clang <c>file:line:col: error: msg</c>、Rust <c>error[E0308]: msg</c>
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
            else if (RxDartAnalyze.Match(line) is { Success: true } md)
            {
                // Dart 把提示分 error/warning/info；info 也代表需要处理的问题，统一按 warning 展示
                var sev = md.Groups["sev"].Value.Equals("error", StringComparison.OrdinalIgnoreCase) ? "error" : "warning";
                d = new Diagnostic(sev, md.Groups["code"].Value.Trim(), md.Groups["msg"].Value.Trim(),
                    md.Groups["file"].Value.Trim(),
                    ParseInt(md.Groups["line"].Value), ParseInt(md.Groups["col"].Value));
            }
            else if (RxBareDiag.Match(line) is { Success: true } m3)
            {
                var prefix = m3.Groups["prefix"].Value.Trim();
                // 只接受「项目文件 : error XXX」这种前缀，避免把正文里的 error 误当诊断
                var isProjectPrefix = prefix.Length == 0
                    || prefix.EndsWith(".csproj", StringComparison.OrdinalIgnoreCase)
                    || prefix.EndsWith(".fsproj", StringComparison.OrdinalIgnoreCase)
                    || prefix.EndsWith(".vbproj", StringComparison.OrdinalIgnoreCase);
                if (isProjectPrefix && !line.Contains(": warning:", StringComparison.OrdinalIgnoreCase))
                    d = new Diagnostic(m3.Groups["sev"].Value.ToLowerInvariant(), m3.Groups["code"].Value.ToUpperInvariant(),
                        m3.Groups["msg"].Value.Trim(), "", 0, 0);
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

    /// <summary>测试结果摘要。</summary>
    internal sealed record TestSummary(int Passed, int Failed, int Skipped, int Total, IReadOnlyList<string> Failures);

    private static readonly Regex RxDotnetSummary = new(
        @"Failed:\s*(?<failed>\d+)\s*,\s*Passed:\s*(?<passed>\d+)\s*,\s*Skipped:\s*(?<skipped>\d+)\s*,\s*Total:\s*(?<total>\d+)",
        RegexOptions.Compiled | RegexOptions.IgnoreCase);

    private static readonly Regex RxJestSummary = new(
        @"Tests:\s*(?:(?<failed>\d+)\s+failed,\s*)?(?:(?<skipped>\d+)\s+(?:skipped|todo),\s*)?(?:(?<passed>\d+)\s+passed,\s*)?(?<total>\d+)\s+total",
        RegexOptions.Compiled | RegexOptions.IgnoreCase);

    private static readonly Regex RxCargoSummary = new(
        @"test result:\s*(?:ok|FAILED)\.\s*(?<passed>\d+)\s+passed;\s*(?<failed>\d+)\s+failed;\s*(?<skipped>\d+)\s+ignored",
        RegexOptions.Compiled | RegexOptions.IgnoreCase);

    // Flutter test 进度行："00:05 +2 -1: Some tests failed."（+通过 -失败 ~跳过）
    private static readonly Regex RxFlutterProgress = new(
        @"^\d{2,}:\d{2}\s+\+(?<passed>\d+)(?:\s+-(?<failed>\d+))?(?:\s+~(?<skipped>\d+))?\s*:",
        RegexOptions.Compiled | RegexOptions.Multiline);

    // Flutter test 失败用例："00:05 +1 -1: test/widget_test.dart: counter increments [E]"
    private static readonly Regex RxFlutterFailure = new(
        @"^\d{2,}:\d{2}\s+\+\d+(?:\s+-\d+)?(?:\s+~\d+)?\s*:\s*(?<name>.+?)\s*\[E\]\s*$",
        RegexOptions.Compiled | RegexOptions.Multiline);

    private static readonly Regex RxDotnetFailure = new(
        @"^\s*(?:Failed|失败)\s+(?<name>.+?)\s*(?:\[|\(|$)",
        RegexOptions.Compiled | RegexOptions.IgnoreCase);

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

        // dotnet（VSTest）
        if (RxDotnetSummary.Match(text) is { Success: true } dotnet)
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
    [KernelFunction("run_build")]
    [ToolContract("编译项目并提取错误位置",
        "改完代码先跑一次 run_build：直接看 文件:行: 错误码 去修，不要靠猜或整篇重读。",
        "失败时先修 error 再看 warning；不要反复重跑同一条命令。",
        Quiet = true)]
    [Description("编译当前项目（自动识别 .NET / Node / Rust / Go / Flutter）。返回错误与警告数量、前若干条 file:line 定位，完整日志落盘到临时目录。Flutter 项目可用 platform 指定构建平台（默认 apk）。")]
    public async Task<string> RunBuildAsync(
        [Description("可选：目标目录/解决方案/项目文件（相对工作目录），默认自动探测")] string? target = null,
        [Description("可选：构建配置，默认 Release（.NET 的 -c；cargo 用 Release 加 --release；Flutter 支持 Release/Debug/Profile）")] string configuration = "Release",
        [Description("可选：Flutter 构建平台（apk/appbundle/web/windows/ios/macos/linux/aar），默认 apk；其它项目忽略")] string? platform = null,
        [Description("可选：超时毫秒数，默认 300000（5 分钟）")] int timeoutMs = 300000,
        CancellationToken cancellationToken = default)
    {
        var (project, error) = ResolveProject(target, VerificationGoal.Build);
        if (error is not null)
            return error;
        var (flutterPlatform, platformError) = ResolveFlutterPlatform(platform);
        if (project!.Kind == BuildKind.Flutter && platformError is not null)
            return platformError;
        var plan = BuildPlan(project, configuration, flutterPlatform);
        var run = await RunAsync(plan, timeoutMs, "build", cancellationToken);

        var sb = new StringBuilder();
        sb.AppendLine(run.Cancelled
            ? $"构建已中断（用时 {run.Elapsed.TotalSeconds:F1}s）"
            : $"构建{(run.ExitCode == 0 ? "成功" : "失败")}（退出码 {run.ExitCode}，用时 {run.Elapsed.TotalSeconds:F1}s）");
        sb.AppendLine($"项目: {project!.Display}");
        sb.AppendLine($"命令: {plan.Display}");
        AppendAbortLine(sb, run, timeoutMs);

        AppendDiagnostics(sb, run.Output, run.ExitCode != 0);
        AppendLogPath(sb, run.LogPath);
        return Trim(sb.ToString());
    }

    /// <summary>运行测试并解析结果。</summary>
    [KernelFunction("run_tests")]
    [ToolContract("运行测试并解析结果",
        "改完逻辑后跑一次，直接看失败用例名去修；只跑相关用例时传 filter。",
        "测试失败先看失败用例与断言消息，不要反复全量重跑。",
        Quiet = true)]
    [Description("运行当前项目的测试（自动识别 dotnet test / npm test / cargo test / go test / pytest / flutter test），返回通过/失败/跳过数量与失败用例清单。可用 filter 只跑匹配的用例。")]
    public async Task<string> RunTestsAsync(
        [Description("可选：目标目录/解决方案/项目文件（相对工作目录），默认自动探测")] string? target = null,
        [Description("可选：只跑匹配的用例（dotnet --filter / pytest -k / go -run / Flutter --name），Node 忽略此参数")] string? filter = null,
        [Description("可选：构建配置，默认 Release")] string configuration = "Release",
        [Description("可选：超时毫秒数，默认 600000（10 分钟）")] int timeoutMs = 600000,
        CancellationToken cancellationToken = default)
    {
        var (project, error) = ResolveProject(target, VerificationGoal.Test);
        if (error is not null)
            return error;
        var plan = TestPlan(project!, configuration, filter);
        var run = await RunAsync(plan, timeoutMs, "test", cancellationToken);

        var sb = new StringBuilder();
        sb.AppendLine(run.Cancelled
            ? $"测试已中断（用时 {run.Elapsed.TotalSeconds:F1}s）"
            : $"测试{(run.ExitCode == 0 ? "通过" : "失败")}（退出码 {run.ExitCode}，用时 {run.Elapsed.TotalSeconds:F1}s）");
        sb.AppendLine($"项目: {project!.Display}");
        sb.AppendLine($"命令: {plan.Display}");
        AppendAbortLine(sb, run, timeoutMs);

        var summary = ParseTestSummary(run.Output);
        if (summary is null)
        {
            sb.AppendLine("未能解析测试汇总，以下为输出尾部：");
            sb.AppendLine(Tail(run.Output, 40));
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
            if (summary.Failed == 0 && summary.Passed == 0 && run.ExitCode != 0)
                sb.AppendLine("--- 输出尾部 ---\n" + Tail(run.Output, 30));
        }

        // 失败但没有任何用例名时，把错误片段也带上（编译失败/找不到测试等）
        if (run.ExitCode != 0 && (summary is null || summary.Failed == 0))
            AppendDiagnostics(sb, run.Output, true);

        AppendLogPath(sb, run.LogPath);
        return Trim(sb.ToString());
    }

    /// <summary>静态检查（格式/风格），不修改文件。</summary>
    [KernelFunction("run_lint")]
    [ToolContract("静态检查（只报告不修改）",
        "提交前可选执行：.NET 用 dotnet format --verify-no-changes，Node 用 lint 脚本，Python 用 ruff，Rust 用 clippy，Go 用 go vet，Flutter 用 flutter analyze。",
        "它只报告问题，不会自动改文件；按提示改完再重跑。",
        Quiet = true)]
    [Description("对当前项目做静态检查（.NET: dotnet format --verify-no-changes；Node: npm run lint；Python: ruff；Rust: clippy；Go: go vet；Flutter: flutter analyze）。只报告不修改文件。")]
    public async Task<string> RunLintAsync(
        [Description("可选：目标目录/解决方案/项目文件（相对工作目录），默认自动探测")] string? target = null,
        [Description("可选：超时毫秒数，默认 600000（10 分钟）")] int timeoutMs = 600000,
        CancellationToken cancellationToken = default)
    {
        var (project, error) = ResolveProject(target, VerificationGoal.Lint);
        if (error is not null)
            return error;
        var plan = LintPlan(project!, "Release");
        var run = await RunAsync(plan, timeoutMs, "lint", cancellationToken);

        var sb = new StringBuilder();
        sb.AppendLine(run.Cancelled
            ? $"静态检查已中断（用时 {run.Elapsed.TotalSeconds:F1}s）"
            : $"静态检查{(run.ExitCode == 0 ? "通过" : "发现问题")}（退出码 {run.ExitCode}，用时 {run.Elapsed.TotalSeconds:F1}s）");
        sb.AppendLine($"项目: {project!.Display}");
        sb.AppendLine($"命令: {plan.Display}");
        AppendAbortLine(sb, run, timeoutMs);

        var diags = ParseDiagnostics(run.Output);
        if (diags.Count > 0)
            AppendDiagnostics(sb, run.Output, run.ExitCode != 0);
        else if (run.ExitCode != 0)
        {
            sb.AppendLine("--- 输出尾部 ---");
            sb.AppendLine(Tail(run.Output, 40));
        }
        else if (run.Output.Trim().Length > 0)
        {
            sb.AppendLine("--- 输出 ---");
            sb.AppendLine(Tail(run.Output, 20));
        }

        AppendLogPath(sb, run.LogPath);
        return Trim(sb.ToString());
    }

    // ---------------------------------------------------------------
    // 执行层
    // ---------------------------------------------------------------

    private sealed record RunResult(int ExitCode, string Output, bool TimedOut, TimeSpan Elapsed,
        string? LogPath, bool Cancelled = false);

    private (BuildProject? Project, string? Error) ResolveProject(string? target, VerificationGoal goal)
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

        var project = Detect(start, goal);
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

    /// <summary>超时 / 用户中断的提示行（构建、测试、静态检查三处共用同一口径）。</summary>
    private static void AppendAbortLine(StringBuilder sb, RunResult run, int timeoutMs)
    {
        if (run.Cancelled)
            sb.AppendLine("⚠ 已被用户中断（Ctrl+C），已终止进程树。");
        else if (run.TimedOut)
            sb.AppendLine($"⚠ 超时（>{timeoutMs}ms），已终止进程树。");
    }

    private async Task<RunResult> RunAsync(CommandPlan plan, int timeoutMs, string tag,
        CancellationToken cancellationToken = default)
    {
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
        foreach (var arg in plan.Arguments)
            psi.ArgumentList.Add(arg);

        var sw = Stopwatch.StartNew();
        try
        {
            using var proc = new Process { StartInfo = psi };
            proc.Start();
            var outTask = ReadToEndBytesAsync(proc.StandardOutput.BaseStream);
            var errTask = ReadToEndBytesAsync(proc.StandardError.BaseStream);

            // 超时与「用户 Ctrl+C」走同一条中断路径：长构建 / 长测试再也不必干等到 timeoutMs。
            using var cts = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
            cts.CancelAfter(timeout);
            var timedOut = false;
            var cancelled = false;
            try
            {
                await proc.WaitForExitAsync(cts.Token);
            }
            catch (OperationCanceledException)
            {
                cancelled = cancellationToken.IsCancellationRequested;
                timedOut = !cancelled;
                try { proc.Kill(entireProcessTree: true); } catch { }
                try { await proc.WaitForExitAsync(CancellationToken.None); } catch { }
                // 被杀之后管道可能还被 MSBuild 节点 / 测试宿主占着：最多等 1 秒收尾，
                // 拿不到就当没有输出——不能让一次中断把整轮卡死在这里。
                await Task.WhenAny(Task.WhenAll(outTask, errTask), Task.Delay(1000));
            }

            byte[] stdout, stderr;
            if (cancelled || timedOut)
            {
                stdout = outTask.IsCompletedSuccessfully ? outTask.Result : [];
                stderr = errTask.IsCompletedSuccessfully ? errTask.Result : [];
            }
            else
            {
                stdout = await outTask;
                stderr = await errTask;
            }
            // 剥掉 ANSI 颜色序列：诊断提取用行首锚定正则，`\x1b[31m` 会被吞进 file/prefix 分组
            // （项目级错误的 prefix 判定因此失败 → 漏检），消息尾部还会残留 `\x1b[0m`。
            // 落盘的完整日志也留给模型 read_file 读，带转义只是噪声。
            var output = CommandPlugin.StripAnsi(FileSystemPlugin.DecodeWithEncoding(stdout).Text
                         + FileSystemPlugin.DecodeWithEncoding(stderr).Text);
            sw.Stop();

            var logPath = TrySpill(tag, plan.Display, output);
            return new RunResult(cancelled || timedOut ? -1 : proc.ExitCode, output, timedOut,
                sw.Elapsed, logPath, cancelled);
        }
        catch (Exception ex)
        {
            sw.Stop();
            return new RunResult(-1, $"启动失败: {ex.Message}", false, sw.Elapsed, null);
        }
    }

    private static async Task<byte[]> ReadToEndBytesAsync(Stream stream)
    {
        using var ms = new MemoryStream();
        var buffer = new byte[81920];
        int read;
        while ((read = await stream.ReadAsync(buffer)) > 0)
            ms.Write(buffer, 0, read);
        return ms.ToArray();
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

    private void AppendDiagnostics(StringBuilder sb, string output, bool preferErrors)
    {
        var diags = ParseDiagnostics(output);
        var errors = diags.Where(d => d.Severity == "error").ToList();
        var warnings = diags.Where(d => d.Severity == "warning").ToList();

        if (diags.Count == 0)
        {
            if (preferErrors)
            {
                var tail = Tail(output, 40);
                if (tail.Length > 0)
                    sb.AppendLine("--- 输出尾部 ---").AppendLine(tail);
            }
            return;
        }

        sb.AppendLine($"错误 {errors.Count} 个、警告 {warnings.Count} 个");
        if (errors.Count > 0)
        {
            sb.AppendLine("--- 错误 ---");
            foreach (var d in errors.Take(MaxDiagnostics))
                sb.AppendLine(FormatDiagnostic(d));
            if (errors.Count > MaxDiagnostics)
                sb.AppendLine($"（还有 {errors.Count - MaxDiagnostics} 个错误未列出，详见日志）");
        }
        if (warnings.Count > 0 && errors.Count == 0)
        {
            sb.AppendLine("--- 警告 ---");
            foreach (var d in warnings.Take(10))
                sb.AppendLine(FormatDiagnostic(d));
            if (warnings.Count > 10)
                sb.AppendLine($"（还有 {warnings.Count - 10} 个警告未列出，详见日志）");
        }
    }

    private string FormatDiagnostic(Diagnostic d)
    {
        var location = d.File.Length == 0
            ? ""
            : $"{ShortenPath(d.File)}{(d.Line > 0 ? $":{d.Line}" : "")} ";
        var code = d.Code.Length > 0 ? $"{d.Code}: " : "";
        return $"{location}{code}{d.Message}";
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
