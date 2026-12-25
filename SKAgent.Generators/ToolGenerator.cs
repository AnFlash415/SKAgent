using System;
using System.Collections.Generic;
using System.Collections.Immutable;
using System.Linq;
using System.Text;
using System.Threading;
using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.CSharp;
using Microsoft.CodeAnalysis.CSharp.Syntax;

namespace SKAgent.Generators;

/// <summary>
/// 工具注册源生成器，替代运行时反射：
/// <list type="number">
///   <item><c>GeneratedToolFactories</c>（SKAgent.Llm）：类型 → 工厂。工厂按声明顺序产出该类型自己声明的 [Tool] 函数，
///         参数元数据与 Schema 都是编译期常量，绑定逐参数调用 <c>ToolBinder.Bind&lt;T&gt;</c>，调用是直接方法调用
///         （private / protected 方法走 <c>[UnsafeAccessor]</c>），没有 MethodInfo.Invoke 与装箱参数数组。</item>
///   <item><c>ToolContracts.GeneratedContracts()</c>（SKAgent.Plugins）：[ToolContract] 表，替代 <c>Assembly.GetTypes()</c> 扫描。</item>
///   <item>诊断 SKTG001–007（见 AnalyzerReleases.Unshipped.md）。</item>
/// </list>
/// 只在编译里存在对应的 partial 声明时才生成（声明在 SKAgent/Llm/ToolRegistry.cs 与 SKAgent/Plugins/ToolContract.cs）。
/// </summary>
[Generator(LanguageNames.CSharp)]
public sealed class ToolGenerator : IIncrementalGenerator
{
    private const string ToolAttributeName = "SKAgent.Llm.ToolAttribute";
    private const string ContractAttributeName = "SKAgent.Plugins.ToolContractAttribute";
    private const string ToolPluginName = "SKAgent.Llm.ToolPlugin";
    private const string FactoriesTypeName = "SKAgent.Llm.GeneratedToolFactories";
    private const string ContractsTypeName = "SKAgent.Plugins.ToolContracts";

    private static readonly SymbolDisplayFormat TypeFormat = SymbolDisplayFormat.FullyQualifiedFormat;

    public void Initialize(IncrementalGeneratorInitializationContext context)
    {
        var tools = context.SyntaxProvider.ForAttributeWithMetadataName(
                ToolAttributeName,
                static (node, _) => node is MethodDeclarationSyntax,
                static (ctx, ct) => BuildTool(ctx, ct))
            .Where(static m => m is not null)
            .Select(static (m, _) => m!)
            .Collect();
        var hasFactories = context.CompilationProvider
            .Select(static (c, _) => c.GetTypeByMetadataName(FactoriesTypeName) is not null);
        context.RegisterSourceOutput(tools.Combine(hasFactories),
            static (spc, pair) => EmitFactories(spc, pair.Left, pair.Right));

        var contracts = context.SyntaxProvider.ForAttributeWithMetadataName(
                ContractAttributeName,
                static (node, _) => node is MethodDeclarationSyntax,
                static (ctx, ct) => BuildContract(ctx, ct))
            .Where(static m => m is not null)
            .Select(static (m, _) => m!)
            .Collect();
        var hasContracts = context.CompilationProvider
            .Select(static (c, _) => c.GetTypeByMetadataName(ContractsTypeName) is not null);
        context.RegisterSourceOutput(contracts.Combine(hasContracts),
            static (spc, pair) => EmitContracts(spc, pair.Left, pair.Right));

        // SKTG006：ToolPlugin.FromObject(x) 的 x 静态类型上一个 [Tool] 都没有（运行时必抛）
        var fromObject = context.SyntaxProvider.CreateSyntaxProvider(
                static (node, _) => node is InvocationExpressionSyntax
                {
                    Expression: MemberAccessExpressionSyntax { Name.Identifier.ValueText: "FromObject" },
                    ArgumentList.Arguments.Count: > 0,
                },
                static (ctx, ct) => CheckFromObject(ctx, ct))
            .Where(static d => d is not null)
            .Select(static (d, _) => d!);
        context.RegisterSourceOutput(fromObject, static (spc, d) => spc.ReportDiagnostic(d.ToDiagnostic()));
    }

    // ================= [Tool] =================

    private static ToolMethodModel? BuildTool(GeneratorAttributeSyntaxContext ctx, CancellationToken ct)
    {
        if (ctx.TargetSymbol is not IMethodSymbol method || ctx.Attributes.Length == 0) return null;
        ct.ThrowIfCancellationRequested();

        var type = method.ContainingType;
        var location = SourceLocation.From(method.Locations.FirstOrDefault());
        var diagnostics = new List<DiagnosticInfo>();
        var toolName = ToolName(method, ctx.Attributes[0]);
        var canGenerate = true;

        if (IsGenericChain(type) || method.IsGenericMethod)
        {
            diagnostics.Add(Diag(ToolDiagnostics.GenericNotSupported, location, method.ToDisplayString()));
            canGenerate = false;
        }
        else if (!IsAccessible(type))
        {
            diagnostics.Add(Diag(ToolDiagnostics.InaccessibleType, location, type.ToDisplayString()));
            canGenerate = false;
        }

        var parameters = new List<ParameterModel>();
        foreach (var p in method.Parameters)
        {
            if (p.RefKind == RefKind.None && SchemaBuilder.FullName(p.Type) == "System.Threading.CancellationToken")
            {
                parameters.Add(new ParameterModel(p.Name, p.Type.ToDisplayString(TypeFormat), true, "", false, "null", ""));
                continue;
            }

            var reason = UnsupportedReason(p);
            if (reason is not null)
            {
                diagnostics.Add(Diag(ToolDiagnostics.UnsupportedParameter, location, toolName, p.Name, reason));
                canGenerate = false;
                continue;
            }

            var description = SchemaBuilder.DescriptionOf(p) ?? "";
            var hasDefault = p.HasExplicitDefaultValue;
            var defaultValue = hasDefault ? p.ExplicitDefaultValue : null;

            // 默认值说明并进 Schema 描述（与运行时旧版相同：默认值非 null 且文本非空白才加）
            var schemaDescription = description;
            var defaultText = hasDefault ? DefaultText(p.Type, defaultValue) : null;
            if (!string.IsNullOrWhiteSpace(defaultText))
                schemaDescription += (string.IsNullOrWhiteSpace(schemaDescription) ? "" : " ") + $"(default value: {defaultText})";

            parameters.Add(new ParameterModel(
                p.Name,
                p.Type.ToDisplayString(TypeFormat),
                false,
                description,
                hasDefault,
                hasDefault ? DefaultLiteral(p.Type, defaultValue) : "null",
                SchemaBuilder.ForParameter(p.Type, schemaDescription)));
        }

        var shape = ReturnShapeOf(method);
        if (method.ReturnsByRef || method.ReturnsByRefReadonly || !method.ReturnsVoid && !IsAccessible(method.ReturnType))
        {
            diagnostics.Add(Diag(ToolDiagnostics.UnsupportedParameter, location, toolName, "(返回值)", "ref 返回或类型不可访问"));
            canGenerate = false;
        }

        var methodDescription = SchemaBuilder.DescriptionOf(method);
        if (methodDescription is null)
            diagnostics.Add(Diag(ToolDiagnostics.MissingDescription, location, toolName));

        var memberIndex = 0;
        var members = type.GetMembers();
        for (var i = 0; i < members.Length; i++)
        {
            if (!SymbolEqualityComparer.Default.Equals(members[i], method)) continue;
            memberIndex = i;
            break;
        }

        return new ToolMethodModel(
            TypeName: type.ToDisplayString(TypeFormat),
            TypeDisplay: type.ToDisplayString(),
            MemberIndex: memberIndex,
            ToolName: toolName,
            MethodName: method.Name,
            IsStatic: method.IsStatic,
            DirectCall: method.DeclaredAccessibility is Accessibility.Public or Accessibility.Internal or Accessibility.ProtectedOrInternal,
            ReturnTypeName: method.ReturnsVoid ? "void" : method.ReturnType.ToDisplayString(TypeFormat),
            ReturnShape: shape,
            Description: methodDescription ?? "",
            Parameters: new EquatableArray<ParameterModel>(parameters),
            Schema: SchemaBuilder.BuildObject(parameters),
            CanGenerate: canGenerate,
            Location: location,
            Diagnostics: new EquatableArray<DiagnosticInfo>(diagnostics));
    }

    /// <summary>工具名：[Tool] 给了非空白名字就用它，否则取方法名去掉 Async 后缀（与运行时旧版相同）。</summary>
    private static string ToolName(IMethodSymbol method, AttributeData toolAttribute)
    {
        var explicitName = toolAttribute.ConstructorArguments.Length == 1 ? toolAttribute.ConstructorArguments[0].Value as string : null;
        if (!string.IsNullOrWhiteSpace(explicitName)) return explicitName!;
        var name = method.Name;
        return name.EndsWith("Async", StringComparison.Ordinal) && name.Length > "Async".Length
            ? name.Substring(0, name.Length - "Async".Length)
            : name;
    }

    private static string? UnsupportedReason(IParameterSymbol p)
    {
        if (p.RefKind != RefKind.None) return "ref / out / in 参数";
        if (p.Type is IPointerTypeSymbol or IFunctionPointerTypeSymbol) return "指针类型";
        if (p.Type.TypeKind == TypeKind.TypeParameter) return "泛型类型参数";
        if (p.Type.IsRefLikeType) return "ref struct";
        if (!IsAccessible(p.Type)) return "类型不可访问（private / protected 嵌套类型）";
        return null;
    }

    private static ReturnShape ReturnShapeOf(IMethodSymbol method)
    {
        if (method.ReturnsVoid) return ReturnShape.Void;
        return SchemaBuilder.FullName(method.ReturnType) switch
        {
            "System.Threading.Tasks.Task" => ReturnShape.Task,
            "System.Threading.Tasks.Task`1" => ReturnShape.TaskOfT,
            "System.Threading.Tasks.ValueTask" => ReturnShape.ValueTask,
            "System.Threading.Tasks.ValueTask`1" => ReturnShape.ValueTaskOfT,
            _ => ReturnShape.Value,
        };
    }

    /// <summary>默认值的 C# 表达式（装箱后的运行时类型与反射 ParameterInfo.DefaultValue 相同；结构体的 default 补成实例）。</summary>
    private static string DefaultLiteral(ITypeSymbol type, object? value)
    {
        var underlying = SchemaBuilder.NullableUnderlying(type);
        if (value is null)
            return type.IsValueType && underlying is null ? $"default({type.ToDisplayString(TypeFormat)})" : "null";
        var target = underlying ?? type;
        if (target.TypeKind == TypeKind.Enum)
            return $"(({target.ToDisplayString(TypeFormat)})({SchemaBuilder.ConstantLiteral(value)}))";
        return SchemaBuilder.ConstantLiteral(value);
    }

    private static string? DefaultText(ITypeSymbol type, object? value)
    {
        if (value is not null) return SchemaBuilder.DefaultText(value, type);
        // 非 Nullable 结构体的 default：运行时旧版会补出实例再转文本；目前只有 Guid 有意义
        if (type.IsValueType && SchemaBuilder.NullableUnderlying(type) is null && SchemaBuilder.FullName(type) == "System.Guid")
            return "00000000-0000-0000-0000-000000000000";
        return null;
    }

    // ================= [ToolContract] =================

    private static ContractModel? BuildContract(GeneratorAttributeSyntaxContext ctx, CancellationToken ct)
    {
        if (ctx.TargetSymbol is not IMethodSymbol method || ctx.Attributes.Length == 0) return null;
        ct.ThrowIfCancellationRequested();

        // 口径与旧版反射扫描相同：只看公开方法，跳过接口与非静态的抽象类
        if (method.DeclaredAccessibility != Accessibility.Public) return null;
        var type = method.ContainingType;
        if (type.TypeKind == TypeKind.Interface || type.IsAbstract && !type.IsStatic) return null;

        var contract = ctx.Attributes[0];
        if (contract.AttributeConstructor is null || contract.AttributeClass is null) return null;

        // 名字与工具函数一致：有 [Tool] 按 [Tool] 的规则（含去 Async），没有就用方法名
        var toolAttribute = method.GetAttributes()
            .FirstOrDefault(a => SchemaBuilder.FullName(a.AttributeClass) == ToolAttributeName);
        var name = toolAttribute is null ? method.Name : ToolName(method, toolAttribute);

        var sb = new StringBuilder();
        sb.Append("new ").Append(contract.AttributeClass.ToDisplayString(TypeFormat)).Append('(');
        sb.Append(string.Join(", ", contract.ConstructorArguments.Select(SchemaBuilder.TypedConstantLiteral)));
        sb.Append(')');
        if (contract.NamedArguments.Length > 0)
        {
            sb.Append(" { ");
            sb.Append(string.Join(", ", contract.NamedArguments.Select(kv => $"{kv.Key} = {SchemaBuilder.TypedConstantLiteral(kv.Value)}")));
            sb.Append(" }");
        }

        return new ContractModel(name, sb.ToString(), SourceLocation.From(method.Locations.FirstOrDefault()));
    }

    // ================= FromObject 检查 =================

    private static DiagnosticInfo? CheckFromObject(GeneratorSyntaxContext ctx, CancellationToken ct)
    {
        var invocation = (InvocationExpressionSyntax)ctx.Node;
        if (ctx.SemanticModel.GetSymbolInfo(invocation, ct).Symbol is not IMethodSymbol target
            || SchemaBuilder.FullName(target.ContainingType) != ToolPluginName)
            return null;

        var argument = invocation.ArgumentList.Arguments[0].Expression;
        var type = ctx.SemanticModel.GetTypeInfo(argument, ct).Type;
        // 静态类型看不出具体类（object、接口、抽象类、类型参数）就不判
        if (type is not INamedTypeSymbol { TypeKind: TypeKind.Class or TypeKind.Struct, IsAbstract: false } named
            || named.SpecialType == SpecialType.System_Object)
            return null;

        for (ITypeSymbol? current = named; current is not null; current = current.BaseType)
            foreach (var member in current.GetMembers())
                if (member is IMethodSymbol m && m.GetAttributes().Any(a => SchemaBuilder.FullName(a.AttributeClass) == ToolAttributeName))
                    return null;

        return Diag(ToolDiagnostics.NoToolsOnType, SourceLocation.From(argument.GetLocation()), named.ToDisplayString());
    }

    // ================= 输出 =================

    private static void EmitFactories(SourceProductionContext spc, ImmutableArray<ToolMethodModel> tools, bool enabled)
    {
        foreach (var tool in tools)
            foreach (var d in tool.Diagnostics)
                spc.ReportDiagnostic(d.ToDiagnostic());
        if (!enabled) return;

        var types = tools
            .GroupBy(t => t.TypeName, StringComparer.Ordinal)
            .OrderBy(g => g.Key, StringComparer.Ordinal)
            .ToList();

        var sb = new StringBuilder();
        sb.AppendLine("// <auto-generated/>");
        sb.AppendLine("// 由 SKAgent.Generators.ToolGenerator 生成：[Tool] 方法的描述符与无反射调用代码。");
        sb.AppendLine("#nullable enable annotations");
        sb.AppendLine("#nullable disable warnings");
        sb.AppendLine("#pragma warning disable CS1998, CS0612, CS0618");
        sb.AppendLine();
        sb.AppendLine("namespace SKAgent.Llm");
        sb.AppendLine("{");
        sb.AppendLine("    internal static partial class GeneratedToolFactories");
        sb.AppendLine("    {");
        sb.AppendLine("        private static readonly global::System.Collections.Generic.Dictionary<global::System.Type, global::System.Func<object?, global::System.Text.Json.JsonSerializerOptions, global::SKAgent.Llm.ToolFunction[]>> Factories = new()");
        sb.AppendLine("        {");
        var factoryIndex = new Dictionary<string, int>(StringComparer.Ordinal);
        foreach (var group in types)
        {
            if (!group.Any(t => t.CanGenerate)) continue;
            factoryIndex[group.Key] = factoryIndex.Count;
            sb.AppendLine($"            [typeof({group.Key})] = Create_{factoryIndex[group.Key]},");
        }
        sb.AppendLine("        };");
        sb.AppendLine();
        sb.AppendLine("        internal static partial bool TryGet(global::System.Type type, out global::System.Func<object?, global::System.Text.Json.JsonSerializerOptions, global::SKAgent.Llm.ToolFunction[]>? factory)");
        sb.AppendLine("            => Factories.TryGetValue(type, out factory);");

        foreach (var group in types)
        {
            // 同一类型内工具名重复（大小写不敏感）：注册时 ToolPlugin 会抛，提前在编译期报出来
            var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            foreach (var tool in group.OrderBy(t => t.MemberIndex))
                if (!seen.Add(tool.ToolName))
                    spc.ReportDiagnostic(Diag(ToolDiagnostics.DuplicateToolName, tool.Location, tool.TypeDisplay, tool.ToolName).ToDiagnostic());

            if (!factoryIndex.TryGetValue(group.Key, out var index)) continue;
            EmitFactory(sb, index, group.Key, group.Where(t => t.CanGenerate).OrderBy(t => t.MemberIndex).ToList());
        }

        sb.AppendLine("    }");
        sb.AppendLine("}");
        spc.AddSource("ToolFactories.g.cs", sb.ToString());
    }

    private static void EmitFactory(StringBuilder sb, int index, string typeName, List<ToolMethodModel> tools)
    {
        sb.AppendLine();
        sb.AppendLine($"        // {typeName}");
        sb.AppendLine($"        private static global::SKAgent.Llm.ToolFunction[] Create_{index}(object? target, global::System.Text.Json.JsonSerializerOptions options)");
        sb.AppendLine("        {");
        if (tools.Any(t => !t.IsStatic))
            sb.AppendLine($"            var instance = ({typeName})target!;");

        for (var f = 0; f < tools.Count; f++)
        {
            var bindable = tools[f].Parameters.Where(p => !p.IsCancellationToken).ToList();
            for (var p = 0; p < bindable.Count; p++)
            {
                var parameter = bindable[p];
                sb.Append($"            var p{f}_{p} = new global::SKAgent.Llm.ToolParameter {{ ")
                    .Append($"Name = {SchemaBuilder.StringLiteral(parameter.Name)}, ")
                    .Append($"ParameterType = typeof({parameter.TypeName}), ")
                    .Append($"Description = {SchemaBuilder.StringLiteral(parameter.Description)}, ")
                    .Append($"IsRequired = {(parameter.HasDefault ? "false" : "true")}, ")
                    .Append($"HasDefault = {(parameter.HasDefault ? "true" : "false")}, ")
                    .Append($"DefaultValue = {parameter.DefaultLiteral}, ")
                    .Append($"Schema = {SchemaBuilder.StringLiteral(parameter.Schema)} }};")
                    .AppendLine();
            }
        }

        sb.AppendLine("            return new global::SKAgent.Llm.ToolFunction[]");
        sb.AppendLine("            {");
        for (var f = 0; f < tools.Count; f++)
        {
            var tool = tools[f];
            var bindable = 0;
            var parameterArray = string.Join(", ", tool.Parameters.Where(p => !p.IsCancellationToken).Select((_, p) => $"p{f}_{p}"));
            var returnTypeOf = tool.ReturnTypeName == "void" ? "typeof(void)" : $"typeof({tool.ReturnTypeName})";
            sb.AppendLine($"                global::SKAgent.Llm.ToolFunction.FromGenerated(");
            sb.AppendLine($"                    {SchemaBuilder.StringLiteral(tool.ToolName)},");
            sb.AppendLine($"                    {SchemaBuilder.StringLiteral(tool.Description)},");
            sb.AppendLine($"                    new global::SKAgent.Llm.ToolParameter[] {{ {parameterArray} }},");
            sb.AppendLine($"                    {returnTypeOf},");
            sb.AppendLine($"                    {SchemaBuilder.StringLiteral(tool.Schema)},");
            sb.AppendLine("                    async (args, ct) =>");
            sb.AppendLine("                    {");

            var callArguments = new List<string>();
            foreach (var parameter in tool.Parameters)
            {
                if (parameter.IsCancellationToken)
                {
                    callArguments.Add("ct");
                    continue;
                }
                sb.AppendLine($"                        var a{bindable} = global::SKAgent.Llm.ToolBinder.Bind<{parameter.TypeName}>(args, p{f}_{bindable}, options);");
                callArguments.Add($"a{bindable}");
                bindable++;
            }

            var call = tool.DirectCall
                ? $"{(tool.IsStatic ? typeName : "instance")}.{Identifier(tool.MethodName)}({string.Join(", ", callArguments)})"
                : $"Call_{index}_{f}({string.Join(", ", new[] { tool.IsStatic ? "null!" : "instance" }.Concat(callArguments))})";
            sb.AppendLine(tool.ReturnShape switch
            {
                ReturnShape.Void => $"                        {call};\n                        return null;",
                ReturnShape.Value => $"                        return {call};",
                ReturnShape.Task or ReturnShape.ValueTask => $"                        await {call}.ConfigureAwait(false);\n                        return null;",
                _ => $"                        return await {call}.ConfigureAwait(false);",
            });
            sb.AppendLine("                    }),");
        }
        sb.AppendLine("            };");
        sb.AppendLine("        }");

        // 非公开方法：UnsafeAccessor 直接调用（.NET 8+），不走反射
        for (var f = 0; f < tools.Count; f++)
        {
            var tool = tools[f];
            if (tool.DirectCall) continue;
            var kind = tool.IsStatic ? "StaticMethod" : "Method";
            var parameters = new[] { $"{typeName} target" }
                .Concat(tool.Parameters.Select((p, i) => $"{p.TypeName} a{i}"));
            sb.AppendLine();
            sb.AppendLine($"        [global::System.Runtime.CompilerServices.UnsafeAccessor(global::System.Runtime.CompilerServices.UnsafeAccessorKind.{kind}, Name = {SchemaBuilder.StringLiteral(tool.MethodName)})]");
            sb.AppendLine($"        private static extern {tool.ReturnTypeName} Call_{index}_{f}({string.Join(", ", parameters)});");
        }
    }

    private static void EmitContracts(SourceProductionContext spc, ImmutableArray<ContractModel> contracts, bool enabled)
    {
        var kept = new List<ContractModel>();
        var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        foreach (var contract in contracts)
        {
            if (seen.Add(contract.ToolName)) kept.Add(contract);
            else spc.ReportDiagnostic(Diag(ToolDiagnostics.DuplicateContract, contract.Location, contract.ToolName).ToDiagnostic());
        }
        if (!enabled) return;

        var sb = new StringBuilder();
        sb.AppendLine("// <auto-generated/>");
        sb.AppendLine("// 由 SKAgent.Generators.ToolGenerator 生成：[ToolContract] 契约表。");
        sb.AppendLine("#nullable enable annotations");
        sb.AppendLine("#nullable disable warnings");
        sb.AppendLine();
        sb.AppendLine("namespace SKAgent.Plugins");
        sb.AppendLine("{");
        sb.AppendLine("    public static partial class ToolContracts");
        sb.AppendLine("    {");
        sb.AppendLine("        private static partial global::System.Collections.Generic.KeyValuePair<string, global::SKAgent.Plugins.ToolContractAttribute>[] GeneratedContracts()");
        sb.AppendLine("            => new global::System.Collections.Generic.KeyValuePair<string, global::SKAgent.Plugins.ToolContractAttribute>[]");
        sb.AppendLine("            {");
        foreach (var contract in kept)
            sb.AppendLine($"                new({SchemaBuilder.StringLiteral(contract.ToolName)}, {contract.CreationExpression}),");
        sb.AppendLine("            };");
        sb.AppendLine("    }");
        sb.AppendLine("}");
        spc.AddSource("ToolContracts.g.cs", sb.ToString());
    }

    // ================= 工具函数 =================

    private static DiagnosticInfo Diag(DiagnosticDescriptor descriptor, SourceLocation? location, params string[] arguments)
        => new(descriptor.Id, location, new EquatableArray<string>(arguments));

    private static string Identifier(string name)
        => SyntaxFacts.GetKeywordKind(name) != SyntaxKind.None ? "@" + name : name;

    private static bool IsGenericChain(INamedTypeSymbol type)
    {
        for (var current = type; current is not null; current = current.ContainingType)
            if (current.TypeParameters.Length > 0) return true;
        return false;
    }

    /// <summary>生成代码（同一程序集、无继承关系的类）能否引用该类型。</summary>
    private static bool IsAccessible(ITypeSymbol type)
    {
        switch (type)
        {
            case IArrayTypeSymbol array:
                return IsAccessible(array.ElementType);
            case IPointerTypeSymbol or IFunctionPointerTypeSymbol or ITypeParameterSymbol:
                return false;
            case INamedTypeSymbol named:
                for (var current = named; current is not null; current = current.ContainingType)
                    if (current.DeclaredAccessibility is Accessibility.Private or Accessibility.Protected or Accessibility.ProtectedAndInternal)
                        return false;
                return named.TypeArguments.All(IsAccessible);
            default:
                return true;
        }
    }
}
