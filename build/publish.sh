#!/usr/bin/env bash
# ClawCode CLI 单文件发布脚本(Phase 7) -- bash 版本。
#
# 默认发布 win-x64 -> build/bin/clawcode.exe(直接跟用户 settings.json
# `clawcode.executablePath` 路径对齐)。
#
# 多平台发布场景(--rid-subdir):每个 RID 单独输出到 build/bin/<rid>/。
#
# 用法:
#   ./build/publish.sh                                       # 默认 win-x64 -> build/bin/clawcode.exe
#   ./build/publish.sh linux-x64                             # linux-x64 -> build/bin/clawcode
#   ./build/publish.sh win-x64 linux-x64 osx-arm64 --rid-subdir
#   ./build/publish.sh --r2r win-x64                         # 启用 ReadyToRun
#
# 反模式(已避免):
#   - set -e / set -u / set -o pipefail 严格模式,任何失败立刻退出
#   - 不清理旧输出 -- 每次重跑前清 build/bin/<rid>
#   - 不验证产物 -- publish 完后检查 clawcode.exe / clawcode 是否生成

set -euo pipefail

# 切到项目根目录
SCRIPT_DIR="$(cd "$(dirname "${BASH_SOURCE[0]}")" && pwd)"
PROJECT_ROOT="$(cd "$SCRIPT_DIR/.." && pwd)"
cd "$PROJECT_ROOT"

PROJECT_PATH="src/ClawCode.TUI/ClawCode.TUI.csproj"
BIN_ROOT="$PROJECT_ROOT/build/bin"

# 解析参数
READY_TO_RUN=false
RID_SUBDIR=false
RIDS=()

while [[ $# -gt 0 ]]; do
    case "$1" in
        --r2r)
            READY_TO_RUN=true
            shift
            ;;
        --rid-subdir)
            RID_SUBDIR=true
            shift
            ;;
        win-x64|linux-x64|osx-x64|osx-arm64)
            RIDS+=("$1")
            shift
            ;;
        *)
            echo "[error] 未知参数: $1" >&2
            echo "用法: $0 [--r2r] [--rid-subdir] [win-x64|linux-x64|osx-x64|osx-arm64 ...]" >&2
            exit 1
            ;;
    esac
done

# 默认 win-x64(跟用户当前平台一致,直接生成 build/bin/clawcode.exe)
if [[ ${#RIDS[@]} -eq 0 ]]; then
    RIDS=(win-x64)
fi

if [[ "$RID_SUBDIR" != "true" && ${#RIDS[@]} -gt 1 ]]; then
    echo "[warn] 多个 RID 但没开 --rid-subdir,后面的会覆盖前面的。建议加 --rid-subdir。" >&2
fi

echo "======================================"
echo " ClawCode CLI 单文件发布"
echo "======================================"
echo "项目根: $PROJECT_ROOT"
echo "项目:   $PROJECT_PATH"
echo "输出根: $BIN_ROOT"
echo "RIDs:   ${RIDS[*]}"
echo "配置:   Release"
echo "R2R:    $READY_TO_RUN"
echo "RidSubdir: $RID_SUBDIR"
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

# 2. 清理旧 bin 输出
if [[ -d "$BIN_ROOT" ]]; then
    echo "[clean] 清理旧输出: $BIN_ROOT"
    rm -rf "$BIN_ROOT"
fi
mkdir -p "$BIN_ROOT"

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
    # RidSubdir 模式:输出到 build/bin/<rid>/(多平台各自隔离)
    # 默认模式:输出到 build/bin/(单平台,跟用户 settings.json clawcode.executablePath 对齐)
    if [[ "$RID_SUBDIR" == "true" ]]; then
        out_dir="$BIN_ROOT/$rid"
    else
        out_dir="$BIN_ROOT"
    fi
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
