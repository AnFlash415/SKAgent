using System.Text;

namespace SKAgent.Core;

/// <summary>
/// 原子写入：先写同目录下的临时文件，再整体换上去。
///
/// 直接 <c>File.WriteAllText</c> 有两个坏处：
/// <list type="number">
///   <item>进程在写到一半时退出/断电，目标文件变成半截；</item>
///   <item>读到半截的 JSON 时各 Load 方法都按「没有配置」处理（返回空表），
///         用户下一次改配置触发的 Save 又把原数据整个覆盖掉——数据就此丢失。</item>
/// </list>
/// 这里改成「临时文件 + 原子改名」：要么是旧内容，要么是新内容，不存在中间态。
/// 临时文件放在**同一目录**（跨卷改名不原子），失败时清理掉，不留下垃圾。
///
/// <para>
/// 目标已存在时用 <see cref="File.Replace(string, string, string?)"/> 而不是
/// <see cref="File.Move(string, string, bool)"/> 覆盖：Windows 的 ReplaceFile 会**保留目标文件原有的
/// ACL、属性和创建时间**，只换内容。直接 Move 覆盖会让用户文件继承临时文件的权限，
/// 对系统里那些带自定义 ACL 的文件是破坏性的。
/// </para>
///
/// 编码、BOM 与换行由调用方决定（<paramref name="encoding"/> 决定 BOM，换行沿用已经拼好的文本），
/// 本类只保证「整份内容一次性可见」。
/// </summary>
internal static class AtomicFile
{
    /// <summary>
    /// 写文本（编码含 BOM 时照写 BOM，与原来的 <see cref="File.WriteAllText(string, string?, Encoding)"/> 一致）。
    /// <paramref name="contents"/> 为 null 时写空文件，与 BCL 行为对齐。
    /// </summary>
    internal static void WriteAllText(string path, string? contents, Encoding encoding)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(path);
        ArgumentNullException.ThrowIfNull(encoding);

        WriteCore(path, temp => File.WriteAllText(temp, contents, encoding));
    }

    /// <summary>写字节（用于检查点、撤销快照等无编码概念的内容）。</summary>
    internal static void WriteAllBytes(string path, ReadOnlySpan<byte> bytes)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(path);
        var data = bytes.ToArray();   // 临时文件里要写成 span，闭包拿不到 span
        WriteCore(path, temp => File.WriteAllBytes(temp, data));
    }

    private static void WriteCore(string path, Action<string> writeTemp)
    {
        var directory = Path.GetDirectoryName(Path.GetFullPath(path));
        if (!string.IsNullOrEmpty(directory)) Directory.CreateDirectory(directory);

        // 同目录 + 唯一名字：同卷改名才是原子的，也避免两个进程撞同一个临时文件
        var temp = Path.Combine(directory ?? ".",
            $".{Path.GetFileName(path)}.{Environment.ProcessId:x}.{Interlocked.Increment(ref _counter):x}.tmp");
        try
        {
            writeTemp(temp);

            if (File.Exists(path))
                Replace(temp, path);
            else
                File.Move(temp, path);
        }
        catch
        {
            TryDelete(temp);
            throw;
        }
    }

    private static void Replace(string temp, string path)
    {
        // 只读文件：先去掉只读位（ReplaceFile 对只读目标会失败），换完再恢复
        var attributes = File.GetAttributes(path);
        var readOnly = (attributes & FileAttributes.ReadOnly) != 0;
        if (readOnly) File.SetAttributes(path, attributes & ~FileAttributes.ReadOnly);

        try
        {
            File.Replace(temp, path, destinationBackupFileName: null, ignoreMetadataErrors: true);
        }
        catch (PlatformNotSupportedException)
        {
            // 极少数文件系统（网络盘、某些容器卷）不支持 ReplaceFile，退回「改名覆盖」
            File.Move(temp, path, overwrite: true);
        }
        finally
        {
            if (readOnly && File.Exists(path))
                File.SetAttributes(path, File.GetAttributes(path) | FileAttributes.ReadOnly);
        }
    }

    private static int _counter;

    private static void TryDelete(string path)
    {
        try
        {
            if (File.Exists(path)) File.Delete(path);
        }
        catch (IOException)
        {
            // 清理失败不掩盖真正的写入异常
        }
        catch (UnauthorizedAccessException)
        {
        }
    }
}
