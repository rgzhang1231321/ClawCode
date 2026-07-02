using System.Net.Http.Json;
using System.Text.Json;

namespace ClawCode.Agents.Tools
{
    /// <remarks>
    /// 博查 Bocha —— 国内直连的中文 AI 搜索 API
    /// 端点:POST https://api.bochaai.com/v1/web-search
    /// 请求:{ "query": "string", "summary": false, "count": int, "freshness": "noLimit" }
    /// 响应(成功):{ "code": 200, "data": { "webPages": { "value": [ { "name", "url", "snippet", "datePublished" } ] } } }
    /// 响应(失败):{ "code": 4xx, "message": "..." }
    ///   summary=false 不调二次 LLM 摘要 —— 跟 WebFetch 同理,节省成本,正文让主 LLM 自取
    /// </remarks>
    public sealed class BochaSearchProvider : ISearchProvider
    {
        public string Name => "bocha";
        private const string DefaultEndpoint = "https://api.bochaai.com/v1/web-search";
        private readonly HttpClient _http;
        private readonly string _apiKey;
        private readonly string _endpoint;

        public BochaSearchProvider(HttpClient http, string apiKey, string endpoint = "")
        {
            _http = http ?? throw new ArgumentNullException(nameof(http));
            if (string.IsNullOrWhiteSpace(apiKey))
                throw new ArgumentException("Bocha apiKey is required", nameof(apiKey));
            _apiKey = apiKey;
            _endpoint = string.IsNullOrWhiteSpace(endpoint) ? DefaultEndpoint : endpoint.TrimEnd('/');
        }

        public async Task<WebSearchResults> SearchAsync(string query, int count, CancellationToken ct = default)
        {
            // count 限 1-50:博查文档范围;超了直接截断
            if (count <= 0) count = 10;
            if (count > 50) count = 50;

            // Bocha 接口是 application/json POST
            var payload = new
            {
                query,
                summary = false,           // 不调二次摘要,raw 即可
                count,
                freshness = "noLimit"
            };

            using var req = new HttpRequestMessage(HttpMethod.Post, _endpoint)
            {
                Content = JsonContent.Create(payload)
            };
            req.Headers.Authorization = new System.Net.Http.Headers.AuthenticationHeaderValue("Bearer", _apiKey);

            using var resp = await _http.SendAsync(req, ct).ConfigureAwait(false);
            var raw = await resp.Content.ReadAsStringAsync(ct).ConfigureAwait(false);

            if (!resp.IsSuccessStatusCode)
            {
                return new WebSearchResults($"ERROR: Bocha HTTP {(int)resp.StatusCode}: {Truncate(raw, 200)}", 0);
            }

            return ParseBochaResponse(raw, count);
        }

        // 用 JsonDocument 解析而不是强类型 record:博查字段多而杂 + 我们只取 3 个,
        //   强类型 + 系统源代码生成器会写一大坨,JsonDocument + 链式 TryGetProperty 紧凑得多
        private static WebSearchResults ParseBochaResponse(string raw, int requested)
        {
            try
            {
                using var doc = JsonDocument.Parse(raw);
                var root = doc.RootElement;

                // Bocha 失败响应:code != 200 + message
                if (root.TryGetProperty("code", out var codeEl) && codeEl.ValueKind == JsonValueKind.Number)
                {
                    var code = codeEl.GetInt32();
                    if (code != 200)
                    {
                        var msg = root.TryGetProperty("message", out var m) ? m.GetString() : "(no message)";
                        return new WebSearchResults($"ERROR: Bocha returned code={code}: {msg}", 0);
                    }
                }

                // data.webPages.value[] —— 防御性逐层 TryGetProperty,字段不存在不崩
                if (!root.TryGetProperty("data", out var data) ||
                    !data.TryGetProperty("webPages", out var pages) ||
                    !pages.TryGetProperty("value", out var arr) ||
                    arr.ValueKind != JsonValueKind.Array)
                {
                    return new WebSearchResults("ERROR: Bocha response shape unexpected (no data.webPages.value).", 0);
                }

                var sb = new System.Text.StringBuilder();
                var n = 0;
                foreach (var item in arr.EnumerateArray())
                {
                    var name = item.TryGetProperty("name", out var nEl) ? nEl.GetString() ?? "" : "";
                    var url = item.TryGetProperty("url", out var uEl) ? uEl.GetString() ?? "" : "";
                    var snippet = item.TryGetProperty("snippet", out var sEl) ? sEl.GetString() ?? "" : "";
                    var date = item.TryGetProperty("datePublished", out var dEl) ? dEl.GetString() ?? "" : "";

                    if (string.IsNullOrEmpty(name) && string.IsNullOrEmpty(url)) continue;
                    sb.Append(n + 1).Append(". [")
                      .Append(string.IsNullOrEmpty(name) ? url : name).Append("](")
                      .Append(url).Append(")\n");
                    if (!string.IsNullOrEmpty(snippet)) sb.Append("   ").Append(snippet.Trim()).Append('\n');
                    if (!string.IsNullOrEmpty(date)) sb.Append("   日期: ").Append(date).Append('\n');
                    n++;
                }

                if (n == 0)
                {
                    return new WebSearchResults("搜索未返回结果。", 0);
                }
                sb.Insert(0, $"搜索到 {n} 条结果(请求 {requested}):\n\n");
                return new WebSearchResults(sb.ToString().TrimEnd(), n);
            }
            catch (JsonException ex)
            {
                return new WebSearchResults($"ERROR: failed to parse Bocha response: {ex.Message}", 0);
            }
        }

        private static string Truncate(string s, int max) => s.Length <= max ? s : s.Substring(0, max) + "...";
    }
}
