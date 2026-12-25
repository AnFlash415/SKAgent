using System.Text.Json;
using System.Text.Json.Nodes;
using SKAgent.Core;
using SKAgent.Plugins;

// 离线用例：测试 3.243 – 3.243（询问界面的排版预览分栏）。
partial class Program
{
    static void Part14(string[] cmdArgs, bool onlyPlugin, bool onlyChat, string root, string skillsDir)
    {
        _ = cmdArgs; _ = onlyChat; _ = root; _ = skillsDir;
        if (!onlyPlugin && onlyChat) return; // 只有对话模式时不跑

        // -----------------------------------------------------------------
        // 3.243 选项排版预览（clarify / ask_questions 的 Preview 字段）
        //       ① 宽窗口分栏、右侧预览随高亮切换；② 窄窗口 / 无预览退回竖向（逐字回归）；
        //       ③ 预览行数封顶与宽度裁剪；④ OptionSpec 三种 JSON 形态；⑤ 决策簿记的是 Title。
        // -----------------------------------------------------------------
        {
            Console.WriteLine("【测试 3.243】选项排版预览（分栏 / 回退 / 裁剪 / JSON 往返）");

            static string Box(int w) => $"+{new string('-', w)}+";

            var previews = new List<OptionSpec>
            {
                new("上下一栏", "标题在上、内容在下",
                    string.Join('\n', Box(20), "| 标题             |", Box(20), "| 内容             |", "| 内容             |", Box(20))),
                new("左右两栏", "左边列表、右边详情",
                    string.Join('\n', Box(9) + Box(10), "| 列表    | 详情     |", Box(9) + Box(10))),
                new("卡片网格", "两列卡片铺开",
                    string.Join('\n', Box(20), "| [卡片 1] [卡片 2]|", Box(20))),
            };

            // ① 宽窗口（120）分栏：每行含 ASCII 竖线，右侧出现框图的字符
            var wide = TerminalUi.BuildChoiceLayout(
                "", "这套列表用哪种排版？", "", previews, discuss: false, multiSelect: false,
                width: 120, highlight: 0);
            var wideLines = wide.Lines;
            var okWide = wide.SplitChars is { Count: > 0 }
                && wideLines.Any(l => l.Contains(TerminalUi.PreviewSeparator, StringComparison.Ordinal))
                && wideLines.Any(l => l.Contains("+--------------------+", StringComparison.Ordinal))
                && wide.SplitChars!.Count == wideLines.Count
                && wide.SplitChars[0] == 0                               // 题干行右侧无内容
                && wide.SplitChars.Skip(1).All(c => c > 0)               // 选项行全部带预览
                && wideLines.All(l => TerminalUi.DisplayWidth(l) <= 119);

            // ② 切换高亮：右侧换成另一个候选的框图（左右两栏的画框比上下一栏窄）
            var wide2 = TerminalUi.BuildChoiceLayout(
                "", "这套列表用哪种排版？", "", previews, discuss: false, multiSelect: false,
                width: 120, highlight: 1);
            var okSwitch = wide2.SplitChars is not null
                && wide2.Lines.Any(l => l.Contains("| 列表    | 详情     |", StringComparison.Ordinal))
                && !wide2.Lines.Any(l => l.Contains("+--------------------+", StringComparison.Ordinal));

            // ③ 窄窗口（70）不分栏：与改动前的竖向排版逐字一致
            var narrow = TerminalUi.BuildChoiceLayout(
                "", "这套列表用哪种排版？", "", previews, discuss: false, multiSelect: false,
                width: 70, highlight: 0);
            var okNarrow = narrow.SplitChars is null
                && !narrow.Lines.Any(l => l.Contains(TerminalUi.PreviewSeparator, StringComparison.Ordinal))
                && narrow.Lines[0] == "这套列表用哪种排版？"
                && narrow.Lines[1] == "> 1. 上下一栏"
                && narrow.Lines[2] == new string(' ', 5) + "标题在上、内容在下";

            // ④ 没有 preview 的候选永远走竖向（哪怕窗口很宽）
            var plain = TerminalUi.BuildChoiceLayout(
                "", "选一个", "", new List<OptionSpec> { new("甲"), new("乙", "乙的说明") },
                discuss: false, multiSelect: false, width: 120, highlight: 0);
            var okPlain = plain.SplitChars is null
                && plain.Lines[1] == "> 1. 甲"
                && plain.Lines[2] == "  2. 乙"
                && plain.Lines[3] == new string(' ', 5) + "乙的说明";

            // ⑤ 预览行数封顶 16 行，超出时末行是 "..."
            var longPreview = string.Join('\n', Enumerable.Range(1, 20).Select(i => $"行 {i}"));
            var capped = TerminalUi.BuildChoiceLayout(
                "", "选一个", "", new List<OptionSpec> { new("甲", null, longPreview) },
                discuss: false, multiSelect: false, width: 120, highlight: 0);
            var rightTexts = capped.Lines
                .Select((l, i) => capped.SplitChars is { } sc && sc[i] > 0 ? l[sc[i]..].TrimEnd() : "")
                .Where(t => t.Length > 0)
                .ToList();
            var okCapped = rightTexts.Count == TerminalUi.PreviewMaxLines
                && rightTexts[^1] == "..."
                && rightTexts[0] == "行 1";

            // ⑥ 单行超宽：裁到预览栏宽，整行仍在窗口内
            var ultra = new OptionSpec("甲", null, new string('x', 200));
            var clipped = TerminalUi.BuildChoiceLayout(
                "", "选一个", "", new List<OptionSpec> { ultra },
                discuss: false, multiSelect: false, width: 120, highlight: 0);
            var okClip = clipped.SplitChars is not null
                && clipped.Lines[1].Length < 120
                && TerminalUi.DisplayWidth(clipped.Lines[1]) <= 119;

            // ⑦ OptionSpec 的三种 JSON 形态：纯字符串 / 对象 / 带 preview
            var json = new JsonSerializerOptions { PropertyNameCaseInsensitive = true, TypeInfoResolver = AppJsonContext.Default };
            var fromString = JsonSerializer.Deserialize<List<OptionSpec>>("""["是","否"]""", json)!;
            var fromObject = JsonSerializer.Deserialize<List<OptionSpec>>(
                """[{"title":"卡片网格","description":"两列铺开","preview":"+--+\n|  |\n+--+"}]""", json)!;
            var roundTrip = JsonSerializer.Serialize(fromObject, json);
            var okJson = fromString.Count == 2 && fromString[0].Title == "是" && fromString[0].Preview is null
                && fromObject[0].Title == "卡片网格"
                && fromObject[0].Description == "两列铺开"
                && fromObject[0].Preview!.Contains("+--+", StringComparison.Ordinal)
                // 序列化用默认编码器，`+` 会写成 +；比较解码后的值而不是字面量
                && JsonSerializer.Deserialize<List<OptionSpec>>(roundTrip, json)![0].Preview == "+--+\n|  |\n+--+";

            // ⑧ 决策簿记的是 Title（不是带 preview 的整个对象）
            var log = new DecisionLog();
            var clarify = new ClarifyPlugin(log);
            var reply = clarify.Clarify("列表用哪种排版？", previews);
            var okDecision = log.Count == 1
                && log.Items[^1].Answer == "上下一栏"
                && reply.Contains("上下一栏", StringComparison.Ordinal)
                && !reply.Contains("+---", StringComparison.Ordinal);

            // ⑨ ask_questions 的 Options 用对象形态，回执里是 Title
            var ask = new ClarifyPlugin();
            var askReply = ask.AskQuestions(new List<ClarifyPlugin.QuestionSpec>
            {
                new()
                {
                    Prompt = "列表用哪种排版？",
                    Options = new List<OptionSpec> { new("卡片网格", "两列铺开", "+--+"), new("上下一栏") },
                    DefaultIndex = 0,
                },
            });
            var okAsk = askReply.Contains("列表用哪种排版？ → 卡片网格", StringComparison.Ordinal)
                && !askReply.Contains("+--+", StringComparison.Ordinal);

            // ⑩ 多问题锚点高度覆盖到带 preview 的页（逐个候选取最大值，不会低估）
            var anchorQuestions = new List<ChoiceQuestion>
            {
                new("列表用哪种排版？", previews),
            };
            var anchorNoPreview = TerminalUi.ComputeChoiceAnchorHeight(
                new List<ChoiceQuestion> { new("列表用哪种排版？", previews.Select(p => new OptionSpec(p.Title)).ToList()) }, 120);
            var anchorWithPreview = TerminalUi.ComputeChoiceAnchorHeight(anchorQuestions, 120);
            var okAnchor = anchorNoPreview == 0                            // 单题不走锚点
                || anchorWithPreview >= anchorNoPreview;

            Console.WriteLine($"  宽窗口分栏: {(okWide ? "OK" : "FAIL")}");
            Console.WriteLine($"  换高亮换预览: {(okSwitch ? "OK" : "FAIL")}");
            Console.WriteLine($"  窄窗口退回竖向: {(okNarrow ? "OK" : "FAIL")}");
            Console.WriteLine($"  无 preview 不分栏: {(okPlain ? "OK" : "FAIL")}");
            Console.WriteLine($"  预览行数封顶: {(okCapped ? "OK" : "FAIL")}");
            Console.WriteLine($"  超宽预览裁剪: {(okClip ? "OK" : "FAIL")}");
            Console.WriteLine($"  OptionSpec JSON 三态: {(okJson ? "OK" : "FAIL")}");
            Console.WriteLine($"  决策簿记 Title: {(okDecision ? "OK" : "FAIL")}");
            Console.WriteLine($"  ask_questions 回执: {(okAsk ? "OK" : "FAIL")}");
            Console.WriteLine($"  锚点高度覆盖预览: {(okAnchor ? "OK" : "FAIL")}");

            var all = okWide && okSwitch && okNarrow && okPlain && okCapped && okClip
                      && okJson && okDecision && okAsk && okAnchor;
            Console.WriteLine($"  【测试 3.243】{(all ? "全部 OK" : "存在失败项")}\n");
        }
    }
}
