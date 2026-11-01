using System.Text;
using System.Text.Encodings.Web;
using System.Text.Json;
using System.Text.Json.Nodes;
using SKAgent.Plugins;

namespace SKAgent.Core;

/// <summary>
/// 包管理命令（<c>/pm</c>）——与 <c>AgentService.Commands.cs</c> 同一个类的 partial 分文件。
/// <para>
/// 四件事在这里合流：
/// ① <c>/pm list</c> 已装组件体检（<see cref="ComponentInventory"/>，回答「我明明装了怎么没生效」）；
/// ② <c>/pm search|info|install</c> 包目录（<see cref="PackageRegistry"/> + <see cref="PackageInstaller"/>）；
/// ③ <c>/pm use</c> 把已装组件的声明钉进项目层设置（<c>.skagent/settings.json</c>，向下兼容读 <c>.claude/settings.json</c>）；
/// ④ <c>/pm lock|sources</c> 看来源账本与索引连通性。
/// </para>
/// <para>
/// **安全边界（刻意设计，别改）**：这些方法都**不是** <c>KernelFunction</c>。
/// <c>pm.json</c> 是信任根——往里加一行就等于决定下次安装会拉什么，权限高于
/// <c>permissions.json</c>；因此模型只能通过 <c>/pm search</c> 之类的只读命令看到目录，
/// 装什么、从哪装必须由人在终端敲 <c>/pm install</c> 并二次确认。
/// </para>
/// </summary>
public sealed partial class AgentService
{
    // ------------------------------------------------------------------
    // 路径
    // ------------------------------------------------------------------

    /// <summary>
    /// 本机项目级配置目录名（<c>&lt;WorkingRoot&gt;/.skagent/</c>）。
    /// <para>
    /// **为什么不叫 <c>.claude</c>**：我们是 SKAgent，自己的清单（<c>pm.json</c>）、账本
    /// （<c>components.lock</c>）、设置（<c>settings.json</c>）不该占别人的目录名。
    /// <c>.claude/</c> 只保留**读取**（Claude Code 兼容层：settings、commands、agents、
    /// output-styles、CLAUDE.md），不再往里写我们自己的东西。
    /// </para>
    /// </summary>
    public const string ProjectConfigDirName = ".skagent";

    /// <summary>本地包清单（<c>&lt;WorkingRoot&gt;/.skagent/pm.json</c>，应随项目进版本库）。</summary>
    public string PmJsonPath => Path.Combine(WorkingRoot, ProjectConfigDirName, "pm.json");

    /// <summary>组件来源账本（<c>&lt;WorkingRoot&gt;/.skagent/components.lock</c>，应随项目进版本库）。</summary>
    public string ComponentLockPath => Path.Combine(WorkingRoot, ProjectConfigDirName, ComponentLock.FileName);

    /// <summary>
    /// 插件安装根（<c>&lt;StateDir&gt;/plugins</c>）。
    /// 放状态目录而不是构建输出目录：<c>dotnet clean</c> 不该把已装插件删掉，
    /// 而 <c>plugins.json</c> 本来就在 StateDir，两边路径同源才不会互相找不到。
    /// </summary>
    public string PluginsRoot => Path.Combine(StateDir, "plugins");

    /// <summary>
    /// MCP 登记清单根（<c>&lt;StateDir&gt;/mcp</c>，内含 <c>mcp.json</c>）。
    /// 同样放状态目录而不是运行目录：<c>dotnet clean</c> / 重装二进制不该把已登记的
    /// MCP 服务器一起删掉。旧版本写在 <c>Tool/mcp.json</c>，启动时会一次性复制过来（不删旧文件）。
    /// </summary>
    public string McpRegistryRoot => Path.Combine(StateDir, "mcp");

    /// <summary>打包一次安装需要的全部落点（外部工具仍进运行目录的 <c>Tool/</c>，不改）。</summary>
    private InstallPaths PmInstallPaths() => new(
        WorkingRoot,
        SkillsRoot,
        PluginsRoot,
        PluginsPath,
        ToolsRoot,
        McpRegistryRoot,
        ComponentLockPath);

    /// <summary>
    /// 一次性迁移：<c>pm.json</c> / <c>components.lock</c> 原来写在 <c>.claude/</c>，现在写我们自己的
    /// <c>.skagent/</c>。**只复制、不删旧文件**——<c>.claude/</c> 是 Claude Code 的地盘，我们不删别人的东西，
    /// 也留一条后路（旧版本还能读到它）。目标已存在时以 <c>.skagent/</c> 为准，不覆盖。
    /// </summary>
    private static void MigrateLegacyPmFiles(string workingRoot, Action<string>? log)
    {
        if (string.IsNullOrWhiteSpace(workingRoot)) return;

        var legacyDir = Path.Combine(workingRoot, SettingsLayers.CompatDirName);
        var targetDir = Path.Combine(workingRoot, ProjectConfigDirName);
        foreach (var fileName in new[] { "pm.json", ComponentLock.FileName })
        {
            if (StateRoot.MigrateLegacyFile(
                    Path.Combine(legacyDir, fileName),
                    Path.Combine(targetDir, fileName),
                    log))
                log?.Invoke($"已把 {fileName} 从 {SettingsLayers.CompatDirName}/ 迁移到 {ProjectConfigDirName}/（旧文件保留未删）");
        }
    }

    // ------------------------------------------------------------------
    // 入口
    // ------------------------------------------------------------------

    /// <summary><c>/pm</c> 的命令入口（由 <see cref="TryHandleCommandAsync"/> 分派）。</summary>
    private async Task HandlePmCommandAsync(string args, CancellationToken ct)
    {
        if (!PackageManifest.TryParseArgs(args, out var pm, out var argError))
        {
            Console.WriteLine($"  {argError}");
            return;
        }

        if (pm.Flags.ContainsKey("--help") || pm.Action is "help" or "?" )
        {
            PrintPmHelp();
            return;
        }

        var offline = pm.Flags.ContainsKey("--offline");
        var json = pm.Flags.ContainsKey("--json");
        var yes = pm.Flags.ContainsKey("--yes");
        var force = pm.Flags.ContainsKey("--force");

        switch (pm.Action)
        {
            case "list":
                PrintPmInventoryConsole(includeOk: pm.Flags.ContainsKey("--all"));
                return;
            case "search":
                await PrintPmSearchAsync(pm, offline, json, ct).ConfigureAwait(false);
                return;
            case "info":
                await PrintPmInfoAsync(pm, offline, ct).ConfigureAwait(false);
                return;
            case "install":
                await InstallPmPackageAsync(pm, offline, yes, force, ct).ConfigureAwait(false);
                return;
            case "use":
                await UsePmComponentsAsync(pm, ct).ConfigureAwait(false);
                return;
            case "sources":
                await PrintPmSourcesAsync(offline, ct).ConfigureAwait(false);
                return;
            case "lock":
                PrintPmLockConsole();
                return;
            default:
                Console.WriteLine($"  未知子命令: {pm.Action}");
                PrintPmHelp();
                return;
        }
    }

    private static void PrintPmHelp()
    {
        Console.WriteLine(
            "用法: /pm <子命令> [选项]\n" +
            "  list [--all]              已装组件体检（技能/命令/子代理/输出风格/插件/MCP/外部工具；--all 连正常项一起列）\n" +
            "  search <关键词> [--json] [--offline]   在包目录里检索\n" +
            "  info <名字>[@来源] [--offline]         查看单个包的详情与安装状态\n" +
            "  install <名字>[@来源] [--yes] [--force] [--offline]   安装（先打印计划再确认）\n" +
            "  use [名字...]             把已装组件的声明写进项目层 .skagent/settings.json\n" +
            "  sources [--offline]       各索引来源的检索结果与连通性\n" +
            "  lock                      查看组件来源账本 components.lock\n" +
            "选项: --offline 不联网 / --yes 免确认 / --force 覆盖已存在 / --json 结构化输出 / --source <来源>\n" +
            $"清单: {PmJsonPathPlaceholder}");
    }

    /// <summary>帮助文本里显示的清单路径（静态方法拿不到实例，占位由调用方替换）。</summary>
    private const string PmJsonPathPlaceholder = "<WorkingRoot>/.skagent/pm.json";

    // ------------------------------------------------------------------
    // list：已装组件体检
    // ------------------------------------------------------------------

    private void PrintPmInventoryConsole(bool includeOk)
    {
        Console.WriteLine("  ── 已装组件 ──");
        var items = ComponentInventory.Build(BuildInventoryContext());
        Console.WriteLine(ComponentInventory.Format(items, includeOk));
        Console.WriteLine($"  清单: {PmJsonPath}（不存在时只显示本机已装组件）");
        Console.WriteLine("  提示: /pm search <关键词> 检索可安装的包；/pm install <名字> 安装；/pm lock 看来源账本");
    }

    /// <summary>
    /// 构建体检上下文。目录链与各 Loader 保持同一套（含插件目录），
    /// 否则清单会报出一批「以为丢了其实只是没算进来」的假问题。
    /// </summary>
    private InventoryContext BuildInventoryContext()
    {
        var mcpEntries = (_settings.McpConfigFiles ?? [])
            .Concat(ActivePlugins.SelectMany(p => p.McpEntries)).ToList();
        var servers = McpConfigFile.Resolve(
            _settings.McpServers,
            McpRegistryPlugin.LoadPersistedServers(McpRegistryRoot),
            mcpEntries, _settings.StrictMcpConfig, WorkingRoot, out _);

        IReadOnlyList<string> toolNames = [];
        IReadOnlyList<ToolRegistryPlugin.ToolHealthIssue> toolIssues = [];
        try
        {
            toolNames = _toolPlugin.ToolNames;
            toolIssues = _toolPlugin.CheckHealth();
        }
        catch (Exception ex)
        {
            Console.WriteLine($"  [pm] 外部工具体检失败: {ex.Message}");
        }

        return new InventoryContext(
            SkillsRoot,
            ActivePlugins.SelectMany(p => p.SkillPaths).ToList(),
            CommandsRoot,
            AgentsRoot,
            OutputStylesRoot,
            PluginManifests,
            servers,
            toolNames,
            toolIssues);
    }

    // ------------------------------------------------------------------
    // search / info
    // ------------------------------------------------------------------

    private async Task PrintPmSearchAsync(
        PackageManifest.PmArgs pm, bool offline, bool json, CancellationToken ct)
    {
        var keyword = string.Join(' ', pm.Positional).Trim();
        var catalog = await LoadPmCatalogAsync(offline, ct).ConfigureAwait(false);
        if (catalog is null) return;

        var hits = keyword.Length == 0
            ? catalog.Packages
            : catalog.Packages.Where(p => MatchesKeyword(p, keyword)).ToList();

        if (json)
        {
            var payload = hits.Select(p => new
            {
                name = p.Name,
                type = PackageManifest.TypeKey(p.Type),
                version = p.Version,
                source = p.Source,
                description = p.Description,
                tags = p.Tags,
                url = p.Url,
                sha256 = p.Sha256,
            });
            Console.WriteLine(JsonSerializer.Serialize(payload, JsonOutputOptions));
            return;
        }

        PrintCatalogStatus(catalog);
        if (hits.Count == 0)
        {
            Console.WriteLine(keyword.Length == 0
                ? "  包目录是空的。"
                : $"  没有匹配 “{keyword}” 的包（目录里共 {catalog.Packages.Count} 个）。");
            return;
        }

        var header = keyword.Length == 0
            ? $"包目录（{hits.Count} 个）："
            : $"匹配 “{keyword}”（{hits.Count} 个）：";
        Console.WriteLine("  " + PackageManifest.FormatList(hits, header));
        Console.WriteLine("  安装: /pm install <名字>[@来源]    详情: /pm info <名字>");
    }

    private async Task PrintPmInfoAsync(
        PackageManifest.PmArgs pm, bool offline, CancellationToken ct)
    {
        if (pm.Positional.Count == 0)
        {
            Console.WriteLine("  用法: /pm info <名字>[@来源]");
            return;
        }

        var catalog = await LoadPmCatalogAsync(offline, ct).ConfigureAwait(false);
        if (catalog is null) return;

        var sourceFlag = pm.Flags.TryGetValue("--source", out var sv) ? sv : null;
        if (!PackageInstaller.TryResolve(catalog, pm.Positional[0], sourceFlag, out var pkg, out var error))
        {
            Console.WriteLine("  " + error.Replace("\n", "\n  "));
            return;
        }

        var lockEntry = ComponentLock.Find(
            ComponentLock.Load(ComponentLockPath), pkg.Name, PackageManifest.TypeKey(pkg.Type));
        Console.WriteLine("  " + PackageManifest.FormatDetail(pkg, lockEntry is not null, lockEntry?.Path)
            .Replace("\n", "\n  "));
        if (lockEntry is not null)
            Console.WriteLine($"  来源账本: {lockEntry.Source} · {lockEntry.InstalledAt} · sha256 {ShortHash(lockEntry.Sha256)}");
    }

    // ------------------------------------------------------------------
    // sources / lock
    // ------------------------------------------------------------------

    private async Task PrintPmSourcesAsync(bool offline, CancellationToken ct)
    {
        var catalog = await LoadPmCatalogAsync(offline, ct).ConfigureAwait(false);
        if (catalog is null) return;

        Console.WriteLine("  ── 索引来源 ──");
        PrintCatalogStatus(catalog);
        if (catalog.Sources.Count == 0)
            Console.WriteLine("  没有配置任何远程来源（只使用本地清单）。");
        Console.WriteLine($"  清单: {PmJsonPath}");
    }

    private void PrintPmLockConsole()
    {
        Console.WriteLine("  ── 组件来源账本 ──");
        var entries = ComponentLock.Load(ComponentLockPath);
        if (entries.Count == 0)
        {
            Console.WriteLine($"  {ComponentLockPath} 为空或不存在（还没有用 /pm install 装过东西）。");
            return;
        }

        Console.WriteLine("  " + ComponentLock.FormatList(entries).Replace("\n", "\n  "));
        Console.WriteLine($"  文件: {ComponentLockPath}");
    }

    // ------------------------------------------------------------------
    // install
    // ------------------------------------------------------------------

    private async Task InstallPmPackageAsync(
        PackageManifest.PmArgs pm, bool offline, bool yes, bool force, CancellationToken ct)
    {
        if (pm.Positional.Count == 0)
        {
            Console.WriteLine("  用法: /pm install <名字>[@来源] [--yes] [--force] [--offline]");
            return;
        }

        // 安装会往项目里写文件 / 改 mcp.json（状态目录）/ 登记 plugins.json——只读与计划模式一律拒绝。
        if (!ToolPolicy.IsAllowed("write_file", out var denial))
        {
            Console.WriteLine($"  ! 已拦截安装：{denial}");
            return;
        }

        var catalog = await LoadPmCatalogAsync(offline, ct).ConfigureAwait(false);
        if (catalog is null) return;

        var sourceFlag = pm.Flags.TryGetValue("--source", out var sv) ? sv : null;
        if (!PackageInstaller.TryResolve(catalog, pm.Positional[0], sourceFlag, out var pkg, out var error))
        {
            Console.WriteLine("  " + error.Replace("\n", "\n  "));
            return;
        }

        var paths = PmInstallPaths();
        var plan = PackageInstaller.BuildPlan(pkg, paths);

        Console.WriteLine();
        Console.WriteLine("  " + plan.Format().Replace("\n", "\n  "));
        foreach (var warning in plan.Warnings)
            Console.WriteLine($"  ! {warning}");
        Console.WriteLine();

        if (!yes)
        {
            if (!Prompt.IsInteractive)
            {
                Console.WriteLine("  非交互环境请加 --yes 确认安装（安装会写入文件，不能默认执行）。");
                return;
            }
            var choice = Prompt.AskChoice(
                $"  确认安装 {pkg.Name}？", ["安装", "取消"], defaultIndex: 1);
            if (choice.SingleIndex != 0)
            {
                Console.WriteLine("  已取消。");
                return;
            }
        }

        byte[]? bytes = null;
        if (plan.NeedsDownload)
        {
            try
            {
                Console.WriteLine($"  正在下载 {pkg.Url} …");
                bytes = await PackageRegistry
                    .FetchBytesAsync(pkg.Url, PackageRegistry.DefaultTimeoutSeconds,
                        (int)PackageInstaller.MaxEntryBytes, ct)
                    .ConfigureAwait(false);
            }
            catch (OperationCanceledException) when (ct.IsCancellationRequested)
            {
                Console.WriteLine("  下载已中断（Ctrl+C）。");
                return;
            }
            catch (Exception ex)
            {
                Console.WriteLine($"  下载失败: {ex.Message}");
                return;
            }
        }

        var result = PackageInstaller.Install(
            pkg, bytes, paths, force, DateTime.Now.ToString("yyyy-MM-dd HH:mm:ss"));
        foreach (var warning in result.Warnings)
            Console.WriteLine($"  ! {warning}");

        if (!result.Ok)
        {
            Console.WriteLine($"  x {result.Message.Replace("\n", "\n  ")}");
            return;
        }

        Console.WriteLine($"  + {result.Message}");
        if (result.Lock is not null)
            Console.WriteLine($"  已记账: {ComponentLockPath}（{result.Lock.Ref} · sha256 {ShortHash(result.Lock.Sha256)}）");

        await AfterPmInstallAsync(pkg, ct).ConfigureAwait(false);
        Console.WriteLine("  提示: /pm list 可见体检结果；/pm use 可把声明写进项目层");
    }

    /// <summary>装完之后让组件**真正生效**——否则用户看到「安装成功」但 Agent 还是不知道。</summary>
    private async Task AfterPmInstallAsync(PackageEntry pkg, CancellationToken ct)
    {
        try
        {
            if (pkg.IsMcp)
            {
                await ReloadMcpAsync(ct).ConfigureAwait(false);
                Console.WriteLine("  已重新连接 MCP 服务器。");
            }
            else if (pkg.Type == PackageType.Plugin)
            {
                await ReloadPluginsAsync(ct).ConfigureAwait(false);
            }
            else if (pkg.Type == PackageType.Skill)
            {
                await RefreshSkillsDescriptionAsync().ConfigureAwait(false);
                Console.WriteLine("  技能清单已刷新。");
            }
            else if (pkg.Type == PackageType.Tool)
            {
                await RefreshToolsDescriptionAsync().ConfigureAwait(false);
                Console.WriteLine("  工具清单已刷新；若目录是刚放进来、尚未登记，请再跑 /register-tool。");
            }
        }
        catch (Exception ex)
        {
            Console.WriteLine($"  ! 组件已安装，但即时加载失败: {ex.Message}（重启会话后会重新加载）");
        }
    }

    // ------------------------------------------------------------------
    // use：写项目层
    // ------------------------------------------------------------------

    /// <summary>
    /// 把已装组件的**声明**写进项目层 <c>.skagent/settings.json</c>：
    /// 插件 → <c>PluginDirs</c>，MCP → <c>McpServers</c>。
    /// <para>
    /// 只写声明、不复制文件——包本身留在本机，项目层记录「这个项目需要哪些组件」，
    /// 提交后同事拉代码再 <c>/pm install</c> 即可复现。技能/外部工具落在运行目录
    /// （各 Loader 只认那里的根），写进项目层并不会让它们生效，因此明确不写、只提示。
    /// </para>
    /// </summary>
    private async Task UsePmComponentsAsync(PackageManifest.PmArgs pm, CancellationToken ct)
    {
        var lockEntries = ComponentLock.Load(ComponentLockPath);
        if (lockEntries.Count == 0)
        {
            Console.WriteLine($"  {ComponentLockPath} 为空：先 /pm install <名字> 安装。");
            return;
        }

        var wanted = pm.Positional.Count == 0
            ? lockEntries
            : lockEntries.Where(e => pm.Positional.Any(n =>
                string.Equals(e.Name, n, StringComparison.OrdinalIgnoreCase))).ToList();

        if (wanted.Count == 0)
        {
            Console.WriteLine($"  账本里没有: {string.Join("、", pm.Positional)}");
            return;
        }

        var pluginDirs = new List<string>();
        foreach (var entry in wanted.Where(e => string.Equals(e.Type, "plugin", StringComparison.OrdinalIgnoreCase)))
        {
            if (!string.IsNullOrWhiteSpace(entry.Path) && Directory.Exists(entry.Path))
                pluginDirs.Add(entry.Path);
        }

        var pluginStoreEntries = PluginStore.Load(PluginsPath);
        var mcpNames = new HashSet<string>(
            wanted.Where(e => e.Type.StartsWith("mcp-", StringComparison.OrdinalIgnoreCase)).Select(e => e.Name),
            StringComparer.OrdinalIgnoreCase);
        var mcpServers = McpRegistryPlugin.LoadPersistedServers(McpRegistryRoot)
            .Where(s => mcpNames.Contains(s.Name))
            .ToList();

        var skipped = wanted
            .Where(e => !string.Equals(e.Type, "plugin", StringComparison.OrdinalIgnoreCase)
                        && !e.Type.StartsWith("mcp-", StringComparison.OrdinalIgnoreCase))
            .ToList();

        var settingsPath = SettingsLayers.ProjectSettingsPath(WorkingRoot);
        if (!TryWriteProjectSettings(settingsPath, pluginDirs, mcpServers, out var writeError))
        {
            Console.WriteLine($"  x 写入项目层失败: {writeError}");
            return;
        }

        Console.WriteLine($"  已写入项目层: {settingsPath}");
        if (pluginDirs.Count > 0)
            Console.WriteLine($"    插件目录 +{pluginDirs.Count}：{string.Join("、", pluginDirs.Select(Path.GetFileName))}");
        if (mcpServers.Count > 0)
            Console.WriteLine($"    MCP 服务器 +{mcpServers.Count}：{string.Join("、", mcpServers.Select(s => s.Name))}");
        foreach (var entry in skipped)
            Console.WriteLine($"    跳过 {entry.Name}（{entry.Type}）：落在运行目录，项目层声明不会让它生效");
        if (pluginDirs.Count == 0 && mcpServers.Count == 0)
            Console.WriteLine("    没有可写进项目层的条目。");

        // 项目层可能在下次启动才生效；本次会话已装的组件上面已经即时加载过。
        await Task.CompletedTask;
    }

    /// <summary>
    /// 合并写入项目层设置：只增不删、只改这两组数组，其它键与 <c>AgentSettings</c> 包裹原样保留。
    /// 坏 JSON 一律拒绝覆盖——配置文件写坏了比不写更糟。
    /// </summary>
    private static bool TryWriteProjectSettings(
        string path,
        IReadOnlyList<string> pluginDirs,
        IReadOnlyList<McpServerConfig> mcpServers,
        out string error)
    {
        error = "";
        try
        {
            JsonObject root;
            if (File.Exists(path))
            {
                var text = FileSystemPlugin.DecodeWithEncoding(File.ReadAllBytes(path)).Text;
                if (JsonNode.Parse(text) is not JsonObject parsed)
                {
                    error = $"{path} 的顶层不是 JSON 对象，已拒绝覆盖";
                    return false;
                }
                root = parsed;
            }
            else
            {
                root = new JsonObject();
            }

            // 兼容 {"AgentSettings":{...}} 包裹
            var target = root["AgentSettings"] is JsonObject wrapped ? wrapped : root;

            if (pluginDirs.Count > 0)
            {
                var existing = ReadStringArray(target["PluginDirs"]);
                foreach (var dir in pluginDirs)
                    if (!existing.Contains(dir, StringComparer.OrdinalIgnoreCase))
                        existing.Add(dir);
                target["PluginDirs"] = ToJsonArray(existing);
            }

            if (mcpServers.Count > 0)
            {
                var existing = target["McpServers"] as JsonArray ?? new JsonArray();
                var names = new HashSet<string>(
                    existing.OfType<JsonObject>()
                        .Select(o => o["Name"]?.GetValue<string>() ?? o["name"]?.GetValue<string>() ?? "")
                        .Where(n => n.Length > 0),
                    StringComparer.OrdinalIgnoreCase);
                foreach (var server in mcpServers)
                {
                    if (names.Contains(server.Name)) continue;
                    existing.Add(McpServerToJson(server));
                    names.Add(server.Name);
                }
                target["McpServers"] = existing;
            }

            Directory.CreateDirectory(Path.GetDirectoryName(path)!);
            File.WriteAllText(path,
                root.ToJsonString(new JsonSerializerOptions
                {
                    WriteIndented = true,
                    Encoder = JavaScriptEncoder.UnsafeRelaxedJsonEscaping,
                }),
                new UTF8Encoding(false));
            return true;
        }
        catch (Exception ex)
        {
            error = ex.Message;
            return false;
        }
    }

    private static List<string> ReadStringArray(JsonNode? node)
    {
        var result = new List<string>();
        if (node is not JsonArray array) return result;
        foreach (var item in array)
        {
            var value = item?.GetValue<string>();
            if (!string.IsNullOrWhiteSpace(value)) result.Add(value);
        }
        return result;
    }

    private static JsonArray ToJsonArray(IEnumerable<string> values)
    {
        var array = new JsonArray();
        foreach (var value in values) array.Add(value);
        return array;
    }

    private static JsonObject McpServerToJson(McpServerConfig server)
    {
        var obj = new JsonObject
        {
            ["Name"] = server.Name,
            ["Transport"] = server.Transport.ToString().ToLowerInvariant(),
            ["TimeoutSeconds"] = server.TimeoutSeconds,
        };
        if (!string.IsNullOrWhiteSpace(server.Endpoint)) obj["Endpoint"] = server.Endpoint;
        if (!string.IsNullOrWhiteSpace(server.Command)) obj["Command"] = server.Command;
        if (server.Arguments is { Length: > 0 })
            obj["Arguments"] = ToJsonArray(server.Arguments);
        if (server.Headers is { Count: > 0 })
        {
            var headers = new JsonObject();
            foreach (var (key, value) in server.Headers) headers[key] = value;
            obj["Headers"] = headers;
        }
        return obj;
    }

    // ------------------------------------------------------------------
    // 共用辅助
    // ------------------------------------------------------------------

    private static readonly JsonSerializerOptions JsonOutputOptions = new()
    {
        WriteIndented = true,
        Encoder = JavaScriptEncoder.UnsafeRelaxedJsonEscaping,
    };

    /// <summary>加载包目录；清单不存在时给出可操作指引并返回 null。</summary>
    private async Task<Catalog?> LoadPmCatalogAsync(bool offline, CancellationToken ct)
    {
        Catalog catalog;
        try
        {
            catalog = await PackageRegistry
                .LoadAsync(PmJsonPath, offline, PackageRegistry.DefaultTimeoutSeconds, ct)
                .ConfigureAwait(false);
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested)
        {
            Console.WriteLine("  已中断（Ctrl+C）。");
            return null;
        }
        catch (Exception ex)
        {
            Console.WriteLine($"  x 读取包清单失败: {ex.Message}");
            return null;
        }

        if (!File.Exists(PmJsonPath) && catalog.Packages.Count == 0)
        {
            Console.WriteLine($"  未找到包清单: {PmJsonPath}");
            Console.WriteLine("  新建该文件即可检索与安装，例如：");
            Console.WriteLine("    {\"version\":1,\"sources\":[],\"packages\":[{\"name\":\"...\",\"type\":\"mcp-stdio\",...}]}");
            Console.WriteLine("  本机已装组件用 /pm list 查看。");
            return null;
        }

        return catalog;
    }

    private static void PrintCatalogStatus(Catalog catalog)
    {
        if (catalog.Status.Count == 0) return;
        foreach (var status in catalog.Status)
            Console.WriteLine($"  {(status.Ok ? "·" : "x")} {status.Name}: {status.Detail}");
        foreach (var error in catalog.Errors.Take(5))
            Console.WriteLine($"  ! {error}");
        if (catalog.Errors.Count > 5)
            Console.WriteLine($"  ! 另有 {catalog.Errors.Count - 5} 条问题未列出");
    }

    private static bool MatchesKeyword(PackageEntry p, string keyword)
    {
        bool Hit(string? text) =>
            !string.IsNullOrEmpty(text) && text.Contains(keyword, StringComparison.OrdinalIgnoreCase);

        return Hit(p.Name) || Hit(p.Description) || Hit(p.Source)
               || p.Tags.Any(Hit)
               || Hit(PackageManifest.TypeText(p.Type))
               || Hit(PackageManifest.TypeKey(p.Type));
    }

    private static string ShortHash(string hash)
        => string.IsNullOrWhiteSpace(hash) ? "（无）" : hash.Length <= 12 ? hash : hash[..12] + "…";
}
