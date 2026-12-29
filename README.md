# SKAgent

基于 **.NET 10** 的本地会话式编程 Agent（对标 Claude Code）。通过 OpenAI 兼容网关连接任意大模型，在本地项目中完成**读代码、改文件、跑命令、跑测试、查资料、连 MCP** 等任务；既支持全屏交互式终端对话，也支持 `-p` 无界面模式接入脚本与 CI。

模型传输与工具层为**自写实现**（`SKAgent/Llm/`，已移除 Semantic Kernel 依赖），工具注册走**源生成器**、运行时零反射，支持 **Native AOT** 发布为单个可执行文件。

## 核心特性

### 会话与终端体验

- **三区终端布局**：上方回滚区 / 中间 dock（任务清单、命令候选、历史搜索、选项模态）/ 底部常驻输入栏；全屏备用屏 + 应用内滚动与鼠标拖选复制。
- **流式输出**：Markdown 增量渲染、语法高亮、GFM 表格盒线排版；思考与工具的实时计时行、并行工具调用树。
- **交互细节**：vim 输入模式、`Ctrl+R` 反向搜索、命令自动补全、输入历史、`Ctrl+V` 粘贴文本/截图、多行输入、`@文件` 引用、`@session` 跨会话引用。
- **会话管理**：自动落盘 JSONL、`--resume` / `--continue` 续聊、`--fork-session` 派生会话、`/sessions`、`/search`、`/export`、`/stats`、`/usage`、`/cost`。
- **输入中途参与**：任务执行期间可以直接发消息或回答澄清；长前台命令在用户开口时自动转入后台，稍后用 `wait_command` 取回完整结果。
- **上下文管理**：真实 `prompt_tokens` 校准、自动压缩与摘要、结构性折叠、上下文分类明细（`/context`）。

### 工具与能力

- **文件**：`read_file` / `write_file` / `edit_file` / `append_file` / `delete_file` / `copy_file`，diff 预览、编码自动识别（UTF-8 / GBK）、写入前先读后写与灾难性缩减护栏。
- **检索**：`grep` / `glob` / `strings` / `file_outline` / `replace_in_files` / `repo_overview` / `read_json_path`。
- **命令与构建**：`run_command`（前台/后台/超时/中断）、`run_build` / `run_tests` / `run_lint`（自动识别 .NET / Node / Python / Go / Rust 等生态）、命令护栏与危险命令识别。
- **技能 / 外部工具 / 知识库**：`SKILL.md` 技能按需加载、`.skagent/Tool/` 第三方可执行工具登记与经验沉淀、按分类长期记忆（`list_knowledge` / `read_knowledge` / `note_knowledge`）。
- **MCP**：官方 C# SDK 接入 stdio / HTTP 服务器，支持运行时自管理（`mcp_list` / `mcp_add` / `mcp_remove`）、资源与提示模板读取、长调用进度展示。
- **子代理与工作流**：`invoke_subagent` / `invoke_subagents` 并行子代理；`run_workflow` DAG 工作流（校验、限流、失败传播）。
- **Git 协作**：`/review`（确定性规则 + 模型复核自检）、`/commit`、`/pr`、`/pr-comments`、`/worktree`、`/diff`、`/undo`、`/rewind code`。
- **联网与多模态**：`web_search` / `web_fetch` / `http_get` / `http_post`；图片输入与 `view_image`（截图、剪贴板图片、路径图片）。
- **交互协议**：`clarify` / `ask_questions` 选项提问（支持 ASCII 排版预览分栏）、`todo_write` 任务清单、`present` 交付声明、`show_intent` 计划先行。
- **扩展**：Claude Code 兼容插件（`.claude-plugin/plugin.json`）、自定义斜杠命令（`.skagent/Commands/*.md`）、命名子代理（`.skagent/Agents/*.md`）、生命周期钩子、工具权限规则、输出风格、状态栏模板、`/pm` 包管理。

### 无界面模式

对标 `claude -p`：执行一条指令后退出，stdout 为纯结果、日志走 stderr，适合脚本 / CI / 管道。

```bash
# 纯文本结果
dotnet run -c Release -- -p "列出当前目录的文件"

# 结构化 JSON 结果
dotnet run -c Release -- -p "统计 src 下的 .cs 文件数" --output-format json

# 组合：限制步数、只读工具白名单、指定模型、续聊既有会话
dotnet run -c Release -- -p "总结上次的改动" \
  --max-turns 10 --allowed-tools "read_file,grep,glob,git_diff" \
  --model deepseek-v4-flash --resume 20261024-120000
```

更多参数：`--input-format stream-json`、`--output-format stream-json`、`--fallback-model`、`--max-budget-usd`、`--json-schema`、`--permission-mode`、`--append-system-prompt`、`--mcp-config`、`--debug`、`--version` 等，详见 [SKAgent/README.md](SKAgent/README.md)。

## 项目结构

```
.
├── SKAgent/                 # 主体：.NET 10 控制台会话 Agent
│   ├── Core/                #   会话循环、上下文、配置、权限、会话存储、终端 UI、护栏等
│   ├── Llm/                 #   自写模型栈：ChatTypes / OpenAiWire / ChatClient / ToolRegistry / ToolBinding
│   ├── Plugins/             #   注册给模型的内置工具（文件、命令、构建、Git、Web、MCP、子代理…）
│   ├── .skagent/            #   随程序分发的资产：Skills / Tool / Commands / Agents / Knowledge
│   ├── appsettings.json     #   Agent 配置（模型网关地址、模型名、目录、限额等）
│   └── SKAgent.md           #   外置核心系统提示词
├── SKAgent.Generators/      # 源生成器：为 [Tool] 生成 Schema / 绑定代码 / 契约表（无运行时反射）
├── E2ETest/                 # 端到端验证：离线用例 Cases/PartNN.cs + 网关对话
├── scripts/                 # 本地 CI：ci.ps1（Windows）/ ci.sh（Linux, macOS）
├── Directory.Build.props    # 全仓编译基线（Nullable / 分析器 / 语言版本）
└── SKAgent.slnx             # 解决方案
```

更详细的模块说明、设计取舍与踩坑记录见 [SKAgent/README.md](SKAgent/README.md)。

## 下载发布包使用（普通用户，不需要 .NET）

到 GitHub Releases 下载对应平台的压缩包并解压到**一个固定目录**（不要只拷走可执行文件）：

| 平台 | 资产 | 说明 |
|---|---|---|
| Windows x64 | `SKAgent-v0.7.2-win-x64-aot.zip` | 解压后得到 `SKAgent.exe` + `appsettings.json` + `SKAgent.md` + `.skagent/` |
| Linux x64 | `SKAgent-v0.7.2-linux-x64-aot.tar.gz` | `tar -xzf …` 解压；如无执行权限先 `chmod +x SKAgent` |
| macOS arm64 (Apple Silicon) | `SKAgent-v0.7.2-osx-arm64-aot.tar.gz` | 由流水线在 macOS runner 可用时补传（发布时该 job 因 runner 排队被自动取消，可手动重跑 `release` workflow 或本地交叉编译，见第 4 节）；`chmod +x SKAgent`；首次运行若被拦截执行 `xattr -d com.apple.quarantine ./SKAgent` |

> Release 资产由 [`.github/workflows/release.yml`](.github/workflows/release.yml) 的 Windows / Linux / macOS 三个 job 构建 Native AOT 发布包并上传。`v0.7.2` 发布时 macOS job 因托管 runner 排队 15 分钟未分配被自动取消，因此 Release 里暂无 `osx-arm64` 包（Windows / Linux 照常上传）；`win-x64-r2r.zip` 不在流水线产出，需本机构建。

**首次使用先跑安装向导**（只打印现状不改东西用 `--setup --check`）：

```cmd
:: Windows：在解压目录打开 cmd 或 PowerShell
SKAgent.exe --setup
```

向导做四件事：① 打印现状（程序目录、配置文件路径、网关/模型、API Key 是否仍是占位值、是否已加入 PATH、当前目录是否有项目设置层会覆盖）；② 逐项输入**网关地址 BaseUrl / API Key / 模型 Model**（每项直接回车 = 保留当前值；写进**程序同目录**的 `appsettings.json`，写前自动备份为 `appsettings.json.bak`，配一次所有项目通用）；③ 询问是否把程序目录加入当前用户 PATH（Windows 直接写用户级 PATH，新开终端生效）；④ 打印使用说明。非交互终端（管道/重定向）下跳过向导，只打印现状与说明。

**开始使用**（先 `cd` 到要操作的项目目录，程序以启动时的当前目录作为工作目录）：

```cmd
:: 方式一：完整路径（PowerShell 里路径前要加 &）
cd /d D:\你的项目
E:\Tools\SKAgent-v0.7.2-win-x64-aot\SKAgent.exe

:: 方式二：已通过 --setup 或 --setup --add-to-path 加入 PATH 后（新开终端）
cd /d D:\你的项目
SKAgent
```

常用启动方式：

```cmd
SKAgent                                              :: 交互对话（/help 看命令，/exit 退出）
SKAgent --dangerously-skip-permissions               :: 跳过改文件的权限确认（命令护栏与钩子仍生效，知道风险再用）
SKAgent --resume 20261226-090012                     :: 续聊指定会话（须在同一项目目录启动）
SKAgent -c                                           :: 续接最近一次会话
SKAgent --setup --check                              :: 只读检查当前配置与 PATH
SKAgent --setup --add-to-path                        :: 仅把程序目录加入当前用户 PATH
```

- **会话 ID 在哪看**：就是会话创建时间，形如 `20261226-090012`。启动横幅的「当前会话」行、会话内 `/status` 或 `/sessions`、退出时打印的 `--resume` 提示、`-p --output-format json` 结果里的 `session_id` 都会显示。会话保存在 `~/.skagent/<项目键>/Sessions/`，**换目录启动找不到原会话**。
- **Linux / macOS 加 PATH**：向导/`--setup --add-to-path` 只打印一条 `export PATH="$PATH:…"`，自行写进 `~/.bashrc` 或 `~/.zshrc`（程序不擅自改 shell 配置）。
- **升级**：把新压缩包解压覆盖到原目录即可（`appsettings.json` 的网关配置要保留；如被覆盖先用 `appsettings.json.bak` 或重新跑 `--setup`）。
- `--setup` 遇到写权限不足（例如装在 `Program Files` 下）会提示失败；把程序放到有写权限的目录后重试。

## 从源码构建（开发者）

- **.NET 10 SDK**（目标框架 `net10.0`，SDK 9 及以下无法构建）
- Windows 10+ / Linux / macOS（构建跨平台；本地发布配置面向 `win-x64`，三平台 Native AOT 由 CI 产出；离线 E2E 套件目前面向 Windows 本地环境）
- 一个 **OpenAI 兼容网关**（本地或远程），例如 `http://127.0.0.1:8318/v1`
- 可选：`git`（Git 相关命令）、`gh`（`/pr`、`/pr-comments`）、Node.js（`npx` 启动的 MCP 服务器）

## 快速开始

1. 配置模型网关 — 编辑 `SKAgent/appsettings.json`：

```json
{
  "AgentSettings": {
    "BaseUrl": "http://127.0.0.1:8318/v1",
    "ApiKey": "your-api-key",
    "Model": "your-model-name"
  }
}
```

也可以在运行期用分层设置覆盖（`.skagent/settings.json`、`.skagent/settings.local.json`）或用 `/config`、`/model` 修改。

2. 构建并运行：

```bash
dotnet build SKAgent.slnx -c Release
cd SKAgent && dotnet run -c Release
```

启动后进入交互式对话，输入 `/help` 查看全部斜杠命令，`/exit` 退出。

3. 发布（self-contained，可拷到没有 .NET 的机器）：

```bash
# win-x64 + ReadyToRun 预编译（启动快）
dotnet publish SKAgent -c Release -p:PublishProfile=win-x64-r2r

# Native AOT 单个本机 exe（需 MSVC 链接器：VS 或 Build Tools 的「使用 C++ 的桌面开发」）
dotnet publish SKAgent -c Release -p:PublishProfile=win-x64-aot
```

产物位于 `SKAgent/bin/Release/net10.0/publish/win-x64-r2r/`（或 `win-x64-aot/`）。

4. 发布 Release 资产：

- `.github/workflows/release.yml` 在推送 `v*` tag（或手动触发）时，用 GitHub Actions 的 Windows / Linux / macOS 各自构建（Windows 上另跑离线 E2E），并编译 Native AOT 发布包（`win-x64` / `linux-x64` / `osx-arm64`），自动上传到对应的 GitHub Release。
- macOS arm64 的托管 runner 容量长期紧张（排队 15 分钟即被自动取消），因此 macOS job 改为在 `macos-15-intel`（x64）上交叉编译 `osx-arm64`——.NET Native AOT 支持同一 macOS 上 x64↔arm64 交叉编译，产物由 `file` 校验为 arm64；该 job 仍设为非阻断（`continue-on-error`），Windows / Linux 照常构建上传。
- 已发布的 `v0.7.2` Release 附带由流水线产出的 `SKAgent-v0.7.2-win-x64-aot.zip` 与 `SKAgent-v0.7.2-linux-x64-aot.tar.gz`；`SKAgent-v0.7.2-osx-arm64-aot.tar.gz` 在 macOS runner 可用时补传（发布时该 job 因 runner 排队 15 分钟未分配被自动取消——可在 GitHub Actions 页手动重跑 `release` workflow，或在本机交叉编译 `dotnet publish SKAgent/SKAgent.csproj -c Release -r osx-arm64 -p:PublishAot=true --self-contained true`）。`v0.7.1` Release 另附 `SKAgent-v0.7.1-win-x64-r2r.zip`（Windows x64 自包含，ReadyToRun 预编译，由维护者本机构建），需要 r2r 版也可在本地 `dotnet publish SKAgent -c Release -p:PublishProfile=win-x64-r2r` 构建。首次使用运行 `SKAgent.exe --setup`（或 `--setup --check` 只读查看）即可配置网关并打印使用说明。
- Native AOT 不能跨操作系统编译（需要目标平台的链接器与 SDK），同一系统内 x64↔arm64 交叉编译可行；二进制资产只放 GitHub Release，不进 git 历史。

## 测试与本地 CI

`E2ETest` 直接编译 SKAgent 源文件做端到端断言（离线用例 417 组、2237 条断言，覆盖工具、终端渲染、上下文、权限、会话、插件、安装向导等）：

```bash
cd E2ETest
dotnet run -c Release -- --plugin   # 仅离线用例（无需网关）
dotnet run -c Release -- --chat     # 仅网关对话（需网关可用）
dotnet run -c Release               # 全部
```

本地 CI（构建 + 离线 E2E，可选发布冒烟）：

```bash
powershell -ExecutionPolicy Bypass -File scripts/ci.ps1   # -SkipTests / -Publish
bash scripts/ci.sh                                        # --skip-tests / --publish
```

判定只认末尾 `【结果汇总】OK … · FAIL … · SKIP … · 用例组 …` 一行，FAIL 为 0 且构建 0 错误即通过；日志在 `artifacts/`。

## 说明

- 运行状态（会话、检查点、知识库、MCP 配置等）默认存放在用户目录 `~/.skagent/<项目键>/`，不会污染项目仓库。
- `appsettings.json` 里的 `BaseUrl` / `ApiKey` / `Model` 为本地开发占位示例，请替换为自己的网关与密钥。
- 项目遵循 `.gitignore` 忽略构建产物、临时目录与本地设置；`CLAUDE.md` 与 `.claude/` 属于本机开发约定，不随源码分发。

## 许可证

本项目基于 [Apache License 2.0](LICENSE) 开源（Copyright 2026 AnFlash415）。
