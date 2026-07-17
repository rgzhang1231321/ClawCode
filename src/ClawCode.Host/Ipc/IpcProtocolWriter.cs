using System;
using System.IO;
using System.Text;
using System.Text.Encodings.Web;
using System.Text.Json;
using System.Text.Unicode;
using System.Threading;
using System.Threading.Tasks;

namespace ClawCode.Host.Ipc
{
    /// <summary>
    /// Phase 3:把 <see cref="IpcEvent"/> 序列化成 NDJSON 行,写到 stdout。
    /// </summary>
    /// <remarks>
    /// 关键约束(对齐 docs/ipc-protocol.md "实现约束" + "1.4 stdout 写入纪律"):
    ///   <list type="bullet">
    ///     <item><b>stdout 必须加锁</b>:多异步源(trace pump / 流式 chunk / result 回执)并发推事件时,
    ///       必须用 lock 串行化每行写入,防半行交错让 NDJSON 解析失败。</item>
    ///     <item><b>每行 flush</b>:流式要求低延迟,chunk 事件必须立即可见。</item>
    ///     <item><b>严禁 Console.WriteLine</b>:会破坏 NDJSON,只能走本类(诊断日志走 stderr)。</item>
    ///     <item><b>UTF-8 不带 BOM</b>:new UTF8Encoding(false),首字节 BOM 会让插件 JSON 解析报错。</item>
    ///     <item><b>行尾 \n</b>:不用 \r\n(Windows 默认 NewLine 是 \r\n,会破坏 NDJSON 一致性)。</item>
    ///     <item><b>JSON 紧凑输出</b>:WriteIndented=false,每行单对象。</item>
    ///   </list>
    /// </remarks>
    public sealed class IpcProtocolWriter : IAsyncDisposable
    {
        // stdout 流 -- 由调用方注入(默认 Console.OpenStandardOutput())。
        //   注入模式让测试可以用 MemoryStream 替身,不真写控制台。
        private readonly StreamWriter _stdout;
        private readonly object _writeLock = new();
        private readonly JsonSerializerOptions _jsonOptions;

        /// <summary>默认构造:写到 Console.OpenStandardOutput(),UTF-8 不带 BOM,\n 行尾。</summary>
        public IpcProtocolWriter()
            : this(new StreamWriter(
                Console.OpenStandardOutput(),
                new UTF8Encoding(false),
                bufferSize: -1,
                leaveOpen: false)
            {
                NewLine = "\n",
                AutoFlush = false,
            })
        {
        }

        /// <summary>测试构造:传入自定义 StreamWriter(MemoryStream / 管道等)。</summary>
        public IpcProtocolWriter(StreamWriter stdout)
        {
            _stdout = stdout ?? throw new ArgumentNullException(nameof(stdout));
            _jsonOptions = new JsonSerializerOptions
            {
                WriteIndented = false,
                // camelCase wire 命名 -- 跟 docs/ipc-protocol.md §1.1 一致
                PropertyNamingPolicy = JsonNamingPolicy.CamelCase,
                // CJK / emoji / RTL 不写 \uXXXX 转义,落盘后 grep 友好(跟 SessionStore 一致)
                Encoder = JavaScriptEncoder.Create(UnicodeRanges.All),
                // 默认忽略 null 字段 -- 减少 wire 体积,chunk union 的可空字段不发出去
                DefaultIgnoreCondition = System.Text.Json.Serialization.JsonIgnoreCondition.WhenWritingNull,
                // 多态分派需要驼峰属性名 + 反序列化端允许忽略大小写
                PropertyNameCaseInsensitive = true,
            };
        }

        /// <summary>暴露 JsonSerializerOptions,让测试/反序列化端复用同一份配置。</summary>
        public JsonSerializerOptions JsonOptions => _jsonOptions;

        /// <summary>
        /// 序列化 evt + 加锁写一行 + 立即 flush。
        /// 加锁防多异步源并发写撕裂行;flush 保流式低延迟。
        /// </summary>
        public ValueTask WriteAsync(IpcEvent evt, CancellationToken ct = default)
        {
            ArgumentNullException.ThrowIfNull(evt);
            // JSON 序列化在锁外做(序列化是 CPU 密集,不持锁更并发友好)
            var json = JsonSerializer.Serialize(evt, _jsonOptions);
            lock (_writeLock)
            {
                _stdout.WriteLine(json);  // WriteLine 末尾追加 NewLine(\n)
                _stdout.Flush();          // 立即 flush,防缓冲让插件看不到
            }
            return default;
        }

        /// <summary>同步版(用于 finally / dispose 路径,避免异步陷阱)。</summary>
        public void Write(IpcEvent evt)
        {
            ArgumentNullException.ThrowIfNull(evt);
            var json = JsonSerializer.Serialize(evt, _jsonOptions);
            lock (_writeLock)
            {
                _stdout.WriteLine(json);
                _stdout.Flush();
            }
        }

        /// <summary>
        /// dispose:flush + close underlying stdout。正常退出路径最后一步。
        /// 幂等(多次调用不会爆)。
        /// </summary>
        public ValueTask DisposeAsync()
        {
            try
            {
                lock (_writeLock)
                {
                    _stdout.Flush();
                    _stdout.Dispose();
                }
            }
            catch
            {
                // dispose 失败不影响进程退出
            }
            return default;
        }
    }
}