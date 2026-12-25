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

// 离线用例：测试 1 – 3.20（由原 Program.cs 顶层语句原样搬入，执行顺序见 Program.cs）。
partial class Program
{
    static async Task Part01(string[] cmdArgs, bool onlyPlugin, bool onlyChat, string root, string skillsDir)
    {
        // -----------------------------------------------------------------
        // 1. 文件读写插件
        // -----------------------------------------------------------------
        if (!onlyChat)
        {
            Console.WriteLine("【测试 1】文件读写插件");
            // 基础目录用仓库根：测试文件落在真实的 E2ETest/ 目录下，避免在 SKAgent/ 下生成同名空目录
            var fs = new FileSystemPlugin(Path.GetDirectoryName(root)!);
            var w = fs.WriteFile("E2ETest/_demo.txt", "这是测试内容 Hello Agent");
            Console.WriteLine($"  写入: {w}");
            var r = fs.ReadFile("E2ETest/_demo.txt");
            Console.WriteLine($"  读取: {r}");
            var list = fs.ListFiles("E2ETest");
            Console.WriteLine($"  列表: {list}");
            fs.DeleteFile("E2ETest/_demo.txt");
            Console.WriteLine("  删除: OK\n");

            Console.WriteLine("【测试 1.1】追加换行语义");
            fs.WriteFile("E2ETest/_append.txt", "第一行");
            fs.AppendFile("E2ETest/_append.txt", "第二行");
            var appended = fs.ReadFile("E2ETest/_append.txt");
            Console.WriteLine($"  追加后内容: {appended.Replace("\r\n", "␍␊")}");
            var okNewline = appended.Contains("第一行") && appended.Contains("第二行")
                && !appended.Contains("第一行第二行");
            Console.WriteLine($"  换行追加: {(okNewline ? "OK" : "FAIL")}");
            fs.DeleteFile("E2ETest/_append.txt");
            Console.WriteLine();

            Console.WriteLine("【测试 1.2】diff 双行号（无箭头）+ 颜色分支（非交互回退纯文本）");
            // 非交互（stdout 重定向）= 走纯文本 FormatDiff，应含双行号（删除只给旧号、新增只给新号，不再画箭头）。
            // 用 Console 重定向捕获 write/append 输出的 diff 文本再恢复。
            var origOut = Console.Out;
            var sw = new StringWriter();
            Console.SetOut(sw);
            try
            {
                fs.WriteFile("E2ETest/_diff.txt", "第一行\n旧内容\n第三行");
                fs.AppendFile("E2ETest/_diff.txt", "新内容");
                fs.WriteFile("E2ETest/_diff.txt", "第一行\n新内容\n第三行");   // 覆盖：同时产生删除行与新增行
            }
            finally
            {
                Console.SetOut(origOut);
            }
            var diffOut = sw.ToString();
            fs.DeleteFile("E2ETest/_diff.txt");
            // 断言：标题行、无箭头、删除/新增行都带行号、+/- 标记、且不含 ANSI 转义色码（非交互回退纯文本）
            var okTitle = diffOut.Contains("[追加内容]") && diffOut.Contains("[写入文件]");
            var okNoArrow = !diffOut.Contains('→');
            var okDelNum = System.Text.RegularExpressions.Regex.IsMatch(diffOut, @"(?m)^\s*-\s+\d+\s");
            var okAddNum = System.Text.RegularExpressions.Regex.IsMatch(diffOut, @"(?m)^\s*\+\s+\d+\s");
            var okPlus = diffOut.Contains("+");
            var okNoAnsi = !diffOut.Contains("\u001b[");
            Console.WriteLine($"  标题={okTitle} 无箭头={okNoArrow} 删除行号={okDelNum} 新增行号={okAddNum} 新增标记={okPlus} 无ANSI={okNoAnsi} → {((okTitle && okNoArrow && okDelNum && okAddNum && okPlus && okNoAnsi) ? "OK" : "FAIL")}");
            Console.WriteLine();

            Console.WriteLine("【测试 1.3】输入栏粘贴归一化（回车 → 换行，不触发发送）");
            // 括号粘贴内容：CRLF / 裸 CR / LF 三种行尾都应归一化为 \n（纯函数验证）
            var paste1 = TerminalUi.NormalizePaste("第一行\r\n第二行\r\n第三行");
            var okCrlf = paste1 == "第一行\n第二行\n第三行";
            var paste2 = TerminalUi.NormalizePaste("a\rb\rc");
            var okCr = paste2 == "a\nb\nc";
            var paste3 = TerminalUi.NormalizePaste("x\ny\nz");
            var okLf = paste3 == "x\ny\nz";
            Console.WriteLine($"  CRLF归一化: {(okCrlf ? "OK" : "FAIL")}");
            Console.WriteLine($"  裸CR归一化: {(okCr ? "OK" : "FAIL")}");
            Console.WriteLine($"  LF原样保留: {(okLf ? "OK" : "FAIL")}");
            Console.WriteLine($"  粘贴归一化验证: {((okCrlf && okCr && okLf) ? "OK" : "FAIL")}");
            Console.WriteLine();

            Console.WriteLine("【测试 1.4】输入栏按键状态机深度测试（驱动生产 InputBuffer）");
            // 直接驱动生产输入状态机（TerminalUi 运行时委托的同一实现，Core/InputBuffer.cs）：
            //   · 括号粘贴 [200~…[201~ → 多行整体缓冲、回车转 \n、末次真实 Enter 才提交为一条；
            //   · 无括号粘贴终端的回退（连发 \r + nextKeyQueued）→ 视为换行而非逐行发送；
            //   · Shift/Alt+Enter → 换行不发送；普通 Enter（无排队键）→ 发送一条；空白不发送；
            //   · CSI 最终字节判定回归：'[' 是前导、不是最终字节（旧 bug 把 ESC[200~ 截断成 "["）。
            static ConsoleKeyInfo Key(char c, ConsoleKey k = ConsoleKey.NoName, ConsoleModifiers m = 0)
                // ConsoleKeyInfo(char keyChar, ConsoleKey key, bool shift, bool alt, bool control)
                => new(c, k, m.HasFlag(ConsoleModifiers.Shift), m.HasFlag(ConsoleModifiers.Alt), false);

            // --- 场景 A：括号粘贴（有 [200~/[201~ 包裹）---
            var buf = new InputBuffer();
            buf.HandlePasteMarker("[200~");
            foreach (var c in "第一行\r\n第二行\r\n第三行")
                _ = buf.FeedKey(Key(c), nextKeyQueued: false);
            buf.HandlePasteMarker("[201~");
            var okPasteBuffered = !buf.Pasting && buf.Input == "第一行\n第二行\n第三行";
            var submittedA = buf.ApplyKey(Key('\r', ConsoleKey.Enter), nextKeyQueued: false);
            var okPasteSubmit = submittedA == "第一行\n第二行\n第三行";
            var okPasteCleared = buf.Input == "" && buf.Cursor == 0;

            // --- 场景 B：无括号粘贴的终端（连发 \r + nextKeyQueued 回退）---
            buf = new InputBuffer();
            foreach (var c in "ab")
                _ = buf.FeedKey(Key(c), nextKeyQueued: false);
            var noSubmit1 = buf.ApplyKey(Key('\r', ConsoleKey.Enter), nextKeyQueued: true);
            var noSubmit2 = buf.ApplyKey(Key('\r', ConsoleKey.Enter), nextKeyQueued: true);
            var preSubmitB = buf.Input;
            var okNonBracketed = noSubmit1 is null && noSubmit2 is null
                && preSubmitB == "ab\n\n"
                && buf.ApplyKey(Key('\r', ConsoleKey.Enter), nextKeyQueued: false) == "ab\n\n";

            // --- 场景 C：Shift/Alt+Enter 换行不发送 ---
            buf = new InputBuffer();
            _ = buf.FeedKey(Key('x'), nextKeyQueued: false);
            var shiftNewline = buf.ApplyKey(Key('\r', ConsoleKey.Enter, ConsoleModifiers.Shift), nextKeyQueued: false);
            var altNewline = buf.ApplyKey(Key('\r', ConsoleKey.Enter, ConsoleModifiers.Alt), nextKeyQueued: false);
            var okModNewline = shiftNewline is null && altNewline is null && buf.Input == "x\n\n";

            // --- 场景 D：普通单行 Enter（无排队键）→ 发送一条 ---
            buf = new InputBuffer();
            foreach (var c in "hello")
                _ = buf.FeedKey(Key(c), nextKeyQueued: false);
            var single = buf.ApplyKey(Key('\r', ConsoleKey.Enter), nextKeyQueued: false);
            var okSingle = single == "hello" && buf.Input == "";

            // --- 场景 E：空白输入 → 不发送（提交后缓冲清空）---
            buf = new InputBuffer();
            _ = buf.FeedKey(Key(' '), nextKeyQueued: false);
            var blank = buf.ApplyKey(Key('\r', ConsoleKey.Enter), nextKeyQueued: false);
            var okBlankNoSubmit = blank is null && buf.Input == "";

            // --- 场景 F：CSI/SS3 最终字节判定回归（'[' 是 CSI 前导、'O' 是 SS3 前导，都不是最终字节）---
            var okFinal = !InputBuffer.IsEscapeFinalByte(1, '[')
                && !InputBuffer.IsEscapeFinalByte(1, 'O')   // SS3：ESC O D 若把 'O' 当终点，'D' 会被当文本插入
                && InputBuffer.IsEscapeFinalByte(5, '~')
                && InputBuffer.IsEscapeFinalByte(1, 'A')
                && !InputBuffer.IsEscapeFinalByte(5, '2');

            // --- 场景 G：Delete 键编辑（VT 输入下 ESC[3~ 映射回 Delete 删除光标处字符）---
            buf = new InputBuffer();
            foreach (var c in "abcd")
                _ = buf.FeedKey(Key(c), nextKeyQueued: false);
            buf.ApplyKey(Key('\0', ConsoleKey.LeftArrow), nextKeyQueued: false); // 光标移到 'd' 前
            buf.ApplyKey(Key('\0', ConsoleKey.LeftArrow), nextKeyQueued: false); // 光标移到 'c' 前
            var delKey = buf.ApplyKey(Key('\0', ConsoleKey.Delete), nextKeyQueued: false);
            var okDeleteKey = delKey is null && buf.Input == "abd" && buf.Cursor == 2;

            // --- 场景 H：裸控制字节退格（PTY/特殊键位映射：Backspace 以 \x7f 或 \b 送达）---
            buf = new InputBuffer();
            foreach (var c in "hello")
                _ = buf.FeedKey(Key(c), nextKeyQueued: false);
            var del7f = buf.ApplyKey(Key('\x7f'), nextKeyQueued: false);
            var okBs7f = del7f is null && buf.Input == "hell" && buf.Cursor == 4;
            var del08 = buf.ApplyKey(Key('\b'), nextKeyQueued: false);
            var okBs08 = del08 is null && buf.Input == "hel" && buf.Cursor == 3;

            // --- 场景 I：Backspace 键删除（常规）---
            buf = new InputBuffer();
            foreach (var c in "abc")
                _ = buf.FeedKey(Key(c), nextKeyQueued: false);
            var bsNorm = buf.ApplyKey(Key('\0', ConsoleKey.Backspace), nextKeyQueued: false);
            var okBackspace = bsNorm is null && buf.Input == "ab" && buf.Cursor == 2;

            // --- 场景 J：命令建议匹配（首字符 '/' 弹出候选；否则 / 多行 / 无匹配为空）---
            // 纯函数验证，生产 TerminalUi 在输入首字符为 '/' 时用同一实现弹出候选列表。
            var okCmdAll = InputBuffer.MatchCommands("/").Count >= 10; // 只要官网候选都在
            var okCmdStartsWith = InputBuffer.MatchCommands("/s").All(c => c.Command.StartsWith("/s", StringComparison.OrdinalIgnoreCase));
            var okCmdExact = InputBuffer.MatchCommands("/help").All(c => c.Command == "/help");
            var okCmdNoSlash = InputBuffer.MatchCommands("hello").Count == 0;          // 非 '/' 开头不给候选
            var okCmdMultiline = InputBuffer.MatchCommands("/skills\nx").Count == 0;   // 多行（粘贴）不弹建议
            var okCmdUnknown = InputBuffer.MatchCommands("/xyzzy").Count == 0;         // 无匹配命令
            // 断言「命中预期命令」而非精确条数：新增命令（如 /cost）不该让本条测试误报
            var okCmdNew = InputBuffer.MatchCommands("/compact").Any(c => c.Command == "/compact")
                && InputBuffer.MatchCommands("/status").Any(c => c.Command == "/status")
                && InputBuffer.MatchCommands("/co").All(c => c.Command.StartsWith("/co", StringComparison.OrdinalIgnoreCase))
                && InputBuffer.MatchCommands("/co").Any(c => c.Command == "/compact")
                && InputBuffer.MatchCommands("/co").Any(c => c.Command == "/commands")
                && InputBuffer.MatchCommands("/co").Any(c => c.Command == "/cost");
            // 自定义命令参与候选：内置优先，同名不重复
            InputBuffer.SetDynamicCommands([
                new CommandSuggestion("/review", "", "评审改动"),
                new CommandSuggestion("/help", "", "试图覆盖内置命令"),
            ]);
            var okCmdDynamic = InputBuffer.MatchCommands("/re").Any(c => c.Command == "/review")
                && InputBuffer.MatchCommands("/help").Count(c => c.Command == "/help") == 1
                && InputBuffer.MatchCommands("/help").First().Description == "显示帮助"; // 内置定义在前
            InputBuffer.SetDynamicCommands(null);
            var okCmdDynamicCleared = InputBuffer.DynamicCommands.Count == 0;
            var okCmdMatch = okCmdAll && okCmdStartsWith && okCmdExact && okCmdNoSlash
                && okCmdMultiline && okCmdUnknown && okCmdNew && okCmdDynamic && okCmdDynamicCleared;

            // --- 场景 K：方向键序列解析（CSI / SS3 / 带修饰键的 CSI / tilde 系列）---
            // 回归「按左右键却出现字母」：SS3 的 ESC O D 若把 'O' 当最终字节，剩余 'D' 会被当文本插入。
            var okMapCsi = TerminalUi.MapEscapeSeqToKey("[C") == ConsoleKey.RightArrow
                && TerminalUi.MapEscapeSeqToKey("[D") == ConsoleKey.LeftArrow
                && TerminalUi.MapEscapeSeqToKey("[A") == ConsoleKey.UpArrow;
            var okMapSs3 = TerminalUi.MapEscapeSeqToKey("OD") == ConsoleKey.LeftArrow
                && TerminalUi.MapEscapeSeqToKey("OC") == ConsoleKey.RightArrow
                && TerminalUi.MapEscapeSeqToKey("OA") == ConsoleKey.UpArrow;
            var okMapModified = TerminalUi.MapEscapeSeqToKey("[1;5D") == ConsoleKey.LeftArrow
                && TerminalUi.MapEscapeSeqToKey("[1;2C") == ConsoleKey.RightArrow;
            var okMapTilde = TerminalUi.MapEscapeSeqToKey("[3~") == ConsoleKey.Delete
                && TerminalUi.MapEscapeSeqToKey("[1~") == ConsoleKey.Home
                && TerminalUi.MapEscapeSeqToKey("[6~") == ConsoleKey.PageDown;
            var okMapUnknown = TerminalUi.MapEscapeSeqToKey("[99~") is null
                && TerminalUi.MapEscapeSeqToKey("") is null
                && TerminalUi.MapEscapeSeqToKey("\x1b") is null;
            var okMapKeys = okMapCsi && okMapSs3 && okMapModified && okMapTilde && okMapUnknown;

            // --- 场景 L：ESC 起始键兼容（NoName + KeyChar='\x1b'）+ 选项窗口滚动 ---
            // 回归「询问选择时上下键失效」：部分终端/ConPTY 把 ESC 以 NoName+'\x1b' 送达，
            // 只判 ConsoleKey.Escape 会整条方向键序列落空；选项多于可视行数时窗口必须跟随高亮。
            var okEscKey = TerminalUi.IsEscapeKey(Key('\x1b'))
                && TerminalUi.IsEscapeKey(Key('\x1b', ConsoleKey.Escape))
                && !TerminalUi.IsEscapeKey(Key('a', ConsoleKey.A))
                && !TerminalUi.IsEscapeKey(Key('[', ConsoleKey.NoName));
            var okMapLower = TerminalUi.MapEscapeSeqToKey("[a") == ConsoleKey.UpArrow
                && TerminalUi.MapEscapeSeqToKey("[b") == ConsoleKey.DownArrow;
            var okChoiceWindow = TerminalUi.ComputeChoiceWindow(20, 0, 5) == (0, 5)
                && TerminalUi.ComputeChoiceWindow(20, 6, 5) == (2, 5)
                && TerminalUi.ComputeChoiceWindow(20, 19, 5) == (15, 5)
                && TerminalUi.ComputeChoiceWindow(3, 1, 10) == (0, 3)
                && TerminalUi.ComputeChoiceWindow(5, 2, 1) == (2, 1)
                && TerminalUi.ComputeChoiceWindow(0, 0, 5) == (0, 0);

            var ok14 = okPasteBuffered && okPasteSubmit && okPasteCleared
                && okNonBracketed && okModNewline && okSingle && okBlankNoSubmit && okFinal
                && okDeleteKey && okBs7f && okBs08 && okBackspace && okCmdMatch && okMapKeys
                && okEscKey && okMapLower && okChoiceWindow;
            Console.WriteLine($"  括号粘贴缓冲(3行整体): {(okPasteBuffered ? "OK" : "FAIL")}");
            Console.WriteLine($"  括号粘贴末Enter提交1条: {(okPasteSubmit ? "OK" : "FAIL")}");
            Console.WriteLine($"  括号粘贴后缓冲清空: {(okPasteCleared ? "OK" : "FAIL")}");
            Console.WriteLine($"  无括号终端连\\r→换行: {(okNonBracketed ? "OK" : "FAIL")}");
            Console.WriteLine($"  Shift/Alt+Enter换行不发送: {(okModNewline ? "OK" : "FAIL")}");
            Console.WriteLine($"  普通Enter单条发送: {(okSingle ? "OK" : "FAIL")}");
            Console.WriteLine($"  空白不发送: {(okBlankNoSubmit ? "OK" : "FAIL")}");
            Console.WriteLine($"  CSI最终字节回归: {(okFinal ? "OK" : "FAIL")}");
            Console.WriteLine($"  Delete键删除光标处字符: {(okDeleteKey ? "OK" : "FAIL")}");
            Console.WriteLine($"  裸\\x7f退格: {(okBs7f ? "OK" : "FAIL")}");
            Console.WriteLine($"  裸\\b退格: {(okBs08 ? "OK" : "FAIL")}");
            Console.WriteLine($"  Backspace键删除: {(okBackspace ? "OK" : "FAIL")}");
            Console.WriteLine($"  命令建议-疑问时全表: {(okCmdAll ? "OK" : "FAIL")}");
            Console.WriteLine($"  命令建议-前缀过滤: {(okCmdStartsWith ? "OK" : "FAIL")}");
            Console.WriteLine($"  命令建议-精确匹配: {(okCmdExact ? "OK" : "FAIL")}");
            Console.WriteLine($"  命令建议-非/开头无: {(okCmdNoSlash ? "OK" : "FAIL")}");
            Console.WriteLine($"  命令建议-多行不弹: {(okCmdMultiline ? "OK" : "FAIL")}");
            Console.WriteLine($"  命令建议-无匹配空: {(okCmdUnknown ? "OK" : "FAIL")}");
            Console.WriteLine($"  命令建议-新增命令: {(okCmdNew ? "OK" : "FAIL")}");
            Console.WriteLine($"  命令建议-自定义参与: {(okCmdDynamic ? "OK" : "FAIL")}");
            Console.WriteLine($"  命令建议-自定义清空: {(okCmdDynamicCleared ? "OK" : "FAIL")}");
            Console.WriteLine($"  方向键序列-CSI: {(okMapCsi ? "OK" : "FAIL")}");
            Console.WriteLine($"  方向键序列-SS3(ESC O D): {(okMapSs3 ? "OK" : "FAIL")}");
            Console.WriteLine($"  方向键序列-带修饰键: {(okMapModified ? "OK" : "FAIL")}");
            Console.WriteLine($"  方向键序列-tilde系列: {(okMapTilde ? "OK" : "FAIL")}");
            Console.WriteLine($"  方向键序列-未知串不插图: {(okMapUnknown ? "OK" : "FAIL")}");
            Console.WriteLine($"  ESC起始键兼容(NoName+\\x1b): {(okEscKey ? "OK" : "FAIL")}");
            Console.WriteLine($"  方向键序列-小写最终字节: {(okMapLower ? "OK" : "FAIL")}");
            Console.WriteLine($"  选项窗口跟随高亮滚动: {(okChoiceWindow ? "OK" : "FAIL")}");
            Console.WriteLine($"  【测试 1.4】{(ok14 ? "全部 OK" : "存在失败项")}");
            Console.WriteLine();

            Console.WriteLine("【测试 1.5】输入栏底部贴底布局（窗口高度 24~80 全量不变量）");
            // 验证栏体贴底不变量：下边框 == 窗口高（1 基最后一行），滚动区域紧贴栏体上边框上方（无空隙），
            // 栏体高度随内容行数正确展开。旧实现在窗口最底行留空一行（barBottom=h-1）导致「悬浮不贴底」。
            var layoutOk = true;
            foreach (var h in new[] { 8, 12, 24, 30, 50, 80 })
            {
                foreach (var c in new[] { 1, 2, 5, 20, 100 }) // 内容行数含超窗口上限
                {
                    var (rb, bt, bb) = TerminalUi.ComputeLayout(h, c);
                    // 1 基且均在窗口内
                    var inBounds = rb >= 1 && bt >= 1 && bb == h;
                    // 滚动区域末行紧贴栏体上边框上一行：rb == bt - 1
                    var tight = rb == bt - 1;
                    // 栏体高度 = 内容行 + 上下边框：bb - bt + 1 == min(c, h-3) + 2
                    var barRows = bb - bt + 1;
                    var expectBarRows = Math.Min(c, Math.Max(1, h - 3)) + 2;
                    var heightOk = barRows == expectBarRows;
                    var regionOk = rb == h - expectBarRows; // 滚动区域 = 栏体上方全部行
                    if (!(inBounds && tight && heightOk && regionOk))
                    {
                        layoutOk = false;
                        Console.WriteLine($"  FAIL h={h} c={c} → rb={rb} bt={bt} bb={bb} barRows={barRows} expect={expectBarRows}");
                    }
                }
            }
            // 单行/多行边框宽度：任何窗口宽度下边框长度 == 窗口宽（┌ ─...─ ┐ 两端各 1 + 中间 w-2）
            var widthLayoutOk = true;
            foreach (var ww in new[] { 24, 40, 80, 120 })
            {
                var topLine = "┌" + new string('─', Math.Max(0, ww - 2)) + "┐";
                var bottomLine = "└" + new string('─', Math.Max(0, ww - 2)) + "┘";
                if (topLine.Length != ww || bottomLine.Length != ww) widthLayoutOk = false;
            }
            // 输入行按显示宽度裁剪：超宽输入若整行写入会在窗口末行折行，把视口一路推入缓冲空白区
            // （表现为输入框消失、整屏变黑，回车清空输入后才恢复）。插入符超出可视宽度时从左侧滚动保证可见。
            var clipOk = true;
            {
                var shownShort = TerminalUi.ClipInputLine("abc", 3, true, 10, out var caretShort);
                if (shownShort != "abc" || caretShort != 3) clipOk = false;

                var shownLong = TerminalUi.ClipInputLine(new string('a', 200), 200, true, 50, out var caretLong);
                if (TerminalUi.DisplayWidth(shownLong) > 50 || caretLong < 0 || caretLong > 50 || shownLong.Length != 49) clipOk = false;

                var shownCjk = TerminalUi.ClipInputLine(new string('测', 60), 60, true, 40, out var caretCjk);
                if (TerminalUi.DisplayWidth(shownCjk) > 40 || caretCjk < 0 || caretCjk > 40 || shownCjk.Length != 19) clipOk = false;

                var shownZero = TerminalUi.ClipInputLine("abc", 0, false, 0, out var caretZero);
                if (shownZero != "" || caretZero != 0) clipOk = false;
            }
            // 覆盖层（选项提示/命令候选/反向搜索提示）单行也必须按显示宽度裁剪并补齐：
            // 超宽覆盖行折行同样会把视口推出内容区，引发「输入框消失、整屏变黑」。
            var overlayOk = TerminalUi.FitOverlayLine("abc", 5) == "abc  "
                && TerminalUi.FitOverlayLine(new string('测', 10), 5) == "测测 "
                && TerminalUi.FitOverlayLine("", 3) == "   "
                && TerminalUi.FitOverlayLine("abc", 0) == "";
            var ok15 = layoutOk && widthLayoutOk && clipOk && overlayOk;
            Console.WriteLine($"  底部贴底不变量(h=8~80,c=1~100): {(layoutOk ? "OK" : "FAIL")}");
            Console.WriteLine($"  边框宽度==窗口宽(w=24~120): {(widthLayoutOk ? "OK" : "FAIL")}");
            Console.WriteLine($"  输入行按显示宽度裁剪(超宽不折行): {(clipOk ? "OK" : "FAIL")}");
            Console.WriteLine($"  覆盖层行按显示宽度裁剪+补齐: {(overlayOk ? "OK" : "FAIL")}");
            Console.WriteLine($"  【测试 1.5】{(ok15 ? "全部 OK" : "存在失败项")}");
            Console.WriteLine();

            Console.WriteLine("【测试 1.6】选择结果 ChoiceResult 语义（单选/多选/沟通讨论/取消）");
            // 纯数据对象，锁定「沟通讨论」哨兵与映射规则（Prompt/TerminalUi 共用同一实现）。
            var singleSel = ChoiceResult.Ok(new[] { 0 });
            var discuss = ChoiceResult.Discuss();
            var cancel = ChoiceResult.Cancel();
            var multi = ChoiceResult.Ok(new[] { 2, 0, 1 }); // 应升序去重
            var ok16 = singleSel.SingleIndex == 0
                && singleSel.IsDiscuss == false && singleSel.IsCancel == false
                && discuss.SingleIndex == ChoiceResult.DiscussIndex && discuss.IsDiscuss
                && cancel.SingleIndex == ChoiceResult.CancelIndex && cancel.IsCancel
                && !cancel.IsDiscuss
                && multi.Selections.SequenceEqual(new[] { 0, 1, 2 })
                && ChoiceResult.DiscussLabel == "沟通讨论";
            Console.WriteLine($"  单选 Ok → SingleIndex=0: {(ok16 ? "OK" : "FAIL")}");
            Console.WriteLine($"  Discuss → 哨兵 {ChoiceResult.DiscussIndex} + IsDiscuss: {(ok16 ? "OK" : "FAIL")}");
            Console.WriteLine($"  Cancel → 哨兵 {ChoiceResult.CancelIndex} + IsCancel: {(ok16 ? "OK" : "FAIL")}");
            Console.WriteLine($"  多选升序去重 + 标签「沟通讨论」: {(ok16 ? "OK" : "FAIL")}");
            Console.WriteLine($"  【测试 1.6】{(ok16 ? "全部 OK" : "存在失败项")}");
            Console.WriteLine();

            Console.WriteLine("【测试 1.7】临时脚本目录（TempRoot：临时文件写入放行 + 自动清理）");
            // 临时目录位于项目根内（.agent-tmp/），临时文件/脚本写入后 CleanTempDir 自动清空，不污染项目。
            static int CleanupTempDirForTest(string dir)
            {
                var n = 0;
                foreach (var f in Directory.GetFiles(dir)) { try { File.Delete(f); n++; } catch { } }
                foreach (var d in Directory.GetDirectories(dir)) { try { Directory.Delete(d, true); } catch { } }
                return n;
            }
            var tempDir = Path.Combine(root, ".agent-tmp");
            var fsTemp = new FileSystemPlugin(root, approveChanges: true, tempRoot: tempDir);
            // 1) 写入临时脚本（含覆盖已存在临时文件，不应被项目确认门拦截）
            fsTemp.WriteFile(Path.Combine(".agent-tmp", "_t.ps1"), "Write-Host hi");
            fsTemp.WriteFile(Path.Combine(".agent-tmp", "_t.ps1"), "Write-Host hi2"); // 覆盖已有临时文件
            var tempExists = File.Exists(Path.Combine(tempDir, "_t.ps1"));
            // 2) 临时目录内文件读得回
            var tempRead = fsTemp.ReadFile(Path.Combine(".agent-tmp", "_t.ps1"));
            var okTempWrite = tempExists && tempRead.Contains("hi2");
            Console.WriteLine($"  临时脚本写入+覆盖+读取: {(okTempWrite ? "OK" : "FAIL")}");
            // 3) 清理：删除目录下全部文件，目录本身保留
            var cleanedCount = CleanupTempDirForTest(tempDir);
            var okTempClean = cleanedCount >= 1 && !Directory.GetFiles(tempDir).Any();
            Console.WriteLine($"  清理临时目录(删{cleanedCount}个文件, 目录保留): {(okTempClean ? "OK" : "FAIL")}");
            var ok17 = okTempWrite && okTempClean;
            Console.WriteLine($"  【测试 1.7】{(ok17 ? "全部 OK" : "存在失败项")}");
            Console.WriteLine();

            Console.WriteLine("【测试 1.8】输入历史（↑/↓ 回看 + 持久化）");
            // 记录：空白/相邻重复不入库，超出上限丢最旧
            var hist = new InputHistory(maxEntries: 3);
            hist.Add("第一条");
            hist.Add("第二条");
            hist.Add("");        // 空白不入库
            hist.Add("   ");     // 纯空格同样不入库
            hist.Add("第二条");  // 与上一条相同不入库
            hist.Add("第三条");
            hist.Add("第四条");  // 超上限 3 → 丢最旧
            var okHistAdd = hist.Entries.SequenceEqual(new[] { "第二条", "第三条", "第四条" });
            Console.WriteLine($"  记录/去重/上限: {(okHistAdd ? "OK" : "FAIL")}");

            // ↑ 翻历史（首次保存草稿），到顶返回 null；↓ 回到底部恢复草稿并退出浏览
            var h1 = hist.Previous("我正在写的草稿");
            var h2 = hist.Previous(null);
            var h3 = hist.Previous(null);
            var h4 = hist.Previous(null);
            var browsing = hist.IsBrowsing;
            var d1 = hist.Next();
            var d2 = hist.Next();
            var d3 = hist.Next();
            var d4 = hist.Next();
            var okHistNav = h1 == "第四条" && h2 == "第三条" && h3 == "第二条" && h4 is null
                && browsing && hist.IsBrowsing == false
                && d1 == "第三条" && d2 == "第四条" && d3 == "我正在写的草稿" && d4 is null;
            Console.WriteLine($"  ↑ 回看 + 草稿恢复: {(okHistNav ? "OK" : "FAIL")}");

            // 持久化往返（多行输入原样存回）+ 文件不存在按空历史处理
            var histPath = Path.Combine(tempDir, "_history.jsonl");
            var hist2 = new InputHistory();
            hist2.Add("单行");
            hist2.Add("多行\n第二行");
            hist2.Save(histPath);
            var reloaded = InputHistory.Load(histPath);
            var okHistIo = reloaded.Entries.SequenceEqual(new[] { "单行", "多行\n第二行" })
                && InputHistory.Load(Path.Combine(tempDir, "不存在.jsonl")).Entries.Count == 0;
            Console.WriteLine($"  JSONL 往返/多行/文件缺失: {(okHistIo ? "OK" : "FAIL")}");

            // 损坏行容错：跳过坏行，其余照常载入
            File.WriteAllLines(histPath, new[] { "\"好行\"", "{不是JSON", "\"尾巴\"" });
            var okHistBad = InputHistory.Load(histPath).Entries.SequenceEqual(new[] { "好行", "尾巴" });
            Console.WriteLine($"  损坏行容错: {(okHistBad ? "OK" : "FAIL")}");

            var ok18 = okHistAdd && okHistNav && okHistIo && okHistBad;
            Console.WriteLine($"  【测试 1.8】{(ok18 ? "全部 OK" : "存在失败项")}");
            Console.WriteLine();

            // 1.9 多问题作答聚合（ChoiceQuestion / ChoiceAnswers）
            var qEmpty = new ChoiceQuestion("空候选", Array.Empty<string>()).Normalize();
            var qKeep = new ChoiceQuestion("正常", new[] { "a", "b" }, multiSelect: true, defaultIndex: 1, addDiscuss: true).Normalize();
            var okQNormalize = qEmpty.Options.Count == 1 && qEmpty.Options[0].Title.Contains("无候选")
                && qKeep.Options.Count == 2 && qKeep.MultiSelect && qKeep.DefaultIndex == 1 && qKeep.AddDiscuss;

            var okAnsFrom = ChoiceAnswers.From(new[] { ChoiceResult.Ok(new[] { 0 }), ChoiceResult.Ok(new[] { 1, 2 }) });
            var okAnsSingle = ChoiceAnswers.Single(ChoiceResult.Ok(new[] { 3 }));
            var okAnsCancel = ChoiceAnswers.Cancelled(new[] { ChoiceResult.Ok(new[] { 0 }) }, 1);
            var okAnsDiscuss = ChoiceAnswers.DiscussAt(new[] { ChoiceResult.Ok(new[] { 0 }) }, 1);
            var okAnsIndexer = okAnsFrom.Count == 2
                && okAnsFrom[1].Selections.SequenceEqual(new[] { 1, 2 })
                && okAnsFrom[5].IsCancel                       // 越界 → 取消
                && okAnsSingle.Count == 1 && okAnsSingle[0].SingleIndex == 3
                && okAnsCancel.IsCancel && okAnsCancel.CancelIndex == 1 && okAnsCancel.Count == 1
                && okAnsDiscuss.IsDiscuss && okAnsDiscuss.DiscussIndex == 1
                && !okAnsDiscuss.IsCancel
                && ChoiceAnswers.Empty.Count == 0;
            var ok19 = okQNormalize && okAnsFrom.Count == 2 && okAnsSingle.Count == 1
                && okAnsCancel.IsCancel && okAnsDiscuss.IsDiscuss && okAnsIndexer;
            Console.WriteLine($"  【测试 1.9】{(ok19 ? "全部 OK" : "存在失败项")}");
            Console.WriteLine();

            // 1.10 ask_questions 工具层（QuestionSpec 入参 / 多题多选 / 空题过滤 / 超 5 题截断 / 空候选归一）
            var ask10Clarify = new ClarifyPlugin();
            var ask10Ans3 = ask10Clarify.AskQuestions(new List<ClarifyPlugin.QuestionSpec>
            {
                new() { Prompt = "目标范围？", Options = new List<OptionSpec> { "整个模块", "单个页面" }, DefaultIndex = 1 },
                new() { Prompt = "一并处理哪些？", Options = new List<OptionSpec> { "跟进", "公海" }, MultiSelect = true, DefaultIndex = 0 },
                new() { Prompt = "是否落库？", Options = new List<OptionSpec> { "落库", "仅查询时计算" }, DefaultIndex = 0 },
            });
            var okAsk3 = ask10Ans3.Contains("用户回答了全部 3 个问题：")
                && ask10Ans3.Contains("目标范围？ → 单个页面")
                && ask10Ans3.Contains("一并处理哪些？ → 跟进")
                && ask10Ans3.Contains("是否落库？ → 落库");
            var okAskEmpty = ask10Clarify.AskQuestions(Array.Empty<ClarifyPlugin.QuestionSpec>()).Contains("没有可提问的题目");
            var okAskBlank = ask10Clarify.AskQuestions(new List<ClarifyPlugin.QuestionSpec> { new() { Prompt = "  " } }).Contains("没有可提问的题目");
            var ask10Six = Enumerable.Range(1, 6)
                .Select(i => new ClarifyPlugin.QuestionSpec { Prompt = $"Q{i}", Options = new List<OptionSpec> { "是", "否" } })
                .ToList();
            var okAskCap = ask10Clarify.AskQuestions(ask10Six).Contains("用户回答了全部 5 个问题");
            var okAskNoOpt = ask10Clarify.AskQuestions(new List<ClarifyPlugin.QuestionSpec> { new() { Prompt = "空候选题" } })
                .Contains("（无候选，按 Enter 继续）");
            var okAskFn = typeof(ClarifyPlugin).GetMethod(nameof(ClarifyPlugin.AskQuestions))
                ?.GetCustomAttribute<ToolAttribute>()?.Name == "ask_questions";
            var ok110 = okAsk3 && okAskEmpty && okAskBlank && okAskCap && okAskNoOpt && okAskFn;
            Console.WriteLine($"  【测试 1.10】{(ok110 ? "全部 OK" : "存在失败项")}");
            Console.WriteLine();

            // -----------------------------------------------------------------
            // 2. 命令执行插件
            // -----------------------------------------------------------------
            Console.WriteLine("【测试 2】本地命令执行插件");
            var cmd = new CommandPlugin(root);
            var result = await cmd.RunCommandAsync("echo hello-from-cmd && echo exitcode=%errorlevel%", 15000);
            Console.WriteLine($"{result}\n");

            // -----------------------------------------------------------------
            // 3. 技能插件
            // -----------------------------------------------------------------
            Console.WriteLine("【测试 3】技能插件");
            var skReg = new SkillRegistryPlugin(skillsDir, root);
            var listSkills = skReg.ListSkills();
            Console.WriteLine($"  技能列表: {listSkills[..Math.Min(200, listSkills.Length)]}");
            var read = skReg.ReadSkill("code-review");
            Console.WriteLine($"  code-review 读取前 60 字: {read[..Math.Min(60, read.Length)]}\n");

            // -----------------------------------------------------------------
            // 3.5 外部工具插件
            // -----------------------------------------------------------------
            Console.WriteLine("【测试 3.5】外部工具插件");
            var toolsRoot = Path.Combine(Path.GetTempPath(), "SKAgent_E2E_Tools");
            if (Directory.Exists(toolsRoot))
                Directory.Delete(toolsRoot, recursive: true);
            Directory.CreateDirectory(Path.Combine(toolsRoot, "demo"));

            var tr = new ToolRegistryPlugin(toolsRoot);
            var emptyList = tr.ListTools();
            Console.WriteLine($"  空清单 list_tools: {emptyList}");

            // 登记一个 demo 可执行工具（.cmd），写入 tools.json
            var demoExe = Path.Combine(toolsRoot, "demo", "demo.cmd");
            File.WriteAllText(demoExe, "@echo off\r\necho HelloFromTool %1\r\n");
            // service 型测试工具：一个常驻进程（ping 循环 60s），用于验证 run_tool 后台启动 + stop_tool 停止
            var svcDir = Path.Combine(toolsRoot, "svc-demo");
            Directory.CreateDirectory(svcDir);
            File.WriteAllText(Path.Combine(svcDir, "svc.cmd"), "@echo off\r\nping 127.0.0.1 -n 60 >nul\r\n");
            var manifest = new ToolRegistryPlugin.ToolManifest
            {
                Tools =
                [
                    new ToolRegistryPlugin.ToolEntry
                    {
                        Name = "demo",
                        Type = "executable",
                        Entry = "demo/demo.cmd",
                        Description = "测试工具",
                        Capabilities = ["测试"],
                        Usage = "demo <参数>",
                    },
                    new ToolRegistryPlugin.ToolEntry
                    {
                        Name = "svc-demo",
                        Type = "service",
                        Entry = "svc-demo/svc.cmd",
                        Endpoint = "http://127.0.0.1:9999",
                        Description = "后台服务测试",
                        Capabilities = ["后台启动"],
                    },
                ],
            };
            File.WriteAllText(Path.Combine(toolsRoot, "tools.json"), JsonSerializer.Serialize(manifest));

            var listed = tr.ListTools();
            Console.WriteLine($"  登记后 list_tools: {listed}");
            Console.WriteLine($"  未登记目录扫描: {string.Join(",", tr.FindUnregisteredToolDirs())}");
            var readTool = tr.ReadTool("demo");
            Console.WriteLine($"  read_tool demo: {readTool}");

            // 递归全扫：顶层目录作为工具根，可执行文件在任意子目录深度都能探测到
            var nestedDir = Path.Combine(toolsRoot, "nested");
            var nestedExeDir = Path.Combine(nestedDir, "xyz", "bin");
            Directory.CreateDirectory(nestedExeDir);
            File.WriteAllText(Path.Combine(nestedExeDir, "run.cmd"), "@echo off\r\necho NestedOK\r\n");
            var unregNested = tr.FindUnregisteredToolDirs();
            Console.WriteLine($"  递归扫描未登记目录: {string.Join(",", unregNested)}");
            var okScanNested = unregNested.Contains("nested");
            var nestedDetect = tr.DetectExecutable("nested");
            Console.WriteLine($"  递归探测可执行: {nestedDetect}");
            var okDetectNested = nestedDetect == "xyz\\bin\\run.cmd" || nestedDetect == "xyz/bin/run.cmd";
            // 已登记工具的子目录不被当作新工具（如 demo/bin 不应出现）
            Console.WriteLine($"  已登记工具子目录不重复扫描: {(unregNested.Contains("demo") ? "FAIL" : "OK")}");
            var okNoDup = !unregNested.Contains("demo");
            Console.WriteLine($"  递归扫描/探测验证: {((okScanNested && okDetectNested && okNoDup) ? "OK" : "FAIL")}");

            var runResult = await tr.RunToolAsync("demo", "hello-arg", 15000);
            Console.WriteLine($"  run_tool demo 输出:");
            Console.WriteLine(runResult.Replace("\r\n", "\n"));
            var okRun = runResult.Contains("HelloFromTool hello-arg") && runResult.Contains("退出码: 0");
            Console.WriteLine($"  run_tool 验证: {(okRun ? "OK" : "FAIL")}");

            // service 型：后台启动 → 校验 PID → 停止
            var svcStart = await tr.RunToolAsync("svc-demo", null, 5000);
            Console.WriteLine($"  service 启动: {svcStart}");
            var okSvcStart = svcStart.Contains("已启动") && svcStart.Contains("PID=");
            // 等待进程真正起来再读 PID 记录
            await Task.Delay(800);
            var svcStop = tr.StopTool("svc-demo");
            Console.WriteLine($"  service 停止: {svcStop}");
            var okSvcStop = svcStop.Contains("已停止") && svcStop.Contains("已完成清理") is false && !svcStop.Contains("未在运行");
            // 再停一次应提示未在运行
            var svcStop2 = tr.StopTool("svc-demo");
            Console.WriteLine($"  service 再次停止: {svcStop2}");
            var okSvcStop2 = svcStop2.Contains("未在运行");
            Console.WriteLine($"  service 启动/停止验证: {((okSvcStart && okSvcStop && okSvcStop2) ? "OK" : "FAIL")}");

            // 跨实例：每轮都换新的 ToolRegistryPlugin（内存 PID 表为空），只能靠 .pids.json 认出/停掉服务。
            // 曾经 .pids.json 按 camelCase 写、按大小写敏感读回，Pid 全是 0：停止报成功但进程还在，再启动又多起一个。
            static int ParsePid(string text)
            {
                var m = System.Text.RegularExpressions.Regex.Match(text, @"PID=(\d+)");
                return m.Success ? int.Parse(m.Groups[1].Value, CultureInfo.InvariantCulture) : 0;
            }
            static async Task<bool> WaitExitedAsync(int pid)
            {
                for (var i = 0; i < 30; i++)
                {
                    try { using var p = Process.GetProcessById(pid); if (p.HasExited) return true; }
                    catch (ArgumentException) { return true; }
                    await Task.Delay(100);
                }
                return false;
            }
            var pidA = ParsePid(await new ToolRegistryPlugin(toolsRoot).RunToolAsync("svc-demo", null, 5000));
            var againB = await new ToolRegistryPlugin(toolsRoot).RunToolAsync("svc-demo", null, 5000);
            var stopC = new ToolRegistryPlugin(toolsRoot).StopTool("svc-demo");
            var okCross = pidA > 0
                && againB.Contains("已在运行", StringComparison.Ordinal) && ParsePid(againB) == pidA
                && stopC.Contains("已停止", StringComparison.Ordinal)
                && await WaitExitedAsync(pidA);
            // 旧版写出的 PascalCase 文件、键大小写不同也要认得
            var pidD = ParsePid(await new ToolRegistryPlugin(toolsRoot).RunToolAsync("svc-demo", null, 5000));
            File.WriteAllText(Path.Combine(toolsRoot, ToolRegistryPlugin.PidsFile),
                $"{{\"SVC-DEMO\":{{\"Name\":\"svc-demo\",\"Pid\":{pidD},\"StartedAt\":\"2026-01-01T00:00:00\"}}}}");
            var stopE = new ToolRegistryPlugin(toolsRoot).StopTool("svc-demo");
            var okLegacyPids = pidD > 0 && stopE.Contains("已停止", StringComparison.Ordinal) && await WaitExitedAsync(pidD);
            Console.WriteLine($"  跨实例按 .pids.json 识别/停止服务（含旧版 PascalCase 文件）: {((okCross && okLegacyPids) ? "OK" : "FAIL")}");
            if (!(okCross && okLegacyPids))
                Console.WriteLine($"    pidA={pidA} againB={againB} stopC={stopC} pidD={pidD} stopE={stopE}");

            // -----------------------------------------------------------------
            // 3.6 使用经验记录（note_tool_usage + NOTES.md + 去重 + 草稿纯函数）
            // -----------------------------------------------------------------
            Console.WriteLine("【测试 3.6】工具使用经验与 LLM 登记草稿");
            if (!Directory.Exists(toolsRoot))
                Directory.CreateDirectory(toolsRoot);

            // 复用已登记的 demo 工具，首次写入经验
            var none1 = tr.NoteToolUsage("demo", "转码用 libx264 参数");
            Console.WriteLine($"  note_tool_usage（首次）: {none1}");
            var okNoteWrite = File.Exists(Path.Combine(toolsRoot, "demo", "NOTES.md")) && none1.Contains("已记录");
            var notesContent = File.ReadAllText(Path.Combine(toolsRoot, "demo", "NOTES.md"));
            var noteLines = notesContent.Split('\n', StringSplitOptions.RemoveEmptyEntries).Where(l => l.TrimStart().StartsWith("- [")).ToList();
            Console.WriteLine($"  NOTES.md 条目数: {noteLines.Count}");
            var okNoteCount = noteLines.Count == 1;

            // 去重：相同内容不追加
            var none2 = tr.NoteToolUsage("demo", "转码用 libx264 参数");
            Console.WriteLine($"  note_tool_usage（重复）: {none2}");
            var okDup = none2.Contains("已存在") && !none2.Contains("已记录");
            var dupCount = File.ReadAllText(Path.Combine(toolsRoot, "demo", "NOTES.md"))
                .Split('\n', StringSplitOptions.RemoveEmptyEntries).Where(l => l.TrimStart().StartsWith("- [")).Count();
            Console.WriteLine($"  去重后条目数: {dupCount}");
            var okDupCount = dupCount == 1;

            // 近似句：分词交集 >0.6 → 也视为重复（如 1 字之差）
            var none3 = tr.NoteToolUsage("demo", "转码时用libx264参数");
            var okDupFuzzy = none3.Contains("已存在");
            Console.WriteLine($"  note_tool_usage（近似句）: {none3} → {(okDupFuzzy ? "OK 去重" : "FAIL")}");
            var fuzzyCount = File.ReadAllText(Path.Combine(toolsRoot, "demo", "NOTES.md"))
                .Split('\n', StringSplitOptions.RemoveEmptyEntries).Where(l => l.TrimStart().StartsWith("- [")).Count();
            var okFuzzyCount = fuzzyCount == 1;

            // 明显不同的内容 → 允许追加（验证阈值不是"一看到含幻觉"就全拒）
            var none3b = tr.NoteToolUsage("demo", "多段视频拼接应使用 -f concat");
            var okAppend2 = none3b.Contains("已记录");
            var countAfter3b = File.ReadAllText(Path.Combine(toolsRoot, "demo", "NOTES.md"))
                .Split('\n', StringSplitOptions.RemoveEmptyEntries).Where(l => l.TrimStart().StartsWith("- [")).Count();
            Console.WriteLine($"  note_tool_usage（新内容追加）: {none3b}；条目数: {countAfter3b} → {(okAppend2 && countAfter3b == 2 ? "OK" : "FAIL")}");

            // 新一条不同内容 → 追加
            var none4 = tr.NoteToolUsage("demo", "提取音频流用 -vn");
            var okAppend = none4.Contains("已记录");
            var appendCount = File.ReadAllText(Path.Combine(toolsRoot, "demo", "NOTES.md"))
                .Split('\n', StringSplitOptions.RemoveEmptyEntries).Where(l => l.TrimStart().StartsWith("- [")).Count();
            Console.WriteLine($"  note_tool_usage（新内容）: {none4}；条目数: {appendCount}");
            var okAppendCount = appendCount == 3;

            // read_tool 携带 NOTES.md
            var readTool2 = tr.ReadTool("demo");
            var okNotesInRead = readTool2.Contains("【使用经验】") && readTool2.Contains("libx264");
            Console.WriteLine($"  read_tool 携带经验: {(okNotesInRead ? "OK" : "FAIL")}");
            Console.WriteLine($"  经验记录与去重验证: {((okNoteWrite && okNoteCount && okDup && okDupCount && okDupFuzzy && okFuzzyCount && okAppend2 && okAppend && okAppendCount && okNotesInRead) ? "OK" : "FAIL")}");

            // 未登记工具记录经验 → 拒绝
            var noTool = tr.NoteToolUsage("not-registered", "非法工具的经验");
            var okRejectUnknown = noTool.Contains("未登记");
            Console.WriteLine($"  未登记工具拒绝记录: {(okRejectUnknown ? "OK" : "FAIL")}");

            // 纯函数：BuildDraft（带假 LLM JSON）+ IsDuplicateNote
            var draftJson = """{"type":"executable","description":"视频处理工具","capabilities":["转码","音频提取"],"usage":"ffmpeg -i in.mp4 out.mp4"}""";
            var draft = ToolRegistryPlugin.BuildDraft("demo", "demo.cmd", draftJson);
            var okDraft = draft.Type == "executable"
                && draft.Description == "视频处理工具"
                && draft.Capabilities.Count == 2
                && draft.Entry == "demo/demo.cmd"
                && draft.Usage!.Length > 0;
            Console.WriteLine($"  BuildDraft 草稿: name={draft.Name} type={draft.Type} caps={string.Join("/", draft.Capabilities)} entry={draft.Entry}");
            Console.WriteLine($"  BuildDraft 验证: {(okDraft ? "OK" : "FAIL")}");

            // 无 LLM JSON → fallback 默认值
            var draft2 = ToolRegistryPlugin.BuildDraft("svc-demo", null, null);
            var okDraft2 = draft2.Type == "service" && draft2.Entry is null;
            Console.WriteLine($"  BuildDraft 无探测/JSON: type={draft2.Type} entry={draft2.Entry ?? "null"} → {(okDraft2 ? "OK" : "FAIL")}");

            // IsDuplicateNote 纯函数断言（抽公共类 NoteDedup 后，ToolRegistryPlugin 转发到同一实现）
            var noteContent = "# demo 使用经验\n- [2026-09-17 10:00] 转码用 libx264 参数\n";
            var okDupFn = NoteDedup.IsDuplicateNote(noteContent, "转码用 libx264 参数")          // 精确
                && NoteDedup.IsDuplicateNote(noteContent, "转玛用 libx264 参数")                  // 近似（1 字之差，交集 >0.6）
                && NoteDedup.IsDuplicateNote(noteContent, "提取音频流用 -vn") is false;           // 不同
            Console.WriteLine($"  IsDuplicateNote 纯函数: {(okDupFn ? "OK" : "FAIL")}");

            if (Directory.Exists(toolsRoot))
                Directory.Delete(toolsRoot, recursive: true);
            Console.WriteLine($"  清理临时目录: OK\n");

            // 3.6 汇总
            Console.WriteLine($"  【测试 3.6】{(okNoteWrite && okNoteCount && okDup && okDupCount && okAppend && okAppendCount && okNotesInRead && okRejectUnknown && okDraft && okDraft2 && okDupFn ? "全部 OK" : "存在失败项")}\n");

            // -----------------------------------------------------------------
            // 3.7 自管理：知识库（KnowledgePlugin）+ 技能编辑/删除 + 工具注销 + MCP 纯函数
            // -----------------------------------------------------------------
            Console.WriteLine("【测试 3.7】自管理能力（知识库 / 技能编辑删除 / 工具注销 / MCP 注册表）");
            var knowRoot = Path.Combine(Path.GetTempPath(), "SKAgent_E2E_Knowledge");
            if (Directory.Exists(knowRoot))
                Directory.Delete(knowRoot, recursive: true);

            var kp = new KnowledgePlugin(knowRoot);

            // ① 首次写入：创建分类文件，含标题 + ## 日期
            var nk1 = kp.NoteKnowledge("网络知识", "网络问题先查 DNS，再用 ping 定位");
            Console.WriteLine($"  note_knowledge（首次）: {nk1}");
            var okKnow1 = File.Exists(Path.Combine(knowRoot, "网络知识.md"))
                && nk1.Contains("已记录")
                && File.ReadAllText(Path.Combine(knowRoot, "网络知识.md")).Contains("# 网络知识 知识");
            Console.WriteLine($"  分类文件创建与标题: {(okKnow1 ? "OK" : "FAIL")}");

            // ② 重复 → 去重不追加
            var nk2 = kp.NoteKnowledge("网络知识", "网络问题先查 DNS，再用 ping 定位");
            Console.WriteLine($"  note_knowledge（重复）: {nk2}");
            var okKnow2 = nk2.Contains("已存在") && !nk2.Contains("已记录");
            var knowCount1 = File.ReadAllText(Path.Combine(knowRoot, "网络知识.md"))
                .Split('\n', StringSplitOptions.RemoveEmptyEntries).Where(l => l.TrimStart().StartsWith("- ")).Count();
            Console.WriteLine($"  去重后条目数: {knowCount1} → {(okKnow2 && knowCount1 == 1 ? "OK" : "FAIL")}");

            // ③ 新分类不同内容 → 追加/新建
            var nk3 = kp.NoteKnowledge("python开发经验", "pip 安装慢用清华镜像源");
            Console.WriteLine($"  note_knowledge（新分类）: {nk3}");
            var okKnow3 = nk3.Contains("已记录") && File.Exists(Path.Combine(knowRoot, "python开发经验.md"));

            // ④ 同分类不同内容 → 追加
            var nk4 = kp.NoteKnowledge("网络知识", "端口不通先查防火墙规则");
            Console.WriteLine($"  note_knowledge（追加）: {nk4}");
            var okKnow4 = nk4.Contains("已记录");
            var knowCount2 = File.ReadAllText(Path.Combine(knowRoot, "网络知识.md"))
                .Split('\n', StringSplitOptions.RemoveEmptyEntries).Where(l => l.TrimStart().StartsWith("- ")).Count();
            Console.WriteLine($"  追加后条目数: {knowCount2} → {(okKnow4 && knowCount2 == 2 ? "OK" : "FAIL")}");

            // ⑤ 分类名校验（防路径穿越）
            var nkBad = kp.NoteKnowledge("../evil", "非法分类");
            Console.WriteLine($"  非法分类拒绝: {nkBad} → {(nkBad.Contains("不合法") ? "OK" : "FAIL")}");

            // ⑥ 读/列
            var kRead = kp.ReadKnowledge("网络知识");
            var kReadOk = kRead.Contains("DNS") && kRead.Contains("防火墙");
            Console.WriteLine($"  read_knowledge 含两条经验: {(kReadOk ? "OK" : "FAIL")}");
            var kList = kp.ListKnowledge();
            var kListOk = kList.Contains("网络知识") && kList.Contains("python开发经验");
            Console.WriteLine($"  list_knowledge 含两个分类: {(kListOk ? "OK" : "FAIL")}");

            // ⑥b 首条摘要：取**最早**一条（追加不影响摘要，系统提示前缀稳定）
            var kSummaryNet = KnowledgePlugin.FirstEntrySummary(kRead);
            var kSummaryOk = kSummaryNet == "网络问题先查 DNS，再用 ping 定位";
            var kSummaryTrunc = KnowledgePlugin.FirstEntrySummary("- " + new string('a', 100));
            var kSummaryTruncOk = kSummaryTrunc.EndsWith('…') && kSummaryTrunc.Length == 61;
            var kSummaryEmptyOk = KnowledgePlugin.FirstEntrySummary("") == "" && KnowledgePlugin.FirstEntrySummary(null) == "";
            Console.WriteLine($"  首条摘要（最早一条/截断/空）: {kSummaryNet} → {((kSummaryOk && kSummaryTruncOk && kSummaryEmptyOk) ? "OK" : "FAIL")}");

            // ⑥c 注入用的可读清单：分类（N 条）：首条摘要；空库与坏 JSON 都要给可读结果
            var kOverview = KnowledgePlugin.FormatKnowledgeOverview(kList);
            var kOverviewOk = kOverview.Contains("网络知识（2 条）：网络问题先查 DNS，再用 ping 定位")
                && kOverview.Contains("python开发经验（1 条）：pip 安装慢用清华镜像源")
                && kOverview.Contains("现有 2 个分类");
            var kOverviewEmptyOk = KnowledgePlugin.FormatKnowledgeOverview("[]").Contains("知识库为空");
            var kOverviewBadOk = KnowledgePlugin.FormatKnowledgeOverview("{坏}") == "{坏}";
            Console.WriteLine($"  注入清单渲染/空库/坏 JSON: {(kOverviewOk ? "OK" : "FAIL")} → {((kOverviewOk && kOverviewEmptyOk && kOverviewBadOk) ? "OK" : "FAIL")}");

            var knowAllOk = okKnow1 && okKnow2 && knowCount1 == 1 && okKnow3 && okKnow4 && knowCount2 == 2
                && nkBad.Contains("不合法") && kReadOk && kListOk
                && kSummaryOk && kSummaryTruncOk && kSummaryEmptyOk
                && kOverviewOk && kOverviewEmptyOk && kOverviewBadOk;
            Console.WriteLine($"  知识库验证: {(knowAllOk ? "OK" : "FAIL")}");

            // ⑦ 技能编辑/删除（用临时技能目录，不碰真实 Skills）
            var skillRoot = Path.Combine(Path.GetTempPath(), "SKAgent_E2E_Skills");
            if (Directory.Exists(skillRoot))
                Directory.Delete(skillRoot, recursive: true);
            var skr = new SkillRegistryPlugin(skillRoot, Path.GetTempPath());
            var created = skr.CreateSkill("e2e-tmp", "临时技能", "## 内容\n旧内容");
            var okSkillCreated = created.Contains("创建成功");
            var edit1 = skr.EditSkill("e2e-tmp", "---\nname: e2e-tmp\ndescription: 已更新\n---\n\n## 新内容");
            var edited = File.ReadAllText(Path.Combine(skillRoot, "e2e-tmp", "SKILL.md"));
            var okSkillEdit = edit1.Contains("已更新") && edited.Contains("新内容");
            var editMissing = skr.EditSkill("no-such", "xxx");
            var okSkillEditMissing = editMissing.Contains("不存在");
            var del1 = skr.DeleteSkill("e2e-tmp");
            var okSkillDel = del1.Contains("已删除") && !Directory.Exists(Path.Combine(skillRoot, "e2e-tmp"));
            var delMissing = skr.DeleteSkill("no-such");
            var okSkillDelMissing = delMissing.Contains("不存在");
            Console.WriteLine($"  技能编辑/删除: 创建={okSkillCreated} 编辑={okSkillEdit} 编辑不存在={okSkillEditMissing} 删除={okSkillDel} 删不存在={okSkillDelMissing} → {((okSkillCreated && okSkillEdit && okSkillEditMissing && okSkillDel && okSkillDelMissing) ? "OK" : "FAIL")}");
            if (Directory.Exists(skillRoot))
                Directory.Delete(skillRoot, recursive: true);

            // ⑧ 工具注销（复用 3.6 的 toolsRoot，先重建一个登记清单）
            var toolsRoot2 = Path.Combine(Path.GetTempPath(), "SKAgent_E2E_Tools2");
            if (Directory.Exists(toolsRoot2))
                Directory.Delete(toolsRoot2, recursive: true);
            Directory.CreateDirectory(Path.Combine(toolsRoot2, "ffmpeg"));
            var tr2 = new ToolRegistryPlugin(toolsRoot2);
            var manifest2 = new ToolRegistryPlugin.ToolManifest
            {
                Tools =
                [
                    new ToolRegistryPlugin.ToolEntry { Name = "ffmpeg", Type = "executable", Entry = "ffmpeg/ffmpeg.exe", Description = "视频处理" },
                ],
            };
            File.WriteAllText(Path.Combine(toolsRoot2, "tools.json"), JsonSerializer.Serialize(manifest2));
            var listed2 = tr2.ListTools();
            Console.WriteLine($"  unregister 前 list_tools: {listed2}");
            var unreg = tr2.UnregisterTool("ffmpeg");
            Console.WriteLine($"  unregister_tool: {unreg}");
            var unregOk = unreg.Contains("已注销") && tr2.ListTools().Contains("[]");
            var unregMissing = tr2.UnregisterTool("not-exist");
            var unregMissingOk = unregMissing.Contains("未登记");
            Console.WriteLine($"  工具注销验证: {(unregOk && unregMissingOk ? "OK" : "FAIL")}");
            if (Directory.Exists(toolsRoot2))
                Directory.Delete(toolsRoot2, recursive: true);

            // ⑨ MCP 注册表纯函数（临时目录，不真连网）
            var mcpRoot = Path.Combine(Path.GetTempPath(), "SKAgent_E2E_Mcp");
            if (Directory.Exists(mcpRoot))
                Directory.Delete(mcpRoot, recursive: true);
            var mr = new McpRegistryPlugin(mcpRoot);
            var mcpAdd = await mr.McpAddAsync("my-api", "http", endpoint: "http://127.0.0.1:9999/mcp", timeoutSeconds: 30);
            Console.WriteLine($"  mcp_add: {mcpAdd}");
            var mcpFileOk = File.Exists(Path.Combine(mcpRoot, "mcp.json"));
            var mcpList1 = mr.McpList();
            Console.WriteLine($"  mcp_list: {mcpList1}");
            var mcpListOk = mcpList1.Contains("my-api") && mcpList1.Contains("http");
            var mcpAddBad = await mr.McpAddAsync("bad-name", "ftp", endpoint: "http://x");
            var mcpAddBadOk = mcpAddBad.Contains("不合法");
            var mcpRemove = await mr.McpRemoveAsync("my-api");
            Console.WriteLine($"  mcp_remove: {mcpRemove}");
            var mcpRemoveOk = mcpRemove.Contains("已移除") && !mr.McpList().Contains("my-api");
            var mcpRemoveMissing = await mr.McpRemoveAsync("no-such");
            var mcpRemoveMissingOk = mcpRemoveMissing.Contains("未在");
            Console.WriteLine($"  MCP 注册表验证: 文件={mcpFileOk} 列表={mcpListOk} 非法传输={mcpAddBadOk} 移除={mcpRemoveOk} 移除不存在={mcpRemoveMissingOk} → {((mcpFileOk && mcpListOk && mcpAddBadOk && mcpRemoveOk && mcpRemoveMissingOk) ? "OK" : "FAIL")}");
            if (Directory.Exists(mcpRoot))
                Directory.Delete(mcpRoot, recursive: true);

            // ⑩ 合并纯函数：运行时持久化覆盖 appsettings 静态同名
            var merged = McpRegistryPlugin.MergeServers(
                [new McpServerConfig { Name = "static-srv", Transport = McpTransportType.Http, Endpoint = "http://a" }],
                [new McpServerConfig { Name = "runtime-srv", Transport = McpTransportType.Stdio, Command = "node" },
                 new McpServerConfig { Name = "static-srv", Transport = McpTransportType.Http, Endpoint = "http://b" }]);
            var okMerge = merged.Count == 2
                && merged.Any(s => s.Name == "runtime-srv" && s.Transport == McpTransportType.Stdio)
                && merged.First(s => s.Name == "static-srv").Endpoint == "http://b";
            Console.WriteLine($"  合并（运行时覆盖静态）: {(okMerge ? "OK" : "FAIL")}");

            if (Directory.Exists(knowRoot))
                Directory.Delete(knowRoot, recursive: true);
            Console.WriteLine($"  清理临时目录: OK");
            Console.WriteLine($"  【测试 3.7】{(knowAllOk && okSkillCreated && okSkillEdit && okSkillEditMissing && okSkillDel && okSkillDelMissing && unregOk && unregMissingOk && mcpFileOk && mcpListOk && mcpAddBadOk && mcpRemoveOk && mcpRemoveMissingOk && okMerge ? "全部 OK" : "存在失败项")}\n");
        }

        // -----------------------------------------------------------------
        // 3.8 压缩持久化：meta 行写入 + 载入识别 + 最近用户指令提取
        // -----------------------------------------------------------------
        if (!onlyChat)
        {
            Console.WriteLine("【测试 3.8】上下文压缩（meta 持久化 + 最近用户指令提取）");
            var sessRoot = Path.Combine(Path.GetTempPath(), "SKAgent_E2E_Sessions");
            if (Directory.Exists(sessRoot))
                Directory.Delete(sessRoot, recursive: true);

            var store = new SessionStore(sessRoot);
            store.AppendUser("通过 demo 里的 UserProfile.vue 和 SourceFields.txt 生成员工档案表、劳动合同、培训服务协议、制度学习及合同条款确认表的网页模板");
            store.AppendToolCall("FileSystemPlugin", "read_file", new SKAgent.Llm.ToolArguments { ["path"] = "demo/UserProfile.vue" });
            store.AppendToolResult("FileSystemPlugin", "read_file", "<template>...", isError: false);
            store.AppendMeta("【用户目标】生成 4 个网页模板\n【未完成的计划】只写了员工档案表.html，还剩劳动合同/培训服务协议/制度学习及合同条款确认表 3 个未完成");
            store.AppendAssistant("已写入 员工档案表.html");

            // ① meta 行能写入并被 LoadRawLines 读到（role=meta）
            var rawLines = store.LoadRawLines();
            var metaLines = rawLines.Where(l => l.Contains("\"role\":\"meta\"")).ToList();
            var okMetaPersist = metaLines.Count == 1;
            if (okMetaPersist)
            {
                using var doc = JsonDocument.Parse(metaLines[0]);
                var summary = doc.RootElement.TryGetProperty("summary", out var sv) ? (sv.GetString() ?? "") : "";
                okMetaPersist = summary.Contains("未完成的计划") && summary.Contains("生成 4 个网页模板");
            }
            Console.WriteLine($"  meta 持久化（role=meta 可读）: {(okMetaPersist ? "OK" : "FAIL")}");

            // ② meta 的 summary 字段能保留「未完成计划」关键信息（供 /resume 还原为早前会话摘要）
            //    （① 已解析确认 summary 含"未完成的计划"与"生成 4 个网页模板"）

            // ③ ExtractPendingTask：从含工具调用/结果的用户消息里提取「最近一条用户指令」原文
            var msgs = new List<ChatMessageContent>
            {
                new(AuthorRole.Assistant, "我先看下文件。"),
                new(AuthorRole.User, "通过 demo 里的 UserProfile.vue 生成 4 个网页模板"),
                new(AuthorRole.Assistant, "已读取，开始生成。"),
                new(AuthorRole.User, "生成员工档案表.html"),   // 最近用户指令
            };
            var pending = AgentService.ExtractPendingTask(msgs);
            var okPending = pending.Contains("生成员工档案表.html");
            Console.WriteLine($"  ExtractPendingTask 取最近用户指令: {(okPending ? "OK" : "FAIL")}");

            // ④ 无用户消息 → 空串
            var noUser = AgentService.ExtractPendingTask(new List<ChatMessageContent> {
                new(AuthorRole.Assistant, "只有助手消息") });
            var okNoUser = noUser == "";
            Console.WriteLine($"  无用户消息返回空: {(okNoUser ? "OK" : "FAIL")}");

            Directory.Delete(sessRoot, recursive: true);
            Console.WriteLine($"  【测试 3.8】{(okMetaPersist && okPending && okNoUser ? "全部 OK" : "存在失败项")}\n");
        }

        // -----------------------------------------------------------------
        // 3.9 自检工具：read_json_path / check_placeholder_diff + 意图展示 show_intent
        // -----------------------------------------------------------------
        if (!onlyChat)
        {
            Console.WriteLine("【测试 3.9】自检工具与意图展示（自检闭环：交付前客观验证）");
            var selfRoot = Path.Combine(Path.GetTempPath(), "SKAgent_E2E_SelfCheck");
            if (Directory.Exists(selfRoot))
                Directory.Delete(selfRoot, recursive: true);
            Directory.CreateDirectory(selfRoot);
            var fsSelf = new FileSystemPlugin(selfRoot);

            // 自检未通过时首行是结论「自检未通过：…」，明细 JSON 在空行之后。
            // 不能找第一个 '{'——结论里的占位符清单本身就以 {{ 开头。
            static string DiffJson(string s)
            {
                var i = s.IndexOf("\n\n{", StringComparison.Ordinal);
                return i < 0 ? s : s[(i + 2)..];
            }

            // 构造成含中文与嵌套数组的测试 JSON（模拟接口返回）
            fsSelf.WriteFile("data.json", """
                {
                  "ContractInfo": { "LegalRep": "张三", "Items": [ { "name": "第一条" }, { "name": "第二条" } ] },
                  "meta": { "total": 2 }
                }
                """);

            // ① read_json_path：标量 命中 / 数组下标 命中 / 不存在字段
            var hitScalar = fsSelf.ReadJsonPath("data.json", "ContractInfo.LegalRep");
            var okHitScalar = hitScalar == "张三";
            var hitArr = fsSelf.ReadJsonPath("data.json", "ContractInfo.Items[0].name");
            var okHitArr = hitArr == "第一条";
            var hitMissing = fsSelf.ReadJsonPath("data.json", "NoSuch.Key");
            var okMissing = hitMissing.Contains("未找到字段");
            Console.WriteLine($"  read_json_path 标量命中 = {hitScalar}: {(okHitScalar ? "OK" : "FAIL")}");
            Console.WriteLine($"  read_json_path 数组下标 = {hitArr}: {(okHitArr ? "OK" : "FAIL")}");
            Console.WriteLine($"  read_json_path 不存在字段 = {hitMissing}: {(okMissing ? "OK" : "FAIL")}");

            // ② check_placeholder_diff：缺失 / 多出 / 全部保留 / 自定义 pattern
            fsSelf.WriteFile("src.tpl", "{{员工姓名}}{{部门}}{{工号}}{{员工姓名}}");   // 重复占位符：去重后 3 个
            fsSelf.WriteFile("out1.txt", "{{员工姓名}}{{部门}}");

            var diff1 = fsSelf.CheckPlaceholderDiff("src.tpl", "out1.txt");
            Console.WriteLine($"  check_placeholder_diff(缺): {diff1.Replace("\r\n", "\n")}");
            var okDiffMissing = false;
            using (var doc1 = JsonDocument.Parse(DiffJson(diff1)))
            {
                var r1 = doc1.RootElement;
                okDiffMissing = r1.TryGetProperty("sourceCount", out var sc) && sc.GetInt32() == 3
                    && r1.TryGetProperty("outputCount", out var oc) && oc.GetInt32() == 2
                    && r1.TryGetProperty("passedBool", out var pb) && !pb.GetBoolean()
                    && r1.TryGetProperty("missing", out var ms) && ms.GetArrayLength() == 1
                    && ms[0].GetString() == "{{工号}}";
            }
            Console.WriteLine($"  缺失占位符检出: {(okDiffMissing ? "OK" : "FAIL")}");

            fsSelf.WriteFile("out2.txt", "{{员工姓名}}{{部门}}{{工号}}{{加价比例}}");
            var diff2 = fsSelf.CheckPlaceholderDiff("src.tpl", "out2.txt");
            Console.WriteLine($"  check_placeholder_diff(多出): {diff2.Replace("\r\n", "\n")}");
            var okDiffExtra = false;
            using (var doc2 = JsonDocument.Parse(DiffJson(diff2)))
            {
                var r2 = doc2.RootElement;
                okDiffExtra = r2.TryGetProperty("passedBool", out var pb2) && !pb2.GetBoolean()
                    && r2.TryGetProperty("extra", out var ex) && ex.GetArrayLength() == 1
                    && ex[0].GetString() == "{{加价比例}}";
            }
            Console.WriteLine($"  多出占位符检出: {(okDiffExtra ? "OK" : "FAIL")}");

            fsSelf.WriteFile("out3.txt", "{{员工姓名}}{{部门}}{{工号}}");
            var diff3 = fsSelf.CheckPlaceholderDiff("src.tpl", "out3.txt");
            var okDiffPass = false;
            using (var doc3 = JsonDocument.Parse(DiffJson(diff3)))
            {
                var r3 = doc3.RootElement;
                okDiffPass = r3.TryGetProperty("passedBool", out var pb3) && pb3.GetBoolean()
                    && r3.TryGetProperty("missing", out var m3) && m3.GetArrayLength() == 0
                    && r3.TryGetProperty("extra", out var e3) && e3.GetArrayLength() == 0;
            }
            Console.WriteLine($"  全部保留通过: {(okDiffPass ? "OK" : "FAIL")}");

            // 自定义 pattern：@...@ 风格占位符
            fsSelf.WriteFile("cus.tpl", "@A@@B@@C@");
            fsSelf.WriteFile("cus.out", "@A@@C@");
            var diff4 = fsSelf.CheckPlaceholderDiff("cus.tpl", "cus.out", "@[^@]+@");
            Console.WriteLine($"  check_placeholder_diff(自定义): {diff4.Replace("\r\n", "\n")}");
            var okDiffPattern = false;
            using (var doc4 = JsonDocument.Parse(DiffJson(diff4)))
            {
                var r4 = doc4.RootElement;
                okDiffPattern = r4.TryGetProperty("missing", out var m4) && m4.GetArrayLength() == 1
                    && m4[0].GetString() == "@B@"
                    && r4.TryGetProperty("passedBool", out var pb4) && !pb4.GetBoolean();
            }
            Console.WriteLine($"  自定义 pattern 检出: {(okDiffPattern ? "OK" : "FAIL")}");

            // 未通过时首行是结论（终端 ✘ 摘要与 ToolFailure 都只看首行）；通过时不加任何前缀
            var okVerdict = ToolFailure.FirstLine(diff1).StartsWith("自检未通过：", StringComparison.Ordinal)
                && ToolFailure.FirstLine(diff1).Contains("{{工号}}")
                && ToolFailure.FirstLine(diff2).StartsWith("自检未通过：", StringComparison.Ordinal)
                && ToolFailure.FirstLine(diff2).Contains("{{加价比例}}")
                && !diff3.Contains("自检未通过", StringComparison.Ordinal);
            Console.WriteLine($"  未通过首行结论: {(okVerdict ? "OK" : "FAIL")}");

            // 源/产物不存在 → 返回 error
            var diffErr = fsSelf.CheckPlaceholderDiff("no-src.tpl", "out1.txt");
            var okDiffErr = diffErr.Contains("error") && diffErr.Contains("源文件不存在");
            Console.WriteLine($"  源缺失报错: {(okDiffErr ? "OK" : "FAIL")}");

            // ④ 多段模板源：sourceJsonPath 只比较指定片段（真实事故回归）
            //    源是接口 JSON 里的 4 段 RichText，不指定片段时 missing 会混入别的文档的占位符，掩盖本模板的丢失。
            fsSelf.WriteFile("multi.json", """
                {
                  "EmployeeFiles": { "RichText": "<b>{{X}}{{Y}}{{Z}}</b>" },
                  "LaborContract": { "RichText": "<i>{{P}}{{Q}}</i>" }
                }
                """);
            fsSelf.WriteFile("outA.html", "<b>{{X}}{{Y}}</b>");   // 丢了 {{Z}}

            var diffWhole = fsSelf.CheckPlaceholderDiff("multi.json", "outA.html");
            Console.WriteLine($"  check_placeholder_diff(整份JSON): {diffWhole.Replace("\r\n", "\n")}");
            var okDiffWhole = false;
            using (var docW = JsonDocument.Parse(DiffJson(diffWhole)))
            {
                var rW = docW.RootElement;
                // 整份比较：源 5 个，missing 里混入别的片段（P/Q），看起来"丢了 3 个"，反而分不清哪个是本模板的
                okDiffWhole = rW.TryGetProperty("sourceCount", out var scW) && scW.GetInt32() == 5
                    && rW.TryGetProperty("candidates", out var cands) && cands.GetArrayLength() == 2
                    && rW.TryGetProperty("hint", out var hintW) && hintW.GetString()!.Contains("sourceJsonPath")
                    && rW.TryGetProperty("sourceJsonPath", out var sjpW) && sjpW.GetString() == "";
            }
            Console.WriteLine($"  多段源候选提示: {(okDiffWhole ? "OK" : "FAIL")}");

            // 多段源未指定片段：结论之后紧跟一行指引，说明 missing 可能来自别的片段
            var wholeLines = diffWhole.Replace("\r\n", "\n").Split('\n');
            var okVerdictHint = wholeLines.Length > 1
                && wholeLines[0].StartsWith("自检未通过：", StringComparison.Ordinal)
                && wholeLines[1].Contains("sourceJsonPath", StringComparison.Ordinal);
            Console.WriteLine($"  多段源结论带指引: {(okVerdictHint ? "OK" : "FAIL")}");

            var diffScoped = fsSelf.CheckPlaceholderDiff("multi.json", "outA.html", sourceJsonPath: "EmployeeFiles.RichText");
            Console.WriteLine($"  check_placeholder_diff(片段): {diffScoped.Replace("\r\n", "\n")}");
            var okDiffScoped = false;
            using (var docS = JsonDocument.Parse(DiffJson(diffScoped)))
            {
                var rS = docS.RootElement;
                okDiffScoped = rS.TryGetProperty("sourceCount", out var scS) && scS.GetInt32() == 3
                    && rS.TryGetProperty("outputCount", out var ocS) && ocS.GetInt32() == 2
                    && rS.TryGetProperty("missing", out var msS) && msS.GetArrayLength() == 1
                    && msS[0].GetString() == "{{Z}}"
                    && rS.TryGetProperty("sourceJsonPath", out var sjpS) && sjpS.GetString() == "EmployeeFiles.RichText"
                    && !rS.TryGetProperty("candidates", out _);
            }
            Console.WriteLine($"  片段比较只报本模板丢失: {(okDiffScoped ? "OK" : "FAIL")}");

            // 片段路径不存在 / 源不是 JSON → 明确的错误，不静默按整份比较
            var diffBadPath = fsSelf.CheckPlaceholderDiff("multi.json", "outA.html", sourceJsonPath: "NoSuch.RichText");
            var okDiffBadPath = diffBadPath.Contains("未找到字段");
            var diffNotJson = fsSelf.CheckPlaceholderDiff("src.tpl", "out1.txt", sourceJsonPath: "A.B");
            var okDiffNotJson = diffNotJson.Contains("不是有效 JSON");
            Console.WriteLine($"  片段路径不存在报错: {(okDiffBadPath ? "OK" : "FAIL")}");
            Console.WriteLine($"  源非 JSON 报错: {(okDiffNotJson ? "OK" : "FAIL")}");

            // ③ show_intent：返回值 + 静默展示边框（捕获 stdout）
            var ip = new IntentionPlugin();
            var origOut = Console.Out;
            var swIntent = new StringWriter();
            Console.SetOut(swIntent);
            string intentRet;
            try
            {
                intentRet = ip.ShowIntent("生成员工档案表等4个HTML模板", "1.读源结构 2.复用源模板 3.自检占位符 4.交付",
                    IntentionPlugin.ExecutorKind.None, "源接口已有4个RichText模板");
            }
            finally
            {
                Console.SetOut(origOut);
            }
            var intentOut = swIntent.ToString();
            // 默认不阻塞（PlanConfirmMode=auto）：展示完直接继续，返回的是「已展示、按计划继续」的说明
            var okIntent = intentRet.Contains("已向用户展示你的意图与计划", StringComparison.Ordinal)
                && intentRet.Contains("按计划继续执行", StringComparison.Ordinal)
                && intentOut.Contains("* " + IntentionPlugin.IntentTitle, StringComparison.Ordinal)
                && intentOut.Contains("生成员工档案表等4个HTML模板", StringComparison.Ordinal)
                && intentOut.Contains("  - 复用", StringComparison.Ordinal)
                && intentOut.Contains("    源接口已有4个RichText模板", StringComparison.Ordinal)
                && intentOut.Contains("  - 计划", StringComparison.Ordinal)
                && intentOut.Contains("1.读源结构", StringComparison.Ordinal)
                && !intentOut.Contains('│');
            Console.WriteLine($"  show_intent 返回: {intentRet}");
            Console.WriteLine($"  show_intent 意图树+内容: {(okIntent ? "OK" : "FAIL")}");

            // ④ TimeDrivenNudge：时间驱动需求闸门（纯函数；不调用 ShowIntent，以免进入阻塞确认）
            var okTdAuto = TimeDrivenNudge.LooksTimeDriven("超过30天无跟进自动入公海");
            var okTdWeekly = TimeDrivenNudge.LooksTimeDriven("每周一自动生成报表");
            var okTdExempt = !TimeDrivenNudge.LooksTimeDriven("仅查询时计算、不落库");
            var okTdAutoOnly = !TimeDrivenNudge.LooksTimeDriven("自动生成文件名");
            var okHintOn = TimeDrivenNudge.HintFor(true, false, false) is { } tdHint
                && tdHint.Contains("本轮需求里有时间驱动语义");
            var okHintConfirmed = TimeDrivenNudge.HintFor(true, true, false) is null;
            var okHintNudged = TimeDrivenNudge.HintFor(true, false, true) is null;
            var okNeedExec = TimeDrivenNudge.NeedsExecutorConfirmation("每天凌晨清理过期数据");
            var okNeedQueryOnly = !TimeDrivenNudge.NeedsExecutorConfirmation("仅查询时计算、不落库");
            var okNeedEmpty = !TimeDrivenNudge.NeedsExecutorConfirmation("");
            var okIsClarify = TimeDrivenNudge.IsClarifyTool("ClarifyPlugin.clarify");
            Console.WriteLine($"  时间驱动识别（自动+天/每周/豁免/仅自动）: {(okTdAuto && okTdWeekly && okTdExempt && okTdAutoOnly ? "OK" : "FAIL")}");
            Console.WriteLine($"  时间驱动提醒（未确认要提示/已确认不提示/已提醒不重复）: {(okHintOn && okHintConfirmed && okHintNudged ? "OK" : "FAIL")}");
            Console.WriteLine($"  执行者确认（定时任务要确认/仅查询不问/空不问/工具名识别）: {(okNeedExec && okNeedQueryOnly && okNeedEmpty && okIsClarify ? "OK" : "FAIL")}");

            if (Directory.Exists(selfRoot))
                Directory.Delete(selfRoot, recursive: true);
            Console.WriteLine($"  清理临时目录: OK");
            Console.WriteLine($"  【测试 3.9】{(okHitScalar && okHitArr && okMissing && okDiffMissing && okDiffExtra && okDiffPass && okDiffPattern && okDiffErr
                && okDiffWhole && okDiffScoped && okDiffBadPath && okDiffNotJson && okVerdict && okVerdictHint && okIntent ? "全部 OK" : "存在失败项")}\n");
        }

        // -----------------------------------------------------------------
        // 3.10 压缩优先级：跳过系统注入消息提取真实指令 + 活跃指令链保留
        // -----------------------------------------------------------------
        if (!onlyChat)
        {
            Console.WriteLine("【测试 3.10】压缩优先级（活跃任务不被位置裁剪压掉）");
            var sys = new List<ChatMessageContent>
            {
                new(AuthorRole.System, "你是 Agent."),
                new(AuthorRole.User, "通过 demo 里的 UserProfile.vue 生成 4 个模板"),  // 真实指令 L2
                new(AuthorRole.Assistant, "已读取，开始生成。"),
                new(AuthorRole.Assistant, "【历史工具调用】这里发生了 tool call"),       // 历史工具聚合
                new(AuthorRole.User, "（上一轮你没有输出任何内容。请基于当前任务直接给出答复：若需要操作工具就直接调用，否则用文字作答，不要留空。）"), // 空回复催答
                new(AuthorRole.Assistant, "我先读源文件"),
                new(AuthorRole.User, "生成员工档案表.html"),  // 最近真实指令 L7
                new(AuthorRole.Assistant, "已写入 员工档案表.html"),
            };

            // ① ExtractPendingTask：跳过空回复催答，取最近真实指令
            var pend = AgentService.ExtractPendingTask(sys);
            var okPend = pend.Contains("生成员工档案表.html") && !pend.Contains("上一轮你没有输出");
            Console.WriteLine($"  提取最近真实指令: {pend} → {(okPend ? "OK" : "FAIL")}");

            // ①b 精确复现真实会话 bug：压缩区内「真实指令在前、nudge 在后」，
            //    旧逻辑倒序命中 nudge 当任务指令；新逻辑应跳过 nudge 找到真实指令。
            var sysIdx = new List<ChatMessageContent>
            {
                new(AuthorRole.System, "你是 Agent."),
                new(AuthorRole.User, "通过 demo 里的 UserProfile.vue 生成 4 个模板"),       // 真实指令
                new(AuthorRole.Assistant, "已读取，开始生成。"),
                new(AuthorRole.Assistant, "【历史工具调用】死亡循环 write_file check_ph.ps1"), // 工具往返
                new(AuthorRole.User, "（上一轮你没有输出任何内容。请基于当前任务直接给出答复：若需要操作工具就直接调用，否则用文字作答，不要留空。）"), // nudge（最后一条）
            };
            var pendReal = AgentService.ExtractPendingTask(sysIdx);
            var okPendNudge = pendReal.Contains("生成 4 个模板") && !pendReal.Contains("上一轮你没有输出");
            Console.WriteLine($"  nudge在真实指令之后 提取: {(okPendNudge ? "OK" : "FAIL")}");
            Console.WriteLine($"    → ExtractPendingTask = {pendReal}");

            // ② ExtractPendingTask：历史工具聚合消息不能被当成用户指令（它是 assistant role 聚合的）
            //    （这里 sys[1] 是真实指令、sys[2] 是 assistant，已覆盖"过滤注入"）

            // ③ IsInjectedPrompt 纯函数：空回复 / 步数上限 → true；真实指令 → false
            var okInj = AgentService.IsInjectedPrompt("（上一轮你没有输出任何内容。请基于当前任务直接给出答复…）") is true
                && AgentService.IsInjectedPrompt("你已接近本会话允许的最大工具调用次数。请立即基于已有信息给出最终结论，不要调用任何工具。") is true
                && AgentService.IsInjectedPrompt("通过接口返回值 把模板占位符换成 数据") is false;
            Console.WriteLine($"  IsInjectedPrompt 识别: {(okInj ? "OK" : "FAIL")}");

            // ④ FindActiveInstructionIndex：限步内找最近真实指令（模拟真实病理会话 near-cut 场景）
            //    构造：系统 + 2 条真实指令 + 一堆失败重试 tool 往返 + 空回复催答
            var history = new List<ChatMessageContent>
            {
                new(AuthorRole.System, "你是 Agent."),
                new(AuthorRole.User, "通过 demo 里的 UserProfile.vue 生成 4 个模板"), // L2 真实指令 #1（远）
                new(AuthorRole.Assistant, "开始。"),
                new(AuthorRole.User, "生成员工档案表.html"),  // L4 真实指令 #2（近）
                new(AuthorRole.Assistant, "【历史工具调用】read_file UserProfile.vue"), // 工具往返
                new(AuthorRole.Assistant, "【历史工具调用】write_file 员工档案表.html"),
            };
            var cutAtIdx8 = 8; // 模拟裁剪点在索引 8（超出历史无意义，主要验证 limit 行为）
            // 最近真实指令是 L4（index 3），在裁剪点 index 8 往前 12 内 → 应命中 index 3
            var actIdx = AgentService.FindActiveInstructionIndex(history, cutAtIdx8, limit: 12);
            var okActNear = actIdx == 3;
            Console.WriteLine($"  限步内找活跃指令 idx={actIdx}（期望 3）: {(okActNear ? "OK" : "FAIL")}");

            // ⑤ 距离过远（超过 limit）→ 不命中（返回 -1）：病理会话只有一条真实指令在开头
            var farHist = new List<ChatMessageContent>
            {
                new(AuthorRole.System, "你是 Agent."),
                new(AuthorRole.User, "通过 demo 生成 4 个模板"),        // L2 真实指令（在开头）
                new(AuthorRole.Assistant, "开始。"),
                // 中间 20 条死亡循环往返（都是 assistant tool 聚合）
            };
            for (int k = 0; k < 20; k++)
                farHist.Add(new(AuthorRole.Assistant, "【历史工具调用】失败重试 run_command"));
            // 裁剪点：只保留最后 5 条（index = farHist.Count-5=22），往前 12 条范围内没有真实用户指令
            var farCut = farHist.Count - 5;
            var farIdx = AgentService.FindActiveInstructionIndex(farHist, farCut, limit: 12);
            var okActFar = farIdx == -1;
            Console.WriteLine($"  远超 limit 不命中 idx={farIdx}（期望 -1）: {(okActFar ? "OK" : "FAIL")}");

            // ⑥ limit 内没有用户指令（全是注入消息）→ 返回 -1
            var injHist = new List<ChatMessageContent>
            {
                new(AuthorRole.System, "你是 Agent."),
                new(AuthorRole.User, "（上一轮你没有输出任何内容…）"), // 注入催答，非真实
                new(AuthorRole.Assistant, "【历史工具调用】x"),
            };
            var injIdx = AgentService.FindActiveInstructionIndex(injHist, cutBefore: 3, limit: 12);
            var okActInj = injIdx == -1;
            Console.WriteLine($"  仅注入消息不命中 idx={injIdx}（期望 -1）: {(okActInj ? "OK" : "FAIL")}");

            Console.WriteLine($"  【测试 3.10】{(okPend && okPendNudge && okInj && okActNear && okActFar && okActInj ? "全部 OK" : "存在失败项")}\n");
        }

        // -----------------------------------------------------------------
        // 3.11 借鉴 pi.net：读取上限 / 局部编辑 / 压缩切点 / 摘要增量 / 工具契约
        // -----------------------------------------------------------------
        if (!onlyChat)
        {
            Console.WriteLine("【测试 3.11】大文件读取、局部编辑、压缩切点与工具契约");

            var alignRoot = Path.Combine(Path.GetTempPath(), "SKAgent_E2E_PiAlign");
            if (Directory.Exists(alignRoot))
                Directory.Delete(alignRoot, recursive: true);
            Directory.CreateDirectory(alignRoot);
            var fsA = new FileSystemPlugin(alignRoot);

            // ① read_file：offset/limit 分段 + 截断提示（大文件不再一次全塞进上下文）
            var threeHundred = string.Join("\n", Enumerable.Range(1, 300).Select(i => $"第{i}行内容"));
            fsA.WriteFile("big.txt", threeHundred);
            var head = fsA.ReadFile("big.txt", null, 1, 100);
            var okReadHead = head.StartsWith("第1行内容") && head.Contains("显示第 1-100 行，共 300 行") && head.Contains("offset=101");
            var tail = fsA.ReadFile("big.txt", null, 200, 100);
            var okReadTail = tail.StartsWith("第200行内容") && tail.Contains("共 300 行");
            var whole = fsA.ReadFile("big.txt");
            var okReadWhole = whole == threeHundred;
            Console.WriteLine($"  read_file offset/limit: 头部={okReadHead} 尾部={okReadTail} 小文件原样={okReadWhole}");

            // 字节上限：2500 行 × 100 汉字 ≈ 750KB → 默认读取必须截断并给出续读提示
            var hugeLines = string.Join("\n", Enumerable.Repeat(new string('贝', 100), 2500));
            fsA.WriteFile("huge.txt", hugeLines);
            var huge = fsA.ReadFile("huge.txt");
            var okReadHuge = huge.Contains("已截断") && huge.Contains("共 2500 行") && huge.Contains("offset=");
            Console.WriteLine($"  read_file 字节上限截断: {(okReadHuge ? "OK" : "FAIL")}");

            // ② edit_file：唯一匹配批量替换；找不到/不唯一/重叠 → 整批拒绝且文件不动
            fsA.WriteFile("tpl.html", "<div>{{姓名}}</div>\n<div>{{部门}}</div>");
            var okEdit = fsA.EditFile("tpl.html", new List<FileSystemPlugin.EditOperation>
            {
                new() { OldText = "{{姓名}}", NewText = "{{员工姓名}}" },
                new() { OldText = "{{部门}}", NewText = "{{所属部门}}" },
            });
            var afterTpl = fsA.ReadFile("tpl.html");
            var okEditApply = okEdit.Contains("2 处替换")
                && afterTpl.Contains("{{员工姓名}}") && afterTpl.Contains("{{所属部门}}") && !afterTpl.Contains("{{姓名}}");

            var miss = fsA.EditFile("tpl.html", new List<FileSystemPlugin.EditOperation>
            {
                new() { OldText = "不存在的原文片段", NewText = "x" },
            });
            // 文件是否没被改动要看磁盘：read_file 现在对「同区间重复读」只回「内容未变」，不再重复返回正文
            // 锚点既没命中、文件里也没有任何一行与它相近 → 必须走「先用 grep 定位或 read_file 重读目标区域」的回退指引
            var okEditMiss = miss.Contains("未找到原文片段")
                && miss.Contains("先用 grep 定位或 read_file 重读目标区域")
                && !miss.Contains("文件里有相近内容")
                && File.ReadAllText(Path.Combine(alignRoot, "tpl.html")) == afterTpl;

            // 相近内容：整段不匹配，但其中一行在文件里逐字存在 → 必须点名该行号并让模型去核对原文
            // （FindNearMatches 是 private，只能通过 EditFile 的返回文案做端到端覆盖）
            const string nearBody = "alpha\npublic int RecycleCustomerPool()\nbeta";
            fsA.WriteFile("near.txt", nearBody);
            var near = fsA.EditFile("near.txt", new List<FileSystemPlugin.EditOperation>
            {
                new() { OldText = "public int RecycleCustomerPool()\ngamma", NewText = "x" },
            });
            var okEditNear = near.Contains("未找到原文片段")
                && near.Contains("文件里有相近内容")
                && near.Contains("第 2 行")
                && near.Contains("RecycleCustomerPool")
                && near.Contains("用 read_file 把 offset 设在那几行附近")
                && near.Contains("不要原样重试")
                && File.ReadAllText(Path.Combine(alignRoot, "near.txt")) == nearBody;

            fsA.WriteFile("dup.txt", "AAA\nAAA");
            var dup = fsA.EditFile("dup.txt", new List<FileSystemPlugin.EditOperation>
            {
                new() { OldText = "AAA", NewText = "BBB" },
            });
            // 不唯一时要指出每一处命中的行号（模型据此看出是哪儿重复了，而不是继续猜上下文）
            var okEditDup = dup.Contains("不唯一") && dup.Contains("第 1、2 行")
                && fsA.ReadFile("dup.txt") == "AAA\nAAA";

            var overlap = fsA.EditFile("tpl.html", new List<FileSystemPlugin.EditOperation>
            {
                new() { OldText = "{{员工姓名}}</div>\n<div>{{所属部门}}", NewText = "x" },
                new() { OldText = "{{所属部门}}", NewText = "y" },
            });
            var okEditOverlap = overlap.Contains("重叠")
                && File.ReadAllText(Path.Combine(alignRoot, "tpl.html")) == afterTpl;
            Console.WriteLine($"  edit_file: 应用={okEditApply} 未找到={okEditMiss} 相近内容={okEditNear} 不唯一={okEditDup} 重叠={okEditOverlap}");

            // ③ 压缩切点：不能把工具结果切到保留侧开头（工具调用必须与其结果同侧）
            static ChatMessageContent ToolCallMsg(string id, string fn, string path)
            {
                var msg = new ChatMessageContent(AuthorRole.Assistant, string.Empty);
                // SK 的构造签名：FunctionCallContent(functionName, pluginName, id, arguments)
                msg.Items.Add(new FunctionCallContent(fn, "FileSystemPlugin", id, new ToolArguments { ["path"] = path }));
                return msg;
            }

            var cutHist = new List<ChatMessageContent>
            {
                new(AuthorRole.System, "系统"),
                new(AuthorRole.User, "生成模板"),
                ToolCallMsg("c1", "write_file", "a.html"),
                new FunctionResultContent(
                    new FunctionCallContent("write_file", "FileSystemPlugin", "c1", new ToolArguments()),
                    "已写入 a.html").ToChatMessage(),
                new ChatMessageContent(AuthorRole.Assistant, "完成"),
            };
            var safeAtToolResult = AgentService.AdjustCutToSafePoint(cutHist, 3); // 指向工具结果 → 前移到调用
            var keepAtAssistant = AgentService.AdjustCutToSafePoint(cutHist, 4);  // 安全点不动
            var okCut = safeAtToolResult == 2 && keepAtAssistant == 4;
            Console.WriteLine($"  AdjustCutToSafePoint: 工具结果处={safeAtToolResult}（期望2） 安全处={keepAtAssistant}（期望4）");

            // ④ 文件清单：读/改分离 + 摘要往返继承
            var ops = AgentService.CollectFileOps(new List<ChatMessageContent>
            {
                ToolCallMsg("r1", "read_file", "demo/UserProfile.vue"),
                ToolCallMsg("e1", "edit_file", "out/员工档案表.html"),
                ToolCallMsg("w1", "write_file", "out/劳动合同.html"),
                ToolCallMsg("r2", "read_file", "out/员工档案表.html"), // 读过又改过 → 只算已修改
            });
            var okOps = ops.Read.SetEquals(["demo/UserProfile.vue"])
                && ops.Modified.SetEquals(["out/员工档案表.html", "out/劳动合同.html"]);

            var withLists = "## 【用户目标】\n生成模板" +
                            AgentService.FormatFileLists(new HashSet<string> { "a.html" }, new HashSet<string> { "b.html" });
            var inheritedRead = new HashSet<string>();
            var inheritedModified = new HashSet<string>();
            AgentService.MergeFileListsFromSummary(withLists, inheritedRead, inheritedModified);
            var okFileLists = okOps && withLists.Contains("<read-files>") && withLists.Contains("<modified-files>")
                && inheritedRead.SetEquals(["a.html"]) && inheritedModified.SetEquals(["b.html"]);
            Console.WriteLine($"  CollectFileOps/摘要文件清单: {okFileLists}");

            // ⑤ 上轮摘要提取（多轮压缩时作为 previous-summary 增量更新）
            var withSummary = new List<ChatMessageContent>
            {
                new(AuthorRole.System, "系统提示"),
                new(AuthorRole.System, "【早期会话摘要】（此前对话的压缩摘要，已代替完整历史。若当前任务与此前无关可忽略）\n## 【用户目标】\n生成 4 个模板"),
                new(AuthorRole.User, "继续"),
            };
            var prevSummary = AgentService.ExtractPreviousSummary(withSummary);
            var okPrev = prevSummary is not null && prevSummary.StartsWith("## 【用户目标】") && !prevSummary.Contains("此前对话的压缩摘要");
            var okNoPrev = AgentService.ExtractPreviousSummary([new ChatMessageContent(AuthorRole.System, "系统提示")]) is null;
            Console.WriteLine($"  ExtractPreviousSummary: 提取={okPrev} 无摘要={okNoPrev}");

            // ⑥ 摘要序列化：角色前缀 + 工具结果截断到 2000 字符
            var longResult = new FunctionResultContent(
                new FunctionCallContent("read_file", "FileSystemPlugin", "c9", new ToolArguments()),
                new string('x', 3000)).ToChatMessage();
            var renderedResult = AgentService.RenderMessage(longResult);
            var renderedCall = AgentService.RenderMessage(ToolCallMsg("c9", "read_file", "a.txt"));
            var renderedUser = AgentService.RenderMessage(new ChatMessageContent(AuthorRole.User, "任务"));
            var okRender = renderedResult.StartsWith("[工具结果]: ")
                && renderedResult.Length < 3000 && renderedResult.Contains("截断")
                && renderedCall.StartsWith("[助手工具调用]: read_file(path=a.txt)")
                && renderedUser == "[用户]: 任务";
            Console.WriteLine($"  RenderMessage 序列化: {(okRender ? "OK" : "FAIL")}");
            if (!okRender)
            {
                Console.WriteLine($"    结果({renderedResult.Length}): {renderedResult[..Math.Min(60, renderedResult.Length)]}");
                Console.WriteLine($"    调用: {renderedCall}");
                Console.WriteLine($"    用户: [{renderedUser}]");
            }

            // ⑦ 系统提示分节 diff：只报告变化/新增的节
            var secBefore = new List<AgentService.SystemPromptSection>
            {
                new("核心提示", "A"),
                new("当前项目技能清单", "B"),
            };
            var secAfter = new List<AgentService.SystemPromptSection>
            {
                new("核心提示", "A"),
                new("当前项目技能清单", "B2"),
                new("工具契约（用错过会出问题，务必遵守）", "C"),
            };
            var sectionDiff = AgentService.DiffSystemPromptSections(secBefore, secAfter);
            var okSectionDiff = sectionDiff.Count == 2
                && sectionDiff.Contains("当前项目技能清单")
                && sectionDiff.Contains("工具契约（用错过会出问题，务必遵守）")
                && AgentService.DiffSystemPromptSections(null, secAfter).Count == 0;
            Console.WriteLine($"  DiffSystemPromptSections: {string.Join("、", sectionDiff)} → {(okSectionDiff ? "OK" : "FAIL")}");

            // ⑧ 工具契约：只输出当前实际注册的工具
            var contracts = ToolPromptCatalog.BuildSection(["read_file", "edit_file"]);
            var okContracts = contracts.Contains("read_file") && contracts.Contains("edit_file")
                && !contracts.Contains("invoke_subagent") && !contracts.Contains("note_knowledge");
            Console.WriteLine($"  ToolPromptCatalog 按注册工具过滤: {(okContracts ? "OK" : "FAIL")}");

            // ⑨ 命令输出上限：超限截断 + 完整输出落盘（可用 read_file 续读）
            var spillDir = Path.Combine(alignRoot, "spill");
            var bigBody = "退出码: 0\n" + new string('x', 60000);
            var limited = CommandPlugin.LimitOutput("echo", bigBody, spillDir);
            string[] spillFiles = Directory.Exists(spillDir) ? Directory.GetFiles(spillDir) : [];
            var spilledText = spillFiles.Length == 1 ? File.ReadAllText(spillFiles[0]) : "";
            var okLimit = limited.Length < bigBody.Length
                && limited.Contains("输出已截断")
                && limited.Contains(spillFiles.Length == 1 ? spillFiles[0] : "<无>")
                && spilledText.Contains(bigBody);
            var okLimitShort = CommandPlugin.LimitOutput("echo", "短输出", spillDir) == "短输出";
            Console.WriteLine($"  run_command 输出上限: 截断={okLimit} 短输出原样={okLimitShort}");

            // ⑩ StripFileLists：文件清单由程序维护，喂回上一版摘要前必须剥掉，否则多轮压缩会越叠越多
            var twiceSummary = "## 【用户目标】\n生成模板" +
                AgentService.FormatFileLists(new HashSet<string> { "a.html" }, new HashSet<string> { "b.html" });
            var strippedSummary = AgentService.StripFileLists(twiceSummary);
            var okStrip = !strippedSummary.Contains("<read-files>")
                && !strippedSummary.Contains("<modified-files>")
                && strippedSummary.Contains("生成模板")
                && AgentService.StripFileLists("## 【用户目标】\n生成模板") == "## 【用户目标】\n生成模板";
            Console.WriteLine($"  StripFileLists 剥离文件清单: {(okStrip ? "OK" : "FAIL")}");

            // ⑪ meta 摘要往返：/resume 还原后的标记必须与 ExtractPreviousSummary 约定一致，
            //    否则续聊后取不到上一版摘要 → 增量更新静默退化为整体重写
            const string metaLine = """{"role":"meta","summary":"## 【用户目标】\n生成 4 个模板"}""";
            var rebuiltChat = AgentService.RebuildChatHistory([metaLine]);
            var rebuiltSummary = AgentService.ExtractPreviousSummary(rebuiltChat);
            var okMeta = rebuiltChat.Count == 1
                && rebuiltChat[0].Role == AuthorRole.System
                && rebuiltSummary is not null
                && rebuiltSummary.StartsWith("## 【用户目标】", StringComparison.Ordinal);
            Console.WriteLine($"  meta 摘要续聊往返: {(okMeta ? "OK" : "FAIL")}");

            // ⑫ 编码保持：覆盖/追加已有文件时沿用原编码（GBK 不转码、UTF-16 的 BOM 与字节序不破坏）
            var fsB = new FileSystemPlugin(alignRoot, approveChanges: false);
            var gbk = Encoding.GetEncoding("GBK");
            File.WriteAllText(Path.Combine(alignRoot, "gbk.txt"), "旧内容", gbk);
            fsB.WriteFile("gbk.txt", "新内容");
            var gbkBytes = File.ReadAllBytes(Path.Combine(alignRoot, "gbk.txt"));
            var okGbk = gbkBytes.AsSpan().SequenceEqual(gbk.GetBytes("新内容"));

            File.WriteAllText(Path.Combine(alignRoot, "utf16.txt"), "开头", Encoding.Unicode);
            fsB.AppendFile("utf16.txt", "尾巴");
            var u16Bytes = File.ReadAllBytes(Path.Combine(alignRoot, "utf16.txt"));
            var u16Text = Encoding.Unicode.GetString(u16Bytes);
            var okUtf16 = u16Bytes.Length >= 4 && u16Bytes[0] == 0xFF && u16Bytes[1] == 0xFE
                && u16Text.LastIndexOf('\uFEFF') == 0   // 追加处不能再插一个 BOM
                && u16Text.Contains("开头") && u16Text.Contains("尾巴");
            Console.WriteLine($"  编码保持: GBK覆盖={okGbk} UTF-16追加={okUtf16}");

            // ⑬ edit_file 换行容错：read_file 截断时归一化成 \n，模型据此写 oldText 也能匹配 CRLF 文件
            File.WriteAllText(Path.Combine(alignRoot, "crlf.txt"), "第一行\r\n第二行\r\n第三行");
            var crlfEdit = fsB.EditFile("crlf.txt", new List<FileSystemPlugin.EditOperation>
            {
                new() { OldText = "第一行\n第二行", NewText = "甲\n乙" },
            });
            var crlfAfter = File.ReadAllText(Path.Combine(alignRoot, "crlf.txt"));
            var okCrlf = crlfEdit.Contains("1 处替换") && crlfAfter == "甲\r\n乙\r\n第三行";
            Console.WriteLine($"  edit_file 换行容错(LF→CRLF): {(okCrlf ? "OK" : "FAIL")}");

            // ⑭ 压缩进度行：开始行必须说清楚「正在压缩多少条 / 保留多少条」，
            //    否则摘要请求跑几分钟期间用户看不到任何动作（末尾留空格，动态计时不会与括号粘连）
            var compactPrefix = AgentService.CompactProgressText(12, 30);
            var okCompactPrefix = compactPrefix.Contains("压缩上下文")
                && compactPrefix.Contains("12 条早期消息")
                && compactPrefix.Contains("保留最近 30 条")
                && compactPrefix.EndsWith(' ');
            Console.WriteLine($"  压缩进度行文本: {(okCompactPrefix ? "OK" : "FAIL")}");

            Directory.Delete(alignRoot, recursive: true);
            var okAlign = okReadHead && okReadTail && okReadWhole && okReadHuge
                && okEditApply && okEditMiss && okEditNear && okEditDup && okEditOverlap
                && okCut && okFileLists && okPrev && okNoPrev && okRender
                && okSectionDiff && okContracts && okLimit && okLimitShort
                && okStrip && okMeta && okGbk && okUtf16 && okCrlf && okCompactPrefix;
            Console.WriteLine($"  【测试 3.11】{(okAlign ? "全部 OK" : "存在失败项")}\n");
        }

        // -----------------------------------------------------------------
        // 3.12 检索能力：grep / glob（定位代码不再靠逐个 read_file）
        // -----------------------------------------------------------------
        if (!onlyChat)
        {
            Console.WriteLine("【测试 3.12】grep / glob 检索");

            var searchRoot = Path.Combine(Path.GetTempPath(), "SKAgent_E2E_Search");
            if (Directory.Exists(searchRoot))
                Directory.Delete(searchRoot, recursive: true);
            Directory.CreateDirectory(Path.Combine(searchRoot, "src", "deep"));
            Directory.CreateDirectory(Path.Combine(searchRoot, "bin"));
            Directory.CreateDirectory(Path.Combine(searchRoot, "node_modules"));
            File.WriteAllText(Path.Combine(searchRoot, "src", "A.cs"), "class Foo { }\n// FooHandler");
            File.WriteAllText(Path.Combine(searchRoot, "src", "B.cs"), "class Bar { }");
            File.WriteAllText(Path.Combine(searchRoot, "src", "deep", "C.cs"), "class FooDeep { }");
            File.WriteAllText(Path.Combine(searchRoot, "bin", "Noise.cs"), "class FooInBin { }");
            File.WriteAllText(Path.Combine(searchRoot, "node_modules", "x.js"), "Foo from deps");
            File.WriteAllBytes(Path.Combine(searchRoot, "blob.bin"), [.. Encoding.UTF8.GetBytes("Foo"), 0, 1, 2]);

            var fsS = new FileSystemPlugin(searchRoot, approveChanges: false);

            // ① grep：命中源码、跳过 bin/node_modules/二进制
            var g1 = fsS.Grep("Foo");
            var okGrepBasic = g1.Contains("src/A.cs:1:") && g1.Contains("src/A.cs:2:")
                && g1.Contains("src/deep/C.cs:1:")
                && !g1.Contains("bin/") && !g1.Contains("node_modules") && !g1.Contains("blob.bin");
            // ② glob 过滤：只搜 .cs
            var g2 = fsS.Grep("Foo", glob: "*.cs");
            var okGrepGlob = g2.Contains("src/A.cs") && g2.Contains("src/deep/C.cs");
            // ③ 大小写敏感
            var g3 = fsS.Grep("foo", ignoreCase: false);
            var okGrepCase = g3.StartsWith("未找到匹配");
            // ④ 无命中
            var g4 = fsS.Grep("绝不存在的内容XYZ");
            var okGrepMiss = g4.StartsWith("未找到匹配") && g4.Contains("已搜索");
            // ⑤ 非法正则
            var okGrepBad = fsS.Grep("[").StartsWith("正则无效");
            Console.WriteLine($"  grep: 基本={okGrepBasic} glob过滤={okGrepGlob} 大小写={okGrepCase} 无命中={okGrepMiss} 非法正则={okGrepBad}");
            if (!okGrepBasic)
                Console.WriteLine($"    实际输出: {g1.ReplaceLineEndings(" | ")}");

            // ⑥ glob：** 跨层 + 跳过产物目录
            var gl1 = fsS.Glob("**/*.cs");
            var okGlobDeep = gl1.Contains("src/A.cs") && gl1.Contains("src/deep/C.cs")
                && !gl1.Contains("bin/") && !gl1.Contains("node_modules");
            // ⑦ glob：单层模式
            var gl2 = fsS.Glob("src/*.cs");
            var okGlobSingle = gl2.Contains("src/A.cs") && gl2.Contains("src/B.cs") && !gl2.Contains("src/deep/C.cs");
            // ⑧ glob：无 / 时只匹配文件名
            var okGlobName = FileSystemPlugin.GlobMatch("*.cs", "src/deep/C.cs")
                && !FileSystemPlugin.GlobMatch("src/*.cs", "src/deep/C.cs")
                && FileSystemPlugin.GlobMatch("**/*.cs", "C.cs")
                && FileSystemPlugin.GlobMatch("**.cs", "src/deep/C.cs");
            Console.WriteLine($"  glob: **跨层={okGlobDeep} 单层={okGlobSingle} 模式匹配={okGlobName}");
            if (!okGlobDeep)
                Console.WriteLine($"    实际输出: {gl1.ReplaceLineEndings(" | ")}");

            // ⑨ 结果上限截断
            var glCap = fsS.Glob("**/*.cs", maxResults: 1);
            var okGlobCap = glCap.Contains("\"truncated\": true") || glCap.Contains("\"truncated\":true");
            Console.WriteLine($"  glob 结果上限: {(okGlobCap ? "OK" : "FAIL")}");

            Directory.Delete(searchRoot, recursive: true);
            var okSearch = okGrepBasic && okGrepGlob && okGrepCase && okGrepMiss && okGrepBad
                && okGlobDeep && okGlobSingle && okGlobName && okGlobCap;
            Console.WriteLine($"  【测试 3.12】{(okSearch ? "全部 OK" : "存在失败项")}\n");
        }

        // -----------------------------------------------------------------
        // 3.13 项目约定注入：CLAUDE.md / AGENTS.md（向上回溯 + GBK + 长度上限）
        // -----------------------------------------------------------------
        if (!onlyChat)
        {
            Console.WriteLine("【测试 3.13】项目约定注入");

            var memRoot = Path.Combine(Path.GetTempPath(), "SKAgent_E2E_Memory");
            if (Directory.Exists(memRoot))
                Directory.Delete(memRoot, recursive: true);
            var memProj = Path.Combine(memRoot, "proj");
            Directory.CreateDirectory(memProj);

            File.WriteAllText(Path.Combine(memProj, "CLAUDE.md"), "规则：修改已有文件优先 edit_file");
            // 上级目录的 AGENTS.md 也要被带出来，且用 GBK 编码验证解码
            File.WriteAllText(Path.Combine(memRoot, "AGENTS.md"), "规则：提交前先构建并跑测试", Encoding.GetEncoding("GBK"));

            var (memText, memSummary, memStamp) = AgentService.ReadProjectConventions(memProj, 4000);
            var okMemBoth = memText.Contains("规则：修改已有文件优先 edit_file")
                && memText.Contains("规则：提交前先构建并跑测试")   // GBK 正确解码
                && memSummary.Contains("CLAUDE.md") && memSummary.Contains("AGENTS.md")
                && memText.IndexOf("CLAUDE.md", StringComparison.Ordinal)
                    < memText.IndexOf("AGENTS.md", StringComparison.Ordinal) // 近的目录优先
                && memStamp.Length > 0;
            Console.WriteLine($"  项目约定 向上回溯/GBK: {(okMemBoth ? "OK" : "FAIL")}");
            if (!okMemBoth)
                Console.WriteLine($"    摘要: {memSummary}\n    正文: {memText.ReplaceLineEndings(" | ")}");

            // 无约定文件 → 全空
            var emptyRoot = Path.Combine(memRoot, "empty");
            Directory.CreateDirectory(emptyRoot);
            // 只看本层（maxAncestors:0）：上级 memRoot 有 AGENTS.md，回溯模式会（正确地）带出来
            var (eText, eSummary, eStamp) = AgentService.ReadProjectConventions(emptyRoot, 4000, maxAncestors: 0);
            var okMemEmpty = eText.Length == 0 && eSummary.Length == 0 && eStamp.Length == 0;

            // 目录不存在 → 不抛异常，返回空
            var (nText, _, nStamp) = AgentService.ReadProjectConventions(Path.Combine(memRoot, "不存在"), 4000, maxAncestors: 0);
            var okMemMissing = nText.Length == 0 && nStamp.Length == 0;

            // 长度上限 → 截断并给出提示
            var bigRoot = Path.Combine(memRoot, "big");
            Directory.CreateDirectory(bigRoot);
            File.WriteAllText(Path.Combine(bigRoot, "CLAUDE.md"), new string('规', 2000));
            var (bText, _, _) = AgentService.ReadProjectConventions(bigRoot, 600);
            var okMemCap = bText.Contains("已截断") && bText.Length < 900;
            Console.WriteLine($"  项目约定: 无文件={okMemEmpty} 目录不存在={okMemMissing} 长度上限={okMemCap}");

            Directory.Delete(memRoot, recursive: true);
            var okMem = okMemBoth && okMemEmpty && okMemMissing && okMemCap;
            Console.WriteLine($"  【测试 3.13】{(okMem ? "全部 OK" : "存在失败项")}\n");

            Console.WriteLine("【测试 3.14】上下文用量与手动压缩入口");
            // 用量格式（数字用不变文化，千分位一定是逗号；百分比保留一位小数）
            var u1 = new AgentService.ContextUsage(Used: 12345, Limit: 60000, Messages: 7);
            var s1 = AgentService.FormatContextUsage(u1);
            var okUsageFmt = s1.Contains("12,345") && s1.Contains("60,000") && s1.Contains("20.6%")
                && s1.Contains("历史 7 条");
            var s0 = AgentService.FormatContextUsage(new AgentService.ContextUsage(500, 0, 2));
            var okUsageNoLimit = s0.Contains("500") && s0.Contains("未设阈值") && !s0.Contains("/");
            var okUsagePct = Math.Abs(u1.Percent - 20.575) < 0.001
                && new AgentService.ContextUsage(1, 0, 0).Percent == 0;
            Console.WriteLine($"  用量格式: {(okUsageFmt ? "OK" : "FAIL")}  {s1}");
            Console.WriteLine($"  未设阈值/百分比: {(okUsageNoLimit && okUsagePct ? "OK" : "FAIL")}");

            var okUsage = okUsageFmt && okUsageNoLimit && okUsagePct;
            Console.WriteLine($"  【测试 3.14】{(okUsage ? "全部 OK" : "存在失败项")}\n");

            Console.WriteLine("【测试 3.15】任务清单（todo_write / todo_read）");
            static bool TodoParseThrows(string raw)
            {
                try { TodoPlugin.Parse(raw); return false; }
                catch (FormatException) { return true; }
            }

            // JSON 格式 + 中文/别名状态归一化
            var todosJson = """[{"content":"读源模板","status":"completed"},{"content":"生成模板","status":"进行中"},{"content":"自检占位符"}]""";
            var parsedTodos = TodoPlugin.Parse(todosJson);
            var okTodoJson = parsedTodos.Count == 3
                && parsedTodos[0] is { Content: "读源模板", Status: "completed" }
                && parsedTodos[1].Status == "in_progress"
                && parsedTodos[2].Status == "pending";
            Console.WriteLine($"  JSON 解析/状态归一化: {(okTodoJson ? "OK" : "FAIL")}");

            // 每行简写（含列表符号）
            var parsedLines = TodoPlugin.Parse("- [x] 甲\n- [~] 乙\n2. 丙");
            var okTodoLines = parsedLines.Count == 3
                && parsedLines[0].Status == "completed" && parsedLines[0].Content == "甲"
                && parsedLines[1].Status == "in_progress" && parsedLines[1].Content == "乙"
                && parsedLines[2].Status == "pending" && parsedLines[2].Content == "丙";
            Console.WriteLine($"  每行简写/列表符号: {(okTodoLines ? "OK" : "FAIL")}");

            // 无列表符号的勾选行（实测模型常用）："[x] 甲" 以 '[' 开头，不能一律当 JSON。
            // 它们必须回落到逐行解析，且「勾选 + 序号」要把序号一起剥掉。
            var parsedBare = TodoPlugin.Parse("[x] 甲\n[ ] 乙\n[~] 丙");
            var okTodoBare = parsedBare.Count == 3
                && parsedBare[0].Status == "completed" && parsedBare[0].Content == "甲"
                && parsedBare[1].Status == "pending" && parsedBare[1].Content == "乙"
                && parsedBare[2].Status == "in_progress" && parsedBare[2].Content == "丙";
            Console.WriteLine($"  无符号勾选行: {(okTodoBare ? "OK" : "FAIL")}");

            var parsedBareNum = TodoPlugin.Parse("[x] 1. 甲\n[ ] 2. 乙");
            var okTodoBareNum = parsedBareNum.Count == 2
                && parsedBareNum[0].Content == "甲" && parsedBareNum[0].Status == "completed"
                && parsedBareNum[1].Content == "乙" && parsedBareNum[1].Status == "pending";
            Console.WriteLine($"  勾选+序号不重复编号: {(okTodoBareNum ? "OK" : "FAIL")}");

            // 非法输入：坏 JSON / 元素不是对象 / 缺 content
            var okTodoErr = TodoParseThrows("[{oops") && TodoParseThrows("[1,2]") && TodoParseThrows("""[{"status":"pending"}]""");
            Console.WriteLine($"  非法输入报错: {(okTodoErr ? "OK" : "FAIL")}");

            // 上限截断
            var manyTodos = "[" + string.Join(",", Enumerable.Range(0, 80).Select(i => $$"""{"content":"项{{i}}"}""")) + "]";
            var okTodoCap = TodoPlugin.Parse(manyTodos).Count == TodoPlugin.MaxItems;
            Console.WriteLine($"  上限 {TodoPlugin.MaxItems} 项: {(okTodoCap ? "OK" : "FAIL")}");

            // 写入 → 渲染/读回 → 整表覆盖 → 清空
            var todo = new TodoPlugin();
            var w1 = todo.TodoWrite(todosJson);
            var r1 = todo.TodoRead();
            var w2 = todo.TodoWrite("- [x] 唯一一项");
            var w3 = todo.TodoWrite("");
            var okTodoRound = w1.Contains("共 3 项") && w1.Contains("已完成 1 项") && w1.Contains("生成模板")
                && r1.Contains("[>] 生成模板") && r1.Contains("自检占位符")
                && todo.Items.Count == 0 && w2.Contains("共 1 项") && w3.Contains("已清空");
            Console.WriteLine($"  写入/读回/覆盖/清空: {(okTodoRound ? "OK" : "FAIL")}");

            var okTodo = okTodoJson && okTodoLines && okTodoBare && okTodoBareNum && okTodoErr && okTodoCap && okTodoRound;
            Console.WriteLine($"  【测试 3.15】{(okTodo ? "全部 OK" : "存在失败项")}\n");

            Console.WriteLine("【测试 3.16】Git 只读查询（git_status / git_diff / git_log / git_show）");
            static (int Code, string Text) RunGitForTest(string dir, params string[] args)
            {
                var psi = new ProcessStartInfo("git")
                {
                    WorkingDirectory = dir,
                    RedirectStandardOutput = true,
                    RedirectStandardError = true,
                    UseShellExecute = false,
                    CreateNoWindow = true,
                };
                foreach (var a in args) psi.ArgumentList.Add(a);
                using var p = Process.Start(psi)!;
                var o = p.StandardOutput.ReadToEnd();
                var e = p.StandardError.ReadToEnd();
                p.WaitForExit();
                return (p.ExitCode, (o + e).Trim());
            }

            // .git 里的对象/包文件带只读属性，Windows 上直接 Delete(recursive) 会抛 UnauthorizedAccessException，
            // 先清只读属性再删；失败也不影响测试本身。
            static void ForceDeleteDir(string dir)
            {
                if (!Directory.Exists(dir)) return;
                try
                {
                    foreach (var f in Directory.GetFiles(dir, "*", SearchOption.AllDirectories))
                    { try { File.SetAttributes(f, FileAttributes.Normal); } catch { } }
                    foreach (var d in Directory.GetDirectories(dir, "*", SearchOption.AllDirectories))
                    { try { File.SetAttributes(d, FileAttributes.Normal); } catch { } }
                    Directory.Delete(dir, recursive: true);
                }
                catch { }
            }

            var gitTempDir = Path.Combine(root, ".agent-tmp");
            Directory.CreateDirectory(gitTempDir);
            var gitRoot = Path.Combine(gitTempDir, "gitrepo");
            ForceDeleteDir(gitRoot);
            Directory.CreateDirectory(gitRoot);

            if (RunGitForTest(gitRoot, "--version").Code != 0)
            {
                Console.WriteLine("  未安装 git → 跳过（不影响其它测试）");
                Console.WriteLine("  【测试 3.16】全部 OK（跳过）\n");
            }
            else
            {
                RunGitForTest(gitRoot, "init", "-q");
                RunGitForTest(gitRoot, "config", "user.email", "e2e@example.com");
                RunGitForTest(gitRoot, "config", "user.name", "E2E");
                File.WriteAllText(Path.Combine(gitRoot, "a.txt"), "第一行");
                RunGitForTest(gitRoot, "add", "a.txt");
                var gitCommit = RunGitForTest(gitRoot, "commit", "-q", "-m", "初始提交");
                File.WriteAllText(Path.Combine(gitRoot, "a.txt"), "第一行\n第二行");
                File.WriteAllText(Path.Combine(gitRoot, "b.txt"), "未跟踪");

                var git = new GitPlugin(gitRoot);
                var st = await git.GitStatus();
                var df = await git.GitDiff();
                var dfOne = await git.GitDiff("a.txt");
                var lg = await git.GitLog(5);
                var sh = await git.GitShow("HEAD");

                var okGitStatus = gitCommit.Code == 0 && st.Contains("a.txt") && st.Contains("b.txt");
                var okGitDiff = df.Contains("+第二行") && dfOne.Contains("+第二行") && !dfOne.Contains("b.txt");
                var okGitLog = lg.Contains("初始提交") && lg.Split('\n').Length <= 5;
                var okGitShow = sh.Contains("初始提交") && sh.Contains("+第一行");
                Console.WriteLine($"  status/diff/log/show: {okGitStatus && okGitDiff && okGitLog && okGitShow}");

                // 非仓库目录：友好提示而不是抛异常/刷 stacktrace。
                // 目录必须落在项目仓库之外——项目根已 git init（版本基线），本仓库内的任何子目录
                // 都会被 git 认作「在仓库里」，`git status` 正常返回，测不出「不是 Git 仓库」这条路径。
                var notRepo = Path.Combine(Path.GetTempPath(), "skagent-norepo-" + Guid.NewGuid().ToString("N"));
                Directory.CreateDirectory(notRepo);
                var nr = await new GitPlugin(notRepo).GitStatus();
                var okGitNotRepo = nr.Contains("不是 Git 仓库") && !Directory.Exists(Path.Combine(notRepo, ".git"));
                ForceDeleteDir(notRepo);

                // 防选项注入：ref 以 '-' 开头直接拒绝，且不会产生文件
                var badRef = await git.GitShow("--output=evil.txt");
                var okGitGuard = badRef.Contains("不能以 '-' 开头")
                    && !File.Exists(Path.Combine(gitRoot, "evil.txt"))
                    && GitPlugin.IsSafeRef("HEAD~1", out _)
                    && !GitPlugin.IsSafeRef("--amend", out _)
                    && !GitPlugin.IsSafePathSpec("a\nb", out _);
                Console.WriteLine($"  非仓库提示/防注入: {okGitNotRepo && okGitGuard}");

                // 输出限长
                var longText = new string('x', GitPlugin.MaxOutputChars + 100);
                var okGitLimit = GitPlugin.LimitOutput(longText).Contains("输出已截断")
                    && GitPlugin.LimitOutput("short") == "short";
                Console.WriteLine($"  输出限长: {(okGitLimit ? "OK" : "FAIL")}");

                var okGit = okGitStatus && okGitDiff && okGitLog && okGitShow && okGitNotRepo && okGitGuard && okGitLimit;
                Console.WriteLine($"  【测试 3.16】{(okGit ? "全部 OK" : "存在失败项")}\n");

                ForceDeleteDir(gitRoot);
                ForceDeleteDir(notRepo);
            }

            Console.WriteLine("【测试 3.17】自定义斜杠命令（Commands/*.md）");
            // 解析：frontmatter 的 name/description 覆盖文件名；无 frontmatter 用文件名
            var withFm = CustomCommandStore.Parse("x/ignored.md",
                "---\nname: review\ndescription: 评审改动\n---\n请评审：$ARGUMENTS\n");
            var noFm = CustomCommandStore.Parse("x/explain.md", "解释一下 $1\n");
            var okCmdParse = withFm is { Name: "review", Description: "评审改动" }
                && withFm.Body.StartsWith("请评审", StringComparison.Ordinal)
                && withFm.Body.TrimEnd() == "请评审：$ARGUMENTS"
                && noFm is { Name: "explain", Description: "" };
            // 非法：名字带空格 / 正文为空
            var okCmdParseBad = CustomCommandStore.Parse("bad name.md", "正文") is null
                && CustomCommandStore.Parse("ok.md", "   ") is null
                && CustomCommandStore.Parse("ok.md", "---\nname: 有 空格\n---\n正文") is null;
            Console.WriteLine($"  解析/非法输入: {(okCmdParse && okCmdParseBad ? "OK" : "FAIL")}");

            // 占位符替换：$ARGUMENTS 全量、$1..$9 位置参数、引号包裹、无占位符追加
            var body = withFm!.Body;
            var okCmdExpandAll = CustomCommandStore.Expand(body, "src/a.cs src/b.cs")
                == "请评审：src/a.cs src/b.cs";
            var okCmdExpandPos = CustomCommandStore.Expand("改 $2 而不是 $1，$3 为空",
                    "\"a b\" c") == "改 c 而不是 a b， 为空";
            var okCmdExpandAppend = CustomCommandStore.Expand("看下这个文件", "src/a.cs")
                    == "看下这个文件\n\nsrc/a.cs"
                && CustomCommandStore.Expand("看下这个文件", "") == "看下这个文件";
            // $5 是越界的位置占位符（替换为空，且视为已用占位符不再追加参数）；$xyz 不是占位符，原样保留
            var okCmdExpandDollar = CustomCommandStore.Expand("价格 $5 与 $xyz", "参数")
                    == "价格  与 $xyz"
                && CustomCommandStore.Expand("价格 $xyz", "参数") == "价格 $xyz\n\n参数";
            Console.WriteLine($"  $ARGUMENTS/$1/追加: {(okCmdExpandAll && okCmdExpandPos && okCmdExpandAppend ? "OK" : "FAIL")}");
            Console.WriteLine($"  非占位符的 $ 保留: {(okCmdExpandDollar ? "OK" : "FAIL")}");

            // 调用判定：命中 / 未知 / 多行（粘贴）不展开
            var cmds = new List<CustomCommandStore.CustomCommand> { withFm, noFm! };
            var hit = CustomCommandStore.ExpandInvocation(cmds, "  /review  a.cs ");
            var okCmdInvoke = hit is not null && hit.Value.Command.Name == "review"
                && hit.Value.Prompt == "请评审：a.cs"
                && CustomCommandStore.ExpandInvocation(cmds, "/nope") is null
                && CustomCommandStore.ExpandInvocation(cmds, "普通输入") is null
                && CustomCommandStore.ExpandInvocation(cmds, "/review\na.cs") is null;
            Console.WriteLine($"  调用判定: {(okCmdInvoke ? "OK" : "FAIL")}");

            // 目录加载：多个目录合并、同名以先加载的为准、GBK 文件可读
            var cmdDirA = Path.Combine(gitTempDir, "cmdsA");
            var cmdDirB = Path.Combine(gitTempDir, "cmdsB");
            Directory.CreateDirectory(cmdDirA);
            Directory.CreateDirectory(cmdDirB);
            File.WriteAllText(Path.Combine(cmdDirA, "alpha.md"), "A 版本");
            File.WriteAllText(Path.Combine(cmdDirA, "alpha2.md"), "---\nname: alpha\n---\n应被忽略");
            File.WriteAllText(Path.Combine(cmdDirB, "beta.md"), "看这里：$ARGUMENTS", Encoding.GetEncoding("GBK"));
            var loaded = CustomCommandStore.Load([cmdDirA, cmdDirB, Path.Combine(gitTempDir, "不存在")]);
            var okCmdLoad = loaded.Count == 2
                && loaded.First(c => c.Name == "alpha").Body == "A 版本"
                && loaded.First(c => c.Name == "beta").Description == ""
                && CustomCommandStore.Expand(loaded.First(c => c.Name == "beta").Body, "x") == "看这里：x";
            Console.WriteLine($"  目录加载/同名优先/GBK: {(okCmdLoad ? "OK" : "FAIL")}");

            ForceDeleteDir(cmdDirA);
            ForceDeleteDir(cmdDirB);

            var okCustomCmd = okCmdParse && okCmdParseBad && okCmdExpandAll && okCmdExpandPos
                && okCmdExpandAppend && okCmdExpandDollar && okCmdInvoke && okCmdLoad;
            Console.WriteLine($"  【测试 3.17】{(okCustomCmd ? "全部 OK" : "存在失败项")}\n");
        }

        // -----------------------------------------------------------------
        // 3.18 工具权限策略（AllowedTools / DeniedTools / ReadOnlyMode）
        // -----------------------------------------------------------------
        {
            Console.WriteLine("【测试 3.18】工具权限策略（白名单/黑名单/只读模式）");

            // 无限制
            var unrestricted = ToolPolicy.Unrestricted;
            var okPolicyFree = !unrestricted.IsRestricted
                && unrestricted.IsAllowed("write_file", out _)
                && unrestricted.IsAllowed("任意工具", out _)
                && unrestricted.Describe().Contains("不限制");

            // 白名单：只有清单内允许；大小写不敏感；插件前缀会被忽略
            var allow = new ToolPolicy(allowedTools: ["read_file", "grep"]);
            var okPolicyAllow = allow.IsRestricted
                && allow.IsAllowed("read_file", out _)
                && allow.IsAllowed("GREP", out _)
                && allow.IsAllowed("FileSystemPlugin.read_file", out _)
                && !allow.IsAllowed("write_file", out var allowDeny)
                && allowDeny.Contains("AllowedTools")
                && !allow.IsAllowed(null, out _);

            // 黑名单优先于白名单；只读模式拦截写入/命令/写网络，保留读取与检索
            var deny = new ToolPolicy(allowedTools: ["read_file", "run_command"], deniedTools: ["run_command"]);
            var okPolicyDeny = !deny.IsAllowed("run_command", out var denyMsg)
                && denyMsg.Contains("DeniedTools")
                && deny.IsAllowed("read_file", out _);

            var readOnly = new ToolPolicy(readOnlyMode: true);
            var okPolicyReadOnly = readOnly.IsRestricted
                && !readOnly.IsAllowed("write_file", out var roMsg)
                && roMsg.Contains("只读模式")
                && ToolPolicy.ReadOnlyBlocked.All(t => !readOnly.IsAllowed(t, out _))
                && new[] { "read_file", "grep", "glob", "list_files", "git_status", "git_diff", "todo_write", "read_json_path", "check_placeholder_diff" }
                    .All(t => readOnly.IsAllowed(t, out _))
                && readOnly.Describe().Contains("只读模式");

            Console.WriteLine($"  不限制: {(okPolicyFree ? "OK" : "FAIL")}");
            Console.WriteLine($"  白名单/大小写/插件前缀: {(okPolicyAllow ? "OK" : "FAIL")}");
            Console.WriteLine($"  黑名单优先: {(okPolicyDeny ? "OK" : "FAIL")}");
            Console.WriteLine($"  只读模式: {(okPolicyReadOnly ? "OK" : "FAIL")}");
            Console.WriteLine($"  【测试 3.18】{(okPolicyFree && okPolicyAllow && okPolicyDeny && okPolicyReadOnly ? "全部 OK" : "存在失败项")}\n");
        }

        // -----------------------------------------------------------------
        // 3.19 工具钩子（preToolUse / postToolUse）
        // -----------------------------------------------------------------
        {
            Console.WriteLine("【测试 3.19】工具钩子（preToolUse / postToolUse）");

            var hookRoot = Path.Combine(Path.GetTempPath(), "skagent-hook-test-" + Guid.NewGuid().ToString("N")[..8]);
            Directory.CreateDirectory(hookRoot);
            var isWin = OperatingSystem.IsWindows();
            var preBlock = isWin ? "echo blocked & exit /b 3" : "echo blocked; exit 3";
            var prePass = isWin ? "echo ok" : "echo ok";
            // Windows：cmd 的 echo 按控制台 OEM 代码页输出（英文 runner 上是 437，中文环境变量会被打成 `?`），
            // 换 `chcp 65001` 也救不了内建 echo；改用 PowerShell 以 UTF-8 原样写出，与代码页无关。
            const string psEchoPrefix = "powershell -NoProfile -NonInteractive -Command \"[Console]::OutputEncoding=[Text.Encoding]::UTF8; [Console]::Out.Write(";
            var postName = isWin ? psEchoPrefix + "$env:AGENT_TOOL_NAME)\"" : "echo $AGENT_TOOL_NAME";
            var postFail = isWin ? "echo warn & exit /b 2" : "echo warn; exit 2";
            var postEchoResult = isWin ? psEchoPrefix + "$env:AGENT_TOOL_RESULT)\"" : "echo $AGENT_TOOL_RESULT";

            // 匹配规则：正则（大小写不敏感）、默认 .*、非法正则跳过、事件非法跳过
            var runner = new ToolHookRunner(new[]
            {
                new ToolHookConfig { Event = "preToolUse", Matcher = @"^write_.*", Command = prePass },
                new ToolHookConfig { Event = "postToolUse", Matcher = "", Command = "echo x" },
                new ToolHookConfig { Event = "preToolUse", Matcher = "([", Command = "echo bad" },   // 非法正则 → 跳过
                new ToolHookConfig { Event = "notAnEvent", Matcher = ".*", Command = "echo x" },     // 事件非法 → 跳过
                new ToolHookConfig { Event = "preToolUse", Matcher = ".*", Command = "" },           // 空命令 → 跳过
            }, hookRoot);
            var okHookMatch = runner.HasHooks && runner.PreCount == 1 && runner.PostCount == 1
                && runner.PreMatches("write_file")
                && !runner.PreMatches("read_file")
                && runner.PostMatches("任意工具");

            // pre：通过（exit 0，输出作为提示）、阻断（非零退出，输出作为原因）
            var passRunner = new ToolHookRunner(new[]
            {
                new ToolHookConfig { Event = "preToolUse", Matcher = "run_command", Command = prePass },
            }, hookRoot);
            var pre1 = await passRunner.RunPreAsync("run_command", "{\"command\":\"x\"}", CancellationToken.None);

            var blockRunner = new ToolHookRunner(new[]
            {
                new ToolHookConfig { Event = "preToolUse", Matcher = "run_command", Command = preBlock },
            }, hookRoot);
            var pre2 = await blockRunner.RunPreAsync("run_command", "{}", CancellationToken.None);
            var okHookPre = pre1.Allowed && pre1.Message.Contains("ok")
                && !pre2.Allowed && pre2.Message.Contains("blocked") && pre2.Message.Contains("preToolUse");

            // 未命中 matcher 时直接放行（不执行命令）
            var missRunner = new ToolHookRunner(new[]
            {
                new ToolHookConfig { Event = "preToolUse", Matcher = "write_file", Command = preBlock },
            }, hookRoot);
            var okHookMiss = await missRunner.RunPreAsync("read_file", "{}", CancellationToken.None) is { Allowed: true, Message: "" };

            // post：环境变量（AGENT_TOOL_NAME / AGENT_TOOL_RESULT）传递、非零退出附加说明
            var postRunner = new ToolHookRunner(new[]
            {
                new ToolHookConfig { Event = "postToolUse", Matcher = "read_file", Command = postName },
                new ToolHookConfig { Event = "postToolUse", Matcher = "grep", Command = postFail },
                new ToolHookConfig { Event = "postToolUse", Matcher = "glob", Command = postEchoResult },
            }, hookRoot);
            var postNameOut = await postRunner.RunPostAsync("read_file", "{}", "内容", CancellationToken.None);
            var postFailOut = await postRunner.RunPostAsync("grep", "{}", "内容", CancellationToken.None);
            var postResultOut = await postRunner.RunPostAsync("glob", "{}", "结果文本", CancellationToken.None);
            var okHookPost = postNameOut.Trim() == "read_file"
                && postFailOut.Contains("warn") && postFailOut.Contains("退出码 2")
                && postResultOut.Trim() == "结果文本";

            Console.WriteLine($"  匹配/跳过非法配置: {(okHookMatch ? "OK" : "FAIL")}");
            Console.WriteLine($"  pre 通过/阻断: {(okHookPre ? "OK" : "FAIL")}");
            Console.WriteLine($"  未命中不执行: {(okHookMiss ? "OK" : "FAIL")}");
            Console.WriteLine($"  post 环境变量/退出码: {(okHookPost ? "OK" : "FAIL")}");

            try { Directory.Delete(hookRoot, recursive: true); } catch { /* 清理失败不影响测试结论 */ }
            Console.WriteLine($"  【测试 3.19】{(okHookMatch && okHookPre && okHookMiss && okHookPost ? "全部 OK" : "存在失败项")}\n");
        }

        // -----------------------------------------------------------------
        // 3.20 后台命令（BackgroundCommandRegistry / run_command background=true）
        // -----------------------------------------------------------------
        {
            Console.WriteLine("【测试 3.20】后台命令（BackgroundCommandRegistry）");

            var bgRoot = Path.Combine(Path.GetTempPath(), "skagent-bg-test-" + Guid.NewGuid().ToString("N")[..8]);
            Directory.CreateDirectory(bgRoot);
            var registry = new BackgroundCommandRegistry();
            var isWinBg = OperatingSystem.IsWindows();

            try
            {
                // ReadTail：只取尾部 N 行
                var tailFile = Path.Combine(bgRoot, "tail.log");
                File.WriteAllText(tailFile, string.Join("\n", Enumerable.Range(1, 10).Select(i => $"line{i}")));
                var tail3 = BackgroundCommandRegistry.ReadTail(tailFile, 3).Split('\n');
                var okBgTail = tail3.Length == 3 && tail3[0] == "line8" && tail3[2] == "line10";

                // 日志编码：UTF-8 与 GBK（中文 Windows 的 cmd 输出）都要能正确读回
                var utf8Log = Path.Combine(bgRoot, "utf8.log");
                File.WriteAllText(utf8Log, "中文输出\n完成");
                var gbkLog = Path.Combine(bgRoot, "gbk.log");
                File.WriteAllBytes(gbkLog, System.Text.Encoding.GetEncoding("GBK").GetBytes("中文日志\n第二行"));
                var okBgEnc = BackgroundCommandRegistry.ReadTail(utf8Log, 10).Contains("中文输出")
                    && BackgroundCommandRegistry.ReadTail(gbkLog, 10).Contains("中文日志")
                    && BackgroundCommandRegistry.ReadTail(gbkLog, 10).Contains("第二行");

                // Start / List / ReadOutput：短命令执行完，日志落盘且可读回
                var bgCmd = isWinBg
                    ? "echo alpha & echo beta & echo gamma"
                    : "echo alpha; echo beta; echo gamma";
                var (started, startMsg) = registry.Start(bgCmd, bgRoot, bgRoot);
                var pid = ParsePid(startMsg);

                for (var i = 0; i < 50; i++)   // 等进程退出，最多 5 秒
                {
                    if (registry.List().FirstOrDefault(s => s.Pid == pid) is { Running: false } or null)
                        break;
                    await Task.Delay(100);
                }

                var snap = registry.List().FirstOrDefault(s => s.Pid == pid);
                var output = registry.ReadOutput(pid, 10);
                var okBgStart = started && pid > 0 && startMsg.Contains("日志")
                    && snap is not null && File.Exists(snap.LogPath)
                    && output.Contains("alpha") && output.Contains("gamma");

                // Stop：已退出的进程返回「已退出」并从清单移除
                var stopMsg = registry.Stop(pid);
                var okBgStop = (stopMsg.Contains("已退出") || stopMsg.Contains("已停止"))
                    && registry.List().All(s => s.Pid != pid);

                // 运行中的进程可被 stop_command 杀掉
                var longCmd = isWinBg ? "ping -n 60 127.0.0.1 > nul" : "sleep 60";
                var (okLong, longMsg) = registry.Start(longCmd, bgRoot, bgRoot);
                var longPid = ParsePid(longMsg);
                var longRunning = registry.List().FirstOrDefault(s => s.Pid == longPid)?.Running == true;
                var longStopMsg = longPid > 0 ? registry.Stop(longPid) : "";
                var okBgRunning = okLong && longRunning && longStopMsg.Contains("已停止");

                // StopAll：无残留时返回 0
                var okBgStopAll = registry.StopAll() == 0;

                Console.WriteLine($"  日志尾部读取: {(okBgTail ? "OK" : "FAIL")}");
                Console.WriteLine($"  日志编码（UTF-8/GBK）: {(okBgEnc ? "OK" : "FAIL")}");
                Console.WriteLine($"  启动/PID/日志/回读: {(okBgStart ? "OK" : "FAIL")}");
                Console.WriteLine($"  已退出停止/清理: {(okBgStop ? "OK" : "FAIL")}");
                Console.WriteLine($"  运行中停止: {(okBgRunning ? "OK" : "FAIL")}");
                Console.WriteLine($"  批量收尾: {(okBgStopAll ? "OK" : "FAIL")}");
                Console.WriteLine($"  【测试 3.20】{(okBgTail && okBgEnc && okBgStart && okBgStop && okBgRunning && okBgStopAll ? "全部 OK" : "存在失败项")}\n");
            }
            finally
            {
                registry.StopAll();
                try { Directory.Delete(bgRoot, recursive: true); } catch { /* 清理失败不影响测试结论 */ }
            }
        }
    }
}
