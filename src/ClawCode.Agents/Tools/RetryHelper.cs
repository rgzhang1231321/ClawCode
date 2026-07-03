using System;
using System.ComponentModel;
using System.IO;
using System.Net.Sockets;
using System.Threading;
using System.Threading.Tasks;

namespace ClawCode.Agents.Tools
{
    /// <summary>
    /// 工具执行重试策略 —— 对瞬时失败做指数退避重试,对结构性错误立即抛。
    /// </summary>
    /// <remarks>
    /// 为什么要重试:Windows 上常见瞬时错误——
    ///   1) 文件被另一个进程锁着(VS 编译、AV 扫描、OneDrive 同步),IOException 或 UnauthorizedAccessException
    ///   2) 网络抖动(WebFetch/WebSearch、MCP 调用),SocketException / HttpRequestException
    ///   3) 子进程启动竞态(Win32Exception)
    /// 这些错误重试 2-3 次通常就好,但当前工具层一遇错就把错误塞给 LLM,LLM 会浪费 token 重写工具调用。
    ///
    /// 什么不重试(立即抛):
    ///   - ArgumentException / ArgumentNullException / ArgumentOutOfRangeException —— 参数本来就错
    ///   - FileNotFoundException / DirectoryNotFoundException —— 路径本来就不对
    ///   - UnauthorizedAccessException 持续超过重试上限 —— 真没权限
    ///   - OperationCanceledException —— 用户主动取消
    ///
    /// 使用方式:
    /// <code>
    /// var result = await RetryHelper.ExecuteWithRetryAsync(async attempt =&gt; {
    ///     return await File.ReadAllTextAsync(path, ct);
    /// }, cancellationToken: ct);
    /// </code>
    /// </remarks>
    public static class RetryHelper
    {
        // 默认 3 次尝试:第 1 次失败 → 等 200ms → 第 2 次失败 → 等 400ms → 第 3 次(最终失败抛)
        // 总延迟上限 ~600ms,在"用户可感知"和"足够覆盖瞬时锁"之间取平衡
        public const int DefaultMaxAttempts = 3;
        public const int DefaultBaseDelayMs = 200;

        public static async Task<T> ExecuteWithRetryAsync<T>(
            Func<int, Task<T>> action,
            int maxAttempts = DefaultMaxAttempts,
            int baseDelayMs = DefaultBaseDelayMs,
            CancellationToken cancellationToken = default)
        {
            if (action is null) throw new ArgumentNullException(nameof(action));
            if (maxAttempts < 1) throw new ArgumentOutOfRangeException(nameof(maxAttempts));

            Exception? lastEx = null;
            for (var attempt = 1; attempt <= maxAttempts; attempt++)
            {
                cancellationToken.ThrowIfCancellationRequested();
                try
                {
                    return await action(attempt).ConfigureAwait(false);
                }
                catch (Exception ex) when (attempt < maxAttempts && IsTransient(ex) && !cancellationToken.IsCancellationRequested)
                {
                    lastEx = ex;
                    // 指数退避:200ms → 400ms → 800ms
                    var delay = baseDelayMs * (1 << (attempt - 1));
                    try
                    {
                        await Task.Delay(delay, cancellationToken).ConfigureAwait(false);
                    }
                    catch (OperationCanceledException)
                    {
                        // 等待期间被取消 —— 把原异常包出去,让调用方知道是取消不是失败
                        throw lastEx;
                    }
                }
            }
            // 走到这说明重试用完还是失败,抛最后一次的异常
            throw lastEx ?? new InvalidOperationException("RetryHelper exhausted attempts without capturing an exception.");
        }

        // 判断异常是否瞬时 —— 只对"重试可能成功"的异常返回 true
        //   瞬时:IOException(文件锁/磁盘瞬时错)、SocketException(网络抖动)、Win32Exception(进程启动竞态)
        //   非瞬时:ArgumentException(及子类型:ArgumentNullException/ArgumentOutOfRangeException)
        //          FileNotFoundException(路径错)、OperationCanceledException(取消)
        //   注意:ArgumentException 必须排在 ArgumentNullException 前面,否则编译器报 CS8510
        private static bool IsTransient(Exception ex)
        {
            return ex switch
            {
                OperationCanceledException => false,           // 用户/超时取消,不该重试
                ArgumentException => false,                    // 参数错(含 ANE/AORE),重试也是错
                FileNotFoundException => false,                 // 路径错
                DirectoryNotFoundException => false,
                UnauthorizedAccessException => false,           // 权限错(文件锁的 UnauthorizedAccess 在 IOException 路径里更常见)
                IOException => true,                           // 文件锁 / 磁盘瞬时错 / pipe 中断
                SocketException => true,                        // 网络抖动
                TimeoutException => true,                       // 网络/IO 超时,可能瞬时
                Win32Exception w when IsTransientWin32(w) => true,
                _ => false
            };
        }

        // Win32 瞬时错误码:
        //   ERROR_SHARING_VIOLATION (32) —— 文件被另一进程独占
        //   ERROR_LOCK_VIOLATION (33) —— 文件锁冲突
        //   ERROR_NOT_READY (21) —— 设备未就绪(USB/网络盘瞬时)
        //   ERROR_BUSY (170) —— 资源忙
        // 其他错误码(如 ERROR_ACCESS_DENIED=5、ERROR_FILE_NOT_FOUND=2)是结构性错误,不重试
        private static bool IsTransientWin32(Win32Exception w)
        {
            return w.NativeErrorCode is 21 or 33 or 170 or 32;
        }
    }
}