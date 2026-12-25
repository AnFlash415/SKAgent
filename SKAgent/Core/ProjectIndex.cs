using System.Security.Cryptography;
using System.Text;
using System.Text.Encodings.Web;
using System.Text.Json;
using System.Text.Json.Serialization;

namespace SKAgent.Core;

/// <summary>
/// 跨项目索引：每个项目在自己的状态根旁边登记一张「坐标卡」，让别的项目知道**本机做过什么**。
///
/// <para>
/// 起因是一次真实会话（20261117-140403）：模型要解开一个 Wise 自解压安装包，试了 8 种手段全部失败，
/// 最后是用户把另一个工作目录（上次已经解过**同一个文件**，SHA256 相同）指给它才做成。
/// 失败的原因不是不会用工具，而是**它不知道本机有现成成果**——状态目录按项目物理隔离，
/// 会话头里也没记工作目录，跨项目能力当时等于零。
/// </para>
///
/// <para>
/// 设计上刻意**不做一个大 JSON**：一个项目一个文件（<c>&lt;BaseDir&gt;/_index/&lt;项目键&gt;.json</c>），
/// 各自只写自己那一份。这样并发（两个窗口同时开两个项目）不会互相覆盖，某一份写坏也只损失那一个项目，
/// 删除整个目录更是无痛——索引只是**可重建的缓存**，下一次会话会重新登记。
/// </para>
///
/// <para>
/// 只记**坐标，不记正文**：路径、知识分类名、额外授权过的目录、产出文件的 SHA256/名字/大小。
/// 正文仍在各项目的 <c>knowledge/</c>、<c>Sessions/</c> 里，互相不读对方的私有数据；
/// 需要原文时模型拿绝对路径去 <c>read_file</c>（越过工作目录会走一次授权询问）。
/// </para>
///
/// <para>
/// 纯逻辑部分（<see cref="Merge"/>、<see cref="FormatOverview"/>、<see cref="CollectArtifacts"/>、
/// <see cref="CollectKnowledgeTopics"/>、<see cref="DescribeAge"/>）不碰 Console、可脱离 Agent 单测。
/// </para>
/// </summary>
internal static class ProjectIndex
{
    /// <summary>索引目录名（状态基目录下，与各项目目录平级）。</summary>
    internal const string DirName = "_index";

    /// <summary>结构版本：读到的版本号不一致就当作缓存失效，重新登记（不迁移旧结构）。</summary>
    internal const int SchemaVersion = 1;

    /// <summary>每个项目保留的产出指纹上限（按最近使用保留，按 SHA256 去重）。</summary>
    internal const int MaxArtifactsPerProject = 50;

    /// <summary>每个项目保留的「涉及目录」上限。</summary>
    internal const int MaxDirectoriesPerProject = 20;

    /// <summary>注入系统提示时最多列几个其他项目。</summary>
    internal const int MaxProjectsInPrompt = 8;

    /// <summary>跨项目索引那一节的字符上限（系统提示每轮全文发送，不能随项目数无限增长）。</summary>
    internal const int MaxOverviewChars = 1600;

    /// <summary>每个项目最多列几个知识分类（其余折叠成计数）。</summary>
    private const int MaxTopicsInPrompt = 8;

    /// <summary>一个产出文件的指纹（只记坐标：名字、大小、SHA256、时间）。</summary>
    internal sealed class ArtifactRecord
    {
        /// <summary>文件内容 SHA256（大写十六进制，与 <see cref="FileChangeEntry.AfterHash"/> 同口径）。</summary>
        public string Sha256 { get; set; } = "";

        /// <summary>相对工作目录的路径（同一台机器上比纯文件名好认）。</summary>
        public string Name { get; set; } = "";

        public long Size { get; set; }

        public DateTime At { get; set; }
    }

    /// <summary>一个项目的坐标卡。</summary>
    internal sealed class ProjectRecord
    {
        public int Version { get; set; } = SchemaVersion;

        /// <summary>状态目录的项目键（<c>&lt;目录名&gt;-&lt;路径哈希&gt;</c>，与状态根同名）。</summary>
        public string Key { get; set; } = "";

        /// <summary>工作目录（项目根）。</summary>
        public string Path { get; set; } = "";

        /// <summary>最近一次会话的标题（没有用户消息时是会话 ID）。</summary>
        public string Title { get; set; } = "";

        /// <summary>最近一次活动时间。</summary>
        public DateTime LastActive { get; set; }

        /// <summary>该项目知识库的分类名（不含扩展名）。</summary>
        public List<string> KnowledgeTopics { get; set; } = [];

        /// <summary>该项目额外授权过的目录（<c>/add-dir</c>）。仅作线索，不授予访问权。</summary>
        public List<string> Directories { get; set; } = [];

        /// <summary>本项目的产出文件指纹（用于「同类文件先比 SHA256」）。</summary>
        public List<ArtifactRecord> Artifacts { get; set; } = [];
    }

    private static readonly JsonSerializerOptions JsonOpts = new()
    {
        WriteIndented = true,
        DefaultIgnoreCondition = JsonIgnoreCondition.WhenWritingNull,
        PropertyNamingPolicy = JsonNamingPolicy.CamelCase,
        PropertyNameCaseInsensitive = true,
        // 中文路径/分类名写原文，用户翻 JSON 时能直接看懂
        Encoder = JavaScriptEncoder.UnsafeRelaxedJsonEscaping,
        TypeInfoResolver = AppJsonContext.Default,
    };

    // ---------------------------------------------------------------
    // 文件读写
    // ---------------------------------------------------------------

    /// <summary>某个项目的坐标卡路径。<paramref name="key"/> 来自 <see cref="StateRoot.ProjectKey"/>。</summary>
    internal static string FilePath(string indexDir, string key)
        => System.IO.Path.Combine(indexDir, key + ".json");

    /// <summary>
    /// 读一张坐标卡。文件不存在、JSON 损坏、版本不认识都返回 null——
    /// 索引是缓存，读不到就重新登记，绝不因为一个坏文件让会话起不来。
    /// </summary>
    internal static ProjectRecord? Load(string file)
    {
        try
        {
            if (string.IsNullOrWhiteSpace(file) || !File.Exists(file))
                return null;
            var record = JsonSerializer.Deserialize(File.ReadAllText(file, Encoding.UTF8),
                JsonOpts.TypeInfo<ProjectRecord>());
            return record is { Version: SchemaVersion } && record.Key.Length > 0 ? record : null;
        }
        catch (Exception)
        {
            return null;
        }
    }

    /// <summary>原子写入一张坐标卡（临时文件 + 改名，见 <see cref="AtomicFile"/>）。</summary>
    internal static void Save(string indexDir, ProjectRecord record)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(indexDir);
        ArgumentNullException.ThrowIfNull(record);
        Directory.CreateDirectory(indexDir);
        AtomicFile.WriteAllText(FilePath(indexDir, record.Key),
            JsonSerializer.Serialize(record, JsonOpts.TypeInfo<ProjectRecord>()),
            new UTF8Encoding(encoderShouldEmitUTF8Identifier: false));
    }

    /// <summary>
    /// 读其他项目的坐标卡：跳过自己、跳过没有任何可用线索的（只有路径还没做过事）、
    /// 按最近活动倒序、最多 <paramref name="max"/> 个。目录不存在/读不了时返回空表。
    /// </summary>
    internal static List<ProjectRecord> ReadOthers(string indexDir, string ownKey, int max = MaxProjectsInPrompt)
    {
        var list = new List<ProjectRecord>();
        try
        {
            if (string.IsNullOrWhiteSpace(indexDir) || !Directory.Exists(indexDir))
                return list;
            foreach (var file in Directory.EnumerateFiles(indexDir, "*.json"))
            {
                var record = Load(file);
                if (record is null) continue;
                if (string.Equals(record.Key, ownKey, StringComparison.OrdinalIgnoreCase)) continue;
                if (!HasReusableContent(record)) continue;
                list.Add(record);
            }
        }
        catch (Exception)
        {
            return list;
        }

        return list.OrderByDescending(r => r.LastActive)
            .Take(Math.Max(1, max))
            .ToList();
    }

    /// <summary>
    /// 有没有值得让别的项目看见的内容。刚打开还没做事的项目（只有路径与时间）不进提示——
    /// 系统提示里的每一行都在消耗上下文，不能为了「登记过」而登记。
    /// <para>
    /// 会话标题也算线索：有些活（逆向分析、排障定位）只读不写、也不一定沉淀知识，
    /// 但「这个项目当时在做解包」本身就是别的项目最需要的判断依据。
    /// </para>
    /// </summary>
    internal static bool HasReusableContent(ProjectRecord record)
        => !string.IsNullOrWhiteSpace(record.Title)
           || record.KnowledgeTopics.Count > 0
           || record.Artifacts.Count > 0
           || record.Directories.Count > 0;

    // ---------------------------------------------------------------
    // 合并
    // ---------------------------------------------------------------

    /// <summary>
    /// 把本次会话的现状合并进旧卡：知识分类以**本次为准**（反映知识库现状，删掉的分类不该继续出现在索引里），
    /// 涉及目录与产出指纹做并集（「上次做过什么」不会因为这次没碰就消失），并按上限截断。
    /// 纯函数，E2E 直接断言。
    /// </summary>
    internal static ProjectRecord Merge(ProjectRecord? existing, ProjectRecord update)
    {
        ArgumentNullException.ThrowIfNull(update);
        var old = existing ?? new ProjectRecord();

        return new ProjectRecord
        {
            Version = SchemaVersion,
            Key = string.IsNullOrWhiteSpace(update.Key) ? old.Key : update.Key,
            Path = string.IsNullOrWhiteSpace(update.Path) ? old.Path : update.Path,
            Title = string.IsNullOrWhiteSpace(update.Title) ? old.Title : update.Title,
            LastActive = update.LastActive == default ? DateTime.Now : update.LastActive,
            KnowledgeTopics = DistinctStrings(update.KnowledgeTopics, 32),
            Directories = UnionStrings(update.Directories, old.Directories, MaxDirectoriesPerProject),
            Artifacts = MergeArtifacts(update.Artifacts, old.Artifacts, MaxArtifactsPerProject),
        };
    }

    private static List<string> DistinctStrings(IEnumerable<string>? values, int max)
        => (values ?? [])
            .Where(v => !string.IsNullOrWhiteSpace(v))
            .Select(v => v.Trim())
            .Distinct(StringComparer.OrdinalIgnoreCase)
            .Take(Math.Max(1, max))
            .ToList();

    /// <summary>并集：新值在前（最近用过的排前面），旧值补在后面，按上限截断。</summary>
    private static List<string> UnionStrings(IEnumerable<string>? fresh, IEnumerable<string>? old, int max)
    {
        var result = new List<string>();
        var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        foreach (var value in (fresh ?? []).Concat(old ?? []))
        {
            if (string.IsNullOrWhiteSpace(value)) continue;
            var trimmed = value.Trim();
            if (seen.Add(trimmed)) result.Add(trimmed);
            if (result.Count >= Math.Max(1, max)) break;
        }
        return result;
    }

    /// <summary>产出指纹并集：新的一律在前，旧的里 SHA256 没出现过的补在后面。</summary>
    private static List<ArtifactRecord> MergeArtifacts(
        IEnumerable<ArtifactRecord>? fresh, IEnumerable<ArtifactRecord>? old, int max)
    {
        var result = new List<ArtifactRecord>();
        var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        var seenNames = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        foreach (var artifact in (fresh ?? []).Concat(old ?? []))
        {
            if (artifact is null) continue;
            // 脚本产出的大文件不读盘算哈希（见 CollectFreshFiles）：按名字去重
            if (string.IsNullOrWhiteSpace(artifact.Sha256))
            {
                if (string.IsNullOrWhiteSpace(artifact.Name) || !seenNames.Add(artifact.Name)) continue;
            }
            else if (!seen.Add(artifact.Sha256)) continue;
            result.Add(artifact);
            if (result.Count >= Math.Max(1, max)) break;
        }
        return result;
    }

    // ---------------------------------------------------------------
    // 采集（从程序已有的账本里取，不让模型另做动作）
    // ---------------------------------------------------------------

    /// <summary>知识库目录下的分类名（<c>*.md</c> 文件名），按文件名排序。</summary>
    internal static List<string> CollectKnowledgeTopics(string? knowledgeDir)
    {
        var topics = new List<string>();
        try
        {
            if (string.IsNullOrWhiteSpace(knowledgeDir) || !Directory.Exists(knowledgeDir))
                return topics;
            foreach (var file in Directory.EnumerateFiles(knowledgeDir, "*.md")
                         .OrderBy(f => f, StringComparer.Ordinal))
            {
                var name = System.IO.Path.GetFileNameWithoutExtension(file);
                if (!string.IsNullOrWhiteSpace(name))
                    topics.Add(name);
            }
        }
        catch (Exception)
        {
            // 目录读不了就当没有分类：索引只是附加信息，不该影响会话
        }
        return topics;
    }

    /// <summary>
    /// 从文件改动日记里提取产出指纹：按新到旧、按 SHA256 去重、跳过已被删除的文件、
    /// 跳过临时脚本目录里的脚手架。
    /// 用 <see cref="FileChangeEntry.AfterHash"/>（改动时已经算过，不再重复读盘）。
    /// </summary>
    /// <param name="workingRoot">项目根（用于判定临时目录；省略时不过滤）。</param>
    /// <param name="tempDir">临时脚本目录的相对名（<see cref="AgentSettings.TempDir"/>）。</param>
    internal static List<ArtifactRecord> CollectArtifacts(
        IEnumerable<FileChangeEntry>? entries, int max = MaxArtifactsPerProject,
        string? workingRoot = null, string? tempDir = null)
    {
        var result = new List<ArtifactRecord>();
        if (entries is null) return result;
        var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        foreach (var entry in entries.OrderByDescending(e => e.Id))
        {
            if (result.Count >= Math.Max(1, max)) break;
            if (string.IsNullOrWhiteSpace(entry.AfterHash)) continue;
            if (!seen.Add(entry.AfterHash)) continue;
            if (IsTempScopedArtifact(entry.RelPath, workingRoot, tempDir)) continue;

            long size;
            try
            {
                var info = new FileInfo(entry.FullPath);
                if (!info.Exists) continue;   // 改完又删了：坐标已失效，别登记
                size = info.Length;
            }
            catch (Exception)
            {
                continue;
            }

            result.Add(new ArtifactRecord
            {
                Sha256 = entry.AfterHash,
                Name = entry.RelPath,
                Size = size,
                At = entry.At,
            });
        }
        return result;
    }

    /// <summary>
    /// 扫一遍工作目录**顶层**里「本次会话开始之后才写出来」的文件，作为产出登记。
    ///
    /// 为什么光靠改动日记不够（实测会话 20261126-214748）：PDF→Word 的交付物是
    /// <c>py build.py</c> 用 python-docx 直接写出来的，全程没走 <c>write_file</c>，
    /// <see cref="FileChangeJournal"/> 里根本没有这条记录——索引里这个项目看起来「没产出过东西」，
    /// 而这正是别的项目最想复用的那种成品。改动日记只能看见**经由文件工具**的写入。
    ///
    /// 判据全部是程序能算的：只看顶层（成品通常落在项目根，不去递归几千个源码文件）、
    /// 修改时间 ≥ 会话开始、跳过隐藏文件与临时目录产物、超过 <see cref="MaxHashedArtifactBytes"/>
    /// 的不读盘（只登记名字与大小，SHA256 留空，合并时按名字去重）。
    /// </summary>
    /// <param name="workingRoot">项目根。</param>
    /// <param name="since">会话开始时间；<see cref="DateTime.MinValue"/> 表示不扫描。</param>
    /// <param name="max">最多登记几个（按修改时间倒序取最近的）。</param>
    /// <param name="tempDir">临时脚本目录名（顶层命中的话也跳过）。</param>
    internal static List<ArtifactRecord> CollectFreshFiles(
        string? workingRoot, DateTime since, int max = MaxFreshFiles, string? tempDir = null)
    {
        var result = new List<ArtifactRecord>();
        if (string.IsNullOrWhiteSpace(workingRoot) || since == DateTime.MinValue || max <= 0) return result;

        try
        {
            var root = System.IO.Path.GetFullPath(workingRoot);
            if (!Directory.Exists(root)) return result;

            var candidates = new List<FileInfo>();
            foreach (var path in Directory.EnumerateFiles(root, "*", SearchOption.TopDirectoryOnly))
            {
                var name = System.IO.Path.GetFileName(path);
                if (name.StartsWith('.')) continue;
                if (!string.IsNullOrWhiteSpace(tempDir)
                    && string.Equals(name, tempDir, StringComparison.OrdinalIgnoreCase)) continue;
                if (IsTempScopedArtifact(name, root, tempDir)) continue;
                FileInfo info;
                try { info = new FileInfo(path); if (!info.Exists) continue; }
                catch (Exception) { continue; }
                // 文件系统时间精度按秒，留 2 秒余量避免「刚启动就写」被漏掉
                if (info.LastWriteTime < since.AddSeconds(-2)) continue;
                candidates.Add(info);
            }

            foreach (var info in candidates.OrderByDescending(i => i.LastWriteTime).Take(Math.Max(1, max)))
            {
                var hash = "";
                if (info.Length <= MaxHashedArtifactBytes)
                {
                    try
                    {
                        using var stream = info.OpenRead();
                        hash = Convert.ToHexString(SHA256.HashData(stream));
                    }
                    catch (Exception)
                    {
                        // 读不了（被占用/无权限）就仍登记坐标，SHA256 留空——按名字去重
                    }
                }
                result.Add(new ArtifactRecord
                {
                    Sha256 = hash,
                    Name = System.IO.Path.GetFileName(info.FullName),
                    Size = info.Length,
                    At = info.LastWriteTime,
                });
            }
        }
        catch (Exception)
        {
            // 索引是附加信息：目录读不了就当没有新产出
        }
        return result;
    }

    /// <summary>单次最多登记几个「顶层新文件」（按修改时间倒序）。</summary>
    internal const int MaxFreshFiles = 8;

    /// <summary>超过这个大小的文件不读盘算 SHA256，只登记名字与大小。</summary>
    internal const long MaxHashedArtifactBytes = 256L * 1024 * 1024;

    /// <summary>
    /// 把两批产出合成一批：先前（改动日记，有准确 SHA256），后补（顶层新文件），
    /// SHA256 或文件名重复的只留先出现的那条。纯函数。
    /// </summary>
    internal static List<ArtifactRecord> UnionArtifacts(
        IEnumerable<ArtifactRecord>? first, IEnumerable<ArtifactRecord>? second, int max = MaxArtifactsPerProject)
    {
        var result = new List<ArtifactRecord>();
        var byHash = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        var byName = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        foreach (var artifact in (first ?? []).Concat(second ?? []))
        {
            if (artifact is null) continue;
            if (!string.IsNullOrWhiteSpace(artifact.Sha256) && !byHash.Add(artifact.Sha256)) continue;
            if (!string.IsNullOrWhiteSpace(artifact.Name) && !byName.Add(artifact.Name)) continue;
            result.Add(artifact);
            if (result.Count >= Math.Max(1, max)) break;
        }
        return result;
    }

    /// <summary>
    /// 该产出坐标是否落在**临时脚本目录**（Agent 自己的脚手架，不是交付物）。
    ///
    /// 为什么必须过滤（实测会话 20261126-135729）：那次 148 步的 PDF→Word 任务写了 23 个核对脚本，
    /// 收尾登记出 45 条产出，其中 **44 条是 `.agent-tmp\*.py`**，真正的交付物只有 1 条。
    /// 而 <see cref="FormatOverview"/> 每个项目只展示前 3 条——别的项目进来看到的全是脚本噪音，
    /// 恰恰看不到「这个项目产出过什么可复用的成品」。索引是给跨项目复用的，不是改动流水。
    ///
    /// 判定口径与 <c>VerifyReminder.IsTempScopedWrite</c> 一致（前缀比较、大小写不敏感）；
    /// 解析失败按「不是临时目录」处理——宁可多登记一条，也不要把真实产出漏掉。
    /// </summary>
    internal static bool IsTempScopedArtifact(string? name, string? workingRoot, string? tempDir)
    {
        if (string.IsNullOrWhiteSpace(name)
            || string.IsNullOrWhiteSpace(workingRoot)
            || string.IsNullOrWhiteSpace(tempDir))
            return false;
        try
        {
            var full = Path.GetFullPath(Path.IsPathRooted(name) ? name : Path.Combine(workingRoot, name));
            var temp = Path.GetFullPath(Path.Combine(workingRoot, tempDir));
            var prefix = Path.TrimEndingDirectorySeparator(temp) + Path.DirectorySeparatorChar;
            return full.StartsWith(prefix, StringComparison.OrdinalIgnoreCase);
        }
        catch (Exception ex) when (ex is ArgumentException or NotSupportedException
                                      or PathTooLongException or IOException
                                      or UnauthorizedAccessException)
        {
            return false;
        }
    }

    /// <summary>
    /// 剔掉坐标卡里**已经登记的**临时目录产出，返回清掉了几条。
    ///
    /// 光在 <see cref="CollectArtifacts"/> 里过滤新值不够：<see cref="Merge"/> 是并集，
    /// 旧版本写进去的 `.agent-tmp\*.py` 会一直粘在索引里，并挤掉真正的交付物
    /// （<see cref="FormatOverview"/> 每个项目只展示前 3 条）。实测会话 20261126-135729
    /// 一个项目 45 条产出里 44 条是脚手架，只有 1 条是真成品；20261125-0859f379 27 条、
    /// 另一个项目 50 条同样被脚本占满。这里在写入前把旧值也洗一遍，脏数据下次收尾即自愈。
    /// </summary>
    /// <returns>被剔除的条数（0 表示本来就干净）。</returns>
    internal static int PurgeTempScopedArtifacts(
        ProjectRecord? record, string? workingRoot, string? tempDir)
    {
        if (record?.Artifacts is not { Count: > 0 } artifacts) return 0;
        var kept = artifacts
            .Where(a => !IsTempScopedArtifact(a.Name, workingRoot, tempDir))
            .ToList();
        var removed = artifacts.Count - kept.Count;
        if (removed > 0) record.Artifacts = kept;
        return removed;
    }

    // ---------------------------------------------------------------
    // 渲染（注入系统提示）
    // ---------------------------------------------------------------

    /// <summary>
    /// 把其他项目的坐标卡渲染成系统提示里的一节。没有其他项目时返回空串（调用方据此不注入）。
    /// 刻意只给**线索**（在哪、做过什么、产出指纹），不给结论——同类文件必须自己比 SHA256 确认。
    /// </summary>
    /// <param name="others"><see cref="ReadOthers"/> 的结果（已排序、已过滤）。</param>
    /// <param name="indexDir">索引目录（用于反推其他项目的状态根，给出知识库原文路径）。</param>
    /// <param name="max">最多列几个项目。</param>
    /// <param name="maxChars">
    /// 整节的字符上限。系统提示每轮全文发送，项目多的机器上这一节不能无限长——
    /// 超出就从最旧的开始截断（<paramref name="others"/> 已按最近活动倒序）。
    /// </param>
    internal static string FormatOverview(
        IReadOnlyList<ProjectRecord>? others, string indexDir,
        int max = MaxProjectsInPrompt, int maxChars = MaxOverviewChars)
    {
        if (others is null || others.Count == 0)
            return "";

        var baseDir = "";
        try { baseDir = System.IO.Path.GetDirectoryName(System.IO.Path.GetFullPath(indexDir)) ?? ""; }
        catch (Exception) { /* 路径非法时只是不给知识库绝对路径 */ }

        var sb = new StringBuilder();
        sb.Append($"本机另有 {others.Count} 个项目做过事的记录（程序维护的跨项目索引，只记坐标不记正文）。")
          .Append("遇到不熟悉或卡住的东西（逆向、解包、某格式读写、某工具怎么装），**先看一眼这里有没有做过**，别从零摸索：");

        var shown = 0;
        foreach (var p in others.Take(Math.Max(1, max)))
        {
            if (shown > 0 && sb.Length >= maxChars) break;
            shown++;
            sb.Append("\n- ").Append(string.IsNullOrWhiteSpace(p.Path) ? p.Key : p.Path)
              .Append("（").Append(DescribeAge(p.LastActive)).Append('）');
            if (!string.IsNullOrWhiteSpace(p.Title))
                sb.Append(" 会话「").Append(p.Title).Append('」');

            if (p.KnowledgeTopics.Count > 0)
            {
                sb.Append("\n    知识分类：").Append(string.Join("、", p.KnowledgeTopics.Take(MaxTopicsInPrompt)));
                if (p.KnowledgeTopics.Count > MaxTopicsInPrompt)
                    sb.Append($" 等 {p.KnowledgeTopics.Count} 个");
                if (KnowledgeDirOf(baseDir, p.Key) is { } knowledgeDir)
                    sb.Append("（原文目录 ").Append(knowledgeDir).Append('）');
            }

            if (p.Artifacts.Count > 0)
            {
                // 脚本产出的大文件没有哈希（不读盘）；写「文件较大，未算哈希」比留个空位诚实
                var items = p.Artifacts.Take(3)
                    .Select(a => string.IsNullOrWhiteSpace(a.Sha256)
                        ? $"{a.Name}（{FormatSize(a.Size)}，未算哈希）"
                        : $"{a.Name}（sha256 {ShortHash(a.Sha256)}，{FormatSize(a.Size)}）");
                sb.Append("\n    产出：").Append(string.Join("；", items));
                if (p.Artifacts.Count > 3)
                    sb.Append($"；另有 {p.Artifacts.Count - 3} 个");
            }

            if (p.Directories.Count > 0)
            {
                sb.Append("\n    涉及目录：").Append(string.Join("、", p.Directories.Take(3)));
                if (p.Directories.Count > 3) sb.Append(" 等");
            }
        }

        if (others.Count > shown)
            sb.Append($"\n- 另有 {others.Count - shown} 个项目未列出");

        sb.Append("\n复用方式：上面的绝对路径可以直接 read_file（工作目录之外的目录会问一次授权）；")
          .Append("但**不要照搬结论**——同类文件先比 SHA256、同类任务先看当时的条件，确认是同一样东西再复用。");
        return sb.ToString();
    }

    /// <summary>
    /// 某个项目的知识库目录。两种布局都要认：
    /// 默认布局是 <c>&lt;BaseDir&gt;/&lt;项目键&gt;/knowledge</c>（每个项目一个状态根）；
    /// 配置了 <c>StateDir</c> 时所有项目共用同一个状态根，知识库就在 <c>&lt;BaseDir&gt;/knowledge</c>。
    /// 优先返回实际存在的那个，都不存在时按默认布局给路径（提示里宁可给个路径让模型去试）。
    /// </summary>
    private static string? KnowledgeDirOf(string baseDir, string key)
    {
        if (string.IsNullOrWhiteSpace(baseDir))
            return null;

        var perProject = string.IsNullOrWhiteSpace(key)
            ? null
            : System.IO.Path.Combine(baseDir, key, "knowledge");
        var shared = System.IO.Path.Combine(baseDir, "knowledge");
        try
        {
            if (shared != null && Directory.Exists(shared)) return shared;
            if (perProject is not null && Directory.Exists(perProject)) return perProject;
        }
        catch (Exception)
        {
            // 路径非法/无权限时退回默认布局
        }
        return perProject ?? shared;
    }

    /// <summary>「今天 / 昨天 / N 天前 / 具体日期」。纯函数，便于测试与系统提示前缀稳定（按天变化）。</summary>
    internal static string DescribeAge(DateTime at, DateTime? now = null)
    {
        if (at == default) return "时间未知";
        var days = ((now ?? DateTime.Now).Date - at.Date).Days;
        if (days <= 0) return "今天";
        if (days == 1) return "昨天";
        if (days < 30) return $"{days} 天前";
        return at.ToString("yyyy-MM-dd");
    }

    /// <summary>SHA256 只显示前 12 位：够人眼看、够模型比对提示。</summary>
    internal static string ShortHash(string? sha256)
    {
        if (string.IsNullOrWhiteSpace(sha256)) return "";
        var value = sha256.Trim().ToLowerInvariant();
        return value.Length <= 12 ? value : value[..12];
    }

    private static string FormatSize(long bytes)
    {
        if (bytes >= 1024L * 1024 * 1024) return $"{bytes / 1024.0 / 1024.0 / 1024.0:F1} GB";
        if (bytes >= 1024 * 1024) return $"{bytes / 1024.0 / 1024.0:F1} MB";
        if (bytes >= 1024) return $"{bytes / 1024.0:F0} KB";
        return $"{bytes} B";
    }
}
