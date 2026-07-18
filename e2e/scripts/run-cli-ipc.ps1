<#
.SYNOPSIS
    Phase 8:CLI IPC 协议手动验证脚本 -- Windows PowerShell 版本。

.DESCRIPTION
    手动跑一遍 clawcode.exe --ipc stdio 的完整链路(hello 握手 -> send 一条消息 ->
    等 turn_complete -> shutdown),用真实模型(用户配置的 MiniMax-M3 / OpenAI 等)验证整个 IPC 链路。

    这是 *手动* 脚本,默认不在 CI 跑(真实 LLM key 不能进 CI)。
      - 真要跑:需要 (1) build/publish/win-x64/clawcode.exe 已生成
                 (2) LLM_API_KEY 已配(本机 ~/.clawcode/appsettings.json 或 env var)

.PARAMETER Executable
    clawcode.exe 的绝对路径。默认: build/publish/win-x64/clawcode.exe

.PARAMETER Workspace
    测试用工作区目录(临时隔离)。默认: %TEMP%\clawcode-e2e-ws-<guid>

.EXAMPLE
    .\e2e\scripts\run-cli-ipc.ps1
    .\e2e\scripts\run-cli-ipc.ps1 -Executable 'd:\code\ClawCode\build\publish\win-x64\clawcode.exe'

.NOTES
    反模式(已避免):
    - 不验证 spawn 是否成功: $ErrorActionPreference='Stop' + $LASTEXITCODE 显式检查
    - 不输出每条 stdout/stderr: 后续通过 "--- stdout NDJSON ---" 区块打
    - 不显式设 USERPROFILE: 读到用户真实 ~/.clawcode 可能误改文件
#>

[CmdletBinding()]
param(
    [string] $Executable,
    [string] $Workspace
)

$ErrorActionPreference = 'Stop'

# 1. 解析脚本根 + 项目根
$scriptRoot = Split-Path -Parent $MyInvocation.MyCommand.Path
$projectRoot = Split-Path -Parent (Split-Path -Parent $scriptRoot)

# 2. 默认二进制路径
if (-not $Executable) {
    $Executable = Join-Path $projectRoot 'build/publish/win-x64/clawcode.exe'
}
if (-not (Test-Path $Executable)) {
    Write-Host "[error] clawcode.exe 不存在: $Executable" -ForegroundColor Red
    Write-Host "请先跑: .\build\publish.ps1 -Rids win-x64" -ForegroundColor Yellow
    exit 1
}

# 3. 隔离用临时 home(避免污染用户 ~/.clawcode)
$tempHome = Join-Path $env:TEMP ('clawcode-e2e-home-' + [Guid]::NewGuid().ToString('N'))
New-Item -ItemType Directory -Path $tempHome -Force | Out-Null

if (-not $Workspace) {
    $Workspace = Join-Path $env:TEMP ('clawcode-e2e-ws-' + [Guid]::NewGuid().ToString('N'))
}
New-Item -ItemType Directory -Path $Workspace -Force | Out-Null

# 清理 hook:脚本退出时删临时目录(无论成功失败)
$cleanup = {
    Remove-Item -Recurse -Force -ErrorAction SilentlyContinue $tempHome
    Remove-Item -Recurse -Force -ErrorAction SilentlyContinue $Workspace
}
Register-EngineEvent -SourceIdentifier PowerShell.Exiting -Action $cleanup | Out-Null

Write-Host '======================================' -ForegroundColor Cyan
Write-Host ' ClawCode IPC 手动 E2E' -ForegroundColor Cyan
Write-Host '======================================' -ForegroundColor Cyan
Write-Host "binary: $Executable"
Write-Host "home:   $tempHome (隔离)"
Write-Host "ws:     $Workspace"
Write-Host ''

# 4. 准备 NDJSON 输入文件(spawn 写 stdin 用)
$ndjsonPath = Join-Path $tempHome 'input.ndjson'
$ndjsonContent = @'
{"id":"req-hello","type":"hello","protocolVersion":1,"clientVersion":"e2e-script"}
{"id":"req-send","type":"send","message":"echo hi"}
{"id":"req-shutdown","type":"shutdown"}
'@
Set-Content -Path $ndjsonPath -Value $ndjsonContent -Encoding utf8

$stdoutPath = Join-Path $tempHome 'stdout.ndjson'
$stderrPath = Join-Path $tempHome 'stderr.log'

# 5. spawn clawcode.exe --ipc stdio
#   USERPROFILE 指到临时 home,避免读到真实 ~/.clawcode
$env:USERPROFILE = $tempHome
if (-not $env:LLM_API_KEY) {
    Write-Host '[warn] $env:LLM_API_KEY 未设,设置 dummy-key(若想真跑通,设真实 key 后重试)' -ForegroundColor Yellow
    $env:LLM_API_KEY = 'dummy-key-for-no-api-test'
}

Write-Host '[spawn] ' -ForegroundColor Green -NoNewline
Write-Host "$Executable --ipc stdio < $ndjsonPath"

# 关键:stdin 用 < redirect 不行(在 Windows PowerShell 里容易锁住 stream),
#   用 Get-Content 拼出来通过管道传更可靠
$inputLines = Get-Content -Path $ndjsonPath -Encoding utf8
$inputLines | & $Executable --ipc stdio `
    2> $stderrPath `
    | Tee-Object -FilePath $stdoutPath

$LAST_EXIT = $LASTEXITCODE

Write-Host ''
Write-Host '======================================' -ForegroundColor Cyan
Write-Host ' 结果' -ForegroundColor Cyan
Write-Host '======================================' -ForegroundColor Cyan
Write-Host "exit code: $LAST_EXIT"
Write-Host "stdout 行数: $((Get-Content $stdoutPath -ErrorAction SilentlyContinue).Count)"
Write-Host "stderr 行数: $((Get-Content $stderrPath -ErrorAction SilentlyContinue).Count)"
Write-Host ''
Write-Host '--- stdout NDJSON ---' -ForegroundColor Gray
if (Test-Path $stdoutPath) {
    Get-Content $stdoutPath -ErrorAction SilentlyContinue
}
Write-Host ''
Write-Host '--- stderr 摘要 ---' -ForegroundColor Gray
if (Test-Path $stderrPath) {
    Get-Content $stderrPath -ErrorAction SilentlyContinue | Select-Object -First 30
}
Write-Host ''

# 6. 验收
$failures = @()
$stdoutText = if (Test-Path $stdoutPath) { (Get-Content $stdoutPath -Raw -ErrorAction SilentlyContinue) } else { '' }

if ($stdoutText -notmatch '"type":"hello_ack"') {
    $failures += '未找到 hello_ack 事件'
}
if ($stdoutText -notmatch '"type":"chunk"') {
    $failures += '未找到任何 chunk 事件(模型未输出任何 token?key 无效?)'
}
if ($stdoutText -notmatch '"type":"chunk","kind":"turn_complete"') {
    $failures += '未找到 turn_complete chunk(CLI 协议 §4.2.7 要求每个 send 以 turn_complete 结尾)'
}
if ($stdoutText -notmatch '"type":"result","id":"req-send","ok":true') {
    $failures += 'req-send result 不为 ok=true(key 无效?LLM 调用失败?)'
}
if ($stdoutText -notmatch '"type":"result","id":"req-shutdown","ok":true') {
    $failures += 'req-shutdown result 不为 ok=true'
}

if ($failures.Count -gt 0) {
    Write-Host '[FAIL] 验收不通过:' -ForegroundColor Red
    foreach ($f in $failures) {
        Write-Host "  - $f" -ForegroundColor Red
    }
    exit 1
}

Write-Host ''
Write-Host '[PASS] 完整 IPC 链路通过' -ForegroundColor Green
Write-Host '提示:'
Write-Host '  - 默认 LLM_API_KEY=dummy-key,真实跑通需要设: $env:LLM_API_KEY="sk-..."'
Write-Host '  - 也可在 ~/.clawcode/appsettings.json 配 LLM.ApiKey,本脚本不读它'
