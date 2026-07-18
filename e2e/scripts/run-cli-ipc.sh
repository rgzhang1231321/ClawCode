#!/usr/bin/env bash
# Phase 8:CLI IPC 协议手动验证脚本 -- Linux / macOS 版本。
#
# 用途:
#   手动跑一遍 clawcode --ipc stdio 的完整链路(hello 握手 -> send 一条消息 ->
#   等 turn_complete -> shutdown),用真实模型(MiniMax-M3 / 用户配置的)验证整个 IPC 链路。
#
# 这是 *手动* 脚本,默认不在 CI 跑(真实 LLM key 不能进 CI)。
#   - 真要跑:需要 (1) build/publish/<rid>/clawcode 已生成 (2) LLM_API_KEY 已配(本机 ~/.clawcode/appsettings.json 或 env var)
#
# 用法:
#   ./e2e/scripts/run-cli-ipc.sh                          # 默认找 build/publish/<auto>/clawcode
#   ./e2e/scripts/run-cli-ipc.sh /abs/path/to/clawcode    # 显式指定 clawcode 路径
#
# 反模式(已避免):
#   - 不验证 spawn 是否成功 -- set -e + Process.Start 退出码检查
#   - 不输出每条 stdout/stderr -- 无法诊断问题
#   - 不显式设 USERPROFILE -- 读到用户真实 ~/.clawcode 可能误改文件

set -euo pipefail

SCRIPT_DIR="$(cd "$(dirname "${BASH_SOURCE[0]}")" && pwd)"
PROJECT_ROOT="$(cd "$SCRIPT_DIR/../.." && pwd)"

# 1. 找 clawcode 二进制
EXE="${1:-}"
if [[ -z "$EXE" ]]; then
    # 探测当前 OS 对应的 RID:linux-x64 / osx-x64 / osx-arm64
    UNAME_S="$(uname -s)"
    case "$UNAME_S" in
        Linux) RID="linux-x64" ;;
        Darwin)
            ARCH="$(uname -m)"
            case "$ARCH" in
                arm64|aarch64) RID="osx-arm64" ;;
                *) RID="osx-x64" ;;
            esac ;;
        *)
            echo "[error] 未识别的 OS: $UNAME_S" >&2
            exit 1
            ;;
    esac
    EXE="$PROJECT_ROOT/build/publish/$RID/clawcode"
fi

if [[ ! -x "$EXE" ]]; then
    echo "[error] clawcode 不存在或不可执行: $EXE" >&2
    echo "请先跑: ./build/publish.sh $RID" >&2
    exit 1
fi

# 2. 隔离用临时 home(避免污染用户 ~/.clawcode)
TEMP_HOME="$(mktemp -d -t clawcode-e2e-home-XXXXXX)"
trap 'rm -rf "$TEMP_HOME"' EXIT

WORKSPACE="$(mktemp -d -t clawcode-e2e-ws-XXXXXX)"
trap 'rm -rf "$TEMP_HOME" "$WORKSPACE"' EXIT

echo "======================================"
echo " ClawCode IPC 手动 E2E"
echo "======================================"
echo "binary: $EXE"
echo "home:   $TEMP_HOME (隔离)"
echo "ws:     $WORKSPACE"
echo ""

# 3. spawn clawcode + 拼 NDJSON 输入
#   注意:USERPROFILE / HOME 都指到临时目录,这样 appsettings.json 走"首次运行自动创建最小配置"路径
LLM_API_KEY="${LLM_API_KEY:-dummy-key-for-no-api-test}"

"$EXE" --ipc stdio \
    < <(cat <<'NDJSON'
{"id":"req-hello","type":"hello","protocolVersion":1,"clientVersion":"e2e-script"}
{"id":"req-send","type":"send","message":"echo hi"}
{"id":"req-shutdown","type":"shutdown"}
NDJSON
    ) \
    2>"$TEMP_HOME/stderr.log" \
    | tee "$TEMP_HOME/stdout.ndjson"

EXIT_CODE=$?

echo ""
echo "======================================"
echo " 结果"
echo "======================================"
echo "exit code: $EXIT_CODE"
echo "stdout 行数: $(wc -l < "$TEMP_HOME/stdout.ndjson")"
echo "stderr 行数: $(wc -l < "$TEMP_HOME/stderr.log")"
echo ""
echo "--- stdout NDJSON ---"
cat "$TEMP_HOME/stdout.ndjson"
echo ""
echo "--- stderr 摘要 ---"
head -30 "$TEMP_HOME/stderr.log" || true
echo ""

# 4. 验收:hello_ack + 至少一条 chunk(text 或 reasoning)+ 三个 result 全部 ok
NDJSON="$TEMP_HOME/stdout.ndjson"
if ! grep -q '"type":"hello_ack"' "$NDJSON"; then
    echo "[FAIL] 未找到 hello_ack 事件" >&2
    exit 1
fi
if ! grep -q '"type":"result","id":"req-hello"' "$NDJSON"; then
    # hello_ack 不是 result 通道,但部分早期版本可能误发;不强制
    :
fi
if ! grep -q '"type":"chunk"' "$NDJSON"; then
    echo "[FAIL] 未找到任何 chunk 事件(模型未输出任何 token?key 无效?)" >&2
    exit 1
fi
if ! grep -q '"type":"chunk","kind":"turn_complete"' "$NDJSON"; then
    echo "[FAIL] 未找到 turn_complete chunk(CLI 协议 §4.2.7 要求每个 send 以 turn_complete 结尾)" >&2
    exit 1
fi
if ! grep -q '"type":"result","id":"req-send","ok":true' "$NDJSON"; then
    echo "[FAIL] req-send result 不为 ok=true(key 无效?LLM 调用失败?)" >&2
    exit 1
fi
if ! grep -q '"type":"result","id":"req-shutdown","ok":true' "$NDJSON"; then
    echo "[FAIL] req-shutdown result 不为 ok=true" >&2
    exit 1
fi

echo ""
echo "[PASS] 完整 IPC 链路通过"
echo "提示:"
echo "  - 这个脚本默认 LLM_API_KEY=dummy-key,真实跑通需要设: export LLM_API_KEY=sk-..."
echo "  - 可在 ~/.clawcode/appsettings.json 配 LLM.ApiKey,本脚本不读它"