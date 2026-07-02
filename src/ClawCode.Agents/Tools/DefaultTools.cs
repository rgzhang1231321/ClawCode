using ClawCode.Core.Observability;
using Microsoft.Extensions.AI;
using System;
using System.Collections.Generic;

namespace ClawCode.Agents.Tools
{
    /// <summary>
    /// 默认工具集 —— Phase 5 文件工具 + Phase 6 shell 工具的"收口注册"。
    /// 两个独立工厂方法,刻意拆开:
    ///   - CreateFileToolSet:5 个文件工具(Read/Write/Edit/Glob/Grep)
    ///   - CreateShellToolSet:1 个 shell 工具(Bash)
    /// </summary>
    /// <remarks>
    /// 为什么拆成两个工厂(不混在一个数组里):
    ///   1) Gateway 默认不暴露 exec(Phase 12 接入 HTTP/SSE 时,sandbox 没就绪就别开 shell)
    ///   2) shell 工具不走文件工具的 approval 包装,有自己的 permission policy 流
    ///   3) 测试可以 mock 一边不影响另一边
    ///   4) 配置驱动时(Phase 9 appsettings.json)可以单独开/关其中一组
    /// 
    /// 调用方按需 concat 两者(本项目 TUI 都开,生产 Gateway 可能只开文件集)
    /// </remarks>
    public static class DefaultTools
    {
        /// <summary>
        /// 5 个文件工具(Read/Write/Edit/Glob/Grep),共享 workspaceRoot/approval/strictMode。
        /// </summary>
        public static AIFunction[] CreateFileToolSet(
            string? workspaceRoot = null,
            IFrameworkApprovalCallback? approval = null,
            bool strictMode = false)
        {
            return new AIFunction[]
            {
                AIFunctionFactory.Create(new ReadFileTool(workspaceRoot, approval, strictMode).ReadFileAsync),
                AIFunctionFactory.Create(new WriteFileTool(workspaceRoot, approval, strictMode).WriteFileAsync),
                AIFunctionFactory.Create(new EditFileTool(workspaceRoot, approval, strictMode).EditFileAsync),
                AIFunctionFactory.Create(new GlobTool(workspaceRoot, approval, strictMode).GlobAsync),
                AIFunctionFactory.Create(new GrepTool(workspaceRoot, approval, strictMode).GrepAsync),
            };
        }

        /// <summary>
        /// 1 个 shell 工具(Bash),共享 workspaceRoot/approval/strictMode,自带 permissions/runner。
        /// </summary>
        public static AIFunction[] CreateShellToolSet(
            string? workspaceRoot = null,
            IFrameworkApprovalCallback? approval = null,
            bool strictMode = false,
            ICommandPermissionPolicy? permissions = null,
            IProcessRunner? runner = null)
        {
            return new AIFunction[]
            {
                AIFunctionFactory.Create(
                    new BashTool(workspaceRoot, approval, strictMode, permissions, runner).BashAsync),
                 AIFunctionFactory.Create(
                    new PowerShellTool(workspaceRoot, approval, strictMode, permissions, runner).PowerShellAsync),
            };
        }

        /// <summary>
        /// Web 工具集:WebFetch 无 key 恒注册,WebSearch 仅在 provider+key 都配齐时才注册
        ///   没配就跳过注册 —— 不给 LLM 暴露一个"调了必报错"的工具(防安慰剂)
        /// 返回数组包含 1 或 2 个工具,调用方无脑 AddRange 即可
        /// </summary>
        /// <param name="http">共享 HttpClient —— 工厂外 new 一次传入,避免每次 new HttpClient 耗尽 socket</param>
        /// <param name="summarizer">二次摘要器(用 FastModel/Model 建);null = 不摘要,工具直接回原始内容</param>
        /// <param name="searchProviderName">留空 = 不注册 WebSearch。可选:"bocha"</param>
        /// <param name="searchApiKey">key 留空 = 不注册 WebSearch</param>
        /// <param name="searchEndpoint">provider 端点,留空走 provider 默认</param>
        /// <param name="maxContentLength">搜索结果/抓取正文的截断阈值</param>
        public static AIFunction[] CreateWebToolSet(
            HttpClient http,
            WebContentSummarizer? summarizer = null,
            string searchProviderName = "",
            string searchApiKey = "",
            string searchEndpoint = "",
            int maxContentLength = 100_000)
        {
            if (http is null) throw new ArgumentNullException(nameof(http));

            var tools = new List<AIFunction>
            {
                // WebFetch 永远在(无 key 也能跑,只用得起公网 + 不需要鉴权)
                AIFunctionFactory.Create(new WebFetchTool(http, maxContentLength, summarizer).WebFetchAsync)
            };

            // WebSearch 条件注册:provider + key 都有才挂,跟防"调了必失败"的安慰剂
            if (!string.IsNullOrWhiteSpace(searchProviderName) && !string.IsNullOrWhiteSpace(searchApiKey))
            {
                ISearchProvider? provider = searchProviderName.Trim().ToLowerInvariant() switch
                {
                    "bocha" => new BochaSearchProvider(http, searchApiKey, searchEndpoint),
                    // 留扩展点:Tavily / Brave / Serper 之后按相同 contract 实现
                    _ => null
                };
                if (provider is not null)
                {
                    tools.Add(AIFunctionFactory.Create(
                        new WebSearchTool(provider, maxContentLength, summarizer).WebSearchAsync));
                }
                else
                {
                    // 配了 provider 名但 factory 不识别 → 显式 stderr 提示
                    Console.Error.WriteLine(
                        $"[Web] SearchProvider '{searchProviderName}' 未识别,WebSearch 工具不注册(支持: bocha)");
                }
            }
            return tools.ToArray();
        }
    }
}
