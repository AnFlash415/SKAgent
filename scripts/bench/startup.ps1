<#
  启动耗时/内存/体积基准（路线 C：移除 Semantic Kernel 前后对比用）。

  用法：
    powershell -ExecutionPolicy Bypass -File scripts/bench/startup.ps1 -Exe <发布目录>\SKAgent.exe
    （-Runs 次数，默认 10；-Port 假网关端口，默认 18999）
    发布目录例如 SKAgent\bin\Release\net10.0\publish\win-x64-r2r

  测三项，均取中位数：
    1. --version 冷启动耗时（不组装工具表与系统提示，只看运行时 + 入口）
    2. -p 无界面一轮的总耗时：对本机假网关（FakeGateway.cs，立即回 "OK"），
       所以耗时 = 进程启动 + 配置/工具/系统提示组装 + 一次请求往返，与模型快慢无关
    3. -p 那一轮进程的峰值工作集
  外加发布目录总体积。
  工作目录用一个空的临时目录，避免项目约定/技能目录的大小影响结果。
#>
param(
    [Parameter(Mandatory = $true)][string]$Exe,
    [int]$Runs = 10,
    [int]$Port = 18999
)

$ErrorActionPreference = 'Stop'
$exePath = (Resolve-Path $Exe).Path
$publishDir = Split-Path $exePath -Parent
$gatewaySrc = Join-Path $PSScriptRoot 'FakeGateway.cs'

$work = Join-Path ([IO.Path]::GetTempPath()) ("skagent-bench-" + [Guid]::NewGuid().ToString('N').Substring(0, 8))
New-Item -ItemType Directory -Force $work | Out-Null
$settings = Join-Path $work 'bench-settings.json'
"{ `"BaseUrl`": `"http://127.0.0.1:$Port/v1`", `"ApiKey`": `"bench`", `"Model`": `"fake`", `"McpServers`": [] }" |
    Out-File -Encoding ascii $settings

# 假网关先编译好再计时（dotnet run 文件程序首次会构建）
$gateway = Start-Process dotnet -ArgumentList @('run', $gatewaySrc, '--', $Port) -PassThru -WindowStyle Hidden
$deadline = (Get-Date).AddSeconds(120)
while ($true) {
    try { $c = New-Object Net.Sockets.TcpClient('127.0.0.1', $Port); $c.Close(); break }
    catch { if ((Get-Date) -gt $deadline) { throw "假网关 120 秒内没有起来" }; Start-Sleep -Milliseconds 300 }
}

function Measure-Run([string[]]$arguments) {
    $psi = New-Object Diagnostics.ProcessStartInfo $exePath
    # PS 5.1 跑在 .NET Framework 上，没有 ArgumentList，只能拼命令行（参数都不含引号）
    $psi.Arguments = ($arguments | ForEach-Object { '"' + $_ + '"' }) -join ' '
    $psi.WorkingDirectory = $work
    $psi.UseShellExecute = $false
    $psi.RedirectStandardOutput = $true
    $psi.RedirectStandardError = $true
    $psi.RedirectStandardInput = $true
    $sw = [Diagnostics.Stopwatch]::StartNew()
    $p = [Diagnostics.Process]::Start($psi)
    $p.StandardInput.Close()
    $peak = 0
    $outTask = $p.StandardOutput.ReadToEndAsync()
    $errTask = $p.StandardError.ReadToEndAsync()
    while (-not $p.HasExited) {
        try { $p.Refresh(); if ($p.PeakWorkingSet64 -gt $peak) { $peak = $p.PeakWorkingSet64 } } catch { }
        Start-Sleep -Milliseconds 5
    }
    $p.WaitForExit()
    $sw.Stop()
    [pscustomobject]@{ Ms = $sw.Elapsed.TotalMilliseconds; PeakMB = [math]::Round($peak / 1MB, 1); Exit = $p.ExitCode; Out = $outTask.Result; Err = $errTask.Result }
}

function Median([double[]]$xs) {
    $s = $xs | Sort-Object
    if ($s.Count % 2) { return $s[[int][math]::Floor($s.Count / 2)] }
    return ($s[$s.Count / 2 - 1] + $s[$s.Count / 2]) / 2
}

try {
    # 预热一次（磁盘缓存），不计入
    [void](Measure-Run @('--version'))
    [void](Measure-Run @('-p', 'hi', '--no-session-persistence', '--settings', $settings))

    $ver = 1..$Runs | ForEach-Object { Measure-Run @('--version') }
    $print = 1..$Runs | ForEach-Object { Measure-Run @('-p', 'hi', '--no-session-persistence', '--settings', $settings) }

    $bad = $print | Where-Object { $_.Exit -ne 0 -or $_.Out -notmatch 'OK' }
    if ($bad) {
        Write-Host "-p 运行异常（退出码 $($bad[0].Exit)）："
        Write-Host $bad[0].Out
        Write-Host $bad[0].Err
        exit 1
    }

    $sizeMB = [math]::Round(((Get-ChildItem $publishDir -Recurse -File | Measure-Object Length -Sum).Sum) / 1MB, 1)
    $files = (Get-ChildItem $publishDir -Recurse -File).Count
    # AOT 的 .pdb 是本机符号（约 90 MB），不随程序分发，单列一行
    $noPdbMB = [math]::Round(((Get-ChildItem $publishDir -Recurse -File | Where-Object Extension -ne '.pdb' | Measure-Object Length -Sum).Sum) / 1MB, 1)

    Write-Host ("exe            : {0}" -f $exePath)
    Write-Host ("--version      : {0:N0} ms（中位数，{1} 次）" -f (Median ($ver | ForEach-Object Ms)), $Runs)
    Write-Host ("-p 一轮        : {0:N0} ms（中位数，{1} 次）" -f (Median ($print | ForEach-Object Ms)), $Runs)
    Write-Host ("-p 峰值工作集  : {0:N1} MB（中位数）" -f (Median ($print | ForEach-Object PeakMB)))
    Write-Host ("发布目录       : {0} MB，{1} 个文件" -f $sizeMB, $files)
    Write-Host ("  不含 .pdb    : {0} MB" -f $noPdbMB)
}
finally {
    if ($gateway -and -not $gateway.HasExited) {
        # dotnet run 会再拉起真正的网关进程，按端口找到它一起结束
        Get-NetTCPConnection -LocalPort $Port -State Listen -ErrorAction SilentlyContinue |
            ForEach-Object { Stop-Process -Id $_.OwningProcess -Force -ErrorAction SilentlyContinue }
        Stop-Process -Id $gateway.Id -Force -ErrorAction SilentlyContinue
    }
    Remove-Item -Recurse -Force $work -ErrorAction SilentlyContinue
}
