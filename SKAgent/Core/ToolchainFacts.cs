using System.Diagnostics;
using System.Text;

namespace SKAgent.Core;

/// <summary>
/// 本机工具链常识：**程序算出来**的「工具在哪、包会被装到哪里」，注入系统提示供模型直接引用。
///
/// 为什么需要（实测会话 20261116-075936）：用户说「我已执行过 npx rea-agents@latest setup」，
/// 模型于是要找「rea 装在哪」。它没有任何关于包管理器落盘位置的知识，只能写
/// <c>Get-ChildItem -Recurse -Depth 6</c> 在 <c>%USERPROFILE%</c> 和 Android SDK 缓存里捞，
/// 一次吐出 7.5MB，请求估算从 64k 冲到 79k（maxTokens 16384），真答案
/// （<c>npx …@latest</c> 本身就是免安装用法，包在 <c>_npx\&lt;hash&gt;</c> 缓存里、退出即可能被回收）
/// 反而被埋掉。这不是模型不听话，是**它被要求知道一件程序可以算出来的事**。
///
/// **面向所有机器，不面向本机**：不能把某台设备上装了什么写死。这里探的是三条通用线索——
/// <list type="number">
///   <item>**PATH**：几乎所有安装器都会把可执行文件放进 PATH。扫 PATH 就能发现「这台机器上
///         node / python / go 分别在哪」，不必预判安装位置，新设备上也成立；</item>
///   <item>**环境变量**：各生态都有自述位置的变量（CARGO_HOME / GOMODCACHE / NUGET_PACKAGES /
///         PNPM_HOME / NPM_CONFIG_PREFIX …），用户把包装到别处时就是靠它们；</item>
///   <item>**跨平台默认布局**：Windows 的 <c>%APPDATA%\npm</c> 与 Unix 的 <c>/usr/local/lib/node_modules</c>
///         都是「默认值」，只在目录确实存在时才当作事实。</item>
/// </list>
/// 外加一张**自述命令表**（<see cref="SelfReportCheatSheet"/>）：上面三条都没命中时，让模型直接问
/// 工具本人（<c>npm root -g</c> / <c>go env GOMODCACHE</c> / <c>pnpm store path</c>…）——
/// 这比任何写死的路径表都更能覆盖新机器，也比递归遍历磁盘快几个数量级。
///
/// 设计约束：
/// <list type="bullet">
///   <item>**零进程**：只看环境变量 + 文件系统存在性。实测 9 个版本探测进程要 6.2 秒，
///         放启动路径上等于每次开窗都卡一下；这里的总开销是几十次 stat（PATH 每条目录 × 十来个名字）。</item>
///   <item>**纯函数**：<see cref="Build"/> 接受环境变量字典与两个存在性谓词，无副作用，E2E 可直接断言；
///         真实环境由 <see cref="CurrentEnvironment"/> 提供。</item>
///   <item>**只报存在的**：目录/文件不存在就不写这一行，避免把「可能的位置」当成事实让模型去撞。</item>
///   <item>**写清「哪些是推导的」**：npm prefix 可以被 npmrc 改掉，版本管理器还会切换同一路径指向的版本；
///         提示里给出各生态的核对命令，不当成绝对事实。</item>
/// </list>
/// </summary>
internal static class ToolchainFacts
{
    /// <summary>系统提示分节名。改名时 E2E 3.259 会失败，<c>CommandPlugin</c> 的提示里也引用了「本机工具链」。</summary>
    internal const string SectionName = "本机工具链（程序探测；找不到时按各生态的自述命令去问）";

    /// <summary>JDK 目录在 <see cref="Facts.Stores"/> 里的标签（<see cref="FillBuildEnvironment"/> 也按它取）。</summary>
    internal const string JdkLabel = "Java home（gradle / flutter build 需要 JAVA_HOME 指向这里）";

    /// <summary>Android SDK 目录在 <see cref="Facts.Stores"/> 里的标签。</summary>
    internal const string AndroidSdkLabel = "Android SDK（sdk.dir / ANDROID_HOME）";

    /// <summary>PATH 上找的一个可执行文件（名字 + 绝对路径）。</summary>
    internal sealed record ToolFact(string Name, string Location);

    /// <summary>一个包/缓存目录（标签 + 绝对路径）。</summary>
    internal sealed record StoreFact(string Label, string Path);

    /// <summary>
    /// 一份探测结果：<paramref name="Tools"/> 是 PATH 上真实存在的可执行文件，
    /// <paramref name="Stores"/> 是确认存在的包目录/缓存，<paramref name="VersionManagers"/> 是环境变量暴露的版本管理器。
    /// 前两者都只含「确认存在」的项。
    /// </summary>
    internal sealed record Facts(IReadOnlyList<ToolFact> Tools, IReadOnlyList<StoreFact> Stores,
        IReadOnlyList<string> VersionManagers)
    {
        /// <summary>至少探到一项。没有时 <see cref="Format"/> 只输出机器无关的自述命令表。</summary>
        internal bool Any => Tools.Count > 0 || Stores.Count > 0 || VersionManagers.Count > 0;

        /// <summary>取某个可执行文件的绝对路径（没探到返回 null）。</summary>
        internal string? Executable(string name)
            => Tools.FirstOrDefault(t => string.Equals(t.Name, name, StringComparison.OrdinalIgnoreCase))?.Location;

        /// <summary>取某个目录（没探到返回 null）。</summary>
        internal string? Store(string label)
            => Stores.FirstOrDefault(s => s.Label == label)?.Path;
    }

    /// <summary>
    /// 在 PATH 上找这些可执行文件。刻意精简：<c>npx</c> 随 npm、<c>pip</c> 随 python，
    /// 真正有「装在哪」歧义的才需要各自一行。
    /// </summary>
    private static readonly string[] ProbeNames =
        ["node", "npm", "pnpm", "yarn", "bun", "python", "py", "go", "cargo", "dotnet", "java", "git", "docker"];

    /// <summary>PATH 最多看多少条目录（极长的 PATH 常见于多层版本管理器，全扫是浪费）。</summary>
    private const int MaxPathEntries = 48;

    /// <summary>
    /// 探测本机工具链。纯函数：只读 <paramref name="env"/>、只调两个存在性谓词。
    /// </summary>
    /// <param name="env">环境变量快照（建议大小写不敏感）。</param>
    /// <param name="fileExists">文件是否存在；默认 <see cref="File.Exists(string?)"/>。</param>
    /// <param name="dirExists">目录是否存在；默认 <see cref="Directory.Exists(string?)"/>。</param>
    /// <param name="windows">按哪套布局推导；默认当前系统（E2E 用它模拟两种平台）。</param>
    internal static Facts Build(IReadOnlyDictionary<string, string> env,
        Func<string, bool>? fileExists = null,
        Func<string, bool>? dirExists = null,
        bool? windows = null,
        Func<string, IReadOnlyList<string>>? listDirs = null)
    {
        var win = windows ?? OperatingSystem.IsWindows();
        fileExists ??= File.Exists;
        dirExists ??= Directory.Exists;
        // 只用于「一个目录下装了多个 JDK」的布局（Program Files\Java、/usr/lib/jvm）；
        // 默认列真实目录，E2E 可注入假实现保持纯函数。
        listDirs ??= path =>
        {
            try { return Directory.EnumerateDirectories(path).ToList(); }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { return []; }
        };

        string? Get(string name)
            => env.TryGetValue(name, out var v) && !string.IsNullOrWhiteSpace(v)
                ? v.Trim().Trim('"').TrimEnd('\\', '/')
                : null;

        // 不用 Path.Combine：它按**运行平台**的分隔符拼接，而这里要按 <paramref name="win"/> 指定的
        // 目标平台拼（E2E 在 Windows 上模拟 Unix 布局；将来做交叉诊断同样需要）。
        // 每一段里混用的 '\' 与 '/' 先拆开、再用目标分隔符接回去。
        var sep = win ? '\\' : '/';
        string Combine(string? root, params string[] parts)
        {
            if (string.IsNullOrWhiteSpace(root)) return "";
            var sb = new StringBuilder(root.TrimEnd('\\', '/'));
            foreach (var part in parts)
                foreach (var segment in part.Split(['\\', '/'], StringSplitOptions.RemoveEmptyEntries))
                    sb.Append(sep).Append(segment);
            return sb.Length == 0 ? "" : sb.ToString();
        }

        string? ExistingDir(string? path)
            => string.IsNullOrWhiteSpace(path) ? null : dirExists(path) ? path : null;

        string? ExistingFile(string? path)
            => string.IsNullOrWhiteSpace(path) ? null : fileExists(path) ? path : null;

        // ---------- ① PATH 扫描：新设备上最通用的一条线索 ----------
        var pathDirs = PathDirectories(env, win);
        var found = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        foreach (var dir in pathDirs)
        {
            if (found.Count == ProbeNames.Length) break;
            foreach (var name in ProbeNames)
            {
                if (found.ContainsKey(name)) continue;
                if (FindIn(dir, name, win, fileExists) is { } hit) found[name] = hit;
            }
        }
        // 按固定顺序输出，避免系统提示每轮因哈希顺序抖动（影响前缀缓存）。
        var tools = ProbeNames.Where(found.ContainsKey).Select(n => new ToolFact(n, found[n])).ToList();

        // ---------- ② 用户目录与各类「数据/缓存」根 ----------
        var home = Get("HOME") ?? Get("USERPROFILE")
            ?? (Get("HOMEDRIVE") is { } drive && Get("HOMEPATH") is { } homePath ? drive + homePath : null);
        var appData = Get("APPDATA") ?? (win ? Combine(home, "AppData", "Roaming") : null);
        var userData = win
            ? Get("LOCALAPPDATA") ?? Combine(home, "AppData", "Local")
            : Get("XDG_DATA_HOME") ?? Combine(home, ".local", "share");
        var userCache = win ? userData : Get("XDG_CACHE_HOME") ?? Combine(home, ".cache");

        var stores = new List<StoreFact>();

        void AddStore(string label, string? path, bool isDirectory)
        {
            if (string.IsNullOrWhiteSpace(path)) return;
            var hit = isDirectory ? ExistingDir(path) : ExistingFile(path);
            if (hit is not null) stores.Add(new StoreFact(label, hit));
        }

        // ---------- ③ npm / npx ----------
        // 缓存的默认位置两个平台不同：Windows 在 %LOCALAPPDATA%\npm-cache，Unix 在 ~/.npm
        // （**不是** ~/.cache/npm —— npm 不用 XDG 布局）。
        var npmCache = ExistingDir(Get("NPM_CONFIG_CACHE"))
            ?? ExistingDir(win ? Combine(userData, "npm-cache") : Combine(home, ".npm"));

        // 全局前缀：先看用户显式配置，再看「node 自己所在的安装目录」，最后看各平台默认。
        // Unix 上全局包在 <prefix>/lib/node_modules，Windows 上在 <prefix>\node_modules。
        var nodePath = found.GetValueOrDefault("node");
        var nodeDir = nodePath is null ? null : ParentOf(nodePath, sep);
        var prefixCandidates = new List<string>();
        if (Get("NPM_CONFIG_PREFIX") is { } configuredPrefix) prefixCandidates.Add(configuredPrefix);
        if (nodeDir is not null)
        {
            // Unix 的 node 在 <prefix>/bin/node，Windows 的 node 就在 <prefix> 里。
            prefixCandidates.Add(win ? nodeDir : ParentOf(nodeDir, sep) ?? nodeDir);
            prefixCandidates.Add(nodeDir);
        }
        if (win)
        {
            if (Get("ProgramFiles") is { } pf) prefixCandidates.Add(Combine(pf, "nodejs"));
            if (appData is not null) prefixCandidates.Add(Combine(appData, "npm"));
        }
        else
        {
            prefixCandidates.Add("/usr/local");
            prefixCandidates.Add(Combine(home, ".npm-global"));
        }
        string ModulesUnder(string prefix) => Combine(prefix, win ? "node_modules" : "lib/node_modules");
        var npmPrefix = prefixCandidates.Where(p => !string.IsNullOrWhiteSpace(p))
            .Distinct(StringComparer.OrdinalIgnoreCase)
            .FirstOrDefault(p => dirExists(ModulesUnder(p)));

        // node 安装目录：PATH 上 node 的父目录（版本管理器下它是 shim，故只作为线索）。
        AddStore("node 安装目录", nodeDir, isDirectory: true);
        AddStore("npm 全局前缀", npmPrefix, isDirectory: true);
        AddStore("npm 全局包目录（`npm ls -g` 看的就是这里）", npmPrefix is null ? null : ModulesUnder(npmPrefix), isDirectory: true);
        AddStore("npm 缓存", npmCache, isDirectory: true);
        // npx 的临时安装：`npx -y pkg@latest` 每次解析到一个 <hash> 子目录，
        // 用完不保证保留——「npx 跑过的包找不到」多半就在这，而不是没装。
        AddStore("npx 临时安装缓存（`npx -y pkg@latest` 装到这里）",
            npmCache is null ? null : Combine(npmCache, "_npx"), isDirectory: true);

        // ---------- ④ 其它生态 ----------
        // pnpm：PNPM_HOME 是用户显式设的，优先采信；否则按平台默认根。
        // **store 不猜**：它能被 pnpm config 改到任意盘（实测本机在 E:\.pnpm-store），
        // 按默认布局写一条不存在的路径等于给模型一个新的错误答案；让模型用 `pnpm store path` 问。
        var pnpmHome = ExistingDir(Get("PNPM_HOME"))
            ?? ExistingDir(Combine(userData, "pnpm"));
        AddStore("pnpm 全局包目录", pnpmHome is null ? null : Combine(pnpmHome, "global"), isDirectory: true);

        AddStore("yarn 全局包目录",
            win ? Combine(userData, "Yarn", "Data", "global", "node_modules")
                : Combine(userData, "yarn", "global", "node_modules"), isDirectory: true);

        // Python 装在自有目录时（Windows 官方安装器的典型布局），site-packages 是可推导的；
        // 系统级/发行版 Python 的布局依赖版本号，交给自述命令。
        var pythonDir = found.GetValueOrDefault("python") is { } pyPath ? ParentOf(pyPath, sep) : null;
        var pythonExeDir = found.GetValueOrDefault("py") is { } pyLauncher ? ParentOf(pyLauncher, sep) : null;
        AddStore("Python 安装目录", pythonDir ?? pythonExeDir, isDirectory: true);
        AddStore("Python site-packages",
            pythonDir is null ? null : Combine(pythonDir, win ? "Lib" : "lib", "site-packages"), isDirectory: true);

        var cargoHome = ExistingDir(Get("CARGO_HOME"))
            ?? ExistingDir(Combine(home, ".cargo"));
        AddStore("Cargo home", cargoHome, isDirectory: true);
        AddStore("Cargo registry（crates 源码）", cargoHome is null ? null : Combine(cargoHome, "registry"), isDirectory: true);

        // Go：GOMODCACHE 优先，其次 GOPATH/pkg/mod（GOPATH 可能是多路径，取第一条），最后 ~/go。
        var goPath = Get("GOPATH")?.Split(win ? ';' : ':', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries)
            .FirstOrDefault();
        var goModCache = ExistingDir(Get("GOMODCACHE"))
            ?? (goPath is null ? null : ExistingDir(Combine(goPath, "pkg", "mod")))
            ?? ExistingDir(Combine(home, "go", "pkg", "mod"));
        AddStore("Go module 缓存（GOMODCACHE）", goModCache, isDirectory: true);

        AddStore("NuGet 包缓存", ExistingDir(Get("NUGET_PACKAGES")) ?? Combine(home, ".nuget", "packages"), isDirectory: true);
        AddStore("Gradle 缓存", Combine(ExistingDir(Get("GRADLE_USER_HOME")) ?? Combine(home, ".gradle"), "caches"), isDirectory: true);
        AddStore("Maven 本地仓库", Combine(home, ".m2", "repository"), isDirectory: true);
        AddStore("pip 缓存", ExistingDir(Get("PIP_CACHE_DIR")) ?? Combine(userCache, "pip"), isDirectory: true);

        // ---------- ⑤ JDK 与 Android SDK ----------
        // Gradle（含 flutter build / gradlew）只认 JAVA_HOME，而 SDKMAN / Android Studio 自带的
        // JRE 往往不在 PATH 上：实测会话 20261203-105945 里 gradlew 直接报
        // 「JAVA_HOME is not set」，模型只好用 wmic 猜出 Android Studio 的 jre 路径再逐条命令写死——
        // 换台机器就废。这里按「环境变量 → PATH 上的 java → 各安装器的默认布局」依次探。
        var javaHome = ExistingDir(Get("JAVA_HOME"));
        if (javaHome is null && found.GetValueOrDefault("java") is { } javaPath)
        {
            // <home>\bin\java.exe（Unix 为 <home>/bin/java）：上一级就是 home
            var bin = ParentOf(javaPath, sep);
            if (bin is not null && ParentOf(bin, sep) is { } homeOfJava) javaHome = ExistingDir(homeOfJava);
        }
        if (javaHome is null)
        {
            var jdkCandidates = win
                ? new[]
                {
                    Get("ProgramFiles") is { } pf ? Combine(pf, "Java") : "",
                    Get("LOCALAPPDATA") is { } la ? Combine(la, "Programs", "Android Studio", "jre") : "",
                    Get("ProgramFiles") is { } pf2 ? Combine(pf2, "Android", "Android Studio", "jre") : "",
                    Get("LOCALAPPDATA") is { } la2 ? Combine(la2, "Programs", "Android Studio", "jbr") : "",
                    Combine(home, ".jdks"),
                    Combine(home, ".sdkman", "candidates", "java", "current"),
                }
                : new[]
                {
                    "/Applications/Android Studio.app/Contents/jbr/Contents/Home",
                    "/usr/lib/jvm",
                    Combine(home, ".sdkman", "candidates", "java", "current"),
                    "/opt/homebrew/opt/openjdk",
                    "/usr/local/opt/openjdk",
                };
            // Program Files\Java 与 /usr/lib/jvm 是**目录套目录**（多个 JDK），取第一个有 bin 的子目录
            foreach (var root in jdkCandidates.Where(r => !string.IsNullOrWhiteSpace(r)))
            {
                if (dirExists(Combine(root, "bin"))) { javaHome = root; break; }
                if (!dirExists(root)) continue;
                var sub = listDirs(root).OrderBy(d => d, StringComparer.OrdinalIgnoreCase)
                    .FirstOrDefault(d => dirExists(Combine(d, "bin")));
                if (sub is not null) { javaHome = sub; break; }
            }
        }
        AddStore(JdkLabel, javaHome, isDirectory: true);

        var androidSdk = ExistingDir(Get("ANDROID_HOME"))
            ?? ExistingDir(Get("ANDROID_SDK_ROOT"))
            ?? ExistingDir(win ? Combine(userData, "Android", "Sdk") : "")
            ?? ExistingDir(win ? "" : Combine(home, "Library", "Android", "sdk"))
            ?? ExistingDir(win ? "" : Combine(home, "Android", "Sdk"));
        AddStore(AndroidSdkLabel, androidSdk, isDirectory: true);

        // ---------- ⑥ 版本管理器：同一路径可能指向不同版本，值得单独提醒 ----------
        var managers = new List<string>();
        foreach (var (envName, label) in new[]
                 {
                     ("NVM_HOME", "nvm-windows"), ("NVM_SYMLINK", "nvm-windows"), ("NVM_DIR", "nvm"),
                     ("FNM_DIR", "fnm"), ("VOLTA_HOME", "volta"), ("ASDF_DATA_DIR", "asdf"),
                     ("PYENV_ROOT", "pyenv"), ("MISE_DATA_DIR", "mise"),
                 })
            if (Get(envName) is { } dir && dirExists(dir) && !managers.Contains(label))
                managers.Add(label);

        return new Facts(tools, stores, managers);
    }

    /// <summary>当前进程的环境变量快照（大小写不敏感的副本，便于纯函数按 Windows 习惯取键）。</summary>
    internal static IReadOnlyDictionary<string, string> CurrentEnvironment()
    {
        var dict = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        foreach (System.Collections.DictionaryEntry entry in Environment.GetEnvironmentVariables())
            if (entry.Key is string key && entry.Value is string value)
                dict[key] = value;
        return dict;
    }

    /// <summary>
    /// 各生态「自述位置」的命令。**这是覆盖新机器的兜底**：不依赖任何预判路径，
    /// 工具自己装在哪、包缓存在哪，它自己最清楚。与机器无关，因此每次都注入。
    /// </summary>
    internal const string SelfReportCheatSheet =
        "找不到时用各生态**自述位置**的命令问它本人（比递归找可靠得多）：\n"
        + "- Node/npm：`npm root -g`、`npm config get prefix`；`npx -y pkg@latest` 是**免安装**用法，"
        + "包临时落在 npm 缓存的 `_npx` 下，跑完不保证保留——用户说「我跑过 setup」不等于本机有常驻安装。\n"
        + "- pnpm：`pnpm root -g`、`pnpm store path`；yarn：`yarn global dir`。\n"
        + "- Python：`py -3 -c \"import sys,site;print(sys.executable);print(*site.getsitepackages(),sep='\\n')\"`"
        + "（Unix 用 `python3`；装了依赖却 import 不到，先比对这里和 `pip -V` 指向的解释器是否同一个）。\n"
        + "- Go：`go env GOMODCACHE GOPATH`；Cargo：`cargo --version`，包缓存看 `CARGO_HOME`（默认 `~/.cargo/registry`）。\n"
        + "- .NET：`dotnet --info`；NuGet 包默认在 `~/.nuget/packages`，可被 `NUGET_PACKAGES` 改。\n"
        + "- Java：Maven 用 `mvn help:evaluate -Dexpression=settings.localRepository -q -DforceStdout`；"
        + "Gradle 用 `~/.gradle/caches`（可被 `GRADLE_USER_HOME` 改）。\n"
        + "- JDK / Android：Gradle 只认 `JAVA_HOME`——PATH 上有 `java` 不代表 gradlew 能用。"
        + "JDK 位置问 `java -XshowSettings:properties -version`（看 `java.home`），"
        + "Android SDK 问 `flutter doctor -v` 的「Android SDK at …」行、或读 `android/local.properties` 的 `sdk.dir`。"
        + "Android Studio 自带的 JRE 在安装目录的 `jre`（新版 macOS/Linux 为 `jbr/Contents/Home`）。";

    /// <summary>渲染成系统提示分节正文。始终非空（自述命令表与机器无关）。</summary>
    internal static string Format(Facts facts)
    {
        var sb = new StringBuilder();
        sb.Append("要找「某个工具/某个包装在哪」，先看这里；这里没有的，用下面各生态的自述命令核对。\n");

        if (facts is not null && facts.Any)
        {
            sb.Append("\n**程序按 PATH 与环境变量探到的**（只列确认存在的）：\n");
            foreach (var tool in facts.Tools)
                sb.Append("- ").Append(tool.Name).Append("：").Append(tool.Location).Append('\n');
            foreach (var store in facts.Stores)
                sb.Append("- ").Append(store.Label).Append("：").Append(store.Path).Append('\n');
            if (facts.VersionManagers.Count > 0)
                sb.Append("- 版本管理器：").Append(string.Join("、", facts.VersionManagers))
                  .Append("（切换版本后同一路径指向的版本会变，以命令自述为准）\n");
        }

        sb.Append('\n').Append(SelfReportCheatSheet).Append('\n');
        sb.Append("\n要点：\n");
        sb.Append("① 按名字找可执行文件，先 `where <名字>`（Unix 用 `command -v <名字>`，PowerShell 用 `Get-Command <名字>`），毫秒级。\n");
        sb.Append("② 按内容找用 grep 工具的 path 参数收窄目录，按文件名找用 glob。\n");
        sb.Append("③ **不要做无界递归遍历**（`Get-ChildItem -Recurse` / `dir /s` / `find /` 从用户主目录或整盘开始）：")
          .Append("一次能吐几 MB，上下文装不下，截断后留下的恰好是最无关的开头。真要遍历就限定具体目录 + `-Filter` + 只输出命中行，`-Depth` 压到 2 以内。\n");
        sb.Append("④ 上面「探到的」是**默认布局下的推导值**：npm prefix 可被 npmrc 改、包管理器可被重装到别的盘。")
          .Append("不确定就用自述命令问，不要凭记忆断言。");
        return sb.ToString();
    }

    /// <summary>探测当前机器并渲染。</summary>
    internal static string BuildCurrent() => Format(Build(CurrentEnvironment()));

    /// <summary>
    /// 给构建子进程补上 Gradle / Flutter 真正依赖的环境变量：<c>JAVA_HOME</c> 与
    /// <c>ANDROID_HOME</c>/<c>ANDROID_SDK_ROOT</c>。
    ///
    /// <para>为什么程序补而不是教模型写：Gradle 只认 <c>JAVA_HOME</c>，PATH 上有 <c>java</c>
    /// 不代表 gradlew 能用。实测会话 20261203-105945 里 gradlew 报「JAVA_HOME is not set」，
    /// 模型用 <c>wmic</c> 猜出 Android Studio 自带的 JRE 后把绝对路径写进了每条命令——
    /// 换台机器就废。这里用同一份探测结果（<see cref="Build"/>）补进子进程环境：
    /// 用户自己设了就不覆盖，探不到就不补（绝不写死某台设备的路径）。</para>
    ///
    /// <para>纯函数：只改传入的 <see cref="ProcessStartInfo.Environment"/>，不读进程环境。</para>
    /// </summary>
    /// <param name="psi">即将启动的构建进程。</param>
    /// <param name="facts">探测结果；为 null 时跳过。</param>
    /// <returns>补进去了哪些变量（供结果里注明来源，E2E 直接断言）。</returns>
    internal static IReadOnlyList<string> FillBuildEnvironment(ProcessStartInfo psi, Facts? facts)
    {
        var applied = new List<string>();
        if (facts is null) return applied;

        var jdk = facts.Store(JdkLabel);
        if (jdk is not null && !HasEnvironment(psi, "JAVA_HOME"))
        {
            psi.Environment["JAVA_HOME"] = jdk;
            applied.Add($"JAVA_HOME={jdk}");
        }

        var sdk = facts.Store(AndroidSdkLabel);
        if (sdk is not null)
        {
            if (!HasEnvironment(psi, "ANDROID_HOME"))
            {
                psi.Environment["ANDROID_HOME"] = sdk;
                applied.Add($"ANDROID_HOME={sdk}");
            }
            if (!HasEnvironment(psi, "ANDROID_SDK_ROOT"))
                psi.Environment["ANDROID_SDK_ROOT"] = sdk;
        }
        return applied;

        static bool HasEnvironment(ProcessStartInfo psi, string name)
            => psi.Environment.TryGetValue(name, out var v) && !string.IsNullOrWhiteSpace(v);
    }

    // ================= 内部工具 =================

    /// <summary>PATH 展开成目录列表（去空、去重、展开 %VAR% / ~，最多 <see cref="MaxPathEntries"/> 条）。</summary>
    private static IReadOnlyList<string> PathDirectories(IReadOnlyDictionary<string, string> env, bool win)
    {
        var raw = env.TryGetValue("PATH", out var p) && !string.IsNullOrWhiteSpace(p) ? p : null;
        if (raw is null) return [];

        var home = env.TryGetValue("HOME", out var h) ? h
            : env.TryGetValue("USERPROFILE", out var up) ? up : null;
        var sep = win ? '\\' : '/';
        var result = new List<string>();
        foreach (var part in raw.Split(win ? ';' : ':',
                     StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries))
        {
            var dir = Expand(part.Trim('"'), env);
            if (dir.Length == 0) continue;
            // 展开失败的变量（引用不存在的键）整条丢掉：留着字面量 `%FOO%` 只会在文件系统里空撞。
            if (dir.Contains('%') || dir.Contains("${", StringComparison.Ordinal)) continue;
            // ~ 展开：用目标平台的分隔符接，不能借 Path.Combine（见 Build 里的说明）。
            if (home is not null && (dir == "~" || dir.StartsWith("~/", StringComparison.Ordinal)
                                                  || dir.StartsWith("~\\", StringComparison.Ordinal)))
                dir = dir.Length <= 1 ? home : home.TrimEnd('\\', '/') + sep + dir[2..].TrimStart('\\', '/');
            if (!result.Contains(dir, StringComparer.OrdinalIgnoreCase)) result.Add(dir);
            if (result.Count >= MaxPathEntries) break;
        }
        return result;
    }

    /// <summary>取父目录（按目标平台分隔符，不借 <see cref="Path.GetDirectoryName(string)"/>）。</summary>
    private static string? ParentOf(string path, char sep)
    {
        var trimmed = path.TrimEnd('\\', '/');
        var index = trimmed.LastIndexOfAny(['\\', '/']);
        if (index <= 0) return null;                      // 没有分隔符，或只有根（"C:\" / "/usr"）
        var parent = trimmed[..index];
        return parent.Length == 0 ? null : parent;
    }

    /// <summary>展开 <c>%VAR%</c> / <c>${VAR}</c>（PATH 里偶尔残留未展开的变量）。</summary>
    private static string Expand(string raw, IReadOnlyDictionary<string, string> env)
    {
        if (raw.IndexOf('%') < 0 && raw.IndexOf('$') < 0) return raw;
        var sb = new StringBuilder(raw.Length);
        for (var i = 0; i < raw.Length; i++)
        {
            if (raw[i] == '%'
                && raw.IndexOf('%', i + 1) is var end && end > i + 1
                && env.TryGetValue(raw[(i + 1)..end].Trim(), out var value))
            {
                sb.Append(value);
                i = end;
                continue;
            }
            if (raw[i] == '$' && i + 1 < raw.Length && raw[i + 1] == '{'
                && raw.IndexOf('}', i + 2) is var close && close > i + 2
                && env.TryGetValue(raw[(i + 2)..close].Trim(), out var braced))
            {
                sb.Append(braced);
                i = close;
                continue;
            }
            sb.Append(raw[i]);
        }
        return sb.ToString();
    }

    /// <summary>在某个 PATH 目录里找可执行文件（Windows 依次试 .exe/.cmd/.bat/无扩展名）。</summary>
    private static string? FindIn(string dir, string name, bool win, Func<string, bool> fileExists)
    {
        ReadOnlySpan<string> extensions = win ? [".exe", ".cmd", ".bat", ""] : [""];
        foreach (var ext in extensions)
        {
            var candidate = dir.TrimEnd('\\', '/') + (win ? '\\' : '/') + name + ext;
            if (fileExists(candidate)) return candidate;
        }
        return null;
    }
}
