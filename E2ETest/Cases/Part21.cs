using System.Text;
using System.Text.Json;
using SKAgent;
using SKAgent.Core;

// -----------------------------------------------------------------
// 离线用例：测试 3.401 – 3.403（0.7.1 安装向导 --setup）：
//   3.401 命令行解析：--setup / --setup --check / --setup --add-to-path 三种形态、
//         与 -p 冲突、修饰开关脱离 --setup 报错、Usage 三行说明；
//   3.402 SetupCommand 纯函数：占位检测、PATH 判定与幂等追加、配置写入（保留包裹/其它字段/坏 JSON 拒绝）；
//   3.403 SetupCommand.Run：--setup --check 只读、--setup --add-to-path（假实现不改真实 PATH）、
//         交互向导写配置 + .bak 备份 + 留空跳过 + 加 PATH 询问、非交互降级只打印；
//         全部用临时目录与注入的 TextReader/TextWriter，不碰真实用户配置与 PATH。
// -----------------------------------------------------------------
partial class Program
{
    static void Part21(string[] cmdArgs, bool onlyPlugin, bool onlyChat, string root, string skillsDir)
    {
        _ = cmdArgs; _ = onlyChat; _ = skillsDir;
        if (!onlyPlugin && onlyChat) return;   // 只有对话模式时不跑

        TestSetupCliParse401();
        TestSetupPureHelpers402();
        TestSetupRun403();
    }

    // -----------------------------------------------------------------
    // 3.401 命令行解析
    // -----------------------------------------------------------------
    static void TestSetupCliParse401()
    {
        Console.WriteLine("【测试 3.401】--setup 命令行解析：三种形态 / 冲突 / Usage 文案");

        var check = CliOptions.Parse(["--setup", "--check"]);
        var addPath = CliOptions.Parse(["--setup", "--add-to-path"]);
        var plain = CliOptions.Parse(["--setup"]);
        var interactive = CliOptions.Parse([]);
        var withPrint = CliOptions.Parse(["--setup", "-p", "做点事"]);
        var withPrint2 = CliOptions.Parse(["-p", "做点事", "--setup"]);
        var checkAlone = CliOptions.Parse(["--check"]);
        var addPathAlone = CliOptions.Parse(["--add-to-path"]);
        var checkWithPrint = CliOptions.Parse(["--setup", "--check", "-p", "x"]);
        var help = CliOptions.Parse(["--setup", "--help"]);
        var version = CliOptions.Parse(["--setup", "--version"]);
        var usage = CliOptions.Usage();

        var okParse = plain.ShowSetup && !plain.SetupCheck && !plain.SetupAddToPath && plain.Error is null
            && check.ShowSetup && check.SetupCheck && !check.SetupAddToPath && check.Error is null
            && addPath.ShowSetup && addPath.SetupAddToPath && !addPath.SetupCheck && addPath.Error is null
            && !interactive.ShowSetup && !interactive.SetupCheck && !interactive.SetupAddToPath
            && plain.Mode == CliOptions.RunMode.Interactive;
        Console.WriteLine($"  三种形态解析与默认关闭: {(okParse ? "OK" : "FAIL")}");
        if (!okParse) Console.WriteLine($"    plain={plain.ShowSetup}/{plain.Error} check={check.ShowSetup}/{check.SetupCheck}/{check.Error} add={addPath.ShowSetup}/{addPath.SetupAddToPath}/{addPath.Error}");

        var okConflict = withPrint.Error?.Contains("--setup") == true
            && withPrint2.Error?.Contains("--setup") == true
            && checkWithPrint.Error?.Contains("--setup") == true
            && withPrint.ShowSetup && checkWithPrint.ShowSetup;
        Console.WriteLine($"  --setup 与 -p 冲突报参数错误: {(okConflict ? "OK" : "FAIL")}");
        if (!okConflict) Console.WriteLine($"    errors={withPrint.Error} | {withPrint2.Error} | {checkWithPrint.Error}");

        var okOrphan = checkAlone.Error?.Contains("--setup") == true
            && addPathAlone.Error?.Contains("--setup") == true
            && !checkAlone.ShowSetup && !addPathAlone.ShowSetup;
        Console.WriteLine($"  --check / --add-to-path 单独出现报错: {(okOrphan ? "OK" : "FAIL")}");
        if (!okOrphan) Console.WriteLine($"    errors={checkAlone.Error} | {addPathAlone.Error}");

        // --help / --version 优先级更高：与 --setup 同时出现不报冲突错误
        var okPriority = help.ShowHelp && help.Error is null && version.ShowVersion && version.Error is null;
        Console.WriteLine($"  --help / --version 与 --setup 共存不报错: {(okPriority ? "OK" : "FAIL")}");
        if (!okPriority) Console.WriteLine($"    help={help.Error} version={version.Error}");

        var okUsage = usage.Contains("--setup", StringComparison.Ordinal)
            && usage.Contains("--setup --check", StringComparison.Ordinal)
            && usage.Contains("--setup --add-to-path", StringComparison.Ordinal)
            && usage.Contains("安装向导", StringComparison.Ordinal);
        Console.WriteLine($"  Usage 含三档 --setup 说明: {(okUsage ? "OK" : "FAIL")}");
        if (!okUsage) Console.WriteLine($"    usage missing --setup lines");

        var ok401 = okParse && okConflict && okOrphan && okPriority && okUsage;
        Console.WriteLine($"  【测试 3.401】{(ok401 ? "全部 OK" : "存在失败项")}\n");
    }

    // -----------------------------------------------------------------
    // 3.402 SetupCommand 纯函数
    // -----------------------------------------------------------------
    static void TestSetupPureHelpers402()
    {
        Console.WriteLine("【测试 3.402】SetupCommand 纯函数：占位检测 / PATH 判定与追加 / 配置写入");

        // ① 占位检测
        var okPlaceholder = SetupCommand.IsPlaceholderBaseUrl("http://127.0.0.1:8318/v1")
            && SetupCommand.IsPlaceholderBaseUrl("https://localhost:8318/v1")
            && SetupCommand.IsPlaceholderBaseUrl("  ")
            && !SetupCommand.IsPlaceholderBaseUrl("https://api.example.com/v1")
            && SetupCommand.IsPlaceholderApiKey("nvapi-123456")
            && SetupCommand.IsPlaceholderApiKey("")
            && SetupCommand.IsPlaceholderApiKey(null)
            && !SetupCommand.IsPlaceholderApiKey("sk-real-key-123");
        Console.WriteLine($"  占位网关/占位密钥识别: {(okPlaceholder ? "OK" : "FAIL")}");

        // ② PATH 判定（大小写/斜杠/空段/引号归一）
        var winPath = "C:\\Windows\\System32;C:\\Tools\\SKAgent;";
        var okInPathWin = SetupCommand.IsInPath(winPath, "c:\\tools\\skagent\\", windows: true)
            && SetupCommand.IsInPath("C:/Tools/SKAgent;D:/x", "C:\\Tools\\SKAgent", windows: true)
            && SetupCommand.IsInPath("C:\\A;\"C:\\Tools\\SKAgent\";C:\\B", "C:\\Tools\\SKAgent", windows: true)
            && !SetupCommand.IsInPath(winPath, "C:\\Other", windows: true)
            && !SetupCommand.IsInPath("", "C:\\Tools", windows: true)
            && !SetupCommand.IsInPath("C:\\Tools\\SKAgent2", "C:\\Tools\\SKAgent", windows: true);
        // Unix：大小写敏感、冒号分隔
        var unixPath = "/usr/bin:/opt/my tools/skagent";
        var okInPathUnix = SetupCommand.IsInPath(unixPath, "/opt/my tools/skagent/", windows: false)
            && !SetupCommand.IsInPath(unixPath, "/OPT/My Tools/SKAgent", windows: false)
            && !SetupCommand.IsInPath("/usr/bin:/bin", "/opt/sk", windows: false);
        Console.WriteLine($"  PATH 包含判定（Windows 归一）: {(okInPathWin ? "OK" : "FAIL")}");
        Console.WriteLine($"  PATH 包含判定（Unix 大写敏感）: {(okInPathUnix ? "OK" : "FAIL")}");

        // ③ 追加幂等：已存在原样返回、空白直接给目录、已有尾分隔符不多加
        var appended1 = SetupCommand.AppendPathEntry(winPath, "C:\\NewDir\\", windows: true);
        var appended2 = SetupCommand.AppendPathEntry("C:\\A", "C:\\NewDir", windows: true);
        var appended3 = SetupCommand.AppendPathEntry("C:\\A;", "C:\\NewDir", windows: true);
        var appended4 = SetupCommand.AppendPathEntry(null, "C:\\NewDir", windows: true);
        var appendedUnix = SetupCommand.AppendPathEntry("/usr/bin", "/opt/sk", windows: false);
        var idempotent = SetupCommand.AppendPathEntry(appended1, "C:\\NewDir", windows: true);
        var okAppend = appended1.EndsWith(";C:\\NewDir", StringComparison.Ordinal)
            && appended2 == "C:\\A;C:\\NewDir"
            && appended3 == "C:\\A;C:\\NewDir"
            && appended4 == "C:\\NewDir"
            && appendedUnix == "/usr/bin:/opt/sk"
            && SetupCommand.AppendPathEntry(winPath, "c:\\tools\\skagent", windows: true) == winPath
            && idempotent == appended1;
        Console.WriteLine($"  PATH 追加幂等与分隔符: {(okAppend ? "OK" : "FAIL")}");
        if (!okAppend) Console.WriteLine($"    a1={appended1} a2={appended2} a3={appended3} a4={appended4} unix={appendedUnix}");

        // ④ GatewayKeysInJson：包裹内外、大小写不敏感、坏 JSON 不抛
        var keysWrapped = SetupCommand.GatewayKeysInJson("{\"AgentSettings\":{\"baseurl\":\"u\",\"Model\":\"m\",\"Other\":1}}");
        var keysTop = SetupCommand.GatewayKeysInJson("{\"ApiKey\":\"k\"}");
        var keysEmpty = SetupCommand.GatewayKeysInJson("{bad json");
        var keysNone = SetupCommand.GatewayKeysInJson("{\"AgentSettings\":{\"TimeoutSeconds\":30}}");
        var okKeys = keysWrapped.SequenceEqual(["BaseUrl", "Model"])
            && keysTop.SequenceEqual(["ApiKey"])
            && keysEmpty.Count == 0 && keysNone.Count == 0;
        Console.WriteLine($"  设置层网关键检测: {(okKeys ? "OK" : "FAIL")}");
        if (!okKeys) Console.WriteLine($"    wrapped={string.Join(",", keysWrapped)} top={string.Join(",", keysTop)}");

        // ⑤ TryApplyGatewayConfig：保留包裹、其它字段、键名大小写；空白跳过；新建时自动加包裹
        var existing = "{\n  \"AgentSettings\": {\n    \"baseUrl\": \"http://old/v1\",\n    \"TimeoutSeconds\": 99,\n    \"McpServers\": []\n  },\n  \"Extra\": true\n}\n";
        var okApply = SetupCommand.TryApplyGatewayConfig(existing, "https://new/v1", "sk-new", null, out var applied, out var applyErr);
        using (var doc = JsonDocument.Parse(applied))
        {
            var inner = doc.RootElement.GetProperty("AgentSettings");
            okApply = okApply && applyErr is null
                && inner.GetProperty("baseUrl").GetString() == "https://new/v1"
                && inner.GetProperty("ApiKey").GetString() == "sk-new"
                && !inner.TryGetProperty("Model", out _)            // 空白 = 保留原值（原来没有就不加）
                && inner.GetProperty("TimeoutSeconds").GetInt32() == 99
                && inner.TryGetProperty("McpServers", out _)
                && doc.RootElement.GetProperty("Extra").GetBoolean()
                && applied.EndsWith("\n", StringComparison.Ordinal);
        }
        Console.WriteLine($"  写配置保留包裹/其它字段/大小写: {(okApply ? "OK" : "FAIL")}");
        if (!okApply) Console.WriteLine($"    err={applyErr} json={applied.Replace("\n", " ")}");

        var okCreate1 = SetupCommand.TryApplyGatewayConfig(null, "https://new/v1", "sk-new", "m1", out var created, out _);
        var okCreate2 = SetupCommand.TryApplyGatewayConfig("", "https://x/v1", null, null, out var createdFromEmpty, out _);
        var okCreate = okCreate1 && okCreate2;
        using (var doc = JsonDocument.Parse(created))
        {
            var inner = doc.RootElement.GetProperty("AgentSettings");
            okCreate = okCreate
                && inner.GetProperty("BaseUrl").GetString() == "https://new/v1"
                && inner.GetProperty("ApiKey").GetString() == "sk-new"
                && inner.GetProperty("Model").GetString() == "m1";
        }
        using (var doc = JsonDocument.Parse(createdFromEmpty))
        {
            okCreate = okCreate
                && doc.RootElement.GetProperty("AgentSettings").GetProperty("BaseUrl").GetString() == "https://x/v1";
        }
        Console.WriteLine($"  写配置新建时自动加 AgentSettings 包裹: {(okCreate ? "OK" : "FAIL")}");

        // ⑥ 坏 JSON / 顶层非对象 / 包裹值非对象 → 拒绝覆盖
        var bad1 = SetupCommand.TryApplyGatewayConfig("{bad", "u", null, null, out var untouched1, out var err1);
        var bad2 = SetupCommand.TryApplyGatewayConfig("[1,2]", "u", null, null, out var untouched2, out var err2);
        var bad3 = SetupCommand.TryApplyGatewayConfig("{\"AgentSettings\":\"oops\"}", "u", null, null, out var untouched3, out var err3);
        var okReject = !bad1 && !bad2 && !bad3
            && untouched1 == "{bad" && untouched2 == "[1,2]" && untouched3.Contains("\"oops\"", StringComparison.Ordinal)
            && err1 is not null && err2 is not null && err3 is not null;
        Console.WriteLine($"  坏 JSON/非对象拒绝覆盖且不丢原文: {(okReject ? "OK" : "FAIL")}");
        if (!okReject) Console.WriteLine($"    errs={err1} | {err2} | {err3}");

        var ok402 = okPlaceholder && okInPathWin && okInPathUnix && okAppend && okKeys
            && okApply && okCreate && okReject;
        Console.WriteLine($"  【测试 3.402】{(ok402 ? "全部 OK" : "存在失败项")}\n");
    }

    // -----------------------------------------------------------------
    // 3.403 SetupCommand.Run
    // -----------------------------------------------------------------
    static void TestSetupRun403()
    {
        Console.WriteLine("【测试 3.403】SetupCommand.Run：只读检查 / 加 PATH / 交互向导 / 非交互降级");

        var dir403 = Path.Combine(Path.GetTempPath(), "skagent-e2e-403-" + Guid.NewGuid().ToString("N"));
        try
        {
            Directory.CreateDirectory(dir403);

            var makeSettings = (string baseUrl, string apiKey, string model) => new AgentSettings
            {
                BaseUrl = baseUrl,
                ApiKey = apiKey,
                Model = model,
            };

            // ① --setup --check：只读，不改任何文件
            var settings403 = makeSettings("http://127.0.0.1:8318/v1", SetupCommand.PlaceholderApiKey, "m-default");
            var swCheck = new StringWriter();
            var checkCode = SetupCommand.Run(CliOptions.Parse(["--setup", "--check"]), settings403, dir403,
                input: null, output: swCheck, interactive: false);
            var checkOut = swCheck.ToString();
            var settingsPath403 = Path.Combine(dir403, "appsettings.json");
            var okCheck = checkCode == 0
                && !File.Exists(settingsPath403)
                && checkOut.Contains("SKAgent 安装检查", StringComparison.Ordinal)
                && checkOut.Contains("占位值", StringComparison.Ordinal)
                && checkOut.Contains("使用说明", StringComparison.Ordinal)
                && checkOut.Contains("--resume", StringComparison.Ordinal)
                && checkOut.Contains("--dangerously-skip-permissions", StringComparison.Ordinal)
                && checkOut.Contains(dir403, StringComparison.Ordinal);
            Console.WriteLine($"  --setup --check 只读并打印现状/使用说明: {(okCheck ? "OK" : "FAIL")}");
            if (!okCheck) Console.WriteLine($"    code={checkCode} exists={File.Exists(settingsPath403)} out={checkOut.Replace("\n", " | ")}");

            // ② --setup --add-to-path：Windows 走注入的假实现（不改真实用户 PATH）
            var fakeCalls = new List<string>();
            var swAdd = new StringWriter();
            var addCode = SetupCommand.Run(CliOptions.Parse(["--setup", "--add-to-path"]), settings403, dir403,
                output: swAdd, addToPath: d => { fakeCalls.Add(d); return (true, "已加入 PATH（假）"); },
                interactive: false);
            var addOut = swAdd.ToString();
            var okAdd = addCode == 0 && addOut.Contains("假", StringComparison.Ordinal)
                && (OperatingSystem.IsWindows()
                    ? fakeCalls.Count == 1 && fakeCalls[0] == dir403
                    : addOut.Contains("export PATH=", StringComparison.Ordinal));
            Console.WriteLine($"  --setup --add-to-path（假实现/非 Windows 打印命令）: {(okAdd ? "OK" : "FAIL")}");
            if (!okAdd) Console.WriteLine($"    code={addCode} calls={fakeCalls.Count} out={addOut.Replace("\n", " | ")}");

            // add-to-path 失败 → 退出码 1
            var swAddFail = new StringWriter();
            var addFailCode = SetupCommand.Run(CliOptions.Parse(["--setup", "--add-to-path"]), settings403, dir403,
                output: swAddFail, addToPath: _ => (false, "写 PATH 失败（假）"), interactive: false);
            var okAddFail = OperatingSystem.IsWindows()
                ? addFailCode == 1 && swAddFail.ToString().Contains("写 PATH 失败（假）", StringComparison.Ordinal)
                : addFailCode == 0;
            Console.WriteLine($"  --setup --add-to-path 失败退出码 1: {(okAddFail ? "OK" : "FAIL")}");
            if (!okAddFail) Console.WriteLine($"    code={addFailCode} out={swAddFail}");

            // ③ 非交互降级：不阻塞、不建文件、打印跳过提示
            var swNonInteractive = new StringWriter();
            var nonInteractiveCode = SetupCommand.Run(CliOptions.Parse(["--setup"]), settings403, dir403,
                input: null, output: swNonInteractive, interactive: false);
            var nonInteractiveOut = swNonInteractive.ToString();
            var okNonInteractive = nonInteractiveCode == 0
                && !File.Exists(settingsPath403)
                && nonInteractiveOut.Contains("跳过配置向导", StringComparison.Ordinal);
            Console.WriteLine($"  非交互终端降级只打印: {(okNonInteractive ? "OK" : "FAIL")}");
            if (!okNonInteractive) Console.WriteLine($"    code={nonInteractiveCode} exists={File.Exists(settingsPath403)}");

            // ④ 交互向导：逐项输入 → 写配置 + 备份 + 保留其它字段；加 PATH 询问 y → 走假实现
            File.WriteAllText(settingsPath403,
                "{\n  \"AgentSettings\": {\n    \"BaseUrl\": \"http://127.0.0.1:8318/v1\",\n    \"ApiKey\": \"nvapi-123456\",\n    \"Model\": \"old-model\",\n    \"TimeoutSeconds\": 77\n  },\n  \"Keep\": \"yes\"\n}\n",
                new UTF8Encoding(false));
            var gateCalls403 = new List<string>();
            var inputWizard = new StringReader("https://gateway.example.com/v1\nsk-abc123\n\n" + "n\n");
            var swWizard = new StringWriter();
            var wizardCode = SetupCommand.Run(CliOptions.Parse(["--setup"]), settings403, dir403,
                input: inputWizard, output: swWizard,
                addToPath: d => { gateCalls403.Add(d); return (true, "已加入 PATH（假）"); },
                interactive: true);
            var wizardOut = swWizard.ToString();
            var written = File.ReadAllText(settingsPath403, Encoding.UTF8);
            var backupPath403 = settingsPath403 + ".bak";
            var backupExists = File.Exists(backupPath403);
            var backupText = backupExists ? File.ReadAllText(backupPath403, Encoding.UTF8) : "";
            var okWizard = false;
            using (var doc = JsonDocument.Parse(written))
            {
                var inner403 = doc.RootElement.GetProperty("AgentSettings");
                var okKeep = doc.RootElement.TryGetProperty("Keep", out var keep) && keep.GetString() == "yes";
                okWizard = wizardCode == 0 && okKeep
                    && inner403.GetProperty("BaseUrl").GetString() == "https://gateway.example.com/v1"
                    && inner403.GetProperty("ApiKey").GetString() == "sk-abc123"
                    && inner403.GetProperty("Model").GetString() == "old-model"      // 留空 = 保留
                    && inner403.GetProperty("TimeoutSeconds").GetInt32() == 77
                    && backupExists && backupText.Contains("nvapi-123456", StringComparison.Ordinal)
                    && wizardOut.Contains("已写入", StringComparison.Ordinal)
                    && wizardOut.Contains("已备份", StringComparison.Ordinal)
                    && (OperatingSystem.IsWindows()
                        ? gateCalls403.Count == 0   // 选了 n → 不加 PATH
                        : true);
            }
            Console.WriteLine($"  交互向导写配置 + 备份 + 留空保留 + 其它字段不动: {(okWizard ? "OK" : "FAIL")}");
            if (!okWizard) Console.WriteLine($"    code={wizardCode} backup={backupExists} out={wizardOut.Replace("\n", " | ")}");

            // ⑤ 交互向导：配置文件不存在 → 新建（带 AgentSettings 包裹）；问 PATH 时答 y → 假实现被调用
            var newDir403 = Path.Combine(dir403, "fresh");
            Directory.CreateDirectory(newDir403);
            var fakeCalls2 = new List<string>();
            var wizard2Input = new StringReader("https://g2.example.com/v1\nsk-xyz\nmodel-2\ny\n");
            var swWizard2 = new StringWriter();
            var wizard2Code = SetupCommand.Run(CliOptions.Parse(["--setup"]),
                makeSettings("http://127.0.0.1:8318/v1", SetupCommand.PlaceholderApiKey, ""), newDir403,
                input: wizard2Input, output: swWizard2,
                addToPath: d => { fakeCalls2.Add(d); return (true, "已加入 PATH（假）"); },
                interactive: true);
            var newPath403 = Path.Combine(newDir403, "appsettings.json");
            var newExists = File.Exists(newPath403);
            var okWizard2 = wizard2Code == 0 && newExists
                && !File.Exists(newPath403 + ".bak")      // 原文件不存在 → 不生成备份
                && (OperatingSystem.IsWindows() ? fakeCalls2.Count == 1 && fakeCalls2[0] == newDir403 : true);
            if (newExists)
            {
                using var doc2 = JsonDocument.Parse(File.ReadAllText(newPath403, Encoding.UTF8));
                var inner2 = doc2.RootElement.GetProperty("AgentSettings");
                okWizard2 = okWizard2
                    && inner2.GetProperty("BaseUrl").GetString() == "https://g2.example.com/v1"
                    && inner2.GetProperty("ApiKey").GetString() == "sk-xyz"
                    && inner2.GetProperty("Model").GetString() == "model-2";
            }
            Console.WriteLine($"  交互向导新建配置 + 询问加入 PATH: {(okWizard2 ? "OK" : "FAIL")}");
            if (!okWizard2) Console.WriteLine($"    code={wizard2Code} exists={newExists} calls={fakeCalls2.Count} out={swWizard2}");

            // ⑥ 配置文件是坏 JSON：向导拒绝覆盖、原文件不动、退出码 1
            var badDir403 = Path.Combine(dir403, "bad");
            Directory.CreateDirectory(badDir403);
            var badPath403 = Path.Combine(badDir403, "appsettings.json");
            File.WriteAllText(badPath403, "{not valid json", new UTF8Encoding(false));
            var swBad = new StringWriter();
            var badCode = SetupCommand.Run(CliOptions.Parse(["--setup"]),
                makeSettings("http://old/v1", "nvapi-123456", "m"), badDir403,
                input: new StringReader("https://new/v1\n\n\nn\n"), output: swBad,
                addToPath: _ => (true, "fake"), interactive: true);
            var badUnchanged = File.ReadAllText(badPath403, Encoding.UTF8) == "{not valid json"
                && !File.Exists(badPath403 + ".bak");
            var okBadJson = badCode == 1 && badUnchanged
                && swBad.ToString().Contains("不是有效 JSON", StringComparison.Ordinal);
            Console.WriteLine($"  坏 JSON 拒绝覆盖 + 退出码 1: {(okBadJson ? "OK" : "FAIL")}");
            if (!okBadJson) Console.WriteLine($"    code={badCode} unchanged={badUnchanged} out={swBad}");

            var ok403 = okCheck && okAdd && okAddFail && okNonInteractive
                && okWizard && okWizard2 && okBadJson;
            Console.WriteLine($"  【测试 3.403】{(ok403 ? "全部 OK" : "存在失败项")}\n");
        }
        finally
        {
            try { Directory.Delete(dir403, recursive: true); } catch { /* 清理失败不影响判定 */ }
        }
    }
}
