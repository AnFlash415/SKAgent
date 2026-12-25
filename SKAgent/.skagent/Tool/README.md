# 外部工具接入指南（.skagent/Tool/ 目录）

本文说明**怎么把第三方程序接进来让代理调用**，以及写一个自己的工具时要注意什么。

> 先分清四条路，选错类别会把简单事做复杂：

| 你想要的能力 | 该用哪条路 | 放在哪里 |
|---|---|---|
| 一个**可执行程序**（.exe / .cmd / .sh / .ps1），有固定命令行 | **外部工具**（本文） | `.skagent/Tool/<name>/` |
| 一段**说明书 / 方法论**，教模型怎么做某类事 | 技能 Skill | `.skagent/Skills/<name>/SKILL.md` |
| 一个**远程服务**（数据库、浏览器、SaaS），通过标准协议调用 | **MCP 服务器**（连接器） | `appsettings.json` 的 `McpServers`、状态目录的 `mcp/mcp.json`、`mcp_add`、`--mcp-config` |
| 别人打包好的 **Claude Code 插件**（技能+命令+子代理+钩子+MCP 一体） | 兼容插件 | 任意目录，`--plugin-dir` 或 `/plugin add <目录>` |

判断口诀：**有进程可执行 → 外部工具；没有进程、只有协议 → MCP；只是知识/流程 → 技能。**

---

## 一、目录布局

本目录（`.skagent/Tool/`）**只放可执行文件资产**，跟随构建拷贝到运行目录。登记清单与使用经验是运行时积累的数据，放在**状态目录**里：

```
.skagent/Tool/                  ← 可执行文件（随构建拷贝到 bin/<配置>/net10.0/.skagent/Tool/）
├── <工具名>/
│   ├── tool.exe               入口（也可以是 .cmd/.bat/.sh/.ps1）
│   ├── README.md              首次登记时给模型提炼用法用（一次性燃料，见下）
│   └── ...
└── <另一个工具名>/
    └── bin/xxx.exe            入口在子目录也可以（entry 写相对路径，或留空自动探测）

<StateDir>/tools/               ← 运行时状态目录，默认
│                                  ~/.skagent/<项目名>-<路径哈希8位>/tools/
├── tools.json                 登记清单（唯一索引，run_tool 靠它查表）
├── .pids.json                 service 型后台进程 PID（运行时生成，勿手改）
└── <工具名>/NOTES.md          使用经验（note_tool_usage 自动追加，勿手写）
```

> **路径解析按四层优先级**（与 Skills / Commands / Agents / Knowledge 共用 `AgentService.ResolveAssetDir`）：
> ① `<运行目录>/.skagent/Tool`（csproj 用 `Include=".skagent/**/*"` 整体拷贝，**跑的就是编出来的那份**）→
> ② `<脚本目录>/.skagent/Tool`（源码树里的副本）→
> ③ 旧布局 `<运行目录>/Tool` → ④ 旧布局 `<脚本目录>/Tool`。
> 老安装里那套同级 `Tool/` 照常可用，**不需要搬迁**；但两处 `.skagent/Tool` 一旦出现就整体接管，不会一半新一半旧。

要点：

- **目录名即工具名**（`^[a-z0-9][a-z0-9_\-]{0,63}$`，小写字母/数字/`-`/`_`），`<工具根>/<工具名>/` 是唯一要求的位置约定。
- 以 `.` 开头的目录会被扫描跳过，可以用来放私货。
- 工具目录里的所有文件随构建原样拷到运行目录（`bin/<配置>/net10.0/.skagent/Tool/`），所以不要塞几百 MB 的模型权重——那种东西放外面，用绝对路径引用。
- **为什么登记数据不在工具目录**：`dotnet clean`、删 `bin`、换构建配置都会把运行目录里的东西清掉，登记清单与踩坑经验不该跟着一起消失。首次启动会把旧的 `Tool/tools.json`、`Tool/.pids.json` 与 `Tool/<name>/NOTES.md` 复制到状态目录（**只复制不删旧文件、不覆盖新位置已有内容**），之后一律读写新位置。

---

## 二、五步接入

### 1. 准备可执行文件

把程序放到 `<工具根>/<name>/` 下（工具根默认是 `.skagent/Tool`）。可以带子目录：

```
.skagent/Tool/mycli/bin/mycli.exe
.skagent/Tool/mycli/config/settings.json
```

也可以让包管理器代劳：`/pm search <关键词>` 找到带 `tool` 类型的条目后 `/pm install <名字>`，会把制品解压到 `<工具根>/<名字>/`（`/pm info` 能先看来源与大小）。**但安装只负责放文件**——解压完成后仍需走下一步 `/register-tool` 登记（下载、校验与登记是两件事，故意拆开：登记要模型读文档、确认真实入口，自动猜容易登记错）。

### 2. 登记

二选一：

- **交互（推荐）**：启动后输入 `/register-tool`。它会扫描工具根（默认 `.skagent/Tool`）下所有未登记目录，自动读 README/文档片段、探测可执行文件、跑一次 `--help`，让模型提炼出一份登记草稿（类型/用途/能力/示例/端点），再逐项带默认值确认——**一路回车即可**。
- **手写**：直接编辑 `<StateDir>/tools/tools.json`（见下节）。

> 启动时也会自动扫描并弹登记，但**非交互模式（`-p`、管道、CI）会跳过**，只打印提示。所以脚本化部署请显式用 `/register-tool` 或直接写 `<StateDir>/tools/tools.json`。

### 3. 自检

```
/doctor          # 「外部工具登记」一项：目录/入口是否有漂移
/tools           # 刷新并列出当前清单
```

模型侧也可以自己体检：

- `list_tools()` —— 坏工具会多一个 `"health"` 字段（`missing-dir` / `invalid-entry`），健康工具不输出该字段；
- `read_tool(name)` —— 返回登记信息 + `NOTES.md`；`entry` 没写时会现场探测并标注「入口（现场探测，未登记）」。

### 4. 试跑

让模型 `run_tool("mycli", "参数...")`，或自己用命令行跑一遍同样参数确认。

### 5. 沉淀经验（可选但强烈建议）

模型用出心得后会调 `note_tool_usage`，写进 `<StateDir>/tools/<name>/NOTES.md`（**不是工具根下的 `<name>/NOTES.md`**，那里只放可执行文件）；下次 `read_tool` 自动附带，避免重复踩坑。**不要手写 NOTES.md**——它有去重逻辑（精确/近似/高相似），手写内容会被当成真实经验继续传播。

---

## 三、tools.json 字段

> 文件位置：`<StateDir>/tools/tools.json`（默认 `~/.skagent/<项目名>-<路径哈希8位>/tools/tools.json`）。`entry` 是**相对工具根**（默认 `.skagent/Tool`）的路径。

```json
{
  "version": 1,
  "tools": [
    {
      "name": "ffmpeg",
      "type": "executable",
      "entry": "ffmpeg/bin/ffmpeg.exe",
      "description": "视频/音频转码与剪辑",
      "capabilities": ["转码", "抽帧", "剪辑", "拼接"],
      "usage": "ffmpeg -i 输入 -vf 滤镜 输出",
      "addedAt": "2026-11-01T10:00:00+08:00"
    },
    {
      "name": "qdrant",
      "type": "service",
      "entry": "qdrant/qdrant.exe --storage-snapshot .",
      "endpoint": "http://127.0.0.1:6333",
      "description": "向量数据库服务",
      "capabilities": ["向量检索"],
      "addedAt": "2026-11-01T10:00:00+08:00"
    }
  ]
}
```

| 字段 | 必填 | 说明 |
|---|---|---|
| `name` | ✅ | 必须与工具根（默认 `.skagent/Tool`）下的目录名一致；大小写不敏感查找。 |
| `type` | ✅ | `executable`（前台跑完拿输出）或 `service`（后台常驻，拿 PID + endpoint）。 |
| `entry` | ⬜ | 可执行文件路径。**相对工具根**（如 `ffmpeg/bin/ffmpeg.exe`），也兼容相对 `<name>/` 的短路径（如 `bin/ffmpeg.exe`）。**可以省略**——省略或写错时，运行期会在工具目录里递归找 `.exe/.cmd/.bat/.sh/.ps1` 现场探测（探测结果不写回文件）。 |
| `endpoint` | service 型必填 | 服务监听地址，模型随后用 `http_get`/`http_post` 访问。 |
| `description` | ✅ | **模型唯一能看到的一句话用途**，写清楚「能干什么」，不要写「一个工具」。 |
| `capabilities` | ⬜ | 能力关键词数组，帮模型判断何时选它。 |
| `usage` | ⬜ | 典型命令行示例，写真实可跑的。 |
| `addedAt` | 自动 | 登记时间。 |

> `entry` 里可以带参数（`qdrant/qdrant.exe --uri 0.0.0.0:6333`），解析时只把第一段当路径。

---

## 四、写一个自己的工具：硬性契约

代理通过「启动子进程 → 读 stdout/stderr → 看退出码」使用你的程序，它**没有终端、不会回答问题、也看不到进度条**。遵守下面 10 条，否则会遇到「跑起来了但模型读不懂」。

1. **退出码必须诚实**
   - `0` = 成功；非 `0` = 失败。
   - **不要**用 `1` 表示「查询无结果」这种正常情况（除非你的工具就是 `grep`/`diff` 这类筛选比较语义——那套语义本项目已单独兼容，但自定义工具别蹭）。
   - 失败时把原因写到 **stderr**，一句话说清「哪里错、怎么改」。

2. **stdout 只放结果**
   - stdout = 给模型看的内容；日志/警告/进度请走 stderr。
   - 输出 UTF-8。本项目按「严格 UTF-8 → 无 BOM UTF-16 → GBK」的顺序解码，UTF-8 最稳；GBK 也能读但不要混用。

3. **必须支持 `--help` 且退出码 0**
   - 首次登记会跑一次 `--help` 来提炼用途与参数。帮助写得越结构化（用法/参数/示例/退出码），自动登记越准，也越少需要人工改 `tools.json`。

4. **绝不读 stdin、绝不弹交互**
   - 所有子进程启动时都已重定向 stdin 并在启动后立即关闭（相当于 EOF），没有 TTY、也没有人应答。读 stdin 只会立刻拿到 EOF，循环重试却会一直挂到超时（默认 30s，最长可配）。需要输入的，全部走命令行参数或配置文件。
   - 同理，`Ok to proceed? (y)`、`Password:` 这类交互提问一律不要出现：需要确认就提供 `--yes` / `--non-interactive` 开关。

5. **不要自己 sleep**
   - 要等待请把等待对象（服务就绪、文件出现）做成轮询 + 超时退出，或者干脆交给调用方重试。
   - 长任务请返回「已提交 + 任务 ID」，别让一次调用挂几分钟。

6. **工作目录 = 入口文件所在目录**
   - 所以**相对路径按你自己的目录解析最稳**；需要项目文件时让调用方传绝对路径。
   - 不要假设 cwd 是项目根。

7. **控制单次输出量**
   - 工具结果进模型上下文前有 12000 字符预算（超出会保留头尾、省略中间），`run_tool` 自身另有 50KB 上限并落盘完整日志。
   - 主动分页（`--offset/--limit`）或给出「完整结果已写入文件 X」比灌一屏更有用。

8. **启动要快**
   - 冷启动超过 3~5 秒的工具，每次调用都在烧步数。单文件 .NET 可加 `ReadyToRun`，脚本尽量别每次都重新装依赖。

9. **参数里少用多层引号**
   - 模型传入的参数会经 `cmd /d /s /c`（Windows）或 `bash -c` 执行。多层嵌套引号（尤其 JSON 套 JSON）极易被 shell 吃掉。
   - 需要复杂结构时，让工具支持 `--config-file <路径>`，模型先写文件再传路径。

10. **平台要明确**
    - 单文件发布是 **per-RID** 的（win-x64 / linux-x64 / osx-arm64 各一份）。别把 Linux 二进制放进 Windows 的工具根目录还指望能跑——`run_tool` 会报启动失败。

---

## 五、.NET 10 单文件工具模板

`.skagent/Tool/mycli/Program.cs`（最小可用骨架）：

```csharp
using System.Text;
using System.Text.Json;

Console.OutputEncoding = Encoding.UTF8;

if (args.Length == 0 || args[0] is "-h" or "--help")
{
    Console.WriteLine("""
        mycli — 一句话说明这个工具干什么

        用法:
          mycli hello <名字>        打印问候
          mycli json <名字>         输出 JSON 结果

        参数:
          <名字>   任意字符串

        退出码:
          0  成功
          2  参数错误
        """);
    return 0;
}

try
{
    switch (args[0])
    {
        case "hello":
            Console.WriteLine($"Hello, {args[1]}!");
            return 0;

        case "json":
            Console.WriteLine(JsonSerializer.Serialize(new { ok = true, name = args[1] }));
            return 0;

        default:
            Console.Error.WriteLine($"未知子命令: {args[0]}（用 --help 查看用法）");
            return 2;
    }
}
catch (Exception ex)
{
    Console.Error.WriteLine($"失败: {ex.Message}");
    return 1;
}
```

发布（更快的冷启动）：

```bash
dotnet publish -c Release -r win-x64 --self-contained true \
  -p:PublishSingleFile=true -p:PublishReadyToRun=true -o ./out
```

然后：

```bash
mkdir SKAgent/.skagent/Tool/mycli
cp ./out/mycli.exe SKAgent/.skagent/Tool/mycli/
# 启动后输入 /register-tool，或在 tools.json 里加一条：
# { "name": "mycli", "type": "executable", "entry": "mycli/mycli.exe",
#   "description": "示例工具", "capabilities": ["演示"] }
```

---

## 六、常见问题

| 现象 | 原因 | 处理 |
|---|---|---|
| `工具未登记: xxx` | `tools.json` 里没有该条目 | `/register-tool`，或手工补一条 |
| `list_tools` 里该工具带 `"health":"missing-dir"` | 登记了但工具根下 `<name>/` 不存在 | 补目录，或 `unregister_tool` 注销 |
| `"health":"invalid-entry"` | 目录在，但入口文件找不到 | 修正 `entry`（或留空让它现场探测） |
| `可执行文件不存在: …` | `entry` 写错/文件没跟随构建拷贝 | 检查 `SKAgent/.skagent/Tool/` 源目录与 `bin/.../.skagent/Tool/` 运行目录 |
| 中文全是 `????` 或 `\uFFFD` | 工具输出不是 UTF-8/GBK（例如 UTF-16 但缺 BOM 探测失败） | 输出统一 UTF-8 |
| 调用一直挂到超时 | 工具在等 stdin / 弹了确认框 | 去掉交互，全部改参数 |
| 参数被 shell 吃掉 | 多层引号 | 改用 `--config-file` 传结构化参数 |
| service 型起来了但连不上 | `endpoint` 写错，或服务还没就绪 | 启动后先轮询健康检查；端口要和 `endpoint` 一致 |
| 模型从不选这个工具 | `description` 太笼统 | 写清「能干什么 + 什么时候用」 |

> **附：内置文件/检索工具的重复调用护栏**（与你的外部工具无关，但看到这些文案不用怀疑是自己出错）
>
> - `拒绝重复整篇读取: <文件>`——同一文件整篇读第 3 次起直接拒绝；改 `offset/limit` 分段读不受限。
> - `该模式本回合已搜索过: <pattern>`——同一组 grep 参数在一轮里重复；连续低产出还会升级为熔断提示。
> - `信号: 错误 N 个、警告 M 个` + `--- 原始输出（尾部 200 行） ---`——构建/测试类命令的输出被重排成「诊断先行、原始输出压尾」。
>
> 对工具作者的启示：**输出要有稳定摘要与可定位的行号**，别让调用方为了找一行错误反复整篇重读——那正是这些护栏要拦的行为。

---

## 七、关于「网上现成的技能/连接器」

本项目**已支持对接**，但方式是「**手工放到本地 + 本地加载**」，没有在线商店：

- **MCP 连接器（最接近「现成连接器」）**：兼容标准 MCP 服务器，支持 `stdio` / `http` / `sse` / `streamable-http` 四种传输。可以直接接入社区现成的 Filesystem、GitHub、Postgres、Playwright 等 MCP 服务器——在 `appsettings.json` 的 `McpServers`、状态目录的 `mcp/mcp.json`，或用 `mcp_add` / `--mcp-config` 配置即可。
  局限：只支持**静态 Header 鉴权**（如 `Authorization: Bearer …`），**没有 OAuth 授权流程**；需要浏览器授权登录的托管 MCP 服务（Notion、Linear 等）目前接不了。
- **Claude Code 兼容插件**：把别人打包好的插件目录（`plugin.json` + `skills/` + `commands/` + `agents/` + `hooks/` + `.mcp.json`）下载到本地，用 `--plugin-dir <目录>` 或 `/plugin add <目录>` 加载即可，五类组件都会生效。
  局限：**需要自己下载/解压**，没有 `plugin marketplace add owner/repo` 这种在线拉取。
- **技能（SKILL.md）**：手工放进 `.skagent/Skills/<name>/SKILL.md`，或用 `create_skill` / `/gen-skill` 生成。
- **自定义命令 / 子代理**：`.skagent/Commands/*.md`、`.skagent/Agents/*.md`，同样支持从插件目录加载。

一句话：**协议层（MCP）是通的，分发层（在线安装/更新/OAuth）还没做。**
