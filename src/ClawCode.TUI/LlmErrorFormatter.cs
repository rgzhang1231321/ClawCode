using System;
using System.Net;
using System.Net.Http;

namespace ClawCode.TUI
{
    /// <summary>
    /// 把 LLM 调用相关的异常格式化成用户友好的错误消息(无 stack trace)。
    /// 非识别的异常保留完整 ToString()(开发期诊断需要)。
    /// </summary>
    /// <remarks>
    /// 覆盖范围跟 <see cref="ClawCode.Agents.Middleware.RetryChatClient"/> 对齐:
    /// <list type="bullet">
    /// <item><description><see cref="HttpRequestException"/> -- DNS / 连接失败 / 底层 HttpClient 超时</description></item>
    /// <item><description>协议层异常(Azure HttpOperationException / OpenAI client 异常)带 status code -- 反射读,不耦合具体 SDK</description></item>
    /// </list>
    /// 不覆盖:OperationCanceledException(用户取消,显示简短"被取消")/ 其他异常(显示完整 stack trace 用于诊断)。
    /// </remarks>
    public static class LlmErrorFormatter
    {
        /// <summary>
        /// 把异常格式化成面向用户的错误消息。识别的 LLM 异常返回友好消息(无 stack trace),
        /// 不识别的返回 <c>"未处理异常: {ex}"</c>(完整 ToString(),含 stack trace)。
        /// </summary>
        public static string Format(Exception ex)
        {
            // 网络层:DNS / 连接失败 / 底层 HttpClient 超时
            if (ex is HttpRequestException)
            {
                return $"网络请求失败: {ex.Message}\n" +
                       "请检查 LLM.Endpoint 是否可达、网络是否畅通。";
            }

            // 协议层:反射读 StatusCode,不耦合具体 SDK
            //   HttpOperationException 在 Azure SDK / OpenAI SDK 里 type 全名不同,但都有 StatusCode 属性
            var status = TryGetStatusCode(ex);
            if (status.HasValue)
            {
                return status.Value switch
                {
                    401 => $"API Key 无效或已过期(401)。{ex.Message}\n" +
                           "请在 appsettings.json 配置有效的 LLM.ApiKey,或通过 $env:LLM_API_KEY 设置。",
                    403 => $"API Key 无访问权限(403)。{ex.Message}\n" +
                           "可能 Key 没开该模型权限,或 Endpoint 配置不匹配。",
                    404 => $"请求路径不存在(404)。{ex.Message}\n" +
                           "请检查 LLM.Endpoint 配置(常见:多写了 /chat/completions 或少写了 /v1)。",
                    429 => $"请求过于频繁(429,rate limit)。{ex.Message}\n" +
                           "请稍后再试,或在 appsettings.json 调大 LLM.Retry.MaxAttempts。",
                    >= 500 and < 600 => $"LLM 服务端错误({status.Value})。{ex.Message}\n" +
                                        "已自动重试仍失败,请稍后再试。",
                    _ => $"LLM 请求失败(HTTP {status.Value})。{ex.Message}",
                };
            }

            // 用户取消(Ctrl+C 路径已被 ChatLoop 上面的 catch 抢走,这里是其他取消场景,比如超时)
            if (ex is OperationCanceledException)
            {
                return "请求被取消。";
            }

            // 其他异常 -> 保留完整信息(开发期诊断需要 stack trace)
            //   生产 bug 不打印 stack trace 等于瞎修 -- ex.Message 永远是"Input string was not in a correct format"
            //   这种万能错误,没 stack trace 根本不知道哪一行抛的
            return $"未处理异常: {ex}";
        }

        /// <summary>
        /// 反射读 StatusCode 属性(协议层异常通用模式)。
        /// 跟 RetryChatClient.IsTransient 同款逻辑,不直接共享代码是因为 Agents 层不能引 TUI,
        /// TUI 这边是为 UI 渲染做的格式化,语义上分开更清晰。
        /// </summary>
        private static int? TryGetStatusCode(Exception ex)
        {
            var prop = ex.GetType().GetProperty("StatusCode");
            if (prop is null) return null;
            return prop.GetValue(ex) switch
            {
                int code => code,
                HttpStatusCode httpStatus => (int)httpStatus,
                _ => null,
            };
        }
    }
}
