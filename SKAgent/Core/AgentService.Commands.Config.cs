using System.Reflection;
using System.Text;
using SKAgent.Llm;
using SKAgent.Plugins;

namespace SKAgent.Core;

public sealed partial class AgentService
{
    // ------------------------------------------------------------------
    // 插件（Claude Code 兼容：skills/commands/agents/hooks/mcp）
    // ------------------------------------------------------------------

    /// <summary>
    /// 处理 <c>/plugin [list|info &lt;名字&gt;|add &lt;目录&gt;|remove &lt;名字&gt;|enable &lt;名字&gt;|disable &lt;名字&gt;|reload]</c>。
    /// 增删/启停只改 <c>plugins.json</c> 持久化增量，配置基线（appsettings / --plugin-dir）不可在这里移除。
    /// </summary>
    private async Task HandlePluginCommandAsync(string args, CancellationToken ct)
    {
        var command = PluginStore.ParseCommand(args);
        if (command.Error is not null)
        {
            // 参数缺失给 `~ 用法`，写错子命令给 `x 失败`——两类文案在解析层都叫 Error，这里按前缀分槽
            Console.WriteLine(command.Error.StartsWith("用法", StringComparison.Ordinal)
                ? CommandOutput.Hint(command.Error)
                : CommandOutput.Failure(command.Error));
            return;
        }

        switch (command.Action)
        {
            case "list":
                PrintPluginsConsole();
                return;

            case "info":
                PrintPluginInfoConsole(command.Argument!);
                return;

            case "reload":
                await ReloadPluginsAsync(ct);
                return;

            case "add":
            {
                var persisted = PluginStore.Load(PluginsPath);
                if (!PluginStore.Add(persisted, command.Argument!, WorkingRoot, "持久化", out var addError))
                {
                    Console.WriteLine(addError);
                    return;
                }
                if (!PluginStore.Save(PluginsPath, persisted, out var saveError))
                {
                    Console.WriteLine(CommandOutput.Failure($"插件登记保存失败: {saveError}"));
                    return;
                }
                Console.WriteLine(CommandOutput.Success($"已登记插件目录: {persisted[^1].Path}"));
                await ReloadPluginsAsync(ct);
                return;
            }

            case "remove":
            case "enable":
            case "disable":
            {
                var target = FindPluginByName(command.Argument!);
                if (target is null)
                {
                    Console.WriteLine(CommandOutput.Failure($"插件不存在: {command.Argument}（用 /plugin list 查看）"));
                    return;
                }
                if (string.Equals(target.Source, "配置", StringComparison.Ordinal))
                {
                    Console.WriteLine(CommandOutput.Warning($"插件 “{target.Name}” 来自配置基线（appsettings.PluginDirs / --plugin-dir），不能在这里移除或启停；请修改配置或启动参数。"));
                    return;
                }

                var persisted = PluginStore.Load(PluginsPath);
                var ok = command.Action switch
                {
                    "remove" => PluginStore.Remove(persisted, target.RootPath),
                    _ => PluginStore.SetEnabled(persisted, target.RootPath, command.Action == "enable"),
                };
                if (!ok)
                {
                    Console.WriteLine(CommandOutput.Warning($"插件未在 plugins.json 中登记: {target.Name}"));
                    return;
                }
                if (!PluginStore.Save(PluginsPath, persisted, out var saveError))
                {
                    Console.WriteLine(CommandOutput.Failure($"插件登记保存失败: {saveError}"));
                    return;
                }
                Console.WriteLine(CommandOutput.Success(command.Action switch
                {
                    "remove" => $"已移除插件: {target.Name}",
                    "enable" => $"已启用插件: {target.Name}",
                    _ => $"已禁用插件: {target.Name}",
                }));
                await ReloadPluginsAsync(ct);
                return;
            }
        }
    }

    private PluginManifest? FindPluginByName(string name)
    {
        var text = (name ?? "").Trim();
        return PluginManifests.FirstOrDefault(p =>
            string.Equals(p.Name, text, StringComparison.OrdinalIgnoreCase));
    }

    /// <summary>列出全部插件（/plugin 无参数与 list）。</summary>
    private void PrintPluginsConsole()
    {
        if (PluginManifests.Count == 0)
        {
            Console.WriteLine(CommandOutput.Hint("没有已加载的插件。用 /plugin add <目录> 登记（目录需含 .claude-plugin/plugin.json）。"));
        }
        else
        {
            Console.WriteLine(CommandOutput.Head($"插件（{PluginManifests.Count} 个，启用 {ActivePlugins.Count()}）："));
            foreach (var p in PluginManifests.OrderBy(p => p.Name, StringComparer.OrdinalIgnoreCase))
            {
                var version = string.IsNullOrWhiteSpace(p.Version) ? "" : $" v{p.Version}";
                // 启用标记只用 ASCII：`✓`（U+2713）是 East-Asian Ambiguous 字符，中文终端按双列渲染，
                // 会让 `[✓] 名字` 比 `[ ] 名字` 宽一列、整列名字错位。`[v]` 与任务清单同一套写法
                // （`[x]` 读作「失败」，见 CommandOutput 的槽位说明），条目前缀也用 `- `
                // （`  - [v] …`），与任务清单/交付物清单/后台命令同一套缩进树。
                Console.WriteLine(CommandOutput.Detail($"- {(p.Enabled ? "[v]" : "[ ]")} {p.Name}{version}（{p.DescribeComponents()}）[{p.Source}]"));
                // 续行对齐到条目正文列（`  - ` 之后），与任务清单的折行续行同一口径。
                Console.WriteLine(CommandOutput.Detail($"  {p.RootPath}"));
            }
        }
        Console.WriteLine(CommandOutput.Detail($"- 插件配置文件：{PluginsPath}"));
        Console.WriteLine(CommandOutput.Hint("用法: /plugin info <名字> 查看详情；/plugin add <目录> 登记；/plugin reload 重新加载"));
    }

    /// <summary>查看单个插件详情（/plugin info &lt;名字&gt;）。</summary>
    private void PrintPluginInfoConsole(string name)
    {
        var p = FindPluginByName(name);
        if (p is null)
        {
            Console.WriteLine(CommandOutput.Failure($"插件不存在: {name}（用 /plugin list 查看）"));
            return;
        }

        Console.WriteLine(CommandOutput.Head($"插件：{p.Name}{(string.IsNullOrWhiteSpace(p.Version) ? "" : " v" + p.Version)}"));
        // 键值行统一 `  - 标签：值`，冒号用全角——旧写法靠空格对齐，中文标签一变就整列错开。
        Console.WriteLine(CommandOutput.Detail($"- 状态：{(p.Enabled ? "启用" : "禁用")}（来源：{p.Source}）"));
        Console.WriteLine(CommandOutput.Detail($"- 目录：{p.RootPath}"));
        if (!string.IsNullOrWhiteSpace(p.Description)) Console.WriteLine(CommandOutput.Detail($"- 简介：{p.Description}"));
        if (!string.IsNullOrWhiteSpace(p.Author)) Console.WriteLine(CommandOutput.Detail($"- 作者：{p.Author}"));
        if (!string.IsNullOrWhiteSpace(p.Homepage)) Console.WriteLine(CommandOutput.Detail($"- 主页：{p.Homepage}"));
        if (p.SkillPaths.Count > 0) Console.WriteLine(CommandOutput.Detail($"- 技能目录：{string.Join("；", p.SkillPaths)}"));
        if (p.CommandPaths.Count > 0) Console.WriteLine(CommandOutput.Detail($"- 命令目录：{string.Join("；", p.CommandPaths)}"));
        if (p.AgentPaths.Count > 0) Console.WriteLine(CommandOutput.Detail($"- 子代理目录：{string.Join("；", p.AgentPaths)}"));
        if (p.HookFiles.Count > 0) Console.WriteLine(CommandOutput.Detail($"- 钩子：{p.Hooks.Count} 条规则（{string.Join("；", p.HookFiles)}）"));
        if (p.McpEntries.Count > 0) Console.WriteLine(CommandOutput.Detail($"- MCP：{p.McpEntries.Count} 个配置"));
    }

    /// <summary>调用技能插件的 generate_skill_from_project 函数，根据项目自动生成技能。</summary>
    private async Task<string> GenerateSkillFromProjectAsync(string name, CancellationToken ct)
    {
        if (!_tools.Plugins.TryGetPlugin("SkillRegistryPlugin", out var plugin) ||
            !plugin.TryGetFunction("generate_skill_from_project", out var fn))
            return "技能插件或函数不存在";

        var result = await fn.InvokeAsync(BuildGenerateSkillArguments(name), ct) as string;
        await RefreshSkillsDescriptionAsync();
        return result ?? "技能生成结果为空";
    }

    /// <summary>
    /// <c>generate_skill_from_project</c> 的调用参数（纯函数，供命令层与离线 E2E 共用）。
    ///
    /// 单独抽出来是因为漏参数会**整进程崩溃**：参数绑定阶段会抛
    /// <c>ToolArgumentException: Missing argument for function parameter 'description'</c>，
    /// 而那时异常发生在 <c>InvokeAsync</c> 内部、命令层没有 try 兜底。
    /// E2E 拿插件方法的形参清单逐个核对这里有没有给值，防止插件加参数后再次漏填。
    /// </summary>
    internal static ToolArguments BuildGenerateSkillArguments(string name) => new()
    {
        ["name"] = name,
        ["description"] = $"根据项目自动生成（{name}）",
    };

    /// <summary>列出当前模型与预置可选模型（/model）。</summary>
    private void PrintModelConsole()
        => Console.WriteLine(ModelSelector.FormatList(CurrentModel, DefaultModel, _settings.Models));

    /// <summary>切换当前模型（/model <模型名> | /model default）。只影响之后的请求。</summary>
    private void HandleModelCommand(string argument)
    {
        var arg = argument.Trim();
        if (arg.Length == 0)
        {
            PrintModelConsole();
            return;
        }

        var model = ModelSelector.Resolve(arg, DefaultModel);
        if (string.IsNullOrWhiteSpace(model))
        {
            Console.WriteLine(CommandOutput.Failure("模型名不能为空。用法: /model <模型名> | /model default"));
            return;
        }

        var previous = CurrentModel;
        CurrentModel = model;
        // 历史里已有的系统提示与对话不动：模型切换是「接下来谁接着说」，不是重开会话。
        Console.WriteLine(previous.Equals(model, StringComparison.OrdinalIgnoreCase)
            ? CommandOutput.Hint($"模型未变: {model}")
            : CommandOutput.Success($"已切换模型: {previous} → {model}（下一轮请求生效）"));
    }

    /// <summary>打印当前会话状态与上下文用量（/status）。</summary>
    /// <summary>
    /// 当前状态栏文本（<c>off</c> 时返回空串）。由 <see cref="Program"/> 在启动与每轮结束后打印，
    /// 位置在底部输入栏上方，因此只允许一行（模板里的换行由格式化器压平）。
    /// </summary>
    public string FormatStatusLine()
    {
        if (StatusLineFormatter.IsOff(StatusLineTemplate)) return "";

        var items = Todos?.Items ?? [];
        var done = items.Count(t => t.Status == "completed");
        return StatusLineFormatter.Format(StatusLineTemplate, new StatusLineFormatter.Data(
            CurrentModel,
            SessionTitle,
            WorkingRoot,
            StatusLineFormatter.FormatContext(GetContextUsage()),
            done,
            items.Count,
            SessionCost(),
            _chat.Usage.Total));
    }

    /// <summary>
    /// <c>/statusline [模板|off|default]</c>：查看/设置/关闭状态栏。
    /// 无参时展示当前模板、可用占位符并打印一行预览；设置后立即预览，不用等下一轮。
    /// </summary>
    private void HandleStatusLineCommand(string args)
    {
        var arg = args.Trim();
        if (arg.Length == 0)
        {
            Console.WriteLine(CommandOutput.Detail($"- 状态栏模板：{(StatusLineFormatter.IsOff(StatusLineTemplate) ? "已关闭" : StatusLineTemplate)}"));
            Console.WriteLine(StatusLineFormatter.DescribePlaceholders());
            Console.WriteLine(CommandOutput.Hint("用法: /statusline <模板>  |  /statusline off  |  /statusline default"));
            PrintStatusLinePreview();
            return;
        }

        if (StatusLineFormatter.IsOff(arg))
            StatusLineTemplate = StatusLineFormatter.OffValue;
        else if (arg.Equals("default", StringComparison.OrdinalIgnoreCase))
            StatusLineTemplate = string.IsNullOrWhiteSpace(_settings.StatusLine)
                ? StatusLineFormatter.DefaultTemplate
                : _settings.StatusLine.Trim();
        else
            StatusLineTemplate = arg;

        if (StatusLineFormatter.IsOff(StatusLineTemplate))
        {
            Console.WriteLine(CommandOutput.Detail("- 状态栏已关闭（/statusline default 恢复默认模板）。"));
            return;
        }
        Console.WriteLine(CommandOutput.Detail($"- 状态栏模板：{StatusLineTemplate}"));
        PrintStatusLinePreview();
    }

    private void PrintStatusLinePreview()
    {
        var line = FormatStatusLine();
        if (line.Length > 0) Console.WriteLine(CommandOutput.Detail(line));
    }

    /// <summary>
    /// <c>/config [list|get|set|unset]</c>：查看当前生效配置，或把单个键写回
    /// <c>.claude/settings.local.json</c>。写回只改目标键、保留文件其它内容；
    /// 改完尽力热应用，个别只在启动时构建的配置会提示重启。
    /// </summary>
    private void HandleConfigCommand(string argument)
    {
        var text = (argument ?? "").Trim();
        if (text.Length == 0)
        {
            PrintConfigConsole(ConfigEditor.Catalog);
            return;
        }

        var parts = text.Split([' ', '\t'], 3, StringSplitOptions.RemoveEmptyEntries);
        switch (parts[0].ToLowerInvariant())
        {
            case "list":
            case "ls":
                PrintConfigConsole(ConfigEditor.AllKeys()
                    .Select(k => new ConfigEditor.CatalogEntry(k, ""))
                    .ToList());
                return;

            case "get":
            case "show":
                if (parts.Length < 2)
                {
                    Console.WriteLine(CommandOutput.Hint("用法: /config get <键>"));
                    return;
                }
                PrintConfigValue(parts[1]);
                return;

            case "set":
                if (parts.Length < 3)
                {
                    Console.WriteLine(CommandOutput.Hint("用法: /config set <键> <值>（值含空格时整段保留）"));
                    return;
                }
                WriteConfigKey(parts[1], parts[2], unset: false);
                return;

            case "unset":
            case "remove":
                if (parts.Length < 2)
                {
                    Console.WriteLine(CommandOutput.Hint("用法: /config unset <键>"));
                    return;
                }
                WriteConfigKey(parts[1], null, unset: true);
                return;

            default:
                // 省略子命令：/config Model 等价于 /config get Model
                PrintConfigValue(parts[0]);
                return;
        }
    }

    private void PrintConfigConsole(IReadOnlyList<ConfigEditor.CatalogEntry> entries)
    {
        Console.WriteLine(CommandOutput.Section("当前配置"));
        // 键值行统一 `  - 标签：值`，冒号用全角——旧写法靠空格对齐，中文标签一变就整列错开。
        Console.WriteLine(CommandOutput.Detail($"- 生效层级：{SettingsLayers.DescribeSources(SettingSources)}"
            + "（user → project → local 依次覆盖 appsettings.json）"));
        var width = entries.Count == 0 ? 0 : entries.Max(e => ContextReport.DisplayWidth(e.Key));
        foreach (var entry in entries)
        {
            var value = ConfigEditor.Get(_settings, entry.Key, out _) ?? "(未设置)";
            var desc = entry.Description.Length > 0 ? $"  // {entry.Description}" : "";
            // 配置键落 `  - ` 条目，键名按显示宽度补齐后接 `=`（补齐的是键名，不是整行）。
            Console.WriteLine(CommandOutput.Detail(
                $"- {ContextReport.PadRightDisplay(entry.Key, width)} = {value}{desc}"));
        }
        Console.WriteLine(CommandOutput.Detail($"- 写回文件：{ConfigEditor.LocalSettingsPath(WorkingRoot)}"));
        Console.WriteLine(CommandOutput.Hint("用法: /config list | /config get <键> | /config set <键> <值> | /config unset <键>"));
        Console.WriteLine(CommandOutput.Detail("- 说明：set/unset 只改目标键、保留文件其它内容；能热应用的立即生效，其余提示重启。"));
    }

    private void PrintConfigValue(string key)
    {
        var value = ConfigEditor.Get(_settings, key, out var error);
        if (value is null)
        {
            Console.WriteLine(CommandOutput.Failure($"{error}"));
            return;
        }
        SettingsLayers.TryGetOverridable(key, out var property);
        Console.WriteLine(CommandOutput.Detail($"- {property.Name} = {value}"));
        Console.WriteLine(CommandOutput.Detail($"- 生效层级：{DescribeConfigSource(property.Name)}"));
    }

    /// <summary>该键最终由哪一层提供的（没被任何层覆盖则视为 appsettings.json）。</summary>
    private string DescribeConfigSource(string key)
    {
        // 本次 /config 改过的键：以刚写回的文件为准（启动时的分层结果已经过时）
        if (_configKeySources.TryGetValue(key, out var changed))
            return changed;

        for (var i = SettingsLayerResults.Count - 1; i >= 0; i--)
        {
            var layer = SettingsLayerResults[i];
            if (layer.Applied.Any(a => string.Equals(a, key, StringComparison.OrdinalIgnoreCase)))
                return layer.Label ?? layer.Path;
        }
        return "appsettings.json（或命令行覆盖）";
    }

    private void WriteConfigKey(string key, string? rawValue, bool unset)
    {
        if (!SettingsLayers.TryGetOverridable(key, out var property))
        {
            Console.WriteLine(CommandOutput.Detail($"- 未知配置项：{key.Trim()}（用 /config list 查看可用键）"));
            return;
        }

        var path = ConfigEditor.LocalSettingsPath(WorkingRoot);
        string? existing;
        try
        {
            existing = File.Exists(path)
                ? FileSystemPlugin.DecodeWithEncoding(File.ReadAllBytes(path)).Text
                : null;
        }
        catch (Exception ex)
        {
            Console.WriteLine(CommandOutput.Failure($"读取失败: {path}（{ex.Message}）"));
            return;
        }

        var value = UnquoteConfigValue(rawValue);
        string newJson;
        string? error;
        object? coerced = null;
        if (unset)
        {
            if (!ConfigEditor.Unset(existing, property.Name, out newJson, out var removed, out error))
            {
                Console.WriteLine(CommandOutput.Failure($"{error}"));
                return;
            }
            if (!removed)
            {
                Console.WriteLine(CommandOutput.Detail($"- {property.Name} 未在 {path} 中设置，无需删除。"));
                Console.WriteLine(CommandOutput.Detail($"- 当前生效：{ConfigEditor.FormatValue(property.GetValue(_settings))}"
                    + $"（{DescribeConfigSource(property.Name)}）"));
                return;
            }
        }
        else if (!ConfigEditor.TryCoerce(property.Name, value, out _, out coerced, out error)
                 || !ConfigEditor.Set(existing, property.Name, value, out newJson, out error))
        {
            Console.WriteLine(CommandOutput.Failure($"{error}"));
            return;
        }

        try
        {
            Directory.CreateDirectory(Path.GetDirectoryName(path)!);
            AtomicFile.WriteAllText(path, newJson, new UTF8Encoding(false));
        }
        catch (Exception ex)
        {
            Console.WriteLine(CommandOutput.Failure($"写入失败: {path}（{ex.Message}）"));
            return;
        }

        _configKeySources[property.Name] = unset
            ? "已从 .claude/settings.local.json 移除（重启后按上层/基线生效）"
            : $"{path}（本次 /config 写入）";

        Console.WriteLine(unset
            ? CommandOutput.Success($"[配置] 已从 {path} 删除 {property.Name}")
            : CommandOutput.Success($"[配置] 已写入 {path}: {property.Name} = {ConfigEditor.FormatValue(coerced)}"));

        if (unset)
        {
            Console.WriteLine(CommandOutput.Hint("[配置] 本次会话仍用当前值；重启后按上层/基线生效。"));
        }
        else
        {
            Console.WriteLine(CommandOutput.Hint($"[配置] {ApplyConfigValue(property, coerced)}"));
        }

        if (!SettingSources.HasFlag(SettingsLayers.SettingSources.Local))
            Console.WriteLine(CommandOutput.Hint("[提示] 本次启动未启用 local 层（--setting-sources），写回不会在下次启动生效。"));
    }

    /// <summary>去掉整体包住值的成对引号（<c>/config set StatusLine "a b"</c>）。</summary>
    private static string? UnquoteConfigValue(string? raw)
    {
        var text = raw?.Trim();
        if (string.IsNullOrEmpty(text) || text.Length < 2)
            return raw;
        return (text[0] == '"' && text[^1] == '"') || (text[0] == '\'' && text[^1] == '\'')
            ? text[1..^1]
            : raw;
    }

    /// <summary>
    /// 把刚写入的单个键热应用到当前会话。只在启动时构建的部分（工具策略 / 审批 / 钩子 /
    /// 目录 / MCP / 子代理上限）不就地改，如实提示重启，避免出现「显示已改、实际没变」。
    /// </summary>
    private string ApplyConfigValue(PropertyInfo property, object? value)
    {
        switch (property.Name)
        {
            case nameof(AgentSettings.Model):
                property.SetValue(_settings, value);
                CurrentModel = value as string ?? DefaultModel;
                return $"已切到模型 {CurrentModel}（下一轮请求生效）";

            case nameof(AgentSettings.StatusLine):
                property.SetValue(_settings, value);
                StatusLineTemplate = value is string template && template.Trim().Length > 0
                    ? template.Trim()
                    : StatusLineFormatter.DefaultTemplate;
                return StatusLineFormatter.IsOff(StatusLineTemplate)
                    ? "状态栏已关闭"
                    : "状态栏已更新（下一轮结束后显示）";

            case nameof(AgentSettings.SystemPrompt):
            case nameof(AgentSettings.AppendSystemPrompt):
            case nameof(AgentSettings.LoadProjectConventions):
            case nameof(AgentSettings.ProjectConventionsMaxChars):
                property.SetValue(_settings, value);
                RebuildSystemPrompt();
                return "系统提示已重建（下一轮生效）";

            case nameof(AgentSettings.DisabledNudges):
                // 提醒开关是进程内静态状态，写盘本身不会生效——必须重新装配，否则
                // /config get 显示新值、提醒却照旧响（正是这段 switch 要避免的「显示已改、实际没变」）。
                property.SetValue(_settings, value);
                NudgeGate.Configure(_settings.DisabledNudges, out var unknownNudges, out var protectedNudges);
                if (unknownNudges.Count > 0)
                    Console.WriteLine(CommandOutput.Warning(
                        $"[提醒] 不认识的项已忽略：{string.Join("、", unknownNudges)}（/nudges 查看全部 id）"));
                if (protectedNudges.Count > 0)
                    Console.WriteLine(CommandOutput.Warning(
                        $"[提醒] 安全类护栏不可关闭：{string.Join("、", protectedNudges)}"));
                return $"提醒开关已重载（关闭 {NudgeGate.All.Count(n => !NudgeGate.Allow(n.Id))} 条，"
                    + "命中计数保留）";

            case nameof(AgentSettings.OutputStyle):
            {
                property.SetValue(_settings, value);
                ReloadOutputStyles();
                _outputStyle = OutputStyleStore.Find(_outputStyles, value as string ?? OutputStyleStore.DefaultName)
                    ?? OutputStyleStore.Find(_outputStyles, OutputStyleStore.DefaultName)!;
                RebuildSystemPrompt();
                return $"输出风格已切到 {_outputStyle.Name}（下一轮生效）";
            }

            // 只在启动时构建一次：不就地改，避免「/config get 显示新值但实际仍是旧值」
            case nameof(AgentSettings.AllowedTools):
            case nameof(AgentSettings.DeniedTools):
            case nameof(AgentSettings.ReadOnlyMode):
            case nameof(AgentSettings.ApprovalMode):
            case nameof(AgentSettings.ApproveFileChanges):
            case nameof(AgentSettings.Hooks):
            // 计划确认口径在 IntentionPlugin 构造时就定死（它不看 _settings）：改完要重启才对得上。
            case nameof(AgentSettings.PlanConfirmMode):
            case nameof(AgentSettings.McpServers):
            case nameof(AgentSettings.McpConfigFiles):
            case nameof(AgentSettings.StrictMcpConfig):
            case nameof(AgentSettings.BaseUrl):
            case nameof(AgentSettings.ApiKey):
            case nameof(AgentSettings.MaxSubagentSteps):
            case nameof(AgentSettings.MaxParallelSubagents):
            case nameof(AgentSettings.SkillsDir):
            case nameof(AgentSettings.ToolsDir):
            case nameof(AgentSettings.KnowledgeDir):
            case nameof(AgentSettings.CommandsDir):
            case nameof(AgentSettings.AgentsDir):
            case nameof(AgentSettings.TempDir):
                return "重启会话后生效（本次仍用当前值）";

            default:
                // 其余键都在使用点直接读 _settings，改完即生效
                property.SetValue(_settings, value);
                return "已即时生效";
        }
    }

    /// <summary>
    /// <c>/status</c>：默认只打印最关键的几项（模型 / 会话 / 上下文 / 用量费用），
    /// <c>/status full</c> 再看完整状态（限制与权限、费用上限明细、分层设置、钩子、检查点等）。
    /// </summary>
    private void PrintStatusConsole(string argument = "")
    {
        var arg = (argument ?? "").Trim();
        if (arg.Equals("full", StringComparison.OrdinalIgnoreCase) || arg.Equals("all", StringComparison.OrdinalIgnoreCase))
        {
            PrintStatusConsoleFull();
            return;
        }
        if (arg.Length > 0)
        {
            Console.WriteLine(CommandOutput.Failure($"未知参数: {arg}（用法: /status | /status full）"));
            return;
        }

        Console.WriteLine(CommandOutput.Section("会话状态"));
        // 键值行统一 `  - 标签：值`：状态槽（`  `）之后自带条目符号，冒号用全角——
        // 旧写法靠空格对齐（`模型    : `）在中文标签宽度变化时会整列错开。
        Console.WriteLine(CommandOutput.Detail($"- 模型：{CurrentModel}"
            + (string.Equals(CurrentModel, DefaultModel, StringComparison.OrdinalIgnoreCase)
                ? "" : $"（已切换；配置默认 {DefaultModel}）")));
        Console.WriteLine(CommandOutput.Detail($"- 会话：{SessionId}"
            + (_sessions.Title is { Length: > 0 } t ? $"（{t}）" : "")));
        Console.WriteLine(CommandOutput.Detail($"- 上下文：{FormatContextUsage(GetContextUsage())}"));

        var tokens = _chat.Usage.Total;
        var cost = SessionCost();
        var summary = tokens.Requests > 0
            ? TokenUsageFormatter.Format(tokens)
            : "暂无（网关未返回 usage）";
        if (cost is { } used) summary += $"，费用 {TokenCost.Format(used)}";
        if (MaxBudgetUsd > 0)
            summary += cost is { } c
                ? $"（上限 {TokenCost.Format(MaxBudgetUsd)}"
                    + (IsBudgetExceeded(MaxBudgetUsd, c) is null ? "，未超限）" : "，已超限）")
                : $"（上限 {TokenCost.Format(MaxBudgetUsd)}）";
        Console.WriteLine(CommandOutput.Detail($"- 用量：{summary}"));
    }

    /// <summary>完整状态明细（<c>/status full</c>）。</summary>
    private void PrintStatusConsoleFull()
    {
        var usage = GetContextUsage();
        var compacted = _history.Any(m => m.Role == AuthorRole.System
            && (m.Content ?? "").StartsWith(SummaryMarker, StringComparison.Ordinal));
        Console.WriteLine(CommandOutput.Section("会话状态"));
        // 键值行统一 `  - 标签：值`：状态槽（`  `）之后自带条目符号，冒号用全角——
        // 旧写法靠空格对齐（`模型      : `）在中文标签宽度变化时会整列错开。
        Console.WriteLine(CommandOutput.Detail($"- 模型：{CurrentModel}"
            + (string.Equals(CurrentModel, DefaultModel, StringComparison.OrdinalIgnoreCase)
                ? "" : $"（已切换；配置默认 {DefaultModel}）")));
        if (FallbackModel is { } fallback)
            Console.WriteLine(CommandOutput.Detail($"- 备用模型：{fallback}"
                + (string.Equals(fallback, CurrentModel, StringComparison.OrdinalIgnoreCase)
                    ? "（与当前相同，不会触发回退）" : "（主模型不可用时自动切换）")));
        Console.WriteLine(CommandOutput.Detail($"- 会话ID：{SessionId}"));
        if (_sessions.Title is { Length: > 0 } sessionTitle)
            Console.WriteLine(CommandOutput.Detail($"- 会话标题：{sessionTitle}"));
        Console.WriteLine(CommandOutput.Detail($"- 上下文：{FormatContextUsage(usage)}"));

        // 真实 token 用量（网关返回的 usage，不是字符估算）
        var tokens = _chat.Usage.Total;
        Console.WriteLine(CommandOutput.Detail(tokens.Requests > 0
            ? $"- Token用量：{TokenUsageFormatter.Format(tokens)}（本会话，{tokens.Requests} 次请求）"
            : "- Token用量：暂无（网关未返回 usage）"));
        var cost = SessionCost();
        if (cost is { } totalCost)
            Console.WriteLine(CommandOutput.Detail($"- 费用估算：{TokenCost.Format(totalCost)}（按 ModelPricing 配置）"));
        if (MaxBudgetUsd > 0)
        {
            if (cost is { } usedCost)
            {
                var state = IsBudgetExceeded(MaxBudgetUsd, cost) is null ? "未超限" : "已超限（请求已停止）";
                Console.WriteLine(CommandOutput.Detail($"- 费用上限：{TokenCost.Format(MaxBudgetUsd)}（{state}，已用 {usedCost / MaxBudgetUsd:P0}）"));
            }
            else
            {
                Console.WriteLine(CommandOutput.Detail($"- 费用上限：{TokenCost.Format(MaxBudgetUsd)}（未配置 ModelPricing，无法计算用量）"));
            }
        }
        else
        {
            Console.WriteLine(CommandOutput.Detail("- 费用上限：未设置（--max-budget-usd 可限制）"));
        }
        var byModel = _chat.Usage.ByModel;
        if (byModel.Count > 1)
        {
            // 分模型明细：`  - 模型名：…` 与 /usage 的「按模型」小节同一套写法。
            foreach (var kv in byModel.OrderByDescending(k => k.Value.TotalTokens))
            {
                var modelCost = TokenCost.Compute(kv.Value, PricingFor(kv.Key));
                Console.WriteLine(CommandOutput.Detail($"- {kv.Key}：{TokenUsageFormatter.Format(kv.Value)}"
                    + (modelCost is { } c ? $"，{TokenCost.Format(c)}" : "")));
            }
        }
        var lastRequest = _chat.Usage.LastRequest;
        if (lastRequest.Requests > 0)
            Console.WriteLine(CommandOutput.Detail($"- 最近请求：输入 {lastRequest.PromptTokens:N0} tokens（模型 {_chat.Usage.LastModel}）"));
        Console.WriteLine(CommandOutput.Detail($"- 自动压缩：{(_settings.MaxContextTokens > 0 ? $"超过 {_settings.MaxContextTokens:N0} token 时触发（按网关真实用量校准）" : "已关闭")}"
            + (compacted ? "（当前历史含早期摘要）" : "")));
        Console.WriteLine(CommandOutput.Detail("- 手动压缩：/compact [说明]（如 /compact 只保留接口字段约定）"));
        Console.WriteLine(CommandOutput.Detail($"- 文件审批：{FileApprovalPolicy.Describe(FileApproval.EffectiveMode)}"
            + (FileApproval.AskEnabled ? "" : "（配置 ApproveFileChanges=false）")));
        Console.WriteLine(CommandOutput.Detail($"- 先读后写：{(_settings.RequireReadBeforeWrite ? "开启（改已有文件前必须 read_file 读过；盲改/陈旧覆盖会被拒绝）" : "关闭（RequireReadBeforeWrite=false）")}"));
        Console.WriteLine(CommandOutput.Detail($"- 命令护栏：{CommandGuard.DescribeMode(CommandGuard.ParseMode(_settings.CommandGuard))}"
            + "（配置项 CommandGuard）"));
        Console.WriteLine(CommandOutput.Detail($"- 计划模式：{(PlanMode ? "开启（只读，只给方案；/plan off 关闭）" : "关闭（/plan 开启）")}"));
        Console.WriteLine(CommandOutput.Detail($"- 权限旁路：{(ToolPolicy.BypassPermissions ? "开启（跳过工具/只读/审批/目录边界；/bypass off 恢复）" : "关闭（/bypass 开启）")}"));
        Console.WriteLine(CommandOutput.Detail($"- 工具权限：{ToolPolicy.Describe()}"));
        Console.WriteLine(CommandOutput.Detail($"- 持久化权限：{PermissionStore.Describe(PermissionRules)}（{PermissionsPath}）"));
        Console.WriteLine(CommandOutput.Detail($"- 生命周期钩子：{Hooks.DescribeCounts()}"));
        Console.WriteLine(CommandOutput.Detail($"- 代码检查点：第 {Checkpoints.CurrentTurn} 轮（{Checkpoints.ListTurns().Count} 个轮次，/rewind list 查看）"));
        Console.WriteLine(CommandOutput.Detail($"- 分层设置：{SettingsLayers.DescribeSummary(SettingsLayerResults, WorkingRoot)}"));
        Console.WriteLine(CommandOutput.Detail($"- 状态栏：{(StatusLineFormatter.IsOff(StatusLineTemplate) ? "已关闭" : StatusLineTemplate)}"));
    }

    /// <summary>
    /// 查看/清空任务清单（<c>/todos [list|clear]</c>）。直接读 TodoPlugin 的进程内清单，
    /// 不经过模型——模型用 todo_write 维护的是同一份数据。
    /// </summary>
    private void HandleTodosCommand(string argument)
    {
        var arg = (argument ?? "").Trim().ToLowerInvariant();
        var todos = Todos;
        if (todos is null)
        {
            Console.WriteLine(CommandOutput.Detail("- 任务清单尚未初始化（ToolRegistry 未注册 TodoPlugin）。"));
            return;
        }

        if (arg.Length == 0 || arg is "list" or "show")
        {
            var items = todos.Items;
            // 空清单原本是列首裸文本，落到正文左边界之外；控制台这里补状态槽（Format 本身不变，工具与测试共用）。
            // 非空时按终端宽度折行：清单条目的内容最长 200 字，不折会直接冲出屏幕右侧。
            var todoWidth = Console.IsOutputRedirected ? 0 : Math.Max(20, TerminalUi.SafeWindowWidth() - 1);
            Console.WriteLine(items.Count == 0
                ? CommandOutput.Hint(TodoPlugin.Format(items))
                : TodoPlugin.Format(items, todoWidth, color: !Console.IsOutputRedirected));
            if (items.Count > 0)
                Console.WriteLine(CommandOutput.Detail("- 说明：清单由模型的 todo_write（整表覆盖）/ todo_mark（单项改状态）维护，/todos clear 可清空。"));
            return;
        }

        if (arg is "clear" or "reset")
        {
            Console.WriteLine(CommandOutput.Success(todos.Clear()));
            return;
        }

        Console.WriteLine(CommandOutput.Hint("用法: /todos [list|clear]"));
    }

}
