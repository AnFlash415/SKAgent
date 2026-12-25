<#
.SYNOPSIS
    SKAgent 本地 CI：构建 + 离线 E2E，任一步失败即非零退出。

.NOTES
    本文件必须保存为 **UTF-8 with BOM**。Windows PowerShell 5.1 读无 BOM 的脚本时
    按系统代码页（GBK）解码，中文注释会拆掉引号导致整段 ParserError——
    实测把中文全变成乱码并报「字符串缺少终止符」。改这个文件时别让编辑器把 BOM 去掉。

.DESCRIPTION
    不依赖 pwsh、不接 GitHub Actions，Windows PowerShell 5.1 可直接跑：

        powershell -NoProfile -ExecutionPolicy Bypass -File scripts\ci.ps1

    只做两件事（外加可选的发布冒烟）：
      1. dotnet build SKAgent.slnx -c Release —— 有错误即失败；
      2. dotnet run --project E2ETest -c Release --no-build -- --plugin
         —— 解析离线用例结果，有失败项即失败。

    警告不设 -warnaserror：Directory.Build.props 刻意没有整体提级
    （实测 latest-recommended 约 1800 条，多是既有写法）。要收紧就逐条
    评估后点名，别在这里一刀切。

.PARAMETER Publish
    构建与 E2E 都通过后，额外跑 self-contained win-x64 r2r 发布并冒烟 --version。

.PARAMETER SkipTests
    只构建，不跑 E2E（改文档、纯排版调整时用）。

.EXAMPLE
    .\scripts\ci.ps1
    .\scripts\ci.ps1 -Publish
#>
param(
    [switch]$Publish,
    [switch]$SkipTests
)

$ErrorActionPreference = 'Stop'

# 原生命令输出是 UTF-8，5.1 默认按控制台代码页解码会把中文打成乱码。
try { [Console]::OutputEncoding = [System.Text.Encoding]::UTF8 } catch { }
$OutputEncoding = [System.Text.Encoding]::UTF8

$root = Split-Path -Parent $PSScriptRoot
$logDir = Join-Path $root 'artifacts\ci'
if (-not (Test-Path $logDir)) { New-Item -ItemType Directory -Path $logDir -Force | Out-Null }

function Write-Step([string]$text) { Write-Host "`n==> $text" -ForegroundColor Cyan }
function Write-Ok([string]$text) { Write-Host "    $text" -ForegroundColor Green }
function Write-Bad([string]$text) { Write-Host "    $text" -ForegroundColor Red }

<#
    跑一个原生命令并把 stdout/stderr 分别落到文件（5.1 下对原生 exe 用 2>&1
    会把每行 stderr 包成 NativeCommandError 并让 $? 变假，即使退出码是 0）。
#>
function Invoke-Native {
    param(
        [Parameter(Mandatory)][string]$FilePath,
        [Parameter(Mandatory)][string[]]$Arguments,
        [Parameter(Mandatory)][string]$OutFile
    )
    $errFile = "$OutFile.err"
    Remove-Item $OutFile, $errFile -ErrorAction SilentlyContinue

    # Start-Process 的 -ArgumentList 不做引号处理：含空格的参数必须自己包。
    $quoted = $Arguments | ForEach-Object {
        if ($_ -match '\s') { '"' + ($_ -replace '"', '\"') + '"' } else { $_ }
    }

    $proc = Start-Process -FilePath $FilePath -ArgumentList $quoted `
        -NoNewWindow -Wait -PassThru `
        -RedirectStandardOutput $OutFile -RedirectStandardError $errFile

    $stdout = if (Test-Path $OutFile) { Get-Content $OutFile -Encoding UTF8 -Raw } else { '' }
    $stderr = if (Test-Path $errFile) { Get-Content $errFile -Encoding UTF8 -Raw } else { '' }
    return [pscustomobject]@{
        ExitCode = $proc.ExitCode
        Stdout   = if ($null -eq $stdout) { '' } else { $stdout }
        Stderr   = if ($null -eq $stderr) { '' } else { $stderr }
    }
}

$dotnet = (Get-Command dotnet -ErrorAction SilentlyContinue).Source
if (-not $dotnet) {
    Write-Bad '找不到 dotnet；请先安装 .NET 10 SDK 并确保它在 PATH 上。'
    exit 2
}

# ------------------------------------------------------------------
# 1. 构建
# ------------------------------------------------------------------
Write-Step "构建 SKAgent.slnx -c Release"
$build = Invoke-Native -FilePath $dotnet `
    -Arguments @('build', (Join-Path $root 'SKAgent.slnx'), '-c', 'Release', '-nologo') `
    -OutFile (Join-Path $logDir 'build.log')

# 只给结论不给整屏 MSBuild 输出：失败时才把错误摘出来。
$buildErrors = @($build.Stdout -split "`r?`n" | Where-Object { $_ -match ':\s*error\s' })
if ($build.ExitCode -ne 0) {
    Write-Bad "构建失败（exit=$($build.ExitCode)），完整日志：$logDir\build.log"
    $buildErrors | Select-Object -First 20 | ForEach-Object { Write-Bad $_ }
    if ($build.Stderr.Trim()) { Write-Bad $build.Stderr.Trim() }
    exit 1
}
$warnCount = @($build.Stdout -split "`r?`n" | Where-Object { $_ -match ':\s*warning\s' }).Count
Write-Ok "构建通过（警告 $warnCount 条；不阻塞，收紧请逐条点名 WarningsAsErrors）"

# ------------------------------------------------------------------
# 2. 离线 E2E
# ------------------------------------------------------------------
if ($SkipTests) {
    Write-Step '跳过 E2E（-SkipTests）'
}
else {
    Write-Step '离线 E2E（E2ETest -- --plugin）'
    $e2e = Invoke-Native -FilePath $dotnet `
        -Arguments @('run', '--project', (Join-Path $root 'E2ETest\E2ETest.csproj'),
            '-c', 'Release', '--no-build', '--', '--plugin') `
        -OutFile (Join-Path $logDir 'e2e.log')

    $lines = $e2e.Stdout -split "`r?`n"

    # E2E 末尾自己打一行【结果汇总】OK n · FAIL n · SKIP n · 用例组 n（Program.cs 里的 ResultTally）。
    # 只认这一行，不去 grep 用例输出——用例名本身带「失败」二字（`失败识别: OK`），子串匹配会误伤。
    $summary = $lines | Where-Object { $_ -match '结果汇总' } | Select-Object -Last 1
    if ($summary -and $summary -match 'FAIL\s+(\d+)') {
        $failCount = [int]$Matches[1]
        $okCount = if ($summary -match 'OK\s+(\d+)') { [int]$Matches[1] } else { 0 }
        $skipCount = if ($summary -match 'SKIP\s+(\d+)') { [int]$Matches[1] } else { 0 }
        $groupCount = if ($summary -match '用例组\s+(\d+)') { [int]$Matches[1] } else { 0 }
    }
    else {
        Write-Bad "E2E 没有输出【结果汇总】行（exit=$($e2e.ExitCode)），日志：$logDir\e2e.log"
        $e2e.Stderr.Trim() | ForEach-Object { Write-Bad $_ }
        exit 1
    }

    if ($e2e.ExitCode -ne 0 -or $failCount -gt 0) {
        Write-Bad "E2E 失败：用例组 $groupCount · 断言 $okCount OK · FAIL $failCount · SKIP $skipCount（exit=$($e2e.ExitCode)）"
        Write-Bad "完整日志：$logDir\e2e.log"
        $lines | Where-Object { $_ -match ':\s*FAIL$' -or $_ -match '存在失败项' } |
            Select-Object -First 30 | ForEach-Object { Write-Bad $_ }
        if ($e2e.Stderr.Trim()) { Write-Bad $e2e.Stderr.Trim() }
        exit 1
    }
    Write-Ok "E2E 通过：用例组 $groupCount · 断言 $okCount OK · FAIL 0 · SKIP $skipCount"
}

# ------------------------------------------------------------------
# 3. 发布冒烟（可选）
# ------------------------------------------------------------------
if ($Publish) {
    Write-Step '发布 win-x64-r2r'
    $pub = Invoke-Native -FilePath $dotnet `
        -Arguments @('publish', (Join-Path $root 'SKAgent\SKAgent.csproj'),
            '-c', 'Release', '-p:PublishProfile=win-x64-r2r', '-nologo') `
        -OutFile (Join-Path $logDir 'publish.log')
    if ($pub.ExitCode -ne 0) {
        Write-Bad "发布失败（exit=$($pub.ExitCode)），完整日志：$logDir\publish.log"
        exit 1
    }

    $exe = Join-Path $root 'SKAgent\bin\Release\net10.0\publish\win-x64-r2r\SKAgent.exe'
    if (-not (Test-Path $exe)) {
        Write-Bad "发布产物不存在：$exe"
        exit 1
    }
    $ver = Invoke-Native -FilePath $exe -Arguments @('--version') `
        -OutFile (Join-Path $logDir 'version.log')
    if ($ver.ExitCode -ne 0) {
        Write-Bad "产物冒烟失败（--version exit=$($ver.ExitCode)）"
        exit 1
    }
    Write-Ok "发布通过：$(($ver.Stdout -split "`r?`n")[0])"
}

Write-Host "`nCI 全部通过。" -ForegroundColor Green
exit 0
