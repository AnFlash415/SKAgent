// ------------------------------------------------------------
// 多个 Part 共用的辅助方法（顶层语句里的局部函数不能被其它文件里的 Program 成员调用，所以放这里）。
// ------------------------------------------------------------
using System.Text;

partial class Program
{
    /// <summary>
    /// 离线用例构造子代理 / 工作流插件时用的模型客户端：指向一个不监听的本地端口，
    /// 只为满足构造参数，真被调用会立即连接失败（离线用例不应走到那一步）。
    /// </summary>
    static readonly SKAgent.Llm.ChatClient OfflineChat =
        new(new HttpClient(), new Uri("http://127.0.0.1:1/v1"), "", "offline-model");

    /// <summary>
    /// 顺带统计 OK/FAIL/SKIP 的输出通道。用例统一写成 <c>名字: {(cond ? "OK" : "FAIL")}</c>，
    /// 以及每组末尾的 <c>【测试 X.Y】全部 OK / 存在失败项</c>，两种都要数。
    /// <para>
    /// 为什么不在 CI 脚本里 grep：用例名本身就带「失败」二字（`失败识别: OK`、
    /// `非零退出码计入失败: OK`），按子串匹配要么误判成失败，要么得写一大串排除规则。
    /// 在产生输出的地方数，口径只有一处。
    /// </para>
    /// </summary>
    sealed class ResultTally : TextWriter
    {
        private readonly TextWriter _inner;

        public ResultTally(TextWriter inner) => _inner = inner;

        /// <summary>逐条断言通过数（<c>名字: OK</c>）。</summary>
        public int Assertions { get; private set; }

        /// <summary>整组通过的用例数（<c>【测试 X.Y】全部 OK</c>）。</summary>
        public int Groups { get; private set; }

        /// <summary>失败总数：断言失败 + 整组失败（一组失败时它的断言多半也失败，只作判定用）。</summary>
        public int Fail { get; private set; }

        public int Skip { get; private set; }

        public TextWriter Inner => _inner;

        public override Encoding Encoding => _inner.Encoding;

        public override void Write(char value) => _inner.Write(value);

        public override void Write(string? value)
        {
            if (!string.IsNullOrEmpty(value)) _inner.Write(value);
        }

        public override void WriteLine(string? value)
        {
            _inner.WriteLine(value);
            if (value is null) return;
            // 不少用例写成 `$"…"` 时自带结尾换行（`"…全部 OK\n"`），先去掉首尾空白再判断。
            var line = value.Trim();
            if (line.Length == 0) return;
            // 「  名字: OK」/「  名字: FAIL」——只看行尾，用例名里的「失败」不干扰。
            if (line.EndsWith(": OK", StringComparison.Ordinal)) Assertions++;
            else if (line.EndsWith(": FAIL", StringComparison.Ordinal)) Fail++;
            else if (line.Contains("】存在失败项")) Fail++;
            else if (line.Contains("】全部 OK（跳过）")) { Skip++; Groups++; }
            else if (line.EndsWith("】全部 OK", StringComparison.Ordinal)) Groups++;
        }

        public override void Flush() => _inner.Flush();
    }

    /// <summary>从 run_command(background=true) 的返回文本里取 PID。</summary>
    static int ParsePid(string message)
    {
        var match = System.Text.RegularExpressions.Regex.Match(message, @"PID (\d+)");
        return match.Success ? int.Parse(match.Groups[1].Value) : -1;
    }
}
