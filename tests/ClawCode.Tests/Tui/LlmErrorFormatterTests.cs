using ClawCode.TUI;
using System;
using System.Net;
using System.Net.Http;
using Xunit;

namespace ClawCode.Tests.Tui
{
    /// <summary>
    /// LlmErrorFormatter 单测:验证各种 LLM 异常类型映射到友好消息(无 stack trace),
    /// 不识别的异常保留完整 ToString()(含 stack trace 用于诊断)。
    /// </summary>
    public class LlmErrorFormatterTests
    {
        // 测试用的"假"协议层异常 -- 跟生产 HttpOperationException(Azure SDK / OpenAI SDK)形状一致
        //   都有 StatusCode 属性(反射 read)。测试不引 Azure 包,自己造一个最小等价物。
        public sealed class FakeHttpOperationException : Exception
        {
            public int StatusCode { get; }
            public FakeHttpOperationException(int statusCode, string message = "proto error") : base(message)
            {
                StatusCode = statusCode;
            }
        }

        // HttpStatusCode enum 版本(某些 SDK 的 StatusCode 是 enum 不是 int)
        public sealed class FakeHttpOperationExceptionEnum : Exception
        {
            public HttpStatusCode StatusCode { get; }
            public FakeHttpOperationExceptionEnum(HttpStatusCode statusCode, string message = "proto error") : base(message)
            {
                StatusCode = statusCode;
            }
        }

        [Fact]
        public void HttpRequestException_返回网络层友好消息无stack()
        {
            var ex = new HttpRequestException("connection refused");
            var msg = LlmErrorFormatter.Format(ex);

            Assert.Contains("网络请求失败", msg);
            Assert.Contains("connection refused", msg);
            Assert.DoesNotContain("at ", msg);  // stack trace 不该出现
        }

        [Fact]
        public void Status401_返回APIKey无效消息()
        {
            var ex = new FakeHttpOperationException(401, "invalid api key");
            var msg = LlmErrorFormatter.Format(ex);

            Assert.Contains("API Key 无效或已过期(401)", msg);
            Assert.Contains("invalid api key", msg);
            Assert.Contains("LLM.ApiKey", msg);  // 引导用户配置
            Assert.DoesNotContain("at ", msg);
        }

        [Fact]
        public void Status403_返回无权限消息()
        {
            var ex = new FakeHttpOperationException(403, "forbidden");
            var msg = LlmErrorFormatter.Format(ex);

            Assert.Contains("API Key 无访问权限(403)", msg);
            Assert.Contains("forbidden", msg);
            Assert.DoesNotContain("at ", msg);
        }

        [Fact]
        public void Status404_返回路径不存在消息()
        {
            var ex = new FakeHttpOperationException(404, "not found");
            var msg = LlmErrorFormatter.Format(ex);

            Assert.Contains("请求路径不存在(404)", msg);
            Assert.Contains("LLM.Endpoint", msg);  // 引导检查 Endpoint 配置
            Assert.DoesNotContain("at ", msg);
        }

        [Fact]
        public void Status429_返回rateLimit消息()
        {
            var ex = new FakeHttpOperationException(429, "too many requests");
            var msg = LlmErrorFormatter.Format(ex);

            Assert.Contains("请求过于频繁(429", msg);
            Assert.Contains("too many requests", msg);
            Assert.Contains("MaxAttempts", msg);  // 引导调大重试
            Assert.DoesNotContain("at ", msg);
        }

        [Theory]
        [InlineData(500)]
        [InlineData(502)]
        [InlineData(503)]
        [InlineData(504)]
        public void Status5xx_返回服务端错误消息(int code)
        {
            var ex = new FakeHttpOperationException(code, "server error");
            var msg = LlmErrorFormatter.Format(ex);

            Assert.Contains($"LLM 服务端错误({code})", msg);
            Assert.Contains("server error", msg);
            Assert.DoesNotContain("at ", msg);
        }

        [Fact]
        public void Status418_未知状态码返回通用LLM失败消息()
        {
            // 418 不在 401/403/404/429/5xx 任何分支 -> 走 default
            var ex = new FakeHttpOperationException(418, "i'm a teapot");
            var msg = LlmErrorFormatter.Format(ex);

            Assert.Contains("LLM 请求失败(HTTP 418)", msg);
            Assert.Contains("i'm a teapot", msg);
            Assert.DoesNotContain("at ", msg);
        }

        [Fact]
        public void HttpStatusCode枚举_也能反射识别()
        {
            // 某些 SDK 的 StatusCode 是 enum 不是 int,LlmErrorFormatter 要兼容
            var ex = new FakeHttpOperationExceptionEnum(HttpStatusCode.TooManyRequests, "enum variant");
            var msg = LlmErrorFormatter.Format(ex);

            Assert.Contains("请求过于频繁(429", msg);
            Assert.Contains("enum variant", msg);
        }

        [Fact]
        public void OperationCanceledException_返回被取消消息()
        {
            var ex = new OperationCanceledException("cancelled");
            var msg = LlmErrorFormatter.Format(ex);

            Assert.Contains("请求被取消", msg);
            Assert.DoesNotContain("at ", msg);
        }

        [Fact]
        public void 未识别异常_保留完整ToString含stack()
        {
            // ArgumentException 是 LlmErrorFormatter 不认识的异常 -> 走 fallback,保留 ex.ToString()
            //   这是为了开发期诊断 -- ex.Message 经常是万能错误,没 stack trace 根本定位不到
            try
            {
                throw new ArgumentException("bad arg", "paramName");
            }
            catch (Exception ex)
            {
                var msg = LlmErrorFormatter.Format(ex);

                Assert.Contains("未处理异常:", msg);
                Assert.Contains("bad arg", msg);
                Assert.Contains("at ", msg);  // stack trace 必须保留
            }
        }

        [Fact]
        public void NullReferenceException_保留完整ToString()
        {
            try
            {
                throw new NullReferenceException("obj was null");
            }
            catch (Exception ex)
            {
                var msg = LlmErrorFormatter.Format(ex);

                Assert.Contains("未处理异常:", msg);
                Assert.Contains("obj was null", msg);
                Assert.Contains("at ", msg);
            }
        }

        [Fact]
        public void 无StatusCode属性的异常_不当作LLM错误()
        {
            // InvalidOperationException 没有 StatusCode 属性 -> 走 fallback,保留 stack
            try
            {
                throw new InvalidOperationException("bad state");
            }
            catch (Exception ex)
            {
                var msg = LlmErrorFormatter.Format(ex);

                Assert.Contains("未处理异常:", msg);
                Assert.Contains("bad state", msg);
                Assert.Contains("at ", msg);
            }
        }
    }
}
