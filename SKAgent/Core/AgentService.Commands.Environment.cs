using System.Text;
using SKAgent.Plugins;

namespace SKAgent.Core;

public sealed partial class AgentService
{
    /// <summary>列出当前可用的自定义命令（/commands）。</summary>
    private void ListCustomCommandsConsole()
    {
        ReloadCustomCommands();
        if (_customCommands.Count == 0)
        {
            Console.WriteLine(CommandOutput.Hint($"当前没有自定义命令。把 `.md` 放到以下任一目录即可新增：\n  {CommandsRoot}\n  {Path.Combine(WorkingRoot, ".claude", "commands")}"));
            return;
        }
        Console.WriteLine(CommandOutput.Head($"共 {_customCommands.Count} 个自定义命令（用法: /名字 参数…）："));
        foreach (var c in _customCommands.OrderBy(c => c.Name, StringComparer.OrdinalIgnoreCase))
        {
            var desc = string.IsNullOrWhiteSpace(c.Description) ? "" : $"  — {c.Description}";
            Console.WriteLine(CommandOutput.Detail($"- /{c.Name}{desc}"));
        }
        Console.WriteLine(CommandOutput.Detail("- 模板：用 $ARGUMENTS 引用全部参数，$1..$9 引用单个参数。"));
    }

    /// <summary>列出/查看命名子代理定义（/agents [名字]）。</summary>
    private void ListAgentsConsole(string? name)
    {
        var definitions = ReloadAgentDefinitions();
        if (!string.IsNullOrWhiteSpace(name))
        {
            var def = definitions.FirstOrDefault(d =>
                string.Equals(d.Name, name.Trim(), StringComparison.OrdinalIgnoreCase));
            if (def is null)
            {
                Console.WriteLine(CommandOutput.Failure($"未找到子代理 “{name.Trim()}”。用 /agents 查看可用清单。"));
                return;
            }
            Console.WriteLine(CommandOutput.Head($"子代理 {def.Name}"));
            // 键值行统一 `  - 标签：值`，冒号用全角——旧写法靠空格对齐，中文标签一变就整列错开。
            Console.WriteLine(CommandOutput.Detail($"- 描述：{(def.Description.Length > 0 ? def.Description : "（无）")}"));
            Console.WriteLine(CommandOutput.Detail($"- 工具：{(def.Tools.Count == 0 ? "不限（子代理默认工具集）" : string.Join(", ", def.Tools))}"));
            Console.WriteLine(CommandOutput.Detail($"- 模型：{(def.Model.Length == 0 ? "跟随当前模型" : def.Model)}"));
            Console.WriteLine(CommandOutput.Detail($"- 来源：{def.SourcePath}"));
            Console.WriteLine(CommandOutput.Detail($"- 系统提示：{def.SystemPrompt.Length} 字符"));
            return;
        }

        if (definitions.Count == 0)
        {
            Console.WriteLine(CommandOutput.Hint("当前没有命名子代理。把 `.md` 放到以下任一目录即可新增："));
            Console.WriteLine(CommandOutput.Detail($"- {AgentsRoot}"));
            Console.WriteLine(CommandOutput.Detail($"- {Path.Combine(WorkingRoot, ".claude", "agents")}"));
            return;
        }

        Console.WriteLine(CommandOutput.Head($"共 {definitions.Count} 个子代理（委派时用 invoke_subagent 的 agent 参数指定）："));
        foreach (var def in definitions.OrderBy(d => d.Name, StringComparer.OrdinalIgnoreCase))
        {
            var desc = def.Description.Length > 0 ? $"  — {def.Description}" : "";
            var extra = def.Tools.Count > 0 ? $"（工具 {def.Tools.Count} 个）" : "";
            var model = def.Model.Length > 0 ? $"（模型 {def.Model}）" : "";
            Console.WriteLine(CommandOutput.Detail($"- {def.Name}{desc}{extra}{model}"));
        }
        Console.WriteLine(CommandOutput.Hint("用法: /agents <名字> 查看详情；/agents new|edit|delete 管理定义；不带 agent 参数则使用通用子代理。"));
    }

    /// <summary>
    /// 解析 `/agents` 的参数（纯函数，供 E2E 验证）：
    /// 空 → list；<c>list</c> → list；<c>new|edit|delete</c> → 对应动作 + 名字；
    /// 其它 → show（裸名字即查看详情）。help/用法 也归到 help。
    /// </summary>
    internal static (string Action, string Name, string Args) ParseAgentsCommand(string? argument)
    {
        var text = (argument ?? "").Trim();
        if (text.Length == 0) return ("list", "", "");

        var parts = text.Split([' ', '\t'], 3, StringSplitOptions.RemoveEmptyEntries);
        var head = parts[0].ToLowerInvariant();
        if (head is "list" or "ls") return ("list", "", "");
        if (head is "help" or "?" or "usage") return ("help", "", "");
        if (head is "new" or "create" or "add")
            return ("new", parts.Length > 1 ? parts[1].Trim() : "", parts.Length > 2 ? parts[2].Trim() : "");
        if (head == "edit")
            return ("edit", parts.Length > 1 ? parts[1].Trim() : "", parts.Length > 2 ? parts[2].Trim() : "");
        if (head is "delete" or "remove" or "rm")
            return ("delete", parts.Length > 1 ? parts[1].Trim() : "", "");
        return ("show", text, "");
    }

    /// <summary>
    /// 解析 `key=value` 字段（纯函数）。支持双引号包裹含空格的值，例如
    /// <c>description="只读评审" tools=read_file,grep prompt="你是评审员"</c>。
    /// 未知键、缺等号、引号未闭合都返回错误文本。
    /// </summary>
    internal static (Dictionary<string, string> Fields, string? Error) ParseAgentFields(string? text)
    {
        var fields = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        var raw = (text ?? "").Trim();
        if (raw.Length == 0) return (fields, null);

        var tokens = new List<string>();
        var sb = new StringBuilder();
        var quoted = false;
        var started = false;
        foreach (var ch in raw)
        {
            if (ch == '"')
            {
                quoted = !quoted;
                started = true;
                continue;
            }
            if (!quoted && char.IsWhiteSpace(ch))
            {
                if (started || sb.Length > 0) tokens.Add(sb.ToString());
                sb.Clear();
                started = false;
                continue;
            }
            sb.Append(ch);
            started = true;
        }
        if (quoted) return (fields, "引号未闭合");
        if (started || sb.Length > 0) tokens.Add(sb.ToString());

        foreach (var token in tokens)
        {
            var eq = token.IndexOf('=');
            if (eq <= 0) return (fields, $"字段格式应为 key=value（含空格的值请用双引号包起来）: {token}");
            var key = token[..eq].Trim().ToLowerInvariant();
            var value = token[(eq + 1)..].Trim();
            if (key is not ("description" or "tools" or "model" or "prompt"))
                return (fields, $"未知字段: {key}（可用 description / tools / model / prompt）");
            fields[key] = value;
        }
        return (fields, null);
    }

    /// <summary>默认子代理系统提示（未通过 prompt= 指定时使用），保证新建即可用。纯函数。</summary>
    internal static string DefaultAgentPrompt(string name, string? description)
    {
        var sb = new StringBuilder();
        sb.Append($"你是一名「{name}」子代理。");
        var desc = (description ?? "").Trim().TrimEnd('。');
        if (desc.Length > 0) sb.Append(desc).Append('。');
        sb.Append('\n');
        sb.Append("只处理交给你的这个子任务；完成前先做客观验证，最后用简洁结论回复（做了什么、结果如何、还有什么没完成）。");
        return sb.ToString();
    }

    /// <summary>处理 `/agents [list|名字|new|edit|delete]`。</summary>
    private void HandleAgentsCommand(string argument)
    {
        var (action, name, rest) = ParseAgentsCommand(argument);
        switch (action)
        {
            case "list": ListAgentsConsole(null); return;
            case "show": ListAgentsConsole(name); return;
            case "help": PrintAgentsHelp(); return;
            case "new": CreateAgentConsole(name, rest); return;
            case "edit": EditAgentConsole(name, rest); return;
            case "delete": DeleteAgentConsole(name); return;
            default: PrintAgentsHelp(); return;
        }
    }

    private void PrintAgentsHelp()
    {
        Console.WriteLine(CommandOutput.Section("命名子代理管理"));
        // 用法串一行一条：合并成超长单行会被终端在第 0 列硬折，看起来像另一段话。
        Console.WriteLine(CommandOutput.Hint("用法: "));
        Console.WriteLine(CommandOutput.Detail("- /agents 列出全部定义"));
        Console.WriteLine(CommandOutput.Detail("- /agents <名字> 查看详情（含系统提示）"));
        Console.WriteLine(CommandOutput.Detail("- /agents new <名字> [字段...] 新建定义文件"));
        Console.WriteLine(CommandOutput.Detail("- /agents edit <名字> [字段...] 修改字段（不带字段则用默认程序打开文件）"));
        Console.WriteLine(CommandOutput.Detail("- /agents delete <名字> 确认后删除定义文件"));
        Console.WriteLine(CommandOutput.Detail("- 字段：description=说明 tools=a,b model=模型 prompt=系统提示（含空格用双引号包起来）"));
        Console.WriteLine(CommandOutput.Detail($"- 目录：{AgentsRoot}"));
    }

    /// <summary>新建子代理：写 `<AgentsRoot>/<名字>.md`（UTF-8 无 BOM），立即可用。</summary>
    private void CreateAgentConsole(string name, string rest)
    {
        name = (name ?? "").Trim();
        if (name.Length == 0)
        {
            Console.WriteLine(CommandOutput.Hint("用法: /agents new <名字> [description=… tools=a,b model=… prompt=…]"));
            return;
        }
        if (!AgentDefinitionStore.IsValidName(name))
        {
            Console.WriteLine(CommandOutput.Failure($"名字不合法: {name}（字母/数字/下划线/连字符/中文，1-40 字符）"));
            return;
        }
        if (ReloadAgentDefinitions().Any(d => string.Equals(d.Name, name, StringComparison.OrdinalIgnoreCase)))
        {
            Console.WriteLine(CommandOutput.Failure($"子代理已存在: {name}（用 /agents edit {name} 修改）"));
            return;
        }

        var (fields, error) = ParseAgentFields(rest);
        if (error is not null)
        {
            Console.WriteLine(CommandOutput.Failure($"参数错误: {error}"));
            return;
        }

        var description = fields.GetValueOrDefault("description", "");
        var tools = fields.GetValueOrDefault("tools", "");
        var model = fields.GetValueOrDefault("model", "");
        var prompt = fields.TryGetValue("prompt", out var custom) && custom.Length > 0
            ? custom
            : DefaultAgentPrompt(name, description);

        var path = Path.Combine(AgentsRoot, name + ".md");
        try
        {
            Directory.CreateDirectory(AgentsRoot);
            File.WriteAllText(path, AgentDefinitionStore.BuildMarkdown(name, description, tools, model, prompt), new UTF8Encoding(false));
        }
        catch (Exception ex)
        {
            Console.WriteLine(CommandOutput.Failure($"[子代理] 创建失败: {ex.Message}"));
            return;
        }

        ReloadAgentDefinitions();
        RebuildSystemPrompt();
        Console.WriteLine(CommandOutput.Success($"[子代理] 已创建 {name}: {path}"));
        Console.WriteLine(CommandOutput.Hint("[子代理] 已重建系统提示，下一轮即可用 invoke_subagent 的 agent 参数指定。"));
        Console.WriteLine(CommandOutput.Hint("提示: 需要多行系统提示时用 /agents edit <名字> 打开文件编辑。"));
    }

    /// <summary>修改子代理：带字段就重写 frontmatter（正文沿用或用 prompt= 替换），不带字段则打开编辑器。</summary>
    private void EditAgentConsole(string name, string rest)
    {
        name = (name ?? "").Trim();
        if (name.Length == 0)
        {
            Console.WriteLine(CommandOutput.Hint("用法: /agents edit <名字> [description=… tools=a,b model=… prompt=…]"));
            return;
        }
        var def = FindAgent(name);
        if (def is null)
        {
            Console.WriteLine(CommandOutput.Failure($"未找到子代理 “{name}”。用 /agents 查看可用清单。"));
            return;
        }

        var (fields, error) = ParseAgentFields(rest);
        if (error is not null)
        {
            Console.WriteLine(CommandOutput.Failure($"参数错误: {error}"));
            return;
        }
        if (fields.Count == 0)
        {
            OpenFileInDefaultEditor(def.SourcePath, "子代理", "修改后任意一轮对话会自动重载");
            return;
        }

        var description = fields.GetValueOrDefault("description", def.Description);
        var tools = fields.TryGetValue("tools", out var rawTools) ? rawTools : string.Join(", ", def.Tools);
        var model = fields.GetValueOrDefault("model", def.Model);
        var prompt = fields.TryGetValue("prompt", out var rawPrompt) && rawPrompt.Length > 0
            ? rawPrompt
            : def.SystemPrompt;

        try
        {
            File.WriteAllText(def.SourcePath, AgentDefinitionStore.BuildMarkdown(def.Name, description, tools, model, prompt), new UTF8Encoding(false));
        }
        catch (Exception ex)
        {
            Console.WriteLine(CommandOutput.Failure($"[子代理] 更新失败: {ex.Message}"));
            return;
        }

        ReloadAgentDefinitions();
        RebuildSystemPrompt();
        Console.WriteLine(CommandOutput.Success($"[子代理] 已更新 {def.Name}: {def.SourcePath}"));
        Console.WriteLine(CommandOutput.Hint("[子代理] 已重建系统提示，下一轮生效。"));
    }

    /// <summary>删除子代理：确认后删定义文件（仅限 AgentsRoot 与 .claude/agents 之内）。</summary>
    private void DeleteAgentConsole(string name)
    {
        name = (name ?? "").Trim();
        if (name.Length == 0)
        {
            Console.WriteLine(CommandOutput.Hint("用法: /agents delete <名字>"));
            return;
        }
        var def = FindAgent(name);
        if (def is null)
        {
            Console.WriteLine(CommandOutput.Failure($"未找到子代理 “{name}”。用 /agents 查看可用清单。"));
            return;
        }
        if (!IsAgentDefinitionPath(def.SourcePath))
        {
            Console.WriteLine(CommandOutput.Failure($"[子代理] 拒绝删除（不在子代理目录内）: {def.SourcePath}"));
            return;
        }

        var choice = Prompt.AskChoice($"  删除子代理 {def.Name}（{def.SourcePath}）？", ["删除", "取消"], defaultIndex: 1);
        if (choice.IsCancel || choice.SingleIndex != 0)
        {
            Console.WriteLine(CommandOutput.Detail("- 已取消。"));
            return;
        }

        try
        {
            File.Delete(def.SourcePath);
        }
        catch (Exception ex)
        {
            Console.WriteLine(CommandOutput.Failure($"[子代理] 删除失败: {ex.Message}"));
            return;
        }

        ReloadAgentDefinitions();
        RebuildSystemPrompt();
        Console.WriteLine(CommandOutput.Success($"[子代理] 已删除 {def.Name}。"));
    }

    /// <summary>定义文件是否落在两个子代理目录内（防误删任意文件）。</summary>
    private bool IsAgentDefinitionPath(string path)
    {
        try
        {
            var full = Path.GetFullPath(path);
            foreach (var dir in new[] { AgentsRoot, Path.Combine(WorkingRoot, ".claude", "agents") })
            {
                var root = Path.GetFullPath(dir).TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar)
                           + Path.DirectorySeparatorChar;
                if (full.StartsWith(root, StringComparison.OrdinalIgnoreCase)) return true;
            }
        }
        catch
        {
            // 路径非法按拒绝处理
        }
        return false;
    }

    /// <summary>
    /// 解析 `/permissions` 的参数（纯函数，供 E2E 验证）：
    /// 空 → null（只展示）；allow/deny/remove/clear → 对应动作；其它 → ("unknown", 原文)。
    /// </summary>
    internal static (string Action, string Tool)? ParsePermissionCommand(string? argument)
    {
        var text = (argument ?? "").Trim();
        if (text.Length == 0) return null;
        var parts = text.Split([' ', '\t'], 2, StringSplitOptions.RemoveEmptyEntries);
        var action = parts[0].ToLowerInvariant();
        var tool = parts.Length > 1 ? parts[1].Trim() : "";
        return action switch
        {
            "allow" or "deny" or "remove" or "clear" => (action, tool),
            _ => ("unknown", text),
        };
    }

    /// <summary>`/rewind` 的解析结果：回退对话、回退代码、列出检查点，或用法错误。</summary>
    public sealed record RewindPlan(bool Conversation, bool Code, bool List, int Turns, bool Force, string? Error);

    /// <summary>
    /// 解析 `/rewind` 的参数（纯函数，供 E2E 验证）：
    ///   空 / 数字            → 只回退对话，默认 1 条；
    ///   code|--code [N]      → 只回退最近 N 轮的代码改动；
    ///   both|--both [N]      → 代码 + 对话一起回退；
    ///   list|--list          → 列出检查点轮次；
    ///   --force/-f           → 允许覆盖外部改动。
    /// 无法识别的词进 <see cref="RewindPlan.Error"/>（其余参数仍生效，便于一次报全）。
    /// </summary>
    public static RewindPlan ParseRewindCommand(string? input)
    {
        var text = (input ?? "").Trim();
        if (text.StartsWith("/rewind", StringComparison.OrdinalIgnoreCase))
            text = text["/rewind".Length..].Trim();

        var conversation = true;
        var code = false;
        var list = false;
        var force = false;
        var turns = 1;
        string? error = null;

        foreach (var token in text.Split([' ', '\t'], StringSplitOptions.RemoveEmptyEntries))
        {
            var word = token.ToLowerInvariant();
            switch (word)
            {
                case "--force" or "-f":
                    force = true;
                    continue;
                case "list" or "--list":
                    list = true;
                    continue;
                case "code" or "--code":
                    code = true;
                    conversation = false;
                    continue;
                case "both" or "--both":
                    code = true;
                    conversation = true;
                    continue;
            }

            // 支持 /rewind --code=3（内联数字时同样切到「只回退代码」）
            var numberText = word;
            if (word.StartsWith("--code=", StringComparison.Ordinal))
            {
                code = true;
                conversation = false;
                numberText = word["--code=".Length..];
            }
            if (int.TryParse(numberText, out var n) && n > 0)
            {
                turns = Math.Clamp(n, 1, 500);
                continue;
            }

            error ??= $"无法识别的 /rewind 参数: {token}";
        }

        return new RewindPlan(conversation, code, list, turns, force, error);
    }

    /// <summary>列出代码检查点（/rewind list）：每轮的编号、时间与改动数。</summary>
    private void PrintCheckpointsConsole()
    {
        Console.WriteLine(CommandOutput.Section("代码检查点"));
        Console.WriteLine(CommandOutput.Detail($"- 目录：{Checkpoints.Root}"));
        var turns = Checkpoints.ListTurns();
        if (turns.Count == 0)
        {
            Console.WriteLine(CommandOutput.Detail("- （暂无检查点：每发一条指令算一轮，工具改动文件时自动记录）"));
            return;
        }

        foreach (var turn in turns.TakeLast(20))
            Console.WriteLine(CommandOutput.Detail($"- 第 {turn.Turn} 轮  {turn.At:yyyy-MM-dd HH:mm:ss}  {turn.Changes} 处改动"));
        if (turns.Count > 20)
            Console.WriteLine(CommandOutput.Detail($"- （仅显示最近 20 轮，共 {turns.Count} 轮）"));
        Console.WriteLine(CommandOutput.Hint("回退：/rewind code [N]（代码）/ /rewind both [N]（代码+对话）/ 加 --force 覆盖外部改动"));
        if (Checkpoints.LastError is not null)
            // 状态槽已经是 `! `，不再重复 `[警告]` 这个标签。
            Console.WriteLine(CommandOutput.Warning(Checkpoints.LastError));
    }

    /// <summary>展示当前生效的权限策略与持久化规则（/permissions 无参数）。</summary>
    private void PrintPermissionsConsole()
    {
        Console.WriteLine(CommandOutput.Section("权限"));
        // 键值行统一 `  - 标签：值`，冒号用全角——旧写法靠空格对齐，中文标签一变就整列错开。
        Console.WriteLine(CommandOutput.Detail($"- 生效策略：{ToolPolicy.Describe()}"));
        Console.WriteLine(CommandOutput.Detail($"- 持久化：{PermissionStore.Describe(PermissionRules)}"));
        Console.WriteLine(CommandOutput.Detail($"- 规则文件：{PermissionsPath}"));
        Console.WriteLine(CommandOutput.Hint("用法: /permissions allow|deny|remove <工具名>；/permissions clear 清空持久化规则"));
        Console.WriteLine(CommandOutput.Detail("- 参数级：/permissions deny run_command(git push:*)、allow run_command(git status:*)"));
        Console.WriteLine(CommandOutput.Detail("- /permissions deny write_file(**/*.env)（* 任意、前缀:* 前缀匹配、其余按通配全串匹配）"));
    }

    /// <summary>处理 `/permissions allow|deny|remove|clear`（改动立即生效并落盘）。</summary>
    private void HandlePermissionsCommand(string argument)
    {
        var parsed = ParsePermissionCommand(argument);
        if (parsed is not { } cmd)
        {
            PrintPermissionsConsole();
            return;
        }

        var (action, tool) = cmd;
        if (action == "unknown")
        {
            Console.WriteLine(CommandOutput.Failure($"未知子命令: {tool}（可用 allow / deny / remove / clear）"));
            return;
        }

        if (action == "clear")
        {
            PermissionRules = PermissionStore.PermissionRules.Empty;
        }
        else
        {
            if (tool.Length == 0)
            {
                Console.WriteLine(CommandOutput.Hint($"用法: /permissions {action} <工具名|工具(模式)>"));
                return;
            }

            var name = ToolPolicy.NormalizeRule(tool);
            var toolName = ToolPolicy.RuleTool(name);
            if (!ActiveToolNames().Contains(toolName))
                Console.WriteLine(CommandOutput.Hint($"[提示] 当前没有名为 {toolName} 的工具（可能拼错，或该工具尚未注册）；仍已记录，注册后立即生效。"));

            PermissionRules = action switch
            {
                // 显式允许一个工具时，同时把它从禁用清单里拿掉：否则黑名单优先，用户的意图不会生效
                "allow" => new PermissionStore.PermissionRules(
                    PermissionStore.Add(PermissionRules.Allowed, name),
                    PermissionStore.Remove(PermissionRules.Denied, name)),
                "deny" => new PermissionStore.PermissionRules(
                    PermissionStore.Remove(PermissionRules.Allowed, name),
                    PermissionStore.Add(PermissionRules.Denied, name)),
                _ => new PermissionStore.PermissionRules(
                    PermissionStore.Remove(PermissionRules.Allowed, name),
                    PermissionStore.Remove(PermissionRules.Denied, name)),
            };
        }

        // 每次改动都从「配置基线 + 持久化增量」重算，避免 clear/remove 把 appsettings 的基线也抹掉
        var (allowed, denied) = PermissionStore.Merge(
            _settings.AllowedTools, _settings.DeniedTools, PermissionRules);
        ToolPolicy.ResetRules(allowed, denied);

        var saved = PermissionStore.Save(PermissionsPath, PermissionRules);
        Console.WriteLine(CommandOutput.Failure($"[权限] 已更新{(saved ? "并保存" : "（保存失败，仅本次会话有效）")}：{PermissionStore.Describe(PermissionRules)}"));
        Console.WriteLine(CommandOutput.Hint($"[权限] 当前生效：{ToolPolicy.Describe()}"));
    }

    /// <summary>展示工具钩子：生效统计 + 持久化清单 + 配置基线 + 用法（/hooks 无参数）。</summary>
    private void PrintHooksConsole()
    {
        Console.WriteLine(CommandOutput.Section("生命周期钩子"));
        // 键值行统一 `  - 标签：值`，冒号用全角——旧写法靠空格对齐，中文标签一变就整列错开。
        Console.WriteLine(CommandOutput.Detail($"- 生效：{Hooks.DescribeCounts()}"));
        if (HookRules.Count == 0)
        {
            Console.WriteLine(CommandOutput.Detail("- 持久化：（无持久化钩子）"));
        }
        else
        {
            Console.WriteLine(CommandOutput.Detail($"- 持久化：{HookRules.Count} 条（hooks.json，可 remove / clear）"));
            for (var i = 0; i < HookRules.Count; i++)
                Console.WriteLine(CommandOutput.Detail($"- #{i + 1} {HookRules[i].Describe()}"));
        }
        var baseline = _settings.Hooks ?? [];
        Console.WriteLine(CommandOutput.Detail(baseline.Count == 0
            ? "- 配置基线：（appsettings.json 未配置 Hooks）"
            : $"- 配置基线：{baseline.Count} 条（只读，改 appsettings.json）"));
        Console.WriteLine(CommandOutput.Detail($"- 规则文件：{HooksPath}"));
        Console.WriteLine(CommandOutput.Detail("- 事件：preToolUse / postToolUse / userPromptSubmit / sessionStart / sessionEnd / preCompact / stop / subagentStop"));
        Console.WriteLine(CommandOutput.Hint("用法: /hooks add <事件> <匹配正则> <命令>；/hooks remove [序号]；/hooks clear；"));
        Console.WriteLine(CommandOutput.Detail("- /hooks test <工具名>（查工具事件）或 /hooks test <事件> [主体]"));
        Console.WriteLine(CommandOutput.Detail("- 说明：preToolUse / userPromptSubmit / preCompact 非零退出会阻断本次操作；其余事件只观察不改变结果。"));
    }

    /// <summary>处理 `/hooks add|remove|clear|test`（改动立即热更新并落盘）。</summary>
    private void HandleHooksCommand(string argument)
    {
        var parsed = HookStore.ParseCommand(argument);
        if (parsed is not { } cmd)
        {
            PrintHooksConsole();
            return;
        }

        var (action, rest) = cmd;
        switch (action)
        {
            case "unknown":
                Console.WriteLine(CommandOutput.Failure($"未知子命令: {rest}（可用 add / remove / clear / test）"));
                return;

            case "clear":
                HookRules = [];
                break;

            case "add":
            {
                var (rule, error) = HookStore.ParseAdd(rest);
                if (rule is null)
                {
                    Console.WriteLine(error!.StartsWith("用法", StringComparison.Ordinal)
                        ? CommandOutput.Hint(error)
                        : CommandOutput.Failure(error));
                    return;
                }
                HookRules = [.. HookRules, rule];
                break;
            }

            case "remove":
            {
                var index = ResolveHookIndexToRemove(rest);
                if (index < 0) return;
                Console.WriteLine(CommandOutput.Success($"[钩子] 已删除 #{index + 1} {HookRules[index].Describe()}"));
                HookRules = HookRules.Where((_, i) => i != index).ToList();
                break;
            }

            case "test":
            {
                var parts = rest.Trim().Split([' ', '\t'], 2, StringSplitOptions.RemoveEmptyEntries);
                if (parts.Length == 0)
                {
                    Console.WriteLine(CommandOutput.Hint("用法: /hooks test <工具名> 或 /hooks test <事件> [主体]"));
                    return;
                }

                // 第一个词是已知事件名时按事件测（主体可省略 → 空串）；否则按工具名测 pre/post
                var evt = ToolHookRunner.NormalizeEvent(parts[0]);
                if (evt.Length > 0)
                {
                    var subject = parts.Length > 1 ? parts[1].Trim() : "";
                    Console.WriteLine(Hooks.Matches(evt, subject)
                        ? CommandOutput.Success($"[钩子] {evt}(\"{subject}\"): 命中")
                        : CommandOutput.Hint($"[钩子] {evt}(\"{subject}\"): 没有命中的钩子"));
                    return;
                }

                var tool = rest.Trim();
                var hits = new List<string>();
                if (Hooks.PreMatches(tool)) hits.Add("preToolUse");
                if (Hooks.PostMatches(tool)) hits.Add("postToolUse");
                Console.WriteLine(hits.Count == 0
                    ? CommandOutput.Hint($"[钩子] {tool}: 没有命中的钩子（pre 0 / post 0）")
                    : CommandOutput.Success($"[钩子] {tool}: 命中 {string.Join(" + ", hits)}"));
                return;
            }
        }

        // 就地热更新（子代理持有同一个 runner），再写盘；写盘失败仍在本会话生效
        ReloadHooks();
        var saved = HookStore.Save(HooksPath, HookRules);
        Console.WriteLine(CommandOutput.Failure($"[钩子] 已更新{(saved ? "并保存" : "（保存失败，仅本次会话有效）")}：{HookStore.Describe(HookRules)}"));
        Console.WriteLine(CommandOutput.Hint($"[钩子] 当前生效：{Hooks.DescribeCounts()}"));
    }

    /// <summary>
    /// 取要删除的持久化钩子下标（0 基）：给定 1 基序号直接换算；
    /// 未给序号时在交互终端弹出选择器（非交互提示指定序号）。取消/无效返回 -1。
    /// </summary>
    private int ResolveHookIndexToRemove(string rest)
    {
        var text = rest.Trim();
        if (text.Length > 0)
        {
            if (!int.TryParse(text, out var n) || n < 1 || n > HookRules.Count)
            {
                Console.WriteLine(CommandOutput.Failure($"序号无效: {text}（当前有 {HookRules.Count} 条持久化钩子，先用 /hooks 查看）"));
                return -1;
            }
            return n - 1;
        }

        if (HookRules.Count == 0)
        {
            Console.WriteLine(CommandOutput.Hint("当前没有持久化钩子可删除。"));
            return -1;
        }
        if (!Plugins.Prompt.IsInteractive)
        {
            Console.WriteLine(CommandOutput.Hint("非交互环境请指定序号: /hooks remove <序号>"));
            return -1;
        }

        var options = HookRules.Select((r, i) => $"#{i + 1} {r.Describe()}").ToList();
        options.Add("取消");
        var picked = Plugins.Prompt.AskChoice("选择要删除的持久化钩子：", options, defaultIndex: 0).SingleIndex;
        return picked < 0 || picked >= HookRules.Count ? -1 : picked;
    }

    /// <summary>
    /// 环境自检（`/doctor`）：目录可写性、配置完整性、外部依赖、网关联通逐项检查。
    /// 任何一项失败都只体现在结果里，不抛异常、不中断会话。
    /// </summary>
    private async Task HandleDoctorCommandAsync(CancellationToken ct)
    {
        Console.WriteLine(CommandOutput.Section("环境自检"));
        var ctx = new DoctorContext(
            WorkingRoot, TempRoot, SessionsDir, SkillsRoot, ToolsRoot, KnowledgeRoot, CommandsRoot, AgentsRoot,
            CurrentModel, _settings.BaseUrl, _settings.ApiKey, _settings.MaxContextTokens);

        var checks = EnvironmentDoctor.RunLocal(ctx);
        checks.Add(CheckToolRegistryHealth());
        checks.Add(EnvironmentDoctor.CheckConsoleEncoding());
        checks.Add(EnvironmentDoctor.CheckDependency("dotnet", "--version"));
        checks.Add(EnvironmentDoctor.CheckDependency("git", "--version"));
        checks.Add(await EnvironmentDoctor.CheckGatewayAsync(
            _settings.BaseUrl, _settings.ApiKey, timeoutSeconds: 5, ct: ct).ConfigureAwait(false));

        foreach (var check in checks)
        {
            // 状态槽本身就是 正常 / 警告 / 失败 的区分，不再额外贴「[正常]」标签
            var line = $"{check.Name}: {check.Detail}";
            Console.WriteLine(check.Status switch
            {
                DoctorStatus.Fail => CommandOutput.Failure(line),
                DoctorStatus.Warn => CommandOutput.Warning(line),
                _ => CommandOutput.Success(line),
            });
        }

        var summary = EnvironmentDoctor.Summarize(checks);
        // 汇总行也用状态槽表达结论（`v ` 全通过 / `x ` 有失败），与逐项行同一条左边界；
        // 不再用 Console.ForegroundColor —— 那套属性不进 BarTextWriter 转发的字符串，全屏滚动重绘会丢色
        Console.WriteLine(EnvironmentDoctor.HasFailure(checks)
            ? CommandOutput.Failure(summary)
            : CommandOutput.Success(summary));
    }

    /// <summary>
    /// 外部工具登记漂移体检（`/doctor` 的一项）：目录存在但未登记、已登记但目录/入口不存在。
    /// 漂移不是致命错误（工具不能跑但会话照常），所以无问题时 Ok、有漂移时 Warn，
    /// 不设 Fail——避免 `/doctor` 因为一个忘了登记的目录就把整体判成失败。
    /// </summary>
    private DoctorCheck CheckToolRegistryHealth()
    {
        List<ToolRegistryPlugin.ToolHealthIssue> issues;
        try
        {
            issues = _toolPlugin.CheckHealth();
        }
        catch (Exception ex)
        {
            // 体检本身不能把会话搞崩：读不了目录就如实报 Warn
            return new DoctorCheck("外部工具登记", DoctorStatus.Warn, $"体检失败: {ex.Message}");
        }

        if (issues.Count == 0)
        {
            var count = _toolPlugin.ToolCount;
            return new DoctorCheck("外部工具登记", DoctorStatus.Ok, $"{count} 个外部工具，目录与登记一致");
        }

        var unregistered = issues.Count(i => i.Kind == ToolRegistryPlugin.ToolHealthKind.Unregistered);
        var broken = issues.Count - unregistered;
        var detail = ToolRegistryPlugin.FormatHealth(issues);
        if (unregistered > 0) detail += "；未登记目录可用 /register-tool 补登";
        if (broken > 0) detail += "；失效条目建议修复目录或 unregister_tool 注销";
        return new DoctorCheck("外部工具登记", DoctorStatus.Warn, detail);
    }

    /// <summary>
    /// 处理 `/add-dir [目录 | --remove 目录 | --clear]`：扩展/收缩文件工具的可访问目录。
    /// 只影响本次会话（不写配置）；改动后立即重建系统提示，让模型知道新的访问范围。
    /// </summary>
    private void HandleAddDirCommand(string argument)
    {
        var text = (argument ?? "").Trim();

        if (text.Length == 0)
        {
            PrintAddDirsConsole();
            return;
        }

        if (text.Equals("--clear", StringComparison.OrdinalIgnoreCase))
        {
            var removed = FilePlugin.ClearExtraRoots();
            RebuildSystemPromptAfterRootsChange();
            Console.WriteLine(CommandOutput.Success($"[目录] 已清空额外目录（移除 {removed} 个），当前仅基础目录: {FilePlugin.BasePath}"));
            return;
        }

        if (text.StartsWith("--remove ", StringComparison.OrdinalIgnoreCase))
        {
            var target = text["--remove ".Length..].Trim().Trim('"');
            var (removedOk, removedMsg) = FilePlugin.RemoveRoot(ResolveAddDirPath(target));
            Console.WriteLine(removedOk
                ? CommandOutput.Success($"[目录] 已移除: {removedMsg}")
                : CommandOutput.Failure($"[目录] 未移除: {removedMsg}"));
            if (removedOk) RebuildSystemPromptAfterRootsChange();
            return;
        }

        var (added, message) = FilePlugin.AddRoot(ResolveAddDirPath(text.Trim('"')));
        if (!added)
        {
            Console.WriteLine(CommandOutput.Failure($"[目录] 未添加: {message}"));
            return;
        }

        RebuildSystemPromptAfterRootsChange();
        Console.WriteLine(CommandOutput.Success($"[目录] 已添加: {message}"));
        Console.WriteLine(CommandOutput.Hint($"[目录] 当前可访问: {string.Join("、", FilePlugin.Roots)}"));
    }

    /// <summary>
    /// 启动时应用 <c>--permission-mode</c>：审批模式（ask/auto）已在 <see cref="CliOptions.Apply"/> 写进配置，
    /// 这里只处理 <c>plan</c> —— 它要设置会话级的 <see cref="ToolPolicy.PlanMode"/>，必须在 Agent 建好之后。
    /// </summary>
    public void ApplyStartupPermissionMode(CliOptions.PermissionMode? mode)
    {
        if (mode is not { } value)
            return;

        if (value == CliOptions.PermissionMode.Plan)
        {
            ToolPolicy.PlanMode = true;
            // 续聊时历史里已有系统提示：立即重建，保证模型一开始就看见【计划模式】约束
            if (_history.Count > 0)
                _history[0] = BuildSystemMessage();
        }
        else if (value == CliOptions.PermissionMode.BypassPermissions)
        {
            // 与 /bypass on 同一套语义。CliOptions.Apply 只能清掉配置基线里的白/黑名单，
            // 而 ToolPolicy 是「基线 + permissions.json 增量」合并出来的——真正放行必须在这里置位。
            ToolPolicy.BypassPermissions = true;
            FileApproval.Mode = FileApprovalMode.Auto;
            // 目录边界同样放行（CliOptions.Apply 已把配置写成 auto，这里保证一定生效）
            FilePlugin.PathAccess = PathAccessMode.Auto;
        }

        Console.WriteLine(CommandOutput.Hint($"[权限] 模式: {CliOptions.DescribePermission(value)}"));
    }

    /// <summary>
    /// 启动时应用 <c>--add-dir</c>（可多次）：与 <c>/add-dir</c> 同一套校验与解析，
    /// 成功后立即重建系统提示，让模型一开始就知道扩展后的访问范围。返回成功添加的个数。
    /// </summary>
    public int ApplyStartupDirs(IReadOnlyList<string>? directories)
    {
        if (directories is null || directories.Count == 0)
            return 0;

        var added = 0;
        foreach (var directory in directories)
        {
            if (string.IsNullOrWhiteSpace(directory))
                continue;
            var (ok, message) = FilePlugin.AddRoot(ResolveAddDirPath(directory.Trim().Trim('"')));
            Console.WriteLine(ok
                ? CommandOutput.Success($"[目录] 已添加: {message}")
                : CommandOutput.Failure($"[目录] 未添加: {message}"));
            if (ok) added++;
        }

        if (added > 0)
            RebuildSystemPromptAfterRootsChange();
        if (FilePlugin.ExtraRoots.Count > 0)
            Console.WriteLine(CommandOutput.Hint($"[目录] 当前可访问: {string.Join("、", FilePlugin.Roots)}"));
        return added;
    }

    /// <summary>相对路径按 WorkingRoot 解析（与文件工具的相对路径口径一致）。</summary>
    private string ResolveAddDirPath(string path)
        => string.IsNullOrWhiteSpace(path) || Path.IsPathRooted(path)
            ? path
            : Path.Combine(WorkingRoot, path);

    /// <summary>展示当前可访问目录（/add-dir 无参数）。</summary>
    private void PrintAddDirsConsole()
    {
        Console.WriteLine(CommandOutput.Section("可访问目录"));
        // 键值行统一 `  - 标签：值`，冒号用全角——旧写法靠空格对齐，中文标签一变就整列错开。
        Console.WriteLine(CommandOutput.Detail($"- 基础目录：{FilePlugin.BasePath}"));
        var extras = FilePlugin.ExtraRoots;
        if (extras.Count == 0)
        {
            Console.WriteLine(CommandOutput.Detail("- 额外目录：（无）"));
        }
        else
        {
            Console.WriteLine(CommandOutput.Detail($"- 额外目录：{extras.Count} 个"));
            for (var i = 0; i < extras.Count; i++)
                Console.WriteLine(CommandOutput.Detail($"- #{i + 1} {extras[i]}"));
        }
        Console.WriteLine(CommandOutput.Hint("用法: /add-dir <目录>；/add-dir --remove <目录>；/add-dir --clear"));
        Console.WriteLine(CommandOutput.Detail("- 说明：仅本次会话有效；扩展后文件读写/检索工具与子代理都能访问这些目录。"));
    }

    /// <summary>可访问范围变化后重建系统提示（有一节【额外可访问目录】）。</summary>
    private void RebuildSystemPromptAfterRootsChange() => RebuildSystemPrompt();

    /// <summary>
    /// 重建系统提示（约定/目录等动态分节变化后调用）。
    /// 项目约定的文件指纹会自然触发重载，所以记忆文件改动后也走这里。
    /// </summary>
    private void RebuildSystemPrompt()
    {
        if (_history.Count > 0)
            _history[0] = BuildSystemMessage();
    }

    // ------------------------------------------------------------------
    // 记忆文件（/memory）：CLAUDE.local.md / .claude/CLAUDE.md / CLAUDE.md / ~/.claude/CLAUDE.md
    // ------------------------------------------------------------------

    /// <summary>
    /// 处理 `/memory [add|edit] &lt;user|project|local|root&gt; [内容]`：
    /// 无参数列出各层记忆文件；`&lt;目标&gt;` 查看内容；`add` 追加一条；`edit` 用默认程序打开。
    /// 任何写入后重建系统提示（文件指纹变化会自动重载）。
    /// </summary>
    private void HandleMemoryCommand(string argument)
    {
        var (action, target, content) = MemoryStore.ParseCommand(argument);

        switch (action)
        {
            case "list":
                PrintMemoryConsole();
                return;

            case "error":
                Console.WriteLine(CommandOutput.Failure($"[记忆] {content}"));
                return;
        }

        var path = MemoryStore.ResolveTarget(WorkingRoot, target, MemoryStore.UserMemoryPath());
        if (path is null)
        {
            var names = string.Join(" / ", MemoryStore.Targets(WorkingRoot, MemoryStore.UserMemoryPath()).Select(t => t.Name));
            Console.WriteLine(CommandOutput.Failure($"[记忆] 未知目标: {target}（可选：{names}）"));
            return;
        }

        switch (action)
        {
            case "show":
                ShowMemoryFile(path);
                return;

            case "add":
            {
                var title = $"{Path.GetFileNameWithoutExtension(path)}（{target}）记忆";
                var result = MemoryStore.AppendEntry(path, content, title);
                Console.WriteLine(result.StartsWith("已写入", StringComparison.Ordinal)
                    ? CommandOutput.Success($"[记忆] {result}")
                    : CommandOutput.Failure($"[记忆] {result}"));
                if (File.Exists(path))
                {
                    RebuildSystemPrompt();
                    Console.WriteLine(CommandOutput.Hint("[记忆] 已重建系统提示，本轮对话即生效。"));
                }
                return;
            }

            case "edit":
                OpenMemoryFileInEditor(path);
                return;
        }
    }

    /// <summary>
    /// 处理 `/remember &lt;一句话&gt;` / `/remember --user|--project|--local|--root &lt;一句话&gt;`：
    /// 「教」Agent 的**规矩/偏好**写进 CLAUDE.md（每轮全文注入，必须遵守），
    /// 与知识库（任务中摸索出的经验，按需读取）分工。写入后立即重建系统提示。
    /// </summary>
    private void HandleRememberCommand(string argument)
    {
        var (target, content) = MemoryStore.ParseRememberCommand(argument);
        if (content.Length == 0)
        {
            // 用法串保持「一行一条」：合并成超长单行会被终端在第 0 列硬折，看起来像另一段话。
            Console.WriteLine(CommandOutput.Hint("用法: /remember <一句话> 写入项目根 CLAUDE.md（默认）"));
            Console.WriteLine(CommandOutput.Detail("- /remember --user|--project|--local <一句话> 写入对应层的记忆文件"));
            Console.WriteLine(CommandOutput.Detail("- 说明：这里是让代理 **永久记住的规矩/偏好**（每轮全文注入）；"));
            Console.WriteLine(CommandOutput.Detail("  任务中摸索出的经验请用 /learn <分类> <内容> 记到知识库。"));
            return;
        }

        var path = MemoryStore.ResolveTarget(WorkingRoot, target, MemoryStore.UserMemoryPath());
        if (path is null)
        {
            var names = string.Join(" / ", MemoryStore.Targets(WorkingRoot, MemoryStore.UserMemoryPath()).Select(t => t.Name));
            Console.WriteLine(CommandOutput.Failure($"[记忆] 未知目标: {target}（可选：{names}）"));
            return;
        }

        var title = $"{Path.GetFileNameWithoutExtension(path)}（{target}）记忆";
        var result = MemoryStore.AppendEntry(path, content, title);
        Console.WriteLine(result.StartsWith("已写入", StringComparison.Ordinal)
            ? CommandOutput.Success($"[记忆] {result}")
            : CommandOutput.Failure($"[记忆] {result}"));
        if (File.Exists(path))
        {
            RebuildSystemPrompt();
            Console.WriteLine(CommandOutput.Hint("[记忆] 已重建系统提示，本轮对话即生效。"));
        }
    }

    /// <summary>列出各层记忆文件（存在与否、大小、是否已注入）。</summary>
    private void PrintMemoryConsole()
    {
        var userPath = MemoryStore.UserMemoryPath();
        Console.WriteLine(CommandOutput.Section("记忆文件（CLAUDE.md 分层，全部注入系统提示的【项目约定】）"));
        // 缩进树：目标名 → 状态与说明 → 路径（续行缩进到正文列）。
        // 旧版用 `{Name,-8}` / `{state,-16}` 按**字符数**补齐 + 硬编码 12 空格放路径：
        // 中文说明一进来整列就歪，路径还会跑到一个和任何东西都对不齐的列上。
        foreach (var t in MemoryStore.Targets(WorkingRoot, userPath))
        {
            var exists = File.Exists(t.Path);
            var size = exists ? new FileInfo(t.Path).Length : 0;
            var state = exists ? $"存在，{size:N0} 字节" : "不存在";
            Console.WriteLine(CommandOutput.Detail($"- {t.Name}：{state}（{t.Description}）"));
            Console.WriteLine(CommandOutput.Detail($"  {t.Path}"));
        }

        var injected = MemoryStore.Enumerate(
            WorkingRoot, ProjectConventionsMaxAncestors, userPath, ProjectConventionFileNames,
            ProjectConventionsMaxDescendantDepth, MemoryStore.ClaudeAutoMemoryPath(WorkingRoot));
        if (injected.Count == 0)
        {
            Console.WriteLine(CommandOutput.Detail("- 注入状态：无（没有找到任何记忆/约定文件）"));
        }
        else
        {
            Console.WriteLine(CommandOutput.Detail($"- 注入状态：{injected.Count} 个文件（按优先级：本机私有 → 项目级 → 项目根 → 上级目录 → 子目录 → Claude Code 自动记忆 → 用户级）"));
            Console.WriteLine(CommandOutput.Detail($"  {string.Join("、", injected.Select(e => e.Label))}"));
        }
        // 用法串保持「一行一条」：合并成超长单行会被终端在第 0 列硬折，看起来像另一段话。
        Console.WriteLine(CommandOutput.Hint("用法: /memory <目标> 查看内容"));
        Console.WriteLine(CommandOutput.Detail("- /memory add <目标> <内容> 追加一条（文件不存在自动创建）"));
        Console.WriteLine(CommandOutput.Detail("- /memory edit <目标> 用默认程序打开编辑"));
        Console.WriteLine(CommandOutput.Detail("- /remember <一句话> 快捷追加到项目根 CLAUDE.md（每轮全文注入）"));
        Console.WriteLine(CommandOutput.Detail("- 说明：目标 = user（~/.claude/CLAUDE.md）/ project（.claude/CLAUDE.md）/ local（CLAUDE.local.md）/ root（CLAUDE.md）"));
        Console.WriteLine(CommandOutput.Detail("  规矩/偏好写这里（教条）；任务中摸索出的经验用 /learn 记到知识库。"));
    }

    /// <summary>打印某个记忆文件的正文（不存在时给出创建提示）。</summary>
    private static void ShowMemoryFile(string path)
    {
        if (!File.Exists(path))
        {
            Console.WriteLine(CommandOutput.Failure($"[记忆] 文件不存在: {path}"));
            Console.WriteLine(CommandOutput.Hint("[记忆] 可用 /memory add <目标> <内容> 自动创建。"));
            return;
        }
        try
        {
            var text = Plugins.FileSystemPlugin.DecodeWithEncoding(File.ReadAllBytes(path)).Text;
            Console.WriteLine(CommandOutput.Section($"{path}（{text.Length} 字符）"));
            Console.WriteLine(text.TrimEnd());
        }
        catch (Exception ex)
        {
            Console.WriteLine(CommandOutput.Failure($"[记忆] 读取失败: {ex.Message}"));
        }
    }

    /// <summary>用系统默认程序打开记忆文件（非交互环境只打印路径，不启动进程）。</summary>
    private static void OpenMemoryFileInEditor(string path)
    {
        if (!Plugins.Prompt.IsInteractive)
        {
            Console.WriteLine(CommandOutput.Warning($"[记忆] 非交互环境不启动编辑器，请直接编辑: {path}"));
            return;
        }
        try
        {
            var dir = Path.GetDirectoryName(path);
            if (!string.IsNullOrWhiteSpace(dir) && !Directory.Exists(dir))
                Directory.CreateDirectory(dir);
            if (!File.Exists(path))
                File.WriteAllText(path, $"# {Path.GetFileNameWithoutExtension(path)} 记忆\n");

            OpenFileInDefaultEditor(path, "记忆", "保存后任意一轮对话会自动重载");
        }
        catch (Exception ex)
        {
            Console.WriteLine(CommandOutput.Failure($"[记忆] 打开失败: {ex.Message}；请手动编辑 {path}"));
        }
    }

    /// <summary>用系统默认程序打开文件（非交互环境只打印路径，不启动进程）。</summary>
    private static void OpenFileInDefaultEditor(string path, string label, string hint)
    {
        if (!Plugins.Prompt.IsInteractive)
        {
            Console.WriteLine(CommandOutput.Warning($"[{label}] 非交互环境不启动编辑器，请直接编辑: {path}"));
            return;
        }
        try
        {
            System.Diagnostics.Process.Start(new System.Diagnostics.ProcessStartInfo
            {
                FileName = path,
                UseShellExecute = true,
            });
            Console.WriteLine(CommandOutput.Success($"[{label}] 已打开: {path}（{hint}）"));
        }
        catch (Exception ex)
        {
            Console.WriteLine(CommandOutput.Failure($"[{label}] 打开失败: {ex.Message}；请手动编辑 {path}"));
        }
    }

}
