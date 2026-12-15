# 如何配置 Lunil language server

[English](configuring-the-language-server.pub.md)

本指南面向真实项目配置 language server：界面语言、宿主注入的 library stub、将生成数据文件排除出索引、
require 搜索根、class factory 以及内存预算。前提是插件已安装且 workspace 已索引；安装见
[VS Code](vscode.zh-CN.pub.md)，嵌入库的预算见
[面向大型仓库的 LuaWorkspace](large-workspaces.zh-CN.pub.md)。

下文设置采用 VS Code `settings.json` 格式（`lunil.*` 点分扁平名）。裸 server 载荷把同样的值嵌套在
`settings.lunil` 下（`workspace.library`、`analysis.exclude`、……）；后者形式见
[language server reference](language-server.zh-CN.pub.md)。

## 1. 选择界面语言

`lunil.locale`（`auto`、`en` 或 `zh-cn`，默认 `auto`）本地化 hover card、signature-help 文档、Lunil
菜单项、状态栏文本与索引状态消息。`auto` 跟随 VS Code 界面语言。裸 server 也接受 `locale` 作为
initialization option 或通过 `workspace/didChangeConfiguration` 传入。修改后无需重启 server 即可生效。

## 2. 用 library stub 描述宿主注入的 API

`lunil.workspace.library` 指向只读目录，内含描述宿主（C++、C#、Unity、Godot 或游戏引擎）运行时注入的
global 与 class 的 LuaLS 风格 `---@meta` declaration stub：

```json
{
  "lunil.workspace.library": ["${workspaceFolder}/meta/game", "${workspaceFolder}/meta/net"]
}
```

Stub 中的 global 会参与每一次分析，因此 `Game.Player.Move()` 之类的链式调用保留类型、文档注释、
成员补全与 signature hover，而不是退化为 `any`。声明的 `---@class` 类型加入 workspace 声明图（类型名
导航与继承），`require` 也可以解析 library 目录内的 module。修改 stub 后运行 **Lunil: Reindex
Workspace** 无需重启即可生效。这是手写、社区格式的路径；机器生成的 host contract 使用
`lunil.hostContractPath` / `lunil.hostContractPaths` / `lunil.hostContractJson` 代替。

## 3. 让生成数据远离索引

`lunil.analysis.autoDetectDataFiles`（默认开启）自动把超大的生成数据文件排除出索引。文件只含 key、
字符串与数字的 table 字面量（无函数、require 或控制流）时判定为纯数据。检测适用于至少 512 KB 的文件，
最多检查前 4 MB，因此普通代码和小型配置表不受影响。

`lunil.analysis.exclude` 增加显式 glob 模式：

```json
{
  "lunil.analysis.exclude": ["data/**", "**/*.data.lua", "assets/{tables,configs}/**"]
}
```

- 模式匹配相对 workspace 的路径，使用 `/` 分隔。
- 不含分隔符的模式匹配任意目录下的文件名。
- 匹配不区分大小写。

修改这两个设置都会无重启地重新扫描 workspace。被排除的文件在索引期间不会读入内存或分析，因此数 GB 的
生成语料不再撑大驻留或索引时间。被排除但仍被代码 require 的 module 解析为 untyped value，而不是报告
unresolved-module 诊断；已索引的 module 优先于排除列表。在编辑器中打开被排除的文件仍会分析，关闭后回到
排除集合。**Lunil: Show Index Status** 会列出被排除的文件及其原因（模式匹配或自动检测）。

## 4. 通过搜索根解析 require

`lunil.require.searchPaths` 为 module 解析增加可选目录根。require 字符串会先按原样尝试，再依次把每个
根作为点号前缀尝试：

```json
{
  "lunil.require.searchPaths": ["scripts/client", "scripts/shared"]
}
```

以上面为例，`require("Utils.HttpUtils")` 可以解析名为 `scripts.client.Utils.HttpUtils` 或
`scripts.shared.Utils.HttpUtils` 的 module（按存在顺序取第一个）。根中的 `/` 或 `\` 会规范化为点号，
因此 `scripts/client` 与 `scripts.shared` 等价。修改该设置会无重启地重新扫描 workspace。

## 5. 识别 class factory

`lunil.analysis.classFactories` 告诉分析器哪些全局函数定义 class。factory 调用的第一个字符串字面量
参数是 class 名；当其余裸标识符参数是基类时，设置 `baseArguments: true`：

```json
{
  "lunil.analysis.classFactories": [
    "defineView",
    { "name": "class", "baseArguments": true }
  ]
}
```

被识别的 factory 会让 `local X = class("Name", Base)` 表现得像带注解的 class 值：hover 显示 class
card，`function X:method()` 写入定义方法，`X.new()` 产生实例，基类成员可解析，class hierarchy 也包含
该 class。修改该设置会无重启地重新扫描 workspace。

## 6. 理解内存预算

Server 的驻留预算按运行时授予本进程的内存（受 managed-heap hard limit 封顶的物理内存）自适应：保留的
module 分析、已关闭 document 的源码与缓存的 document analysis 各占总量一个带夹紧的比例（下限 64–96
MiB、上限 512 MiB–1 GiB；合计不超过可用内存四分之一）。未变更 module 从可复用的 snapshot projection
重合并，并跨重建共享驻留的名称与 symbol key，重建峰值接近稳态。`lunil.server.gcHeapHardLimitPercent`
（20–90，默认 70）在进程整体上兜底失控增长。小内存机器把预算收向下限；大内存机器为超大 workspace 获得
余量。

预算本身无需配置，会自动适配。需要显式控制预算的宿主请改为嵌入 `LuaWorkspace`，使用
[LuaWorkspace options](large-workspaces.zh-CN.pub.md)。

## 7. 大型项目中的宿主绑定和元表

如果项目通过 C# 和 C++ 注入了函数，我们可以先让绑定生成器导出 JSON 清单，再把清单的路径写入 VS Code 的设置文件。服务器会先读取 `lunil.hostContractPath`，然后按顺序读取 `lunil.hostContractPaths` 中列出的文件。相对路径将会基于工作区的第一个文件夹解析。每个文件只会被加载一次。如果用户已经设置了非空的 `lunil.hostContractJson`，服务器就只会使用这份内联清单。

每个全局变量或模块都应该由一份清单声明。服务器会合并同一路径下兼容的函数重载，并且会使用第一次声明的源码位置。下面的两段配置分别给出了工作区设置和 `Bindings/native.json` 的内容。

```json
{
  "lunil.hostContractPaths": ["Bindings/managed.json", "Bindings/native.json"]
}
```

```json
{
  "schemaVersion": 1,
  "contractId": "native",
  "functions": {
    "engine.spawn": {
      "path": "engine.spawn",
      "documentation": "Create an entity.",
      "parameters": [{ "name": "kind", "type": { "kind": "String" } }],
      "source": {
        "uri": "../include/entity.hpp", "line": 20, "column": 5,
        "implementationUri": "../src/entity.cpp",
        "implementationLine": 84, "implementationColumn": 5
      }
    }
  }
}
```

源码路径将会基于清单所在的目录解析。行号和列号都从 1 开始，列号按 UTF-16 代码单元计数。对于 C# 接口，我们可以把声明路径和实现路径都指向 `.cs` 文件。编辑器允许清单省略空集合。[宿主契约生成器](external-host-analysis.zh-CN.pub.md)会生成完整的清单。VS Code 会自动重新加载发生变化的文件。如果某个文件解析失败，服务器将会继续使用上一组有效的清单。

我们可以在 `local spawn = engine.spawn` 中选择函数名，然后使用“转到定义”打开头文件，或者使用“转到实现”打开实现文件。如果清单没有提供源码位置，服务器将会打开虚拟的 Lua 声明文件。因为服务器不会执行项目里的宿主代码，所以仅在运行时注册的接口仍然需要由项目提供声明。

至于元表，我们可以把光标放到运算符、调用的左括号或成员名上，再执行跳转。对于通过 `__index` 表继承的成员，编辑器会打开实际的字段定义。如果 `__index` 是一个函数，编辑器会打开该函数。在运算符对应的元方法上查找引用时，结果也会包含隐式调用。工作区符号搜索中的 `__` 查询还会列出私有的元方法声明。对于运行时选择的表和动态生成的键，静态分析可能无法确定唯一的目标。

我们可以在仓库根目录运行以下两组性能测试。测试程序会报告首次索引和交互请求的耗时，还会记录搜索符号和修改单个文件时的性能以及进程的内存占用。

```powershell
dotnet run --project benchmarks/Lunil.LanguageServer.Scale -c Release -- --profile=1m
dotnet run --project benchmarks/Lunil.LanguageServer.Scale -c Release -- --profile=10m
```

## 预期结果

Server 使用所选语言、了解宿主注入的 API 面、解析配置的 require 前缀、识别 class factory、索引时忽略
生成数据，并按机器内存保持驻留成比例——每项设置的查阅事实在
[language server reference](language-server.zh-CN.pub.md)，迁移说明在
[0.18 指南](migration-0.18.0.zh-CN.pub.md)。