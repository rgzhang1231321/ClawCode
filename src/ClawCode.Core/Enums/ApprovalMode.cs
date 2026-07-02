using System;
using System.Collections.Generic;
using System.Text;

namespace ClawCode.Core.Enums
{
    public enum ApprovalMode
    {
        /// <summary>
        /// /// <summary>每次工具调用都询问外部。</summary>
        /// </summary>
        Always = 0,
        /// <summary>只读类工具(Read/Glob/Grep)跳过审批,写入类(Write/Edit/Shell)询问。</summary>
        ReadOnlyAuto = 1,
        /// <summary>完全信任,所有工具调用都跳过审批。仅在用户明确开启时使用。</summary>
        Never = 2,

    }
}
