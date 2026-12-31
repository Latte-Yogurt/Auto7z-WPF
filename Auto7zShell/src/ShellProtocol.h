
// 外壳扩展使用的协议常量。托管主程序独立解析，变更协议时必须同步核对两端。
#pragma once

// 命令行里用 # 打头标记「后面跟的是映射名」，主程序靠它把协议参数和普通参数分开
#define SHELL_MAP_PREFIX L'#'

// 共享内存第一个 wchar_t 是这枚标记，为 0 表示其后按 UTF-16 平铺路径，留出以后换编码的余地
#define SHELL_MAP_MARKER 0

// 映射名和事件名分别由对应前缀加独立生成的 GUID 组成；拒绝复用已有对象。
#define SHELL_MAP_NAME_PREFIX L"Auto7zShellMap"
#define SHELL_EVENT_NAME_PREFIX L"Auto7zShellEvent"
