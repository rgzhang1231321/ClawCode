namespace ClawCode.TUI.Rendering
{
    // AnsiConsole 是全局 static,底层 Console.Out 并发写会错乱 escape 码。
    // trace pump(后台线程)和主循环(流式输出)会同时写 → 用这个全局锁串行化。
    // 只保证"不损坏",不消除"交错"(交错是 trace 实时追加的预期行为)。
    internal static class ConsoleGate
    {
        public static readonly object Sync = new();
    }
}
