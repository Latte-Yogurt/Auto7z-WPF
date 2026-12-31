namespace Auto7z_WPF.Services
{
    /// <summary>
    /// 只按入口和已解析的启动事实判断命令行语义与借用控制台的条件。
    /// 来源探测、控制台操作和实际分流仍由 App 执行。
    /// </summary>
    internal static class StartupRoute
    {
        internal static bool UsesConsolePipeline(bool shellMenuSemantics, bool mustRejectUnknown,
            bool hasSwitch, bool help, bool register, bool unregister, bool guiEntry)
        {
            // 未知或冲突开关即使来自外壳，也要交给命令行管道报错。
            if (guiEntry)
                return mustRejectUnknown || (!shellMenuSemantics && (hasSwitch || help || register || unregister));

            return !shellMenuSemantics || mustRejectUnknown;
        }

        // 图形入口按命令行语义借用；控制台入口的借用条件与管道分流不同。
        internal static bool ShouldAttachForConsoleEntry(bool consoleMode, bool help, bool register, bool unregister)
        {
            return consoleMode || help || register || unregister;
        }
    }
}
