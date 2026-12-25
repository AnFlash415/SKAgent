// netstandard2.0 没有 record / init 需要的 IsExternalInit，补一个内部占位类型。
namespace System.Runtime.CompilerServices
{
    internal static class IsExternalInit
    {
    }
}
