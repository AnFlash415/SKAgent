; Unshipped analyzer release
; https://github.com/dotnet/roslyn-analyzers/blob/main/src/Microsoft.CodeAnalysis.Analyzers/ReleaseTrackingAnalyzers.Help.md

### New Rules

Rule ID | Category | Severity | Notes
--------|----------|----------|-------
SKTG001 | SKAgent.Tools | Error | 工具类型不可访问（private / protected 嵌套类型），生成代码无法引用
SKTG002 | SKAgent.Tools | Warning | 工具方法的参数类型不受支持（ref / out / 指针 / 类型参数 / 不可访问的类型）
SKTG003 | SKAgent.Tools | Warning | 同一类型内工具名重复（大小写不敏感）
SKTG004 | SKAgent.Tools | Warning | 工具方法缺少 [Description]
SKTG005 | SKAgent.Tools | Warning | 泛型类型或泛型方法上的 [Tool] 不受支持
SKTG006 | SKAgent.Tools | Warning | ToolPlugin.FromObject 的参数类型没有任何 [Tool] 方法
SKTG007 | SKAgent.Tools | Warning | [ToolContract] 工具名重复（先到先得，后者被忽略）
