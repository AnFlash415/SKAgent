#!/usr/bin/env bash
# SKAgent 本地 CI（Linux / macOS）。与 scripts/ci.ps1 同口径：
#   build → 离线 E2E → 可选发布冒烟，任一步失败即非零退出。
#
# 用法：
#   ./scripts/ci.sh
#   ./scripts/ci.sh --publish
#   ./scripts/ci.sh --skip-tests
#
# 注意：
#   - 发布目标是 self-contained win-x64，非 Windows 上 --publish 会跳过（并说明原因）；
#   - 离线 E2E 套件目前面向 Windows 本地环境（大量用例依赖 cmd 脚本与中文代码页），
#     非 Windows 上默认跳过 E2E，只做构建。
set -euo pipefail

root="$(cd "$(dirname "${BASH_SOURCE[0]}")/.." && pwd)"
log_dir="$root/artifacts/ci"
mkdir -p "$log_dir"

publish=false
skip_tests=false
for arg in "$@"; do
  case "$arg" in
    --publish) publish=true ;;
    --skip-tests) skip_tests=true ;;
    -h|--help) sed -n '2,12p' "${BASH_SOURCE[0]}"; exit 0 ;;
    *) echo "未知参数：$arg" >&2; exit 2 ;;
  esac
done

command -v dotnet >/dev/null 2>&1 || { echo "找不到 dotnet；请先安装 .NET 10 SDK。" >&2; exit 2; }

echo
echo "==> 构建 SKAgent.slnx -c Release"
if ! dotnet build "$root/SKAgent.slnx" -c Release -nologo >"$log_dir/build.log" 2>&1; then
  echo "    构建失败，完整日志：$log_dir/build.log" >&2
  grep -E ':\s*error\s' "$log_dir/build.log" | head -20 >&2 || tail -30 "$log_dir/build.log" >&2
  exit 1
fi
warns=$(grep -cE ':\s*warning\s' "$log_dir/build.log" || true)
echo "    构建通过（警告 ${warns:-0} 条；不阻塞）"

is_windows() {
  case "$(uname -s)" in
    Windows_NT|MINGW*|MSYS*|CYGWIN*) return 0 ;;
    *) return 1 ;;
  esac
}

if $skip_tests; then
  echo "==> 跳过 E2E（--skip-tests）"
elif ! is_windows; then
  echo "==> 跳过 E2E：离线套件面向 Windows 本地环境（$(uname -s) 上大量用例依赖 cmd 脚本与中文代码页）"
else
  echo "==> 离线 E2E（E2ETest -- --plugin）"
  set +e
  dotnet run --project "$root/E2ETest/E2ETest.csproj" -c Release --no-build -- --plugin \
    >"$log_dir/e2e.log" 2>&1
  e2e_exit=$?
  set -e

  # 只认 E2E 自己打的【结果汇总】行（Program.cs 的 ResultTally）。
  # 不去 grep 用例输出：用例名本身带「失败」二字（`失败识别: OK`），子串匹配会误伤。
  summary="$(grep '结果汇总' "$log_dir/e2e.log" | tail -1 || true)"
  if [ -z "$summary" ]; then
    echo "    E2E 没有输出【结果汇总】行（exit=$e2e_exit），完整日志：$log_dir/e2e.log" >&2
    exit 1
  fi
  echo "    $summary"
  fails="$(printf '%s' "$summary" | sed -nE 's/.*FAIL[[:space:]]+([0-9]+).*/\1/p')"

  if [ "$e2e_exit" -ne 0 ] || [ "${fails:-0}" -ne 0 ]; then
    echo "    E2E 失败（exit=$e2e_exit，失败项 ${fails:-0}），完整日志：$log_dir/e2e.log" >&2
    grep -E ':\s*FAIL$|存在失败项' "$log_dir/e2e.log" | head -30 >&2 || true
    exit 1
  fi
  echo "    E2E 通过"
fi

if $publish; then
  if [ "$(uname -s)" != "Windows_NT" ] && [ "$(uname -s)" != "MINGW64_NT-10.0" ] && [ "$(uname -s)" != "MSYS_NT-10.0" ]; then
    echo "==> 跳过发布：发布目标是 self-contained win-x64，当前平台 $(uname -s) 不适用"
  else
    echo "==> 发布 win-x64-r2r"
    dotnet publish "$root/SKAgent/SKAgent.csproj" -c Release -p:PublishProfile=win-x64-r2r -nologo \
      >"$log_dir/publish.log" 2>&1
    exe="$root/SKAgent/bin/Release/net10.0/publish/win-x64-r2r/SKAgent.exe"
    "$exe" --version
    echo "    发布通过"
  fi
fi

echo
echo "CI 全部通过。"
