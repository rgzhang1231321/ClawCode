using System;
using System.Collections.Generic;
using System.ComponentModel;
using System.Text;

namespace ClawCode.Agents.Tools
{
    /// <summary>
    /// 回显输入 —— Phase 5 文件工具集的"最小模板"。
    /// 注意:没有字段、没有构造注入。
    /// 真正的"实例 + 构造注入 approval/trace"模式在 ReadFileTool 第一次出现。
    /// </summary>
    public sealed class EchoTool           // ← sealed:不让继承(每个工具都是具体类)
    {
        [Description("Echoes the input message back. Useful for testing tool call capability.")]
        // 返回 Task<string> 而不是 string —— 与 MAF / M.E.AI 的 asynWWc 工具约定一致
        // 后面 ReadFileTool/WriteFileTool 等都是 Task<string>,先对齐
        // 方法名 EchoAsync 是约定:async 方法以 Async 结尾
        public Task<string> EchoAsync(
            [Description("The message to echo back.")] string message)
        {
            // Task.FromResult 包装同步结果,避免编译器警告"async 方法缺少 await"
            // 真正的异步工具(ReadFileTool)会用 async/await + File.ReadAllText
            return Task.FromResult($"Echo: {message}");
        }
    }
}
