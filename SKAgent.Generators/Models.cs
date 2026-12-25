using System;
using System.Collections;
using System.Collections.Generic;
using System.Collections.Immutable;
using System.Linq;
using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.Text;

namespace SKAgent.Generators;

// 增量生成器的中间模型：只放字符串 / 值类型，保证可比较（输入没变时整条流水线命中缓存，不重新生成）。

/// <summary>按值比较的不可变数组（ImmutableArray 本身按引用比较，会让增量缓存失效）。</summary>
internal readonly struct EquatableArray<T> : IEquatable<EquatableArray<T>>, IEnumerable<T>
    where T : IEquatable<T>
{
    private readonly ImmutableArray<T> _items;

    public EquatableArray(ImmutableArray<T> items) => _items = items;

    public EquatableArray(IEnumerable<T> items) => _items = items.ToImmutableArray();

    public ImmutableArray<T> Items => _items.IsDefault ? ImmutableArray<T>.Empty : _items;

    public int Length => Items.Length;

    public T this[int index] => Items[index];

    public bool Equals(EquatableArray<T> other) => Items.SequenceEqual(other.Items);

    public override bool Equals(object? obj) => obj is EquatableArray<T> other && Equals(other);

    public override int GetHashCode()
    {
        var hash = 17;
        foreach (var item in Items) hash = unchecked(hash * 31 + (item?.GetHashCode() ?? 0));
        return hash;
    }

    public IEnumerator<T> GetEnumerator() => ((IEnumerable<T>)Items).GetEnumerator();

    IEnumerator IEnumerable.GetEnumerator() => GetEnumerator();
}

/// <summary>可比较的位置（Location 不适合放进增量模型）。</summary>
internal sealed record LocationInfo(string FilePath, TextSpan Span, LinePositionSpan LineSpan)
{
    public static LocationInfo? From(Location? location)
    {
        if (location is null || location.SourceTree is null) return null;
        return new LocationInfo(location.SourceTree.FilePath, location.SourceSpan, location.GetLineSpan().Span);
    }
}

/// <summary>
/// 源码位置：相等性只看位置值（<see cref="LocationInfo"/>），另外捎带真实的 <see cref="Location"/> 用于报告诊断——
/// 只有绑定到 SyntaxTree 的位置才受 <c>#pragma warning disable</c> 约束，<c>Location.Create(path, …)</c> 造出的外部位置不受。
/// </summary>
internal sealed class SourceLocation : IEquatable<SourceLocation>
{
    private readonly Location _location;

    private SourceLocation(Location location, LocationInfo info)
    {
        _location = location;
        Info = info;
    }

    public LocationInfo Info { get; }

    public static SourceLocation? From(Location? location)
        => LocationInfo.From(location) is { } info ? new SourceLocation(location!, info) : null;

    public Location ToLocation() => _location;

    public bool Equals(SourceLocation? other) => other is not null && Info.Equals(other.Info);

    public override bool Equals(object? obj) => Equals(obj as SourceLocation);

    public override int GetHashCode() => Info.GetHashCode();
}

/// <summary>待报告的诊断（描述符按 Id 查表，参数都是字符串）。</summary>
internal sealed record DiagnosticInfo(string Id, SourceLocation? Location, EquatableArray<string> Arguments)
{
    public Diagnostic ToDiagnostic()
        => Diagnostic.Create(ToolDiagnostics.ById(Id), Location?.ToLocation(), Arguments.Items.Cast<object>().ToArray());
}

/// <summary>返回值形态，决定生成的调用代码怎么取结果。</summary>
internal enum ReturnShape
{
    Void,
    Value,
    Task,
    TaskOfT,
    ValueTask,
    ValueTaskOfT,
}

/// <summary>一个方法参数（CancellationToken 也在列，生成时直接传令牌）。</summary>
internal sealed record ParameterModel(
    string Name,
    string TypeName,
    bool IsCancellationToken,
    string Description,
    bool HasDefault,
    string DefaultLiteral,
    string Schema);

/// <summary>一个 [Tool] 方法。</summary>
internal sealed record ToolMethodModel(
    string TypeName,
    string TypeDisplay,
    int MemberIndex,
    string ToolName,
    string MethodName,
    bool IsStatic,
    bool DirectCall,
    string ReturnTypeName,
    ReturnShape ReturnShape,
    string Description,
    EquatableArray<ParameterModel> Parameters,
    string Schema,
    bool CanGenerate,
    SourceLocation? Location,
    EquatableArray<DiagnosticInfo> Diagnostics);

/// <summary>一条 [ToolContract]：工具名 + 重建特性实例的 C# 表达式。</summary>
internal sealed record ContractModel(string ToolName, string CreationExpression, SourceLocation? Location);
