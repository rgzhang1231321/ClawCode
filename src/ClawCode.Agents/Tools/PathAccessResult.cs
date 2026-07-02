using System;
using System.Collections.Generic;
using System.Text;

namespace ClawCode.Agents.Tools
{
    /// <summary>
    /// 路径解析结果 —— WorkspacePathResolver 解析完一条路径后返回的值。
    /// 携带:解析后的绝对路径 + 是否越界标志。
    /// </summary>
    /// <remarks>
    /// 设计选择 —— 用 <c>readonly record struct</c> 而不是 <c>record class</c>:
    /// (1) 每次工具调用都至少调一次 ResolveFilePath,需要零堆分配
    /// (2) record struct 自动生成 Equals / GetHashCode / ToString / 解构
    /// (3) readonly 防止字段被改(不可变值类型)
    /// 字段命名:对齐 ClawAgent 的同名 record,后续 Phase 7 跨项目参考代码无障碍。
    /// </remarks>
    public readonly record struct PathAccessResult(string Path, bool IsOutsideWorkspace);
}
