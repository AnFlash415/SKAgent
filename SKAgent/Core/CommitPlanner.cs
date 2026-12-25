namespace SKAgent.Core;

/// <summary>
/// <c>git status --porcelain</c> 里的一条改动。
/// <see cref="IndexStatus"/> / <see cref="WorkTreeStatus"/> 分别对应暂存区与工作区的状态字符（原样保留），
/// <see cref="Path"/> 是仓库相对路径（统一用 '/'）。
/// </summary>
public sealed record ChangedFile(string Path, char IndexStatus, char WorkTreeStatus, string? OldPath = null)
{
    /// <summary>未跟踪（<c>??</c>）。</summary>
    public bool IsUntracked => IndexStatus == '?' && WorkTreeStatus == '?';

    /// <summary>重命名/复制（新路径在 <see cref="Path"/>，旧路径在 <see cref="OldPath"/>）。</summary>
    public bool IsRename => IndexStatus is 'R' or 'C' || WorkTreeStatus is 'R' or 'C';

    /// <summary>删除（暂存或工作区任一为 D）。</summary>
    public bool IsDeleted => !IsUntracked && (IndexStatus == 'D' || WorkTreeStatus == 'D');

    /// <summary>新增（未跟踪，或暂存区标记为 A）。</summary>
    public bool IsNew => IsUntracked || IndexStatus == 'A' || WorkTreeStatus == 'A';

    /// <summary>两个状态字符原样拼接（便于展示，如 <c>M </c> / <c>??</c>）。</summary>
    public string StateCode => $"{IndexStatus}{WorkTreeStatus}";

    /// <summary>中文动作标签（提交计划里展示用）。</summary>
    public string Action => IsRename ? "重命名"
        : IsDeleted ? "删除"
        : IsNew ? "新增"
        : "修改";
}

/// <summary>
/// 提交计划：把 <c>git status</c> 的原始输出变成「要提交哪些文件 + 提交信息草稿 + 预览文本」。
///
/// 为什么单独抽出来：<c>/commit</c> 里真正危险的是「选了哪些文件」和「提交信息写了什么」，
/// 这两件事必须是可离线测的纯函数，而不是藏在进程调用与终端交互之间。
/// 本类**不执行任何 git 命令**，也不做确认——执行与确认在 <c>AgentService</c> 的命令层。
/// </summary>
public static class CommitPlanner
{
    /// <summary>提交信息首行建议上限（超出提示，但不阻断——不同团队规范不同）。</summary>
    public const int MaxSubjectLength = 100;

    /// <summary>提交信息总长度上限（防把整份 diff 塞进 commit message）。</summary>
    public const int MaxMessageLength = 4000;

    /// <summary>预览里最多列出的文件数（其余折叠为一行提示）。</summary>
    public const int MaxPreviewFiles = 20;

    /// <summary>草稿里最多列出的条目数。</summary>
    public const int MaxDraftBullets = 10;

    private static readonly string[] DocExtensions = [".md", ".markdown", ".txt", ".rst", ".adoc"];
    private static readonly string[] ConfigExtensions =
        [".json", ".jsonc", ".yml", ".yaml", ".toml", ".ini", ".cfg", ".conf", ".config",
         ".props", ".targets", ".csproj", ".sln", ".slnx", ".editorconfig", ".gitignore", ".env"];

    /// <summary>
    /// 解析 <c>git status --porcelain</c> 输出。支持重命名（<c>R  old -&gt; new</c>）、
    /// 被 git 加引号的路径（含空格/中文时的 C 风格引号）与忽略项（<c>!!</c> 直接跳过）。
    /// 无法识别的行跳过，不抛异常。
    /// </summary>
    public static IReadOnlyList<ChangedFile> ParseStatus(string? porcelain)
    {
        var result = new List<ChangedFile>();
        if (string.IsNullOrWhiteSpace(porcelain))
            return result;

        foreach (var raw in porcelain.Replace("\r\n", "\n").Replace('\r', '\n').Split('\n'))
        {
            var line = raw.TrimEnd();
            if (line.Length < 4)
                continue;
            var x = line[0];
            var y = line[1];
            if (line[2] != ' ')
                continue;
            if (x == '!' && y == '!')   // 被忽略的文件（用了 --ignored 才会出现）
                continue;

            var rest = line[3..];
            string path;
            string? oldPath = null;

            // 重命名/复制：`old -> new`（两侧都可能带引号）。
            // 必须找**引号外**的分隔符：文件名本身可以是 `a -> b.txt`，直接 IndexOf 会从中间劈开。
            var arrow = IndexOfUnquotedArrow(rest);
            if (arrow >= 0 && (x is 'R' or 'C' || y is 'R' or 'C'))
            {
                oldPath = UnquotePath(rest[..arrow]);
                path = UnquotePath(rest[(arrow + 4)..]);
            }
            else
            {
                path = UnquotePath(rest);
            }

            path = NormalizePath(path);
            if (path.Length == 0)
                continue;
            result.Add(new ChangedFile(path, x, y, oldPath));
        }

        return result;
    }

    /// <summary>
    /// 从工作区改动里挑出要提交的文件：按路径精确匹配，或以目录形式（<c>src/</c>）包含子文件。
    /// 返回命中的条目；没命中的路径放进 <paramref name="missing"/>（调用方提示后跳过）。
    /// </summary>
    public static IReadOnlyList<ChangedFile> SelectByPaths(
        IReadOnlyList<ChangedFile> all, IEnumerable<string> wanted, out IReadOnlyList<string> missing)
    {
        ArgumentNullException.ThrowIfNull(all);

        var miss = new List<string>();
        var picked = new List<ChangedFile>();
        var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);

        foreach (var raw in wanted)
        {
            var want = NormalizePath(raw.Trim().TrimEnd('/'));
            if (want.Length == 0)
                continue;

            var matched = all
                .Where(f => f.Path.Equals(want, StringComparison.OrdinalIgnoreCase)
                            || f.Path.StartsWith(want + "/", StringComparison.OrdinalIgnoreCase))
                .ToList();

            if (matched.Count == 0)
            {
                miss.Add(want);
                continue;
            }

            foreach (var f in matched)
                if (seen.Add(f.Path))
                    picked.Add(f);
        }

        missing = miss;
        return picked;
    }

    /// <summary>
    /// 提交信息草稿：按改动性质挑一个 Conventional Commits 前缀。
    /// 规则取「最保守的共识」——全部文档 → docs、全部测试 → test、全部配置/删除 → chore、
    /// 全部新增 → feat，其余一律 chore。想更贴合实际内容就用 <c>--model</c> 或 <c>--message</c>。
    /// </summary>
    public static string DraftSubject(IReadOnlyList<ChangedFile> files)
    {
        ArgumentNullException.ThrowIfNull(files);
        if (files.Count == 0)
            return "chore: 无改动";

        var n = files.Count;
        if (files.All(f => f.IsDeleted))
            return $"chore: 删除 {n} 个文件";
        if (files.All(IsDoc))
            return n == 1 ? $"docs: 更新 {files[0].Path}" : $"docs: 更新 {n} 个文档";
        if (files.All(IsTest))
            return n == 1 ? $"test: 更新 {files[0].Path}" : $"test: 更新 {n} 个测试文件";
        if (files.All(IsConfig))
            return n == 1 ? $"chore: 更新 {files[0].Path}" : $"chore: 更新 {n} 个配置文件";
        if (files.All(f => f.IsNew))
            return $"feat: 新增 {n} 个文件";
        return n == 1 ? $"chore: 更新 {files[0].Path}" : $"chore: 更新 {n} 个文件";
    }

    /// <summary>提交信息正文条目（每行一个文件，超过 <see cref="MaxDraftBullets"/> 折叠）。</summary>
    public static IReadOnlyList<string> DraftBullets(IReadOnlyList<ChangedFile> files, int max = MaxDraftBullets)
    {
        ArgumentNullException.ThrowIfNull(files);
        max = Math.Clamp(max, 1, 200);

        var bullets = new List<string>();
        foreach (var f in files.Take(max))
        {
            bullets.Add(f.IsRename && f.OldPath is not null
                ? $"- 重命名 {f.OldPath} → {f.Path}"
                : $"- {f.Action} {f.Path}");
        }
        if (files.Count > max)
            bullets.Add($"- …（另有 {files.Count - max} 个文件未列出）");
        return bullets;
    }

    /// <summary>把首行 + 条目拼成完整提交信息（条目为空时只有首行）。</summary>
    public static string ComposeMessage(string subject, IReadOnlyList<string> bullets)
    {
        var first = (subject ?? "").Trim();
        if (bullets.Count == 0)
            return first;
        return first + "\n\n" + string.Join("\n", bullets);
    }

    /// <summary>
    /// 提交信息校验：非空、不含 NUL、总长与首行长度不超限。
    /// 首行过长只作为错误提示——多数 git 工具（含 GitHub）会把首行当标题展示。
    /// </summary>
    public static bool ValidateMessage(string? message, out string? error)
    {
        error = null;
        if (string.IsNullOrWhiteSpace(message))
        {
            error = "提交信息不能为空";
            return false;
        }
        var trimmed = message.Trim();
        if (trimmed.IndexOf('\0') >= 0)
        {
            error = "提交信息含非法控制字符";
            return false;
        }
        if (trimmed.Length > MaxMessageLength)
        {
            error = $"提交信息过长（{trimmed.Length} 字符，上限 {MaxMessageLength}）";
            return false;
        }

        var subject = trimmed.Split('\n')[0].TrimEnd('\r');
        if (subject.Length > MaxSubjectLength)
        {
            error = $"提交信息首行过长（{subject.Length} 字符，建议 ≤ {MaxSubjectLength}）";
            return false;
        }
        return true;
    }

    /// <summary>提交计划预览（纯文本，无 ANSI，便于测试与日志）。</summary>
    public static string FormatPlan(IReadOnlyList<ChangedFile> files, string message)
    {
        ArgumentNullException.ThrowIfNull(files);

        var sb = new System.Text.StringBuilder();
        // 缩进树：标题 `* `、文件与提交信息正文落 `  - ` / 6 列续行——
        // 与任务清单/交付物清单/本轮改动同一套写法，不再靠空格硬凑列。
        sb.AppendLine(CommandOutput.Head($"将提交 {files.Count} 个文件："));
        foreach (var f in files.Take(MaxPreviewFiles))
            sb.AppendLine(CommandOutput.Detail($"- [{f.Action}] {f.Path}{(f.IsRename && f.OldPath is not null ? $"（原 {f.OldPath}）" : "")}"));
        if (files.Count > MaxPreviewFiles)
            sb.AppendLine(CommandOutput.Detail($"- …（另有 {files.Count - MaxPreviewFiles} 个文件）"));

        sb.AppendLine(CommandOutput.Head("提交信息："));
        // 提交信息是**要原样粘进 git** 的正文，保持 6 列缩进且不做任何改写。
        foreach (var line in (message ?? "").Replace("\r\n", "\n").Split('\n'))
            sb.AppendLine(CommandOutput.Detail($"    {line}"));
        return sb.ToString();
    }

    /// <summary>把路径统一成 Git 用的 '/' 形式（Windows 下改动的相对路径常带反斜杠）。</summary>
    public static string NormalizePath(string? path)
        => (path ?? "").Trim().Replace('\\', '/');

    /// <summary>
    /// 找 <c>old -&gt; new</c> 中间那个分隔符，**跳过引号内的**：被引号包住的路径里可以出现
    /// <c> -> </c>（文件名就叫 <c>a -&gt; b.txt</c>），从中间劈开会得到两个都不存在的路径。
    /// 引号内的 <c>\"</c> 已由 git 转义，所以见到反斜杠要跳过下一个字符。
    /// 找不到返回 -1。
    /// </summary>
    private static int IndexOfUnquotedArrow(string text)
    {
        var inQuote = false;
        for (var i = 0; i < text.Length; i++)
        {
            var ch = text[i];
            if (inQuote && ch == '\\')
            {
                i++;   // 跳过转义对（\" / \\）
                continue;
            }
            if (ch == '"')
            {
                inQuote = !inQuote;
                continue;
            }
            if (!inQuote && ch == ' ' && i + 3 < text.Length
                && text[i + 1] == '-' && text[i + 2] == '>' && text[i + 3] == ' ')
                return i;
        }
        return -1;
    }

    /// <summary>
    /// 还原 git 给路径加的 C 风格引号（<c>status --porcelain</c> / <c>diff --numstat</c> 共用）。
    ///
    /// git 只在路径「不普通」时才加引号（空格、双引号、反斜杠、控制字符；<c>core.quotepath=true</c>
    /// 时还包括所有非 ASCII 字符），引号内按 C 字符串规则转义：
    /// <c>\n \t \\ \" \NNN</c>（八进制字节）。不还原的话，路径里会留下字面量 <c>\346\243\200</c>，
    /// 与磁盘上的「检」对不上——<c>/commit</c> 按路径选中就会漏文件。
    ///
    /// 调用方仍应先让 git 用 <c>-c core.quotepath=false</c>（见 <c>GitPlugin</c>）：那样中文路径
    /// 直接是 UTF-8 原文，这里的还原只剩「带空格/引号的文件名」这一小撮情形。
    /// </summary>
    public static string UnquotePath(string? text)
    {
        var t = (text ?? "").Trim();
        if (t.Length < 2 || t[0] != '"' || t[^1] != '"')
            return t;

        // 转义是**按字节**的（一个汉字是 2~3 个 \NNN），所以先还原成字节数组再统一解码：
        // 逐字节转成 char 会得到一串拉丁字母，中文永远拼不回来。
        var bytes = new List<byte>(t.Length);
        for (var i = 1; i < t.Length - 1; i++)
        {
            var ch = t[i];
            if (ch != '\\' || i + 1 >= t.Length - 1)
            {
                bytes.AddRange(System.Text.Encoding.UTF8.GetBytes(ch.ToString()));
                continue;
            }

            var esc = t[++i];
            switch (esc)
            {
                case 'a': bytes.Add(0x07); break;
                case 'b': bytes.Add(0x08); break;
                case 'f': bytes.Add(0x0C); break;
                case 'n': bytes.Add(0x0A); break;
                case 'r': bytes.Add(0x0D); break;
                case 't': bytes.Add(0x09); break;
                case 'v': bytes.Add(0x0B); break;
                case '\\': bytes.Add(0x5C); break;
                case '"': bytes.Add(0x22); break;
                default:
                    if (esc is >= '0' and <= '7')
                    {
                        // 最多三位八进制 → 一个字节
                        var value = esc - '0';
                        var digits = 1;
                        while (digits < 3 && i + 1 < t.Length - 1 && t[i + 1] is >= '0' and <= '7')
                        {
                            value = value * 8 + (t[++i] - '0');
                            digits++;
                        }
                        bytes.Add((byte)value);
                    }
                    else
                    {
                        // 未知转义：原样保留反斜杠，别把路径吃掉一个字符
                        bytes.Add(0x5C);
                        bytes.AddRange(System.Text.Encoding.UTF8.GetBytes(esc.ToString()));
                    }
                    break;
            }
        }

        // 与读文件同一套识别（UTF-8 优先、失败回退 GBK）：git 的八进制转义是仓库里路径的
        // 原始字节，GBK 仓库的 `.git` 里存的就是 GBK。
        return Plugins.FileSystemPlugin.DecodeWithEncoding([.. bytes]).Text;
    }

    private static bool IsDoc(ChangedFile f)
        => HasExtension(f.Path, DocExtensions)
           || f.Path.StartsWith("docs/", StringComparison.OrdinalIgnoreCase)
           || f.Path.StartsWith("doc/", StringComparison.OrdinalIgnoreCase);

    private static bool IsTest(ChangedFile f)
    {
        var name = f.Path[(f.Path.LastIndexOf('/') + 1)..];
        return name.Contains("test", StringComparison.OrdinalIgnoreCase)
               || name.Contains("spec", StringComparison.OrdinalIgnoreCase)
               || f.Path.Contains("/test/", StringComparison.OrdinalIgnoreCase)
               || f.Path.Contains("/tests/", StringComparison.OrdinalIgnoreCase)
               || f.Path.Contains("__tests__/", StringComparison.OrdinalIgnoreCase);
    }

    private static bool IsConfig(ChangedFile f)
    {
        var name = f.Path[(f.Path.LastIndexOf('/') + 1)..];
        if (name.StartsWith(".env", StringComparison.OrdinalIgnoreCase))
            return true;
        return HasExtension(f.Path, ConfigExtensions);
    }

    private static bool HasExtension(string path, string[] extensions)
    {
        foreach (var ext in extensions)
            if (path.EndsWith(ext, StringComparison.OrdinalIgnoreCase))
                return true;
        return false;
    }
}
