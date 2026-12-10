# TextRewind

TextRewind 为 FolderRewind 的普通文件夹配置提供历史文本比较、行级三方合并和保留原文的 JSON 字段合并。可以为同一文件的不同冲突区段或字段分别选择基线、目标或来源版本，也可在 Host 中用手动文件覆盖整个输出。编码与 BOM、行尾格式、末尾换行可以分别选择。YAML、TOML、INI 和 XML 可比较行差异，冲突时选择完整文件。可选的实验性文件级增量存储保存范围内所有文件的原始字节。

通过兼容 Host 的插件管理页安装本地 `.frplugin` 并启用。比较和合并可直接使用已有可读历史。要使用文件级增量，在普通文件夹配置中显式启用实验性语义备份。恢复这种历史表示需要安装能读取 `content-bundle` v1 的兼容插件。

## 本地构建

需要 .NET 10 SDK、PowerShell 7，以及与 Manifest API 一致的 `FolderRewind.Plugin.Abstractions` 精确 NuGet 包和来源记录。可在 Host 的已提交 SDK 修订运行 `scripts/release/New-DevelopmentPluginContract.ps1` 得到候选目录。将下例中的路径替换为该目录后，在插件仓库执行。

```powershell
$sdk = 'D:\path\to\sdk-candidate'
./tools/Build-Plugin.ps1 -Provenance "$sdk/contract.candidate.json" -NuGetConfig "$sdk/NuGet.Config" -PackageCache "$PWD/artifacts/sdk-cache"
```

脚本校验 SDK 包与程序集的 SHA-256，运行插件测试，并在 `artifacts/packages` 生成带 SHA-256 校验文件的安装包。TextRewind 0.2.0 使用 Plugin API 3.27。
