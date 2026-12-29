using System.Diagnostics;
using System.Globalization;
using System.Net;
using System.Net.Sockets;
using System.Reflection;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using SKAgent;
using SKAgent.Core;
using SKAgent.Plugins;
using SKAgent.Llm;
using ModelContextProtocol.Protocol;

// ------------------------------------------------------------
// 端到端验证脚本：验证文件/命令/技能/MCP 插件 + 网关对话。
// 用法：
//   dotnet run -- --plugin    仅测内置插件（离线）
//   dotnet run -- --chat     仅测网关对话（需网关可用）
//   dotnet run               全部测试
// ------------------------------------------------------------
Console.OutputEncoding = Encoding.UTF8;

// 结果统计：包一层 TextWriter 顺带数 OK/FAIL/SKIP，末尾打一行【结果汇总】。
// 本地 CI（scripts/ci.ps1 / ci.sh）只认这一行，不必猜「某行以 OK 结尾」——
// 用例输出里本来就有「失败识别: OK」这种名字带失败字样的断言，按子串判会误伤。
var tally = new ResultTally(Console.Out);
Console.SetOut(tally);

var cmdArgs = Environment.GetCommandLineArgs().Skip(1).ToArray();
bool onlyPlugin = cmdArgs.Contains("--plugin");
bool onlyChat = cmdArgs.Contains("--chat");

var root = Path.GetFullPath(Path.Combine(AppContext.BaseDirectory, "..", "..", "..", "..", "SKAgent"));
// 资产目录按运行期同一套规则解析（<运行目录>/.skagent → <脚本目录>/.skagent → 旧布局），
// 这样仓库把 Skills/Tool/… 收进 .skagent/ 之后测试不用跟着改路径。
var skillsDir = AgentService.ResolveAssetDir(AppContext.BaseDirectory, root, "Skills");

// -----------------------------------------------------------------
// 1 – 3.x 离线用例：按编号顺序分在 Cases/PartNN.cs（partial class Program 的静态方法）。
// 新增用例接在最后一个 Part 文件末尾；单个文件超过约 2500 行再新开一个 Part。
// -----------------------------------------------------------------
await Part01(cmdArgs, onlyPlugin, onlyChat, root, skillsDir);   // 测试 1 – 3.20
await Part02(cmdArgs, onlyPlugin, onlyChat, root, skillsDir);   // 测试 3.131 – 3.45
Part03(cmdArgs, onlyPlugin, onlyChat, root, skillsDir);   // 测试 3.46 – 3.73
await Part04(cmdArgs, onlyPlugin, onlyChat, root, skillsDir);   // 测试 3.74 – 3.90
await Part05(cmdArgs, onlyPlugin, onlyChat, root, skillsDir);   // 测试 3.91 – 3.106
await Part06(cmdArgs, onlyPlugin, onlyChat, root, skillsDir);   // 测试 3.107 – 3.128
await Part07(cmdArgs, onlyPlugin, onlyChat, root, skillsDir);   // 测试 3.129 – 3.147
await Part08(cmdArgs, onlyPlugin, onlyChat, root, skillsDir);   // 测试 3.148 – 3.164
await Part09(cmdArgs, onlyPlugin, onlyChat, root, skillsDir);   // 测试 3.165 – 3.186
await Part10(cmdArgs, onlyPlugin, onlyChat, root, skillsDir);   // 测试 3.187 – 3.211
await Part11(cmdArgs, onlyPlugin, onlyChat, root, skillsDir);   // 测试 3.212 – 3.224
await Part12(cmdArgs, onlyPlugin, onlyChat, root, skillsDir);   // 测试 3.225 – 3.233
await Part13(cmdArgs, onlyPlugin, onlyChat, root, skillsDir);   // 测试 3.234 – 3.242
Part14(cmdArgs, onlyPlugin, onlyChat, root, skillsDir);   // 测试 3.243
Part15(cmdArgs, onlyPlugin, onlyChat, root, skillsDir);   // 测试 3.244 – 3.245
Part16(cmdArgs, onlyPlugin, onlyChat, root, skillsDir);   // 测试 3.246 – 3.258
await Part17(cmdArgs, onlyPlugin, onlyChat, root, skillsDir);   // 测试 3.259 – 3.285
Part18(cmdArgs, onlyPlugin, onlyChat, root, skillsDir);   // 测试 3.286 – 3.361
Part19(cmdArgs, onlyPlugin, onlyChat, root, skillsDir);   // 测试 3.362 – 3.369
Part20(cmdArgs, onlyPlugin, onlyChat, root, skillsDir);   // 测试 3.370 – 3.400
Part21(cmdArgs, onlyPlugin, onlyChat, root, skillsDir);   // 测试 3.401 – 3.403
Part22(cmdArgs, onlyPlugin, onlyChat, root, skillsDir);   // 测试 3.404 – 3.410
Part23(cmdArgs, onlyPlugin, onlyChat, root, skillsDir);   // 测试 3.411 – 3.414

// -----------------------------------------------------------------
// 4. 网关对话（Agent 自动调用技能插件）
// -----------------------------------------------------------------
if (!onlyPlugin)
{
    Console.WriteLine("【测试 4】网关对话（Agent 自动调用技能插件）");
    var settings = LoadSettings();
    await using var agent = await AgentService.CreateAsync(settings);
    try
    {
        var reply = await agent.SendAsync("请列出当前可用技能。", CancellationToken.None);
        Console.WriteLine($"  Agent 回复: {reply}\n");
    }
    catch (Exception ex)
    {
        Console.WriteLine($"  [对话失败] {ex.Message}\n");
    }
}

// 汇总行放在「全部测试完成」之前：CI 脚本只认这一行，其余输出随便变都不影响判定。
// OK 报的是**断言**条数（每组平均 5~6 条，用户看到的「全部 OK」组数是 Groups）。
Console.SetOut(tally.Inner);
Console.WriteLine($"【结果汇总】OK {tally.Assertions} · FAIL {tally.Fail} · SKIP {tally.Skip} · 用例组 {tally.Groups}");
Console.WriteLine("全部测试完成。");
if (tally.Fail > 0) Environment.ExitCode = 1;

// ------------------------------------------------------------
// 读取 SKAgent 的 appsettings 配置
// ------------------------------------------------------------
static AgentSettings LoadSettings()
{
    var basePath = AppContext.BaseDirectory;
    var configPath = Path.Combine(basePath, "..", "..", "..", "..", "SKAgent", "appsettings.json");
    if (!File.Exists(configPath))
        return new AgentSettings(); // 默认配置

    var json = File.ReadAllText(configPath);
    using var doc = System.Text.Json.JsonDocument.Parse(json);
    var section = doc.RootElement.GetProperty("AgentSettings");
    var settings = new AgentSettings
    {
        BaseUrl = GetStr(section, "BaseUrl") ?? "http://127.0.0.1:8318/v1",
        ApiKey = GetStr(section, "ApiKey") ?? "nvapi-123456",
        Model = GetStr(section, "Model") ?? "deepseek-v4-flash",
        SystemPrompt = GetStr(section, "SystemPrompt") ?? "",
        SkillsDir = "Skills",
        TimeoutSeconds = GetDouble(section, "TimeoutSeconds", 120),
        Temperature = GetDouble(section, "Temperature", 0.3),
        MaxTokens = (int)GetDouble(section, "MaxTokens", 4096),
        McpServers = [],
    };
    // 本机网关/密钥放在 .skagent/settings.local.json（不入库），与运行时同一套分层覆盖
    var localPath = SettingsLayers.LocalSettingsPath(
        Path.GetFullPath(Path.Combine(basePath, "..", "..", "..", "..")));
    if (File.Exists(localPath))
        SettingsLayers.ApplyFile(settings, localPath);
    return settings;

    static string? GetStr(System.Text.Json.JsonElement e, string key)
        => e.TryGetProperty(key, out var v) && v.ValueKind == System.Text.Json.JsonValueKind.String ? v.GetString() : null;

    static double GetDouble(System.Text.Json.JsonElement e, string key, double def)
        => e.TryGetProperty(key, out var v) && v.ValueKind == System.Text.Json.JsonValueKind.Number ? v.GetDouble() : def;
}
