namespace ClawCode.Core.Interfaces
{
    /// <summary>
    /// 输出截断器 —— 把超长 stdout / stderr / 文件内容等塞进 LLM context 之前先截一刀。
    /// Phase 17 抽出来的契约,让 BashTool / PowerShellTool / RunScriptTool 共用同一份实现。
    /// 故意不暴露 stream / async:工具内部同步调用即可,简单直接。
    /// </summary>
    public interface IOutputTruncator
    {
        /// <summary>
        /// 截断字符串内容。返回 (truncated, wasTruncated):
        ///   - truncated:被截后(可能加 footer)的最终字符串
        ///   - wasTruncated:true = 任一维度(byte / line)被截
        /// </summary>
        /// <param name="content">要截的原始字符串(可能为空)</param>
        /// <param name="options">截断参数(默认 50KB / 2000 行)</param>
        (string Truncated, bool WasTruncated) Truncate(string content, OutputTruncatorOptions options);
    }

    /// <summary>
    /// 截断参数。
    /// 默认值跟 BashTool 历史行为一致(50KB / 2000 行),保证兼容。
    /// Label 是 footer 里的标记(典型 "stdout" / "stderr"),方便 LLM 定位丢了哪一段。
    /// </summary>
    public sealed record OutputTruncatorOptions(
        int MaxBytes = 50_000,
        int MaxLines = 2_000,
        string Label = "output");
}
