#!/usr/bin/env bash
# ClawCode CLI 三平台单文件发布脚本(Phase 7) -- bash 版本。
#
# 用法:
#   ./build/publish.sh                  # 发布全平台
#   ./build/publish.sh win-x64          # 只发 win-x64
#   ./build/publish.sh win-x64 linux-x64
#   ./build/publish.sh --r2r win-x64     # 启用 ReadyToRun
#
# 反模式(已避免):
#   - set -e / set -u / set -o pipefail 严格模式,任何失败立刻退出
#   - 不清理旧输出 -- 每次重跑前清 build/publish/<rid>
#   - 不验证产物 -- publish 完后检查 clawcode.exe / clawcode 是否生成

set -euo pipefail

# 切到项目根目录
SCRIPT_DIR="$(cd "$(dirname "${BASH_SOURCE[0]}")" && pwd)"
PROJECT_ROOT="$(cd "$SCRIPT_DIR/.." && pwd)"
cd "$PROJECT_ROOT"

PROJECT_PATH="src/ClawCode.TUI/ClawCode.TUI.csproj"
PUBLISH_ROOT="$PROJECT_ROOT/build/publish"

# 解析参数
READY_TO_RUN=false
RIDS=()

while [[ $# -gt 0 ]]; do
    case "$1" in
        --r2r)
            READY_TO_RUN=true
            shift
            ;;
        win-x64|linux-x64|osx-x64|osx-arm64)
            RIDS+=("$1")
            shift
            ;;
        *)
            echo "[error] 未知参数: $1" >&2
            echo "用法: $0 [--r2r] [win-x64|linux-x64|osx-x64|osx-arm64 ...]" >&2
            exit 1
            ;;
    esac
done

# 默认全平台
if [[ ${#RIDS[@]} -eq 0 ]]; then
    RIDS=(win-x64 linux-x64 osx-x64 osx-arm64)
fi

echo "======================================"
echo " ClawCode CLI 三平台单文件发布"
echo "======================================"
echo "项目根: $PROJECT_ROOT"
echo "项目:   $PROJECT_PATH"
echo "输出根: $PUBLISH_ROOT"
echo "RIDs:   ${RIDS[*]}"
echo "配置:   Release"
echo "R2R:    $READY_TO_RUN"
echo ""

# 0. 前置检查:dotnet 是否在 PATH
if ! command -v dotnet >/dev/null 2>&1; then
    echo "[error] .NET SDK 未找到,请先安装 .NET 10 SDK:https://dotnet.microsoft.com/download" >&2
    exit 1
fi

echo "[check] dotnet 版本:"
dotnet --version
echo ""

# 1. 验证项目文件存在
if [[ ! -f "$PROJECT_PATH" ]]; then
    echo "[error] 项目文件不存在: $PROJECT_PATH" >&2
    exit 1
fi

# 2. 清理旧 publish 输出
if [[ -d "$PUBLISH_ROOT" ]]; then
    echo "[clean] 清理旧输出: $PUBLISH_ROOT"
    rm -rf "$PUBLISH_ROOT"
fi
mkdir -p "$PUBLISH_ROOT"

# 3. 每个 RID 跑一次 publish
PUBLISH_PROPERTIES=(
    -p:PublishSingleFile=true
    -p:IncludeNativeLibrariesForSelfExtract=true
    -p:PublishTrimmed=false
    -p:SelfContained=true
)
if [[ "$READY_TO_RUN" == "true" ]]; then
    PUBLISH_PROPERTIES+=(-p:PublishReadyToRun=true)
fi

declare -a SUCCESS_PATHS=()

for rid in "${RIDS[@]}"; do
    out_dir="$PUBLISH_ROOT/$rid"
    echo ""
    echo "[publish] $rid -> $out_dir"

    dotnet publish "$PROJECT_PATH" \
        -c Release \
        -r "$rid" \
        --self-contained true \
        -o "$out_dir" \
        "${PUBLISH_PROPERTIES[@]}"

    # 4. 验证产物
    if [[ "$rid" == win-* ]]; then
        exe_name="clawcode.exe"
    else
        exe_name="clawcode"
    fi
    exe_path="$out_dir/$exe_name"
    if [[ ! -f "$exe_path" ]]; then
        echo "[error] 未找到预期产物: $exe_path" >&2
        exit 1
    fi
    exe_size_mb=$(du -m "$exe_path" | cut -f1)
    echo "[ok] 生成 $exe_path (${exe_size_mb} MB)"
    SUCCESS_PATHS+=("$exe_path")
done

echo ""
echo "======================================"
echo " 发布完成"
echo "======================================"
for p in "${SUCCESS_PATHS[@]}"; do
    echo "  $p"
done

echo ""
echo "下一步:"
echo "  - 把对应 RID 的二进制加入 PATH 或在 VSCode 配置 clawcode.executablePath 指向它"
echo "  - 验证: ${SUCCESS_PATHS[0]} --ipc stdio"
