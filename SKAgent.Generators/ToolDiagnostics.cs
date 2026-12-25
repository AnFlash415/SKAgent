using System.Collections.Generic;
using Microsoft.CodeAnalysis;

namespace SKAgent.Generators;

/// <summary>生成器诊断（发布记录见 AnalyzerReleases.Unshipped.md）。</summary>
internal static class ToolDiagnostics
{
    private const string Category = "SKAgent.Tools";

    public static readonly DiagnosticDescriptor InaccessibleType = new(
        "SKTG001",
        "工具类型不可访问",
        "类型 '{0}' 含 [Tool] 方法，但它（或外层类型）是 private / protected，生成的工具描述符无法引用；请改为 internal 或 public",
        Category, DiagnosticSeverity.Error, isEnabledByDefault: true);

    public static readonly DiagnosticDescriptor UnsupportedParameter = new(
        "SKTG002",
        "工具参数类型不受支持",
        "工具 '{0}' 的参数 '{1}' 不受支持：{2}；该工具不会被生成",
        Category, DiagnosticSeverity.Warning, isEnabledByDefault: true);

    public static readonly DiagnosticDescriptor DuplicateToolName = new(
        "SKTG003",
        "工具名重复",
        "类型 '{0}' 中工具名 '{1}' 重复（大小写不敏感）；注册插件时会抛异常",
        Category, DiagnosticSeverity.Warning, isEnabledByDefault: true);

    public static readonly DiagnosticDescriptor MissingDescription = new(
        "SKTG004",
        "工具缺少描述",
        "工具 '{0}' 没有 [Description]，模型只能凭名字猜用途",
        Category, DiagnosticSeverity.Warning, isEnabledByDefault: true);

    public static readonly DiagnosticDescriptor GenericNotSupported = new(
        "SKTG005",
        "泛型工具不受支持",
        "'{0}' 是泛型类型或泛型方法，[Tool] 不会被生成",
        Category, DiagnosticSeverity.Warning, isEnabledByDefault: true);

    public static readonly DiagnosticDescriptor NoToolsOnType = new(
        "SKTG006",
        "插件类型没有工具",
        "类型 '{0}' 及其基类没有任何 [Tool] 方法，ToolPlugin.FromObject 运行时会抛异常",
        Category, DiagnosticSeverity.Warning, isEnabledByDefault: true);

    public static readonly DiagnosticDescriptor DuplicateContract = new(
        "SKTG007",
        "工具契约重复",
        "工具 '{0}' 已有 [ToolContract]，这一处会被忽略（先到先得）",
        Category, DiagnosticSeverity.Warning, isEnabledByDefault: true);

    private static readonly Dictionary<string, DiagnosticDescriptor> All = new()
    {
        [InaccessibleType.Id] = InaccessibleType,
        [UnsupportedParameter.Id] = UnsupportedParameter,
        [DuplicateToolName.Id] = DuplicateToolName,
        [MissingDescription.Id] = MissingDescription,
        [GenericNotSupported.Id] = GenericNotSupported,
        [NoToolsOnType.Id] = NoToolsOnType,
        [DuplicateContract.Id] = DuplicateContract,
    };

    public static DiagnosticDescriptor ById(string id) => All[id];
}
