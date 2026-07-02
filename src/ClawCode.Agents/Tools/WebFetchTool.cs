using System.ComponentModel;
using System.Net;
using System.Net.Sockets;
using System.Text;
using System.Text.RegularExpressions;
using HtmlAgilityPack;

namespace ClawCode.Agents.Tools
{
    /// <remarks>
    /// LLM 可调工具:抓一个公开网页,清洗成正文后用便宜模型(FastModel)二次摘要返回。
    ///   二次摘要动机:原始正文可能几万字,直接灌主模型 context 又贵又占;
    ///   先让便宜模型按 prompt 蒸馏成要点,主模型只收精华。summarizer 内部用裸 IChatClient。
    ///   摘要失败(便宜模型报错/超时)→ 降级返回清洗后的原始正文,数据不丢。
    /// 共享一个 HttpClient(构造注入):每次 new HttpClient 会耗尽 socket,这是生产级硬要求。
    /// 安全:只放行 http/https + SSRF 防护(拦内网/环回/云元数据),防 LLM 被诱导去打内网。
    /// </remarks>
    public sealed class WebFetchTool
    {
        private readonly HttpClient _http;
        private readonly int _maxContentLength;
        private readonly WebContentSummarizer? _summarizer;

        public WebFetchTool(HttpClient http, int maxContentLength = 100_000, WebContentSummarizer? summarizer = null)
        {
            _http = http ?? throw new ArgumentNullException(nameof(http));
            _maxContentLength = maxContentLength > 0 ? maxContentLength : 100_000;
            _summarizer = summarizer;
        }

        [Description("Fetch a web page by URL and return its content. " +
            "The page is cleaned to text and then summarized by a fast model. " +
            "Optionally pass a prompt describing exactly what to extract (e.g. 'find the install command'). " +
            "Use this to read documentation, articles, API references, or any public web page. " +
            "Only http/https URLs are allowed.")]
        public async Task<string> WebFetchAsync(
            [Description("The absolute http:// or https:// URL to fetch.")]
            string url,
            [Description("Optional: what to extract or focus on from the page. Leave empty for a general summary.")]
            string? prompt = null,
            CancellationToken cancellationToken = default)
        {
            // 1) URL 合法性 + 协议白名单:非 http/https 一律拒(file:// / ftp:// 等不碰)
            if (!Uri.TryCreate(url, UriKind.Absolute, out var uri) ||
                (uri.Scheme != Uri.UriSchemeHttp && uri.Scheme != Uri.UriSchemeHttps))
            {
                return "ERROR: invalid URL. Provide an absolute http:// or https:// URL.";
            }

            // 2) SSRF 防护:域名 DNS 解析后逐个 IP 判,命中内网/环回/云元数据地址就拒
            if (await IsBlockedHostAsync(uri, cancellationToken).ConfigureAwait(false))
            {
                return $"ERROR: refusing to fetch private/internal address '{uri.Host}'.";
            }

            string cleaned;
            try
            {
                using var req = new HttpRequestMessage(HttpMethod.Get, uri);
                // ResponseHeadersRead:先拿 header 判状态/类型,别急着把整个 body 拉进内存
                using var resp = await _http.SendAsync(req, HttpCompletionOption.ResponseHeadersRead, cancellationToken).ConfigureAwait(false);
                if (!resp.IsSuccessStatusCode)
                {
                    return $"ERROR: HTTP {(int)resp.StatusCode} {resp.ReasonPhrase} for {uri}";
                }

                var media = resp.Content.Headers.ContentType?.MediaType ?? "";
                var body = await resp.Content.ReadAsStringAsync(cancellationToken).ConfigureAwait(false);

                // HTML 走 HtmlAgilityPack 清洗;json/纯文本等直接回原文(再截断)
                var text = media.Contains("html", StringComparison.OrdinalIgnoreCase)
                    ? ExtractText(body)
                    : body;
                cleaned = Truncate(text);
            }
            catch (OperationCanceledException)
            {
                return "ERROR: fetch cancelled or timed out.";
            }
            catch (Exception ex)
            {
                return $"ERROR: fetch failed: {ex.Message}";
            }

            // 3) 二次摘要:没注入 summarizer 就直接回清洗正文;有则让便宜模型蒸馏,失败降级回原文
            if (_summarizer is null || string.IsNullOrWhiteSpace(cleaned))
            {
                return cleaned;
            }
            try
            {
                var instruction = string.IsNullOrWhiteSpace(prompt)
                    ? "你是网页内容提炼助手。用中文简洁提炼下面网页正文的关键信息,保留重要事实、数字、代码、链接,去掉导航/广告/噪声。不要编造正文没有的内容。"
                    : $"你是网页内容提炼助手。用户的关注点是:「{prompt}」。请只围绕这个关注点,从下面网页正文中提取相关信息并简洁作答;正文没有相关内容就明说。不要编造。";
                var summary = await _summarizer.SummarizeAsync(instruction, cleaned, cancellationToken).ConfigureAwait(false);
                // 便宜模型偶尔返回空 → 别把空丢给主模型,降级回原文
                return string.IsNullOrWhiteSpace(summary) ? cleaned : summary;
            }
            catch (OperationCanceledException)
            {
                return "ERROR: fetch cancelled or timed out.";
            }
            catch
            {
                // 摘要模型报错(限流/端点挂)→ 降级返回清洗后的原始正文,数据不丢
                return cleaned;
            }
        }

        // HtmlAgilityPack 抽正文:先删 script/style/nav/footer 等噪声节点,再取 body 的 InnerText
        //   DeEntitize 把 &amp; &#39; 之类实体还原成真字符
        private static string ExtractText(string html)
        {
            var doc = new HtmlDocument();
            doc.LoadHtml(html);

            var noise = doc.DocumentNode.SelectNodes("//script|//style|//noscript|//nav|//footer|//svg|//head|//iframe");
            if (noise is not null)
            {
                foreach (var n in noise) n.Remove();
            }

            var body = doc.DocumentNode.SelectSingleNode("//body") ?? doc.DocumentNode;
            var raw = HtmlEntity.DeEntitize(body.InnerText) ?? "";

            // 折叠空白:每行内多空格压成一个,连续空行压成最多一个 —— 省 token 又保留段落感
            raw = Regex.Replace(raw, "[ \\t\\f\\v]+", " ");
            raw = Regex.Replace(raw, "(\\r?\\n){3,}", "\n\n");
            return raw.Trim();
        }

        private string Truncate(string text)
        {
            if (text.Length <= _maxContentLength) return text;
            return text.Substring(0, _maxContentLength) +
                   $"\n\n... [truncated at {_maxContentLength} chars]";
        }

        // SSRF 判定:host 是字面 IP → 直接判;是域名 → DNS 解析后所有 IP 都判,任一命中即拒
        //   拦:环回(127.*/::1)、私网(10./172.16-31./192.168.)、链路本地(169.254.* 含云元数据 169.254.169.254)、IPv6 唯一本地(fc00::/7)
        private static async Task<bool> IsBlockedHostAsync(Uri uri, CancellationToken ct)
        {
            var host = uri.Host;
            if (host.Equals("localhost", StringComparison.OrdinalIgnoreCase)) return true;

            if (IPAddress.TryParse(host, out var literal))
            {
                return IsPrivate(literal);
            }

            try
            {
                var addrs = await Dns.GetHostAddressesAsync(host, ct).ConfigureAwait(false);
                foreach (var a in addrs)
                {
                    if (IsPrivate(a)) return true;
                }
                return false;
            }
            catch
            {
                // 解析不了的域名:交给后面 HttpClient 去报错,别在这误杀
                return false;
            }
        }

        private static bool IsPrivate(IPAddress ip)
        {
            if (IPAddress.IsLoopback(ip)) return true;

            if (ip.AddressFamily == AddressFamily.InterNetwork)
            {
                var b = ip.GetAddressBytes();
                if (b[0] == 10) return true;                          // 10.0.0.0/8
                if (b[0] == 172 && b[1] >= 16 && b[1] <= 31) return true; // 172.16.0.0/12
                if (b[0] == 192 && b[1] == 168) return true;          // 192.168.0.0/16
                if (b[0] == 169 && b[1] == 254) return true;          // 169.254.0.0/16(含云元数据)
                if (b[0] == 0) return true;                           // 0.0.0.0/8
                return false;
            }

            if (ip.AddressFamily == AddressFamily.InterNetworkV6)
            {
                if (ip.IsIPv6LinkLocal) return true;                  // fe80::/10
                var b = ip.GetAddressBytes();
                if ((b[0] & 0xFE) == 0xFC) return true;               // fc00::/7 唯一本地地址
                return false;
            }
            return false;
        }
    }
}
