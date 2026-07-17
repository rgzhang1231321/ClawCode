using System;
using System.Collections.Generic;
using System.IO;
using System.Runtime.CompilerServices;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;

namespace ClawCode.Host.Ipc
{
    /// <summary>
    /// Phase 3:从 stdin 按行读 NDJSON 请求,反序列化成 <see cref="IpcRequest"/>。
    /// </summary>
    /// <remarks>
    /// 关键约束(对齐 docs/ipc-protocol.md "实现约束"):
    ///   <list type="bullet">
    ///     <item><b>按行读</b>:用 StreamReader.ReadLineAsync,逐行解析。不缓冲字节再切分(边界丢数据)。</item>
    ///     <item><b>空行忽略</b>:解析失败跳过该行,不终止协议。</item>
    ///     <item><b>EOF 视作隐式 shutdown</b>:stdin 关闭(插件关进程)让 ReadAllAsync 自然结束。</item>
    ///     <item><b>bad_json 不终止</b>:跳过该行,可选发 ErrorEvent(bad_json)。</item>
    ///   </list>
    /// </summary>
    public sealed class IpcProtocolReader : IAsyncDisposable
    {
        private readonly StreamReader _stdin;
        private readonly JsonSerializerOptions _jsonOptions;
        // 反序列化失败时的回调(让 IpcLoop 发 ErrorEvent(bad_json));null = 静默跳过
        private readonly Func<IpcErrorDetail?, ValueTask>? _onParseError;

        /// <summary>默认构造:读 Console.OpenStandardInput(),UTF-8。</summary>
        public IpcProtocolReader()
            : this(new StreamReader(
                Console.OpenStandardInput(),
                encoding: new System.Text.UTF8Encoding(false),
                detectEncodingFromByteOrderMarks: false,
                bufferSize: -1,
                leaveOpen: false))
        {
        }

        /// <summary>测试构造:传入自定义 StreamReader(MemoryStream / Channel 等替身)。</summary>
        public IpcProtocolReader(
            StreamReader stdin,
            Func<IpcErrorDetail?, ValueTask>? onParseError = null)
        {
            _stdin = stdin ?? throw new ArgumentNullException(nameof(stdin));
            _onParseError = onParseError;
            _jsonOptions = new JsonSerializerOptions
            {
                WriteIndented = false,
                // camelCase wire 命名 -- 跟 IpcProtocolWriter 对齐
                PropertyNamingPolicy = JsonNamingPolicy.CamelCase,
                PropertyNameCaseInsensitive = true,
                // 读时宽容:不忽略 null 字段(chunk union 的可空字段需要反序列化回来)
            };
        }

        /// <summary>暴露 JsonSerializerOptions,让测试/序列化端复用同一份配置。</summary>
        public JsonSerializerOptions JsonOptions => _jsonOptions;

        /// <summary>
        /// 主循环:持续按行读 stdin,解析成 IpcRequest yield 返回。
        /// stdin 返回 null(EOF)时结束迭代。
        /// 单行 JSON 解析失败时:调 onParseError(可选)+ 跳过该行,不抛异常,不结束迭代。
        /// </summary>
        public async IAsyncEnumerable<IpcRequest> ReadAllAsync(
            [EnumeratorCancellation] CancellationToken ct = default)
        {
            while (!ct.IsCancellationRequested)
            {
                string? line;
                try
                {
                    line = await _stdin.ReadLineAsync(ct).ConfigureAwait(false);
                }
                catch (OperationCanceledException) when (ct.IsCancellationRequested)
                {
                    yield break;
                }
                // stdin EOF:隐式 shutdown
                if (line is null) yield break;

                // 空行 / 全空白行:跳过(协议容错,不报 bad_json)
                if (string.IsNullOrWhiteSpace(line)) continue;

                IpcRequest? req = null;
                try
                {
                    req = JsonSerializer.Deserialize<IpcRequest>(line, _jsonOptions);
                }
                catch (JsonException ex)
                {
                    // 解析失败:发 ErrorEvent(bad_json, fatal=false),跳过该行继续
                    if (_onParseError is not null)
                    {
                        var detail = new IpcErrorDetail(
                            IpcErrorCodes.BadJson,
                            $"stdin JSON parse failed: {ex.Message}",
                            Fatal: false);
                        try { await _onParseError(detail).ConfigureAwait(false); } catch { /* swallow */ }
                    }
                    continue;
                }
                catch (NotSupportedException ex)
                {
                    // 多态 discriminator 缺失 / 未知 type -- 当 bad_json 处理
                    if (_onParseError is not null)
                    {
                        var detail = new IpcErrorDetail(
                            IpcErrorCodes.BadJson,
                            $"stdin JSON polymorphic deserialization failed: {ex.Message}",
                            Fatal: false);
                        try { await _onParseError(detail).ConfigureAwait(false); } catch { /* swallow */ }
                    }
                    continue;
                }

                if (req is not null) yield return req;
            }
        }

        public ValueTask DisposeAsync()
        {
            try { _stdin.Dispose(); } catch { /* swallow */ }
            return default;
        }
    }
}