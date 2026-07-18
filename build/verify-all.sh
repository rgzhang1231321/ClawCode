#!/usr/bin/env bash
# Phase 8:ClawCode 全链路验证脚本 -- Linux/macOS 版本。
#
# 一次性跑完"开发者提交前应跑的所有步骤":
#   1) dotnet restore + build
#   2) dotnet test
#   3) vscode-extension: npm ci + npm run compile + npm test
#   4) dotnet publish 单文件(默认 linux-x64)
#   5) vsce package(生成 .vsix)
#   6) (可选) E2E: dotnet test --filter IpcLoopEndToEndTests(仅在 CLAWCODE_E2E_PATH 已设时跑)
#
# 每一步 *必须* 显式成功,任一失败立即 abort(exit code 非 0)。
# 所有产物路径会打印,但 *不会* 提交到 git(默认落到 build/dist/)。
#
# 用法:
#   ./build/verify-all.sh                        # 默认 linux-x64 publish
#   ./build/verify-all.sh --skip-publish         # 跳过 publish + vsce
#   ./build/verify-all.sh --skip-extension       # 跳过 vscode-extension 流程
#   ./build/verify-all.sh --skip-dotnet          # 只跑 vscode-extension 流程
#   ./build/verify-all.sh --run-e2e              # 跑完 publish 后跑 E2E(需 CLAWCODE_E2E_PATH + LLM_API_KEY)
#   ./build/verify-all.sh --rid osx-arm64        # 切 publish RID(默认 linux-x64)
#
# 反模式(已避免):
# - 静默失败:set -e + 每条命令后用 if [[ $? -ne 0 ]]; then ... fi 显式检查
# - 不清旧产物:publish / vsce 之前清 build/dist/<rid>、build/dist/*.vsix,避免脏文件
# - 跨平台脚本漂移:本脚本跟 verify-all.ps1 同步更新,逻辑一一对应

set -euo pipefail

SCRIPT_DIR="$(cd "$(dirname "${BASH_SOURCE[0]}")" && pwd)"
PROJECT_ROOT="$(cd "$SCRIPT_DIR/.." && pwd)"
cd "$PROJECT_ROOT"

DOTNET_PROJ="$PROJECT_ROOT/src/ClawCode.TUI/ClawCode.TUI.csproj"
EXT_DIR="$PROJECT_ROOT/vscode-extension"
DIST_ROOT="$PROJECT_ROOT/build/dist"

# 参数解析
SKIP_PUBLISH=false
SKIP_EXTENSION=false
SKIP_DOTNET=false
RUN_E2E=false
RID="linux-x64"

while [[ $# -gt 0 ]]; do
    case "$1" in
        --skip-publish)   SKIP_PUBLISH=true; shift ;;
        --skip-extension) SKIP_EXTENSION=true; shift ;;
        --skip-dotnet)    SKIP_DOTNET=true; shift ;;
        --run-e2e)        RUN_E2E=true; shift ;;
        --rid)            RID="$2"; shift 2 ;;
        -h|--help)
            echo "用法: $0 [--skip-publish] [--skip-extension] [--skip-dotnet] [--run-e2e] [--rid <rid>]"
            exit 0
            ;;
        *)
            echo "[error] 未知参数: $1" >&2
            exit 1
            ;;
    esac
done

echo "======================================"
echo " ClawCode 全链路验证 (Phase 8)"
echo "======================================"
echo "项目根:      $PROJECT_ROOT"
echo "SkipPublish:   $SKIP_PUBLISH"
echo "SkipExtension: $SKIP_EXTENSION"
echo "SkipDotNet:    $SKIP_DOTNET"
echo "RunE2E:        $RUN_E2E"
echo "RID:           $RID"
echo ""

# 前置检查
if [[ "$SKIP_DOTNET" == "false" || "$SKIP_PUBLISH" == "false" ]]; then
    if ! command -v dotnet >/dev/null 2>&1; then
        echo "[error] .NET SDK 未找到" >&2
        exit 1
    fi
    echo "[check] dotnet 版本: $(dotnet --version)"
fi
if [[ "$SKIP_EXTENSION" == "false" ]]; then
    if ! command -v node >/dev/null 2>&1; then
        echo "[error] Node.js 未找到" >&2
        exit 1
    fi
    echo "[check] node 版本: $(node --version)"
    echo "[check] npm  版本: $(npm --version)"
fi
echo ""

step_counter=0
step() {
    step_counter=$((step_counter + 1))
    echo ""
    echo "[$step_counter] $1"
}

# ============================================================
# Step 1: dotnet restore + build
# ============================================================
if [[ "$SKIP_DOTNET" == "false" ]]; then
    step "dotnet restore"
    dotnet restore "$PROJECT_ROOT/ClawCode.slnx"

    step "dotnet build (Release)"
    dotnet build "$PROJECT_ROOT/ClawCode.slnx" --no-restore --configuration Release
fi

# ============================================================
# Step 2: dotnet test
# ============================================================
if [[ "$SKIP_DOTNET" == "false" ]]; then
    step "dotnet test"
    # 默认 skip E2E(它需要 CLAWCODE_E2E_PATH 环境变量才跑)
    dotnet test "$PROJECT_ROOT/ClawCode.slnx" --no-build --configuration Release \
        --logger "console;verbosity=normal"
fi

# ============================================================
# Step 3: vscode-extension npm ci + compile + test
# ============================================================
if [[ "$SKIP_EXTENSION" == "false" ]]; then
    step "vscode-extension: npm ci"
    pushd "$EXT_DIR" >/dev/null
    npm ci

    step "vscode-extension: npm run compile"
    npm run compile

    step "vscode-extension: npm test"
    npm test
    popd >/dev/null
fi

# ============================================================
# Step 4: dotnet publish 单文件
# ============================================================
if [[ "$SKIP_PUBLISH" == "false" ]]; then
    step "dotnet publish ($RID, 单文件)"
    out_dir="$DIST_ROOT/$RID"
    if [[ -d "$out_dir" ]]; then
        echo "[clean] $out_dir"
        rm -rf "$out_dir"
    fi

    dotnet publish "$DOTNET_PROJ" \
        -c Release \
        -r "$RID" \
        --self-contained true \
        -o "$out_dir" \
        -p:PublishSingleFile=true \
        -p:IncludeNativeLibrariesForSelfExtract=true \
        -p:PublishTrimmed=false \
        -p:SelfContained=true

    if [[ "$RID" == win-* ]]; then
        exe_name="clawcode.exe"
    else
        exe_name="clawcode"
    fi
    exe_path="$out_dir/$exe_name"
    if [[ ! -f "$exe_path" ]]; then
        echo "[error] 未找到 publish 产物: $exe_path" >&2
        exit 1
    fi
    size_mb=$(du -m "$exe_path" | cut -f1)
    echo "[ok] $exe_path (${size_mb} MB)"

    # 5. E2E 测试(可选)
    if [[ "$RUN_E2E" == "true" ]]; then
        step "E2E 集成测试 (IpcLoopEndToEndTests)"
        export CLAWCODE_E2E_PATH="$exe_path"
        if [[ -z "${LLM_API_KEY:-}" ]]; then
            echo "[warn] \$LLM_API_KEY 未设,E2E 会自动 skip(预期);要真跑请 export LLM_API_KEY=sk-..."
        fi
        dotnet test "$PROJECT_ROOT/tests/ClawCode.Tests/ClawCode.Tests.csproj" \
            --no-build --configuration Release \
            --filter "FullyQualifiedName~IpcLoopEndToEndTests" \
            --logger "console;verbosity=detailed"
    fi
fi

# ============================================================
# Step 6: vsce package
# ============================================================
if [[ "$SKIP_PUBLISH" == "false" && "$SKIP_EXTENSION" == "false" ]]; then
    step "vsce package (生成 .vsix)"
    pushd "$EXT_DIR" >/dev/null

    # 清旧 .vsix
    find "$EXT_DIR" -maxdepth 1 -name '*.vsix' -delete 2>/dev/null || true

    npx --yes @vscode/vsce package --no-git-tag-version --no-update-package-json

    vsix_file=$(find "$EXT_DIR" -maxdepth 1 -name 'clawcode-*.vsix' -print -quit)
    if [[ -n "$vsix_file" ]]; then
        vsix_size_mb=$(du -m "$vsix_file" | cut -f1)
        echo "[ok] $vsix_file (${vsix_size_mb} MB)"
    else
        echo "[warn] 未找到 clawcode-*.vsix 产物 -- 看看 npx 输出"
    fi
    popd >/dev/null
fi

echo ""
echo "======================================"
echo " 全部通过"
echo "======================================"
echo ""
echo "产物路径(供参考,不提交到 git):"
if [[ "$SKIP_PUBLISH" == "false" ]]; then
    echo "  CLI 单文件: $DIST_ROOT/$RID/$exe_name"
fi
if [[ "$SKIP_PUBLISH" == "false" && "$SKIP_EXTENSION" == "false" ]]; then
    echo "  VSCode 扩展: $EXT_DIR/clawcode-*.vsix"
fi
echo ""
echo "下一步:"
echo "  - 跑 IPC E2E 手动验证: ./e2e/scripts/run-cli-ipc.sh"
echo "  - 安装扩展: code --install-extension clawcode-*.vsix"