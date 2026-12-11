# TextRewind

TextRewind 是 [FolderRewind](https://github.com/Leafuke/FolderRewind) 的文本与配置文件插件，为普通文件夹项目提供历史内容比较、文本三方合并和实验性文件级增量存储。

## 功能

- **历史比较**：比较同一来源的两个历史版本，查看文本行差异、JSON 字段位置和文本格式。
- **文本合并**：合并两侧的独立修改，并为每个冲突区段选择共同基点、目标或来源版本。编码与 BOM、行尾格式和末尾换行出现分歧时，可以分别选择。
- **JSON 合并**：按字段组合独立修改，保留未更改的键序、空白、数字和转义写法。两侧对同一数组的冲突修改以整个数组为单位选择。
- **文件级增量存储**：可选的实验性存储会保存备份范围内所有文件的原始字节，包括二进制文件。Smart 模式可以复用未变文件。

文本比较和合并支持 UTF-8，以及带 BOM 的 UTF-16 LE／BE。常见文本、Markdown、源码文件和 `README`、`Dockerfile` 等文件名支持行级合并；JSON 支持字段级合并。YAML、TOML、INI 和 XML 支持行差异比较，冲突时选择整份文件。JSON 无法可靠分析或文件超出细粒度合并预算时，冲突也按整份文件选择。

文本合并分析要求共同基点、目标和来源中都有该文件，每侧文件不超过 2 MiB。不满足这些条件或无法识别的文件由 FolderRewind 按文件处理。比较预览达到上限时，界面会标明只显示了部分内容。

## 安装和使用

TextRewind 0.2.0 需要 **FolderRewind 1.11.3 或更新版本**，宿主须支持 **Plugin API 3.27**。从 [GitHub Releases](https://github.com/Leafuke/FolderRewind-Plugin-Text/releases) 下载 `.frplugin` 和同版 `.sha256` 文件，核对 SHA-256 后，在 FolderRewind 的插件管理中选择「安装 .frplugin 插件包」并启用插件。

创建普通文件夹项目并保存历史版本后，可以使用以下功能：

1. 在历史记录中选择「与其他版本比较…」，选定同一来源的参照版本并点击「比较版本」。选择文件后，在「内容比较插件」中选择「文本比较」查看差异。
2. 在[分支合并](https://folderrewind.top/docs/guides/history-branches)中选择 TextRewind 的「文本与 JSON」策略，处理各处冲突并审阅结果。也可以导入手动整理的文件，作为该文件的完整合并结果。

历史比较和合并可以使用已有的可读备份。要启用文件级增量存储，请在普通文件夹项目设置的「语义备份（实验性）」中开启「启用实验性语义增量备份」并保存。此功能要求完整来源及 Full 或 Smart 备份模式；单个版本最多包含 100,000 个文件，文件内容合计最多 16 GiB。

这种存储使用 `content-bundle` v1 格式。恢复时需要能读取该格式的兼容插件，以及该版本所需的全部备份依赖。关闭实验性备份不会删除已有的增量版本。

## 本地构建

构建需要 [global.json](global.json) 指定的 .NET 10 SDK、PowerShell 7、`FolderRewind.Plugin.Abstractions` 3.27.0 包及其来源记录。可以在 FolderRewind 仓库生成 SDK 候选目录；SDK 和构建输入须已提交，SDK 版本须为 3.27.0，输出目录必须是尚不存在的路径。

```powershell
# 在 FolderRewind 仓库根目录执行
./scripts/release/New-DevelopmentPluginContract.ps1 -OutputDirectory 'D:\path\to\sdk-candidate'
```

然后在 TextRewind 仓库根目录执行，将路径替换为生成的候选目录：

```powershell
$sdk = 'D:\path\to\sdk-candidate'
./tools/Build-Plugin.ps1 -Provenance "$sdk/contract.candidate.json" -NuGetConfig "$sdk/NuGet.Config" -PackageCache "$sdk/cache"
```

脚本校验 SDK 包与程序集的 SHA-256，运行插件测试，并在 `artifacts/packages/` 生成 `.frplugin` 和对应的 `.sha256` 文件。
