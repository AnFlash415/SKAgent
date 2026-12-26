using System.Runtime.InteropServices;
using System.Text;
using System.Text.Encodings.Web;
using System.Text.Json;
using System.Text.Json.Nodes;
using SKAgent.Plugins;

namespace SKAgent.Core;

/// <summary>
/// <c>SKAgent --setup</c>：面向非开发人员的安装向导（打印现状 → 配置网关 → 可加入 PATH → 打印使用说明后退出）。
///
/// 设计要点：
///   - **不改会话逻辑**：在 Program.cs 里紧跟 --help/--version 之后提前退出，不建会话、不连网关、不进全屏；
///   - 配置写 **exe 同目录的 appsettings.json**（安装级基线，配一次所有项目通用），写前备份 <c>.bak</c>；
///   - PATH 只改**当前用户**级（Windows 写 HKCU\Environment，保留 REG_EXPAND_SZ 并广播 WM_SETTINGCHANGE），
///     幂等追加；Linux/macOS 只打印 <c>export PATH=...</c> 命令，不擅自改 shell 配置；
///   - 非交互（stdin 重定向）时跳过向导，只打印现状与使用说明；<c>--setup --check</c> 永远只读；
///   - 纯函数（<see cref="FormatStatus"/> / <see cref="UsageGuide"/> / <see cref="AppendPathEntry"/> /
///     <see cref="TryApplyGatewayConfig"/> 等）不碰 Console/环境，E2E 直接覆盖。
/// </summary>
public static class SetupCommand
{
    /// <summary>占位 API Key（appsettings.json 模板里的示例值）。</summary>
    public const string PlaceholderApiKey = "nvapi-123456";

    /// <summary>appsettings.json / 设置层的网关键（状态检查与覆盖提示用）。</summary>
    private static readonly string[] GatewayKeys = ["BaseUrl", "ApiKey", "Model"];

    private static readonly JsonSerializerOptions WriteOptions = new()
    {
        WriteIndented = true,
        Encoder = JavaScriptEncoder.UnsafeRelaxedJsonEscaping,
    };

    /// <summary>安装检查的输入快照（纯数据，便于 E2E 直接构造）。</summary>
    public sealed record SetupStatus(
        string ProgramDir,
        string AppSettingsPath,
        bool AppSettingsExists,
        string? BaseUrl,
        string? Model,
        string? ApiKey,
        bool InPath,
        IReadOnlyList<(string Path, IReadOnlyList<string> Keys)> Overrides);

    /// <summary>网关地址是否仍是模板占位值（本机 8318 网关、空白）。</summary>
    public static bool IsPlaceholderBaseUrl(string? url)
    {
        if (string.IsNullOrWhiteSpace(url)) return true;
        var text = url.Trim().ToLowerInvariant();
        return text.Contains("127.0.0.1:8318", StringComparison.Ordinal)
            || text.Contains("localhost:8318", StringComparison.Ordinal);
    }

    /// <summary>API Key 是否仍是模板占位值（空 / <see cref="PlaceholderApiKey"/> / 文档示例）。</summary>
    public static bool IsPlaceholderApiKey(string? key)
    {
        if (string.IsNullOrWhiteSpace(key)) return true;
        var text = key.Trim();
        return text.Equals(PlaceholderApiKey, StringComparison.OrdinalIgnoreCase)
            || text.Equals("your-api-key", StringComparison.OrdinalIgnoreCase)
            || text.Equals("api-key", StringComparison.OrdinalIgnoreCase);
    }

    /// <summary>PATH 里是否已包含 <paramref name="dir"/>（大小写与斜杠/反斜杠在 Windows 上归一）。</summary>
    public static bool IsInPath(string? pathValue, string dir, bool windows)
    {
        if (string.IsNullOrWhiteSpace(pathValue) || string.IsNullOrWhiteSpace(dir)) return false;
        var target = NormalizeDir(dir, windows);
        if (target.Length == 0) return false;
        var sep = windows ? ';' : ':';
        var comparison = windows ? StringComparison.OrdinalIgnoreCase : StringComparison.Ordinal;
        foreach (var raw in pathValue.Split(sep))
        {
            if (raw.Trim().Trim('"').Trim().Length == 0) continue;
            if (string.Equals(NormalizeDir(raw, windows), target, comparison))
                return true;
        }
        return false;
    }

    /// <summary>把目录追加到 PATH 字符串（已存在则原样返回；幂等，不重复、不多加分号）。</summary>
    public static string AppendPathEntry(string? existing, string dir, bool windows)
    {
        var entry = NormalizeDir(dir, windows);
        if (entry.Length == 0) return existing ?? "";
        if (IsInPath(existing, entry, windows)) return existing ?? "";
        if (string.IsNullOrWhiteSpace(existing)) return entry;
        var sep = windows ? ';' : ':';
        var trimmed = existing.TrimEnd();
        return trimmed.EndsWith(sep) ? trimmed + entry : trimmed + sep + entry;
    }

    /// <summary>一段设置 JSON 里是否写了网关键（顶层或 <c>AgentSettings</c> 包裹内都可，大小写不敏感）。</summary>
    public static IReadOnlyList<string> GatewayKeysInJson(string? json)
    {
        var found = new List<string>();
        if (string.IsNullOrWhiteSpace(json)) return found;
        try
        {
            using var doc = JsonDocument.Parse(json);
            var root = doc.RootElement;
            if (root.ValueKind != JsonValueKind.Object) return found;
            var target = root;
            if (root.TryGetProperty("AgentSettings", out var inner) && inner.ValueKind == JsonValueKind.Object)
                target = inner;
            foreach (var key in GatewayKeys)
            {
                foreach (var prop in target.EnumerateObject())
                {
                    if (string.Equals(prop.Name, key, StringComparison.OrdinalIgnoreCase))
                    {
                        found.Add(key);
                        break;
                    }
                }
            }
        }
        catch (JsonException)
        {
            // 坏 JSON 当没写（调用方另有 Error 处理）
        }
        return found;
    }

    /// <summary>
    /// 把非空的网关值写进 appsettings 文本（只改传了的键，保留其它字段与 <c>AgentSettings</c> 包裹）。
    /// 坏 JSON / 顶层非对象拒绝覆盖；空白值 = 保留原值。
    /// </summary>
    public static bool TryApplyGatewayConfig(
        string? existingJson, string? baseUrl, string? apiKey, string? model,
        out string newJson, out string? error)
    {
        newJson = existingJson ?? "";
        error = null;

        JsonObject root;
        if (string.IsNullOrWhiteSpace(existingJson))
        {
            root = new JsonObject();
        }
        else
        {
            JsonNode? node;
            try { node = JsonNode.Parse(existingJson); }
            catch (JsonException ex)
            {
                error = $"appsettings.json 不是有效 JSON，已拒绝覆盖：{ex.Message}";
                return false;
            }
            if (node is not JsonObject obj)
            {
                error = "appsettings.json 顶层必须是 JSON 对象，已拒绝覆盖";
                return false;
            }
            root = obj;
        }

        // appsettings.json 由 Program.cs 按 GetSection("AgentSettings") 绑定（键名大小写不敏感）：
        // 顶层裸字段读不到，所以统一保证包在 {"AgentSettings": {...}} 里；已有包裹键保持原拼写。
        // AgentSettings 存在却不是对象（字符串/数组）时拒绝覆盖，不能悄悄把用户写的东西冲掉。
        string? wrapperKey = null;
        foreach (var prop in root)
        {
            if (string.Equals(prop.Key, "AgentSettings", StringComparison.OrdinalIgnoreCase))
            {
                wrapperKey = prop.Key;
                break;
            }
        }
        JsonObject inner;
        if (wrapperKey is not null)
        {
            if (root[wrapperKey] is not JsonObject existingInner)
            {
                error = $"appsettings.json 里的 {wrapperKey} 不是 JSON 对象，已拒绝覆盖";
                return false;
            }
            inner = (JsonObject)existingInner.DeepClone();
        }
        else
        {
            wrapperKey = "AgentSettings";
            inner = new JsonObject();
        }
        root[wrapperKey] = inner;

        void Put(string name, string? value)
        {
            if (string.IsNullOrWhiteSpace(value)) return;
            var trimmed = value.Trim();
            // 保留文件里已有的键名大小写写法，没有就用 CLR 属性名
            var existingKey = inner.Select(p => p.Key)
                .FirstOrDefault(k => string.Equals(k, name, StringComparison.OrdinalIgnoreCase));
            if (existingKey is not null) inner.Remove(existingKey);
            inner[existingKey ?? name] = trimmed;
        }

        Put("BaseUrl", baseUrl);
        Put("ApiKey", apiKey);
        Put("Model", model);
        newJson = root.ToJsonString(WriteOptions) + "\n";
        return true;
    }

    /// <summary>现状检查文本（纯函数）：程序目录 / 配置文件 / 网关 / 模型 / API Key（不打印真实值）/ PATH / 覆盖提醒。</summary>
    public static string FormatStatus(SetupStatus status)
    {
        ArgumentNullException.ThrowIfNull(status);
        var sb = new StringBuilder();
        sb.AppendLine(CommandOutput.Section("SKAgent 安装检查"));
        sb.AppendLine(CommandOutput.Detail($"- 程序目录：{status.ProgramDir}"));
        sb.AppendLine(CommandOutput.Detail(
            $"- 配置文件：{status.AppSettingsPath}{(status.AppSettingsExists ? "" : "（不存在，配置时会创建）")}"));
        sb.AppendLine(CommandOutput.Detail($"- 网关地址：{DisplayOrEmpty(status.BaseUrl)}"));
        if (IsPlaceholderBaseUrl(status.BaseUrl))
            sb.AppendLine(CommandOutput.Warning(
                "- 网关地址仍是默认占位值，请改成你的 OpenAI 兼容网关地址（例: https://api.example.com/v1）"));
        sb.AppendLine(CommandOutput.Detail($"- 模型：{DisplayOrEmpty(status.Model)}"));
        if (IsPlaceholderApiKey(status.ApiKey))
            sb.AppendLine(CommandOutput.Warning($"- API Key 仍是占位值 {PlaceholderApiKey}，请改成你的 API Key"));
        else
            sb.AppendLine(CommandOutput.Detail($"- API Key：已设置（{status.ApiKey!.Trim().Length} 位字符）"));
        if (status.InPath)
            sb.AppendLine(CommandOutput.Success("- PATH：已包含程序目录（任意项目目录直接输入 SKAgent）"));
        else
            sb.AppendLine(CommandOutput.Hint(
                "- PATH：未包含程序目录（加入后可在任意目录直接输入 SKAgent；SKAgent --setup 或 SKAgent --setup --add-to-path）"));
        foreach (var (path, keys) in status.Overrides)
            sb.AppendLine(CommandOutput.Warning(
                $"- 当前目录的项目设置 {path} 含 {string.Join(" / ", keys)}：它会覆盖这里 appsettings.json 的值"));
        return sb.ToString();
    }

    /// <summary>把目录加入 PATH 的操作指引（非 Windows 给可直接粘贴的命令）。</summary>
    public static string PathInstructions(bool windows, string programDir)
    {
        var dir = NormalizeDir(programDir, windows);
        return windows
            ? $"加入 PATH：运行 SKAgent --setup --add-to-path（写入当前用户 PATH，新开终端后生效）"
            : $"加入 PATH：export PATH=\"$PATH:{dir}\"（可写进 ~/.bashrc 或 ~/.zshrc）";
    }

    /// <summary>使用说明（纯函数，所有用户第一次用 --setup 都能看到的「下载包怎么用」）。</summary>
    public static string UsageGuide(bool windows, bool macOS, string programDir, string exeName)
    {
        var exePath = Path.Combine(programDir, exeName);
        var sb = new StringBuilder();
        sb.AppendLine(CommandOutput.Section("使用说明"));
        sb.AppendLine(CommandOutput.Detail(
            $"- 首次使用先配置网关：运行 SKAgent --setup 向导，或直接编辑 {Path.Combine(programDir, "appsettings.json")} 的 BaseUrl / ApiKey / Model"));
        sb.AppendLine(CommandOutput.Detail(
            "- 先在终端进入要操作的项目目录再启动（例: cd /d D:\\你的项目）；程序以启动时的当前目录作为工作目录"));
        sb.AppendLine(CommandOutput.Detail(windows
            ? $"- 直接运行：\"{exePath}\"（PowerShell 里完整路径前要加 &）"
            : $"- 直接运行：\"{exePath}\""));
        sb.AppendLine(CommandOutput.Detail(windows
            ? "- 加入 PATH 后：在任意项目目录直接输入 SKAgent（新开终端生效；SKAgent --setup --add-to-path）"
            : $"- {PathInstructions(false, programDir)}"));
        if (macOS)
            sb.AppendLine(CommandOutput.Hint(
                "- macOS 首次运行若被系统拦截：chmod +x SKAgent && xattr -d com.apple.quarantine ./SKAgent"));
        sb.AppendLine(CommandOutput.Detail(
            "- 程序目录里的 appsettings.json / SKAgent.md / .skagent 必须一起保留，不能只拷走可执行文件"));
        sb.AppendLine(CommandOutput.Section("会话与续聊"));
        sb.AppendLine(CommandOutput.Detail("- 会话ID 就是会话创建时间，形如 20261226-090012"));
        sb.AppendLine(CommandOutput.Detail(
            "- 哪里看会话ID：启动横幅「当前会话」；会话内 /status 或 /sessions；退出时打印的 --resume 提示；-p --output-format json 输出里的 session_id"));
        sb.AppendLine(CommandOutput.Detail(
            "- 续聊指定会话：SKAgent --resume <会话ID>（必须在同一工作目录启动：会话按工作目录保存在 ~/.skagent/<项目键>/Sessions/）"));
        sb.AppendLine(CommandOutput.Detail("- 续接最近一次会话：SKAgent -c"));
        sb.AppendLine(CommandOutput.Section("常用参数"));
        sb.AppendLine(CommandOutput.Detail(
            "- SKAgent --dangerously-skip-permissions：跳过权限确认（自动接受改文件、清空工具白/黑名单、项目外目录自动授权；命令护栏与钩子仍生效）——知道风险再用"));
        sb.AppendLine(CommandOutput.Detail("- SKAgent --help 查看全部参数；会话内输入 /help 查看斜杠命令，/exit 退出"));
        return sb.ToString();
    }

    /// <summary>
    /// 执行 <c>--setup</c>（三种形态：向导 / <c>--check</c> 只读 / <c>--add-to-path</c>）。
    /// 输入来源：<paramref name="input"/> 非空就用它；否则 <paramref name="interactive"/> 为 false
    /// （或未指定且 stdin 被重定向）时跳过向导，只打印现状与使用说明。
    /// 测试可注入 <see cref="StringReader"/>、<paramref name="interactive"/> 与 <paramref name="addToPath"/>
    /// 假实现，避免读真实控制台 / 改真实用户 PATH。
    /// 返回退出码：0 成功；1 写配置或写 PATH 失败。
    /// </summary>
    public static int Run(
        CliOptions cli, AgentSettings settings, string programDir,
        TextReader? input = null, TextWriter? output = null,
        Func<string, (bool Ok, string Message)>? addToPath = null,
        bool? interactive = null)
    {
        ArgumentNullException.ThrowIfNull(cli);
        ArgumentNullException.ThrowIfNull(settings);
        output ??= Console.Out;

        var windows = OperatingSystem.IsWindows();
        var macOS = OperatingSystem.IsMacOS();
        var exeName = windows ? "SKAgent.exe" : "SKAgent";
        var appSettingsPath = Path.Combine(programDir, "appsettings.json");

        var appSettingsExists = File.Exists(appSettingsPath);
        string? existingJson = null;
        string? readError = null;
        if (appSettingsExists)
        {
            try { existingJson = FileSystemPlugin.DecodeWithEncoding(File.ReadAllBytes(appSettingsPath)).Text; }
            catch (Exception ex) { readError = ex.Message; }
        }

        var overrides = FindGatewayOverrides();
        var inPath = IsInPath(Environment.GetEnvironmentVariable("PATH"), programDir, windows);
        var status = new SetupStatus(
            programDir, appSettingsPath, appSettingsExists,
            settings.BaseUrl, settings.Model, settings.ApiKey, inPath, overrides);
        output.Write(FormatStatus(status));
        if (readError is not null)
            output.WriteLine(CommandOutput.Warning($"- 读取 {appSettingsPath} 失败：{readError}（将不会自动改写它）"));

        // 只读检查：打印现状 + 使用说明后退出，不碰任何文件/环境变量
        if (cli.SetupCheck)
        {
            output.Write(UsageGuide(windows, macOS, programDir, exeName));
            return 0;
        }

        // 只加 PATH
        if (cli.SetupAddToPath)
        {
            if (!windows)
            {
                output.WriteLine(CommandOutput.Hint(PathInstructions(false, programDir)));
                return 0;
            }
            var result = (addToPath ?? DefaultAddToPath)(programDir);
            output.WriteLine(result.Ok ? CommandOutput.Success(result.Message) : CommandOutput.Failure(result.Message));
            if (result.Ok)
                output.WriteLine(CommandOutput.Hint("- 新开一个终端后生效：在任意项目目录直接输入 SKAgent"));
            return result.Ok ? 0 : 1;
        }

        // 交互式向导：非交互终端（stdin 重定向）直接跳过，不卡在等输入上
        var reader = input ?? ((interactive ?? !Console.IsInputRedirected) ? Console.In : null);
        if (interactive == false && input is null) reader = null;
        if (reader is null)
        {
            output.WriteLine(CommandOutput.Hint(
                "- 当前不是交互终端：跳过配置向导（SKAgent --setup --check 只读查看现状与使用说明）"));
            output.Write(UsageGuide(windows, macOS, programDir, exeName));
            return 0;
        }

        var exitCode = 0;
        output.WriteLine(CommandOutput.Section("配置向导"));
        output.WriteLine(CommandOutput.Hint(
            $"- 每项直接回车 = 保留当前值；修改写入 {appSettingsPath}（写入前备份为 appsettings.json.bak）"));

        string? Ask(string label, string currentText)
        {
            output.Write(CommandOutput.Hint($"- {label}（当前: {currentText}，回车保留）: "));
            var line = reader.ReadLine();
            if (line is null) return null;
            line = line.Trim();
            return line.Length == 0 ? null : line;
        }

        var newBaseUrl = Ask("网关地址 BaseUrl", DisplayOrEmpty(settings.BaseUrl));
        var newApiKey = Ask("API Key", IsPlaceholderApiKey(settings.ApiKey) ? $"占位值 {PlaceholderApiKey}，未配置" : "已设置");
        var newModel = Ask("模型 Model", DisplayOrEmpty(settings.Model));

        var changes = new List<string>();
        if (newBaseUrl is not null && !string.Equals(newBaseUrl, settings.BaseUrl?.Trim(), StringComparison.Ordinal))
            changes.Add("BaseUrl");
        if (newApiKey is not null) changes.Add("ApiKey");
        if (newModel is not null && !string.Equals(newModel, settings.Model?.Trim(), StringComparison.Ordinal))
            changes.Add("Model");

        if (changes.Count == 0)
        {
            output.WriteLine(CommandOutput.Detail("- 未修改配置"));
        }
        else if (appSettingsExists && existingJson is null)
        {
            output.WriteLine(CommandOutput.Failure($"- 读取 {appSettingsPath} 失败，未写入（请检查文件权限）"));
            exitCode = 1;
        }
        else if (!TryApplyGatewayConfig(existingJson, newBaseUrl, newApiKey, newModel, out var newJson, out var error))
        {
            output.WriteLine(CommandOutput.Failure($"- {error}"));
            exitCode = 1;
        }
        else
        {
            try
            {
                if (appSettingsExists)
                {
                    var backup = appSettingsPath + ".bak";
                    File.Copy(appSettingsPath, backup, overwrite: true);
                    output.WriteLine(CommandOutput.Hint($"- 已备份原配置到 {backup}"));
                }
                AtomicFile.WriteAllText(appSettingsPath, newJson, new UTF8Encoding(false));
                output.WriteLine(CommandOutput.Success(
                    $"- 已写入 {appSettingsPath}：{string.Join(" / ", changes)}（重新启动 SKAgent 后生效）"));
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or NotSupportedException)
            {
                output.WriteLine(CommandOutput.Failure(
                    $"- 写入失败：{appSettingsPath}（{ex.Message}）；请把程序移到有写权限的目录后重试"));
                exitCode = 1;
            }
        }

        // PATH：已包含就不问；Windows 可代为写入用户 PATH，其它平台只打印命令
        if (!inPath)
        {
            if (windows)
            {
                output.Write(CommandOutput.Hint($"- 是否把 {programDir} 加入当前用户 PATH？[y/N]: "));
                var answer = reader.ReadLine()?.Trim();
                if (answer is not null
                    && (answer.Equals("y", StringComparison.OrdinalIgnoreCase)
                        || answer.Equals("yes", StringComparison.OrdinalIgnoreCase)
                        || answer == "是"))
                {
                    var result = (addToPath ?? DefaultAddToPath)(programDir);
                    output.WriteLine(result.Ok ? CommandOutput.Success("- " + result.Message) : CommandOutput.Failure("- " + result.Message));
                    if (!result.Ok) exitCode = 1;
                    else output.WriteLine(CommandOutput.Hint("- 新开一个终端后生效：在任意项目目录直接输入 SKAgent"));
                }
                else
                {
                    output.WriteLine(CommandOutput.Detail("- 未加入 PATH（之后可运行 SKAgent --setup --add-to-path）"));
                }
            }
            else
            {
                output.WriteLine(CommandOutput.Hint("- " + PathInstructions(false, programDir)));
            }
        }

        output.Write(UsageGuide(windows, macOS, programDir, exeName));
        return exitCode;
    }

    /// <summary>把程序目录加入 Windows 当前用户 PATH（HKCU\Environment）。非 Windows 返回指引。</summary>
    public static (bool Ok, string Message) DefaultAddToPath(string dir)
    {
        if (!OperatingSystem.IsWindows())
            return (false, PathInstructions(false, dir));
        try
        {
            using var key = Microsoft.Win32.Registry.CurrentUser.OpenSubKey("Environment", writable: true);
            if (key is null)
                return (false, "无法打开当前用户环境变量（HKCU\\Environment），请手动把程序目录加入 PATH");
            var raw = key.GetValue("Path", "", Microsoft.Win32.RegistryValueOptions.DoNotExpandEnvironmentNames) as string ?? "";
            if (IsInPath(raw, dir, windows: true))
                return (true, $"当前用户 PATH 已包含 {dir}，无需重复添加");
            var updated = AppendPathEntry(raw, dir, windows: true);
            // 原值是 REG_EXPAND_SZ（含 %USERPROFILE% 之类）就保持该类型，否则按 REG_SZ 写回
            var kind = Microsoft.Win32.RegistryValueKind.String;
            try { kind = key.GetValueKind("Path"); }
            catch (Exception) { /* Path 值不存在/无权限读取类型时按普通字符串写 */ }
            key.SetValue("Path", updated,
                kind == Microsoft.Win32.RegistryValueKind.ExpandString
                    ? Microsoft.Win32.RegistryValueKind.ExpandString
                    : Microsoft.Win32.RegistryValueKind.String);
            BroadcastEnvironmentChange();
            return (true, $"已把 {dir} 加入当前用户 PATH（新开终端后生效）");
        }
        catch (Exception ex) when (ex is UnauthorizedAccessException or System.Security.SecurityException
                                       or IOException)
        {
            return (false, $"写入当前用户 PATH 失败：{ex.Message}（请手动在 系统属性→环境变量 里添加 {dir}）");
        }
    }

    private static IReadOnlyList<(string Path, IReadOnlyList<string> Keys)> FindGatewayOverrides()
    {
        var overrides = new List<(string, IReadOnlyList<string>)>();
        try
        {
            var workingRoot = AgentService.ResolveStartupWorkingRoot();
            foreach (var (path, _) in SettingsLayers.ResolvePaths(workingRoot, SettingsLayers.SettingSources.Default))
            {
                if (!File.Exists(path)) continue;
                string? text;
                try { text = FileSystemPlugin.DecodeWithEncoding(File.ReadAllBytes(path)).Text; }
                catch { continue; }
                var keys = GatewayKeysInJson(text);
                if (keys.Count > 0) overrides.Add((path, keys));
            }
        }
        catch
        {
            // 覆盖检查是提示性的，任何异常都不应让 --setup 失败
        }
        return overrides;
    }

    private static string DisplayOrEmpty(string? value)
        => string.IsNullOrWhiteSpace(value) ? "（未配置）" : value.Trim();

    private static string NormalizeDir(string dir, bool windows)
    {
        var item = dir.Trim().Trim('"').Trim();
        if (item.Length == 0) return "";
        // 去掉尾部斜杠/反斜杠，但保留盘符根（C:\）或 Unix 根（/）
        var trimmed = item.TrimEnd('\\', '/');
        if (trimmed.Length == 0) trimmed = item[..1];
        else if (windows && trimmed.Length == 2 && char.IsLetter(trimmed[0]) && trimmed[1] == ':')
            trimmed = item; // "C:\" 保留原样
        return windows ? trimmed.Replace('/', '\\') : trimmed;
    }

    private const int HwndBroadcast = 0xffff;
    private const uint WmSettingChange = 0x001A;
    private const uint SmtoAbortIfHung = 0x0002;

    [DllImport("user32.dll", CharSet = CharSet.Unicode, SetLastError = true)]
    private static extern IntPtr SendMessageTimeout(
        IntPtr hWnd, uint msg, IntPtr wParam, string lParam, uint flags, uint timeout, out IntPtr result);

    /// <summary>通知资源管理器环境变量已变（新开的终端才能立刻读到；失败不影响已写入的注册表值）。</summary>
    private static void BroadcastEnvironmentChange()
    {
        if (!OperatingSystem.IsWindows()) return;
        try
        {
            SendMessageTimeout((IntPtr)HwndBroadcast, WmSettingChange, IntPtr.Zero, "Environment",
                SmtoAbortIfHung, 5000, out _);
        }
        catch
        {
            // 广播失败不影响已写入的路径
        }
    }
}
