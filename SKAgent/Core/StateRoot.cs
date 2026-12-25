using System.Security.Cryptography;
using System.Text;

namespace SKAgent.Core;

/// <summary>
/// 运行时状态目录（会话 / 检查点 / 输入历史 / 权限 / 钩子）的解析与旧位置迁移。
///
/// **为什么不放在运行目录（bin/&lt;配置&gt;/net10.0/）**：那里是构建产物目录，
/// <c>dotnet clean</c>、删除 bin、换构建配置都会把它清掉——而里面装的是**用户数据**。
/// 真实事故：一次 <c>rm -rf bin</c> 直接抹掉了整份会话记录与代码检查点。
/// Claude Code 把会话放在 <c>~/.claude/projects/&lt;项目&gt;/</c> 也是同一个道理：二进制可以重装，数据不能丢。
///
/// 默认位置（可用配置 <see cref="AgentSettings.StateDir"/> 覆盖）：
/// <c>~/.skagent/&lt;项目名&gt;-&lt;8位哈希&gt;/</c>（三个平台统一，与 Claude Code 的 <c>~/.claude/</c> 同理：
/// 一个用户级点目录，一眼能找到、方便整体备份）。
/// 旧版本放在各平台的系统数据目录（Windows <c>%LOCALAPPDATA%\SKAgent\state</c>），
/// 首次启动由 <see cref="MigrateLegacyStateRoot"/> 复制到新位置（只复制、不删旧文件）。
/// 项目键带工作目录的路径哈希，不同项目各自独立；同一项目换 Debug/Release 构建共用一份状态。
///
/// 目录布局：
/// <code>
///   &lt;StateRoot&gt;/Sessions/*.jsonl              会话记录（/resume、/search、/export）
///   &lt;StateRoot&gt;/Sessions/input-history.jsonl   输入历史（↑/↓）
///   &lt;StateRoot&gt;/Sessions/checkpoints/&lt;会话ID&gt;/ 代码检查点（/rewind code）
///   &lt;StateRoot&gt;/permissions.json              /permissions 持久化增量
///   &lt;StateRoot&gt;/hooks.json                    /hooks 持久化增量
///   &lt;StateRoot&gt;/knowledge/*.md                知识库（note_knowledge 沉淀，旧位置 &lt;运行目录&gt;/Knowledge）
///   &lt;StateRoot&gt;/tools/                        工具登记清单 tools.json、.pids.json、&lt;name&gt;/NOTES.md
///   ~/.skagent/_index/&lt;项目键&gt;.json            跨项目索引（坐标卡，见 <see cref="ProjectIndex"/>）
/// </code>
///
/// 纯逻辑（只做路径计算与文件复制，无 Console 依赖），E2E 直接验证。
/// </summary>
public static class StateRoot
{
    /// <summary>会话子目录名（状态根下的固定布局）。</summary>
    public const string SessionsDirName = "Sessions";

    /// <summary>迁移完成标记（放在 Sessions 下，避免每次启动都重扫旧目录）。</summary>
    public const string MigrationMarkerName = ".migrated-from-bin";

    /// <summary>旧默认状态目录的迁移完成标记（放在状态根下）。</summary>
    public const string LegacyStateMarkerName = ".migrated-from-legacy-state";

    /// <summary>
    /// 解析状态根目录。
    /// </summary>
    /// <param name="workingRoot">当前要操作的目录（决定项目键，也是相对路径的基准）。</param>
    /// <param name="configured">
    /// 配置 <see cref="AgentSettings.StateDir"/>：空 = 用平台默认目录；
    /// 相对路径以 <paramref name="workingRoot"/> 为基准；绝对路径原样使用（可把状态放到别的盘）。
    /// </param>
    /// <param name="userHome">用户主目录（测试注入用；null = 按环境变量探测）。</param>
    public static string Resolve(string workingRoot, string? configured = null, string? userHome = null)
    {
        if (!string.IsNullOrWhiteSpace(configured))
        {
            var expanded = Environment.ExpandEnvironmentVariables(configured.Trim());
            return Path.GetFullPath(Path.IsPathRooted(expanded)
                ? expanded
                : Path.Combine(workingRoot, expanded));
        }

        return Path.Combine(DefaultBaseDir(userHome), ProjectKey(workingRoot));
    }

    /// <summary>
    /// 跨项目索引目录（<see cref="ProjectIndex"/> 的坐标卡存放处）。
    ///
    /// 默认布局下各项目目录与索引目录**平级**：<c>~/.skagent/_index/&lt;项目键&gt;.json</c>。
    /// 之所以不放在某个项目的状态根里：索引的全部意义就是「别的项目也看得见」，
    /// 放进项目目录等于又回到物理隔离。
    ///
    /// 配置了 <see cref="AgentSettings.StateDir"/> 时没有「键的同级」这个概念（那是单个项目自己的目录），
    /// 索引就放在它里面（<c>&lt;StateDir&gt;/_index</c>）——跨项目能力随之退化，
    /// 但不会往用户的工作目录里塞文件。
    /// </summary>
    public static string IndexDir(string workingRoot, string? configured = null, string? userHome = null)
        => string.IsNullOrWhiteSpace(configured)
            ? Path.Combine(DefaultBaseDir(userHome), ProjectIndex.DirName)
            : Path.Combine(Resolve(workingRoot, configured, userHome), ProjectIndex.DirName);

    /// <summary>
    /// 旧版默认状态根（升级到 <c>~/.skagent</c> 之前的位置）：按当前工作目录算出项目键，
    /// 逐个平台旧基目录探测，存在即返回（否则 null）。供一次性迁移使用。
    /// </summary>
    public static string? LegacyDefaultStateRoot(string workingRoot, string? userHome = null)
    {
        var key = ProjectKey(workingRoot);
        foreach (var baseDir in LegacyBaseDirs(userHome))
        {
            try
            {
                if (string.IsNullOrWhiteSpace(baseDir)) continue;
                var dir = Path.Combine(baseDir, "SKAgent", "state", key);
                if (Directory.Exists(dir)) return dir;
            }
            catch
            {
                // 路径非法/无权限：换下一个候选
            }
        }
        return null;
    }

    /// <summary>
    /// 把旧默认状态目录整体**复制**到新状态根（只复制、绝不删除旧文件）。
    /// 覆盖 Sessions/、checkpoints/、knowledge/、tools/、mcp/ 与 permissions.json / hooks.json / plugins.json。
    /// 幂等：目标已存在同名文件时以新位置为准；完成后落标记，之后不再重扫。
    /// </summary>
    /// <returns>实际复制的文件数（已迁移过 / 无旧目录时为 0）。</returns>
    public static int MigrateLegacyStateRoot(string? legacyRoot, string stateRoot, Action<string>? log = null)
    {
        if (string.IsNullOrWhiteSpace(legacyRoot) || string.IsNullOrWhiteSpace(stateRoot))
            return 0;
        if (SamePath(legacyRoot, stateRoot)) return 0;
        if (!Directory.Exists(legacyRoot)) return 0;

        var marker = Path.Combine(stateRoot, LegacyStateMarkerName);
        if (File.Exists(marker)) return 0;

        var copied = MigrateLegacyDirectory(legacyRoot, stateRoot, "*", log);
        try
        {
            Directory.CreateDirectory(stateRoot);
            File.WriteAllText(marker,
                $"{DateTime.Now:yyyy-MM-dd HH:mm:ss}{Environment.NewLine}",
                new UTF8Encoding(encoderShouldEmitUTF8Identifier: false));
        }
        catch
        {
            // 标记写不了只意味着下次多扫一遍，不影响数据
        }
        return copied;
    }

    /// <summary>
    /// 项目键：<c>&lt;目录名&gt;-&lt;路径哈希前8位&gt;</c>。
    /// 目录名只是让人一眼认出是哪个项目，真正保证互不冲突的是路径哈希。
    /// </summary>
    public static string ProjectKey(string workingRoot)
    {
        var normalized = Normalize(workingRoot);

        var name = SanitizeForPath(Path.GetFileName(normalized.TrimEnd('/')));
        if (name.Length == 0) name = "project";
        if (name.Length > 40) name = name[..40];

        var hash = Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(normalized)))
            .ToLowerInvariant()[..8];
        return $"{name}-{hash}";
    }

    /// <summary>
    /// 旧版本把会话写在运行目录里（<c>bin/&lt;配置&gt;/net10.0/Sessions</c>）。列出这些目录，
    /// 供一次性迁移与「跨构建查找」兜底使用（目录不存在的不返回，当前目录请调用方自行排除）。
    /// </summary>
    public static IReadOnlyList<string> LegacySessionDirs(string runtimeDir)
    {
        var result = new List<string>();
        if (string.IsNullOrWhiteSpace(runtimeDir)) return result;

        void Add(string dir)
        {
            if (string.IsNullOrWhiteSpace(dir)) return;
            if (!Directory.Exists(dir)) return;
            if (result.Contains(dir, StringComparer.OrdinalIgnoreCase)) return;
            result.Add(dir);
        }

        try
        {
            // 旧版布局：<运行目录>/Sessions
            Add(Path.Combine(runtimeDir, SessionsDirName));

            // bin/<配置>/<TFM>/ → 向上两级到 bin，扫所有配置与目标框架
            var current = new DirectoryInfo(Path.TrimEndingDirectorySeparator(runtimeDir));
            var binDir = current.Parent?.Parent;
            if (binDir is not null && binDir.Name.Equals("bin", StringComparison.OrdinalIgnoreCase))
            {
                foreach (var cfgDir in binDir.EnumerateDirectories())
                {
                    Add(Path.Combine(cfgDir.FullName, SessionsDirName)); // 扁平布局 bin/Debug/Sessions
                    foreach (var outDir in cfgDir.EnumerateDirectories())
                        Add(Path.Combine(outDir.FullName, SessionsDirName));
                }
            }
        }
        catch
        {
            // 目录枚举失败（权限/被占用）不该影响启动：拿不到旧目录就当作没有
        }

        return result;
    }

    /// <summary>
    /// 把旧版留在运行目录里的会话**复制**到新的状态目录（只复制，绝不删除/移动旧文件）。
    /// 已存在同名会话时以新位置为准（不覆盖）；带完成标记，迁移过一次就不再重扫。
    /// </summary>
    /// <returns>本次复制的会话文件 ID 列表（已迁移过或无事可做时为空）。</returns>
    public static IReadOnlyList<string> MigrateLegacySessions(
        string sessionsRoot, string runtimeDir, Action<string>? log = null)
    {
        var copied = new List<string>();
        if (string.IsNullOrWhiteSpace(sessionsRoot)) return copied;

        var marker = Path.Combine(sessionsRoot, MigrationMarkerName);
        if (File.Exists(marker)) return copied;

        // 旧位置一个都不存在（全新安装）→ 不落标记：以后真有旧会话出现时还能迁过来
        var legacyDirs = LegacySessionDirs(runtimeDir).Where(d => !SamePath(d, sessionsRoot)).ToList();
        if (legacyDirs.Count == 0) return copied;

        try
        {
            Directory.CreateDirectory(sessionsRoot);
        }
        catch (Exception ex)
        {
            log?.Invoke($"状态目录不可用（{sessionsRoot}）：{ex.Message}");
            return copied;
        }

        var hadError = false;
        foreach (var legacy in legacyDirs)
        {
            try
            {
                foreach (var file in Directory.EnumerateFiles(legacy, "*.jsonl"))
                {
                    var dest = Path.Combine(sessionsRoot, Path.GetFileName(file));
                    if (File.Exists(dest)) continue; // 新位置已有同名会话：以新的为准
                    try
                    {
                        File.Copy(file, dest, overwrite: false);
                        copied.Add(Path.GetFileNameWithoutExtension(file));
                    }
                    catch (Exception ex)
                    {
                        hadError = true;
                        log?.Invoke($"迁移 {file} 失败：{ex.Message}");
                    }
                }
            }
            catch (Exception ex)
            {
                hadError = true;
                log?.Invoke($"扫描旧会话目录 {legacy} 失败：{ex.Message}");
            }

            // 检查点跟着会话走，否则迁移过来的老会话不能 /rewind code
            if (!CopyDirectoryIfMissing(Path.Combine(legacy, "checkpoints"),
                    Path.Combine(sessionsRoot, "checkpoints"), log))
                hadError = true;
        }

        // 只有全部成功才落标记：下次启动还能重试（复制是幂等的，不会重复覆盖）
        if (!hadError)
        {
            try
            {
                File.WriteAllText(marker,
                    $"{DateTime.Now:yyyy-MM-dd HH:mm:ss}{Environment.NewLine}",
                    new UTF8Encoding(encoderShouldEmitUTF8Identifier: false));
            }
            catch
            {
                // 标记写不了只意味着下次多扫一遍，不影响数据
            }
        }

        return copied;
    }

    /// <summary>
    /// 把旧位置的一个文件**复制**到新位置（只复制，绝不删除或移动旧文件）。
    /// <para>
    /// 与 <see cref="MigrateLegacySessions"/> 同一套取舍：源不存在 / 目标已存在时什么都不做
    /// （幂等，以新位置为准），任何 IO 异常只记日志、不抛出——迁移失败不该让启动失败。
    /// </para>
    /// </summary>
    /// <returns>本次确实复制了文件返回 true；跳过或失败返回 false。</returns>
    public static bool MigrateLegacyFile(string sourceFile, string destFile, Action<string>? log = null)
    {
        if (string.IsNullOrWhiteSpace(sourceFile) || string.IsNullOrWhiteSpace(destFile))
            return false;

        try
        {
            if (!File.Exists(sourceFile) || File.Exists(destFile))
                return false;
            var dir = Path.GetDirectoryName(destFile);
            if (!string.IsNullOrEmpty(dir)) Directory.CreateDirectory(dir);
            File.Copy(sourceFile, destFile, overwrite: false);
            return true;
        }
        catch (Exception ex)
        {
            log?.Invoke($"迁移 {sourceFile} 失败：{ex.Message}");
            return false;
        }
    }

    /// <summary>
    /// 把旧位置的一个目录树**复制**到新位置（只复制，绝不删除或移动旧文件）。
    /// <para>
    /// 与 <see cref="MigrateLegacyFile"/> 同一套取舍：源不存在 / 目标已存在同名文件时什么都不做
    /// （幂等，以新位置为准），任何 IO 异常只记日志、不抛出——迁移失败不该让启动失败。
    /// </para>
    /// </summary>
    /// <param name="sourceDir">旧目录（通常是运行目录下的资源目录）。</param>
    /// <param name="destDir">新目录（状态目录下的对应位置）。</param>
    /// <param name="pattern">只复制匹配的文件（默认全部；如知识库用 <c>*.md</c> 跳过 .gitkeep）。</param>
    /// <param name="log">可选的日志回调。</param>
    /// <returns>本次实际复制的文件数（无可复制内容时为 0）。</returns>
    public static int MigrateLegacyDirectory(
        string sourceDir, string destDir, string pattern = "*", Action<string>? log = null)
    {
        if (string.IsNullOrWhiteSpace(sourceDir) || string.IsNullOrWhiteSpace(destDir))
            return 0;
        if (!Directory.Exists(sourceDir) || SamePath(sourceDir, destDir))
            return 0;

        var copied = 0;
        try
        {
            Directory.CreateDirectory(destDir);
            foreach (var file in Directory.EnumerateFiles(sourceDir, pattern, SearchOption.AllDirectories))
            {
                var target = Path.Combine(destDir, Path.GetRelativePath(sourceDir, file));
                if (File.Exists(target)) continue; // 新位置已有同名文件：以新的为准
                try
                {
                    var parent = Path.GetDirectoryName(target);
                    if (!string.IsNullOrEmpty(parent)) Directory.CreateDirectory(parent);
                    File.Copy(file, target, overwrite: false);
                    copied++;
                }
                catch (Exception ex)
                {
                    log?.Invoke($"迁移 {file} 失败：{ex.Message}");
                }
            }
        }
        catch (Exception ex)
        {
            log?.Invoke($"迁移目录 {sourceDir} 失败：{ex.Message}");
        }
        return copied;
    }

    // ------------------------------------------------------------------
    // 内部
    // ------------------------------------------------------------------

    /// <summary>
    /// 默认状态基目录：<c>~/.skagent</c>（三个平台统一）。
    /// 不再用 <c>%LOCALAPPDATA%</c>——那层路径既深又在“AppData\Local”下，用户很难找到、
    /// 也不便整体备份；点目录与 Claude Code 的 <c>~/.claude</c> 习惯一致。
    /// </summary>
    private static string DefaultBaseDir(string? userHome)
        => Path.Combine(userHome ?? UserHomeDir(), ".skagent");

    /// <summary>旧版默认状态基目录（按平台），仅用于升级时的一次性迁移探测。</summary>
    private static IEnumerable<string?> LegacyBaseDirs(string? userHome)
    {
        if (OperatingSystem.IsWindows())
        {
            var local = Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData);
            if (!string.IsNullOrWhiteSpace(local)) yield return local;
            var env = Environment.GetEnvironmentVariable("LOCALAPPDATA");
            if (!string.IsNullOrWhiteSpace(env)) yield return env;
        }
        else if (OperatingSystem.IsMacOS())
        {
            yield return Path.Combine(userHome ?? UserHomeDir(), "Library", "Application Support");
        }
        else
        {
            var xdg = Environment.GetEnvironmentVariable("XDG_STATE_HOME");
            yield return string.IsNullOrWhiteSpace(xdg)
                ? Path.Combine(userHome ?? UserHomeDir(), ".local", "state")
                : xdg;
        }
    }

    private static string UserHomeDir()
    {
        var home = Environment.GetFolderPath(Environment.SpecialFolder.UserProfile);
        if (!string.IsNullOrWhiteSpace(home)) return home;
        home = Environment.GetEnvironmentVariable("USERPROFILE")
            ?? Environment.GetEnvironmentVariable("HOME");
        return string.IsNullOrWhiteSpace(home) ? Path.GetTempPath() : home;
    }

    private static string Normalize(string path)
    {
        var full = Path.GetFullPath(path).Replace('\\', '/').TrimEnd('/');
        return OperatingSystem.IsWindows() ? full.ToLowerInvariant() : full;
    }

    private static string SanitizeForPath(string name)
    {
        var sb = new StringBuilder(name.Length);
        foreach (var ch in name)
        {
            if (char.IsLetterOrDigit(ch) || ch is '.' or '_' or '-')
                sb.Append(ch);
            else
                sb.Append('-');
        }

        // 合并连续连字符并去掉首尾（避免 Windows 不接受的名字与多余分隔）
        var cleaned = sb.ToString();
        while (cleaned.Contains("--", StringComparison.Ordinal))
            cleaned = cleaned.Replace("--", "-", StringComparison.Ordinal);
        return cleaned.Trim('-', '.', ' ');
    }

    private static bool SamePath(string a, string b)
    {
        try
        {
            return string.Equals(Path.GetFullPath(a), Path.GetFullPath(b), StringComparison.OrdinalIgnoreCase);
        }
        catch
        {
            return false;
        }
    }

    /// <summary>把目录树里缺失的文件补到目标（同名文件不覆盖）。全部成功返回 true。</summary>
    private static bool CopyDirectoryIfMissing(string source, string dest, Action<string>? log)
    {
        if (!Directory.Exists(source)) return true;
        var ok = true;
        try
        {
            foreach (var dir in Directory.EnumerateDirectories(source, "*", SearchOption.AllDirectories))
                Directory.CreateDirectory(Path.Combine(dest, Path.GetRelativePath(source, dir)));
            Directory.CreateDirectory(dest);

            foreach (var file in Directory.EnumerateFiles(source, "*", SearchOption.AllDirectories))
            {
                var target = Path.Combine(dest, Path.GetRelativePath(source, file));
                if (File.Exists(target)) continue;
                try
                {
                    File.Copy(file, target, overwrite: false);
                }
                catch (Exception ex)
                {
                    ok = false;
                    log?.Invoke($"迁移 {file} 失败：{ex.Message}");
                }
            }
        }
        catch (Exception ex)
        {
            ok = false;
            log?.Invoke($"迁移检查点目录 {source} 失败：{ex.Message}");
        }
        return ok;
    }
}
