# 本地打包、验收和回退

## 生成本地测试版

```powershell
pwsh -NoProfile -File ./build-plugin.ps1 -LocalTest
```

版本取自 Directory.Build.props。当前发布版为 1.5.0.0。脚本先在独立目录中构建和验证，再复制到 `LocalTest/BetterMusicControl-1.5.0.0/`。重复构建前请先禁用正在使用这个路径的插件，避免 DLL 被锁定。

| 文件 | 用途 |
| --- | --- |
| BetterMusicControl.dll 与同目录清单、资源 | 在卫月本地插件设置中选择主 DLL，保持其余文件在原位 |
| latest.zip | 已验证的精简插件包，异机测试时整包解压到独立目录 |
| winrt-deps.zip | 两个 WinRT 依赖的离线包，已核对大小及 SHA-256。需要时解压到卫月的 pluginConfigs/BetterMusicControl/dependencies/ |
| 两个 .sha256 文件 | 与相应压缩包的 Get-FileHash 结果比对 |

## 卫月测试和回退

1. 备份当前插件配置、旧版目录和版本号。禁用已安装版及其他测试版，只加载一份同名插件。
2. 添加本地 DLL 并启用，核对版本，依照[验收清单](TESTING.md)逐项检查。离线测试通过不能替代这一步。
3. 回退时禁用候选版，移除它的本地加载项，重新启用原版本。若设置发生变化，先禁用插件再恢复备份配置。不要同时保留两份启用项。

## 发布边界

不带 `-LocalTest` 的脚本将验证后的归档写入 dist，不会自行上传。发布时需将源码和 `pluginmaster.json` 推送到 `main`，创建与程序集版本一致的 `v1.5.0.0` 标签，并把 `latest.zip`、`winrt-deps.zip` 及校验文件附加到 GitHub Release。离线通过不代表完成游戏内验收，发布说明应注明这一区别。
