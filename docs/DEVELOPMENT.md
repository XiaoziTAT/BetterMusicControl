# 本地开发

在仓库根目录使用 Windows x64、.NET 10 SDK 和包含 Dalamud API 15 开发库的 XIVLauncherCN。主项目使用 Dalamud.CN.NET.Sdk。将主项目与后端放在同一解决方案目录，引用后端的实际编译输出。

## 常用命令

```powershell
dotnet build BetterMusicControl.sln -c Release
dotnet run --project tests/BetterMusicControl.MediaTests -c Release
pwsh -NoProfile -File ./build-plugin.ps1 -LocalTest
```

首条命令生成程序，第二条运行离线用例，第三条校验实际安装包及依赖并输出本地测试目录。首次还原需要能访问依赖源，日常离线构建可以在还原成功后使用 `--no-restore`。

## 如何安排一次改动

1. 在 tests/BetterMusicControl.MediaTests 中用最小的合成数据复现问题。客户端标题、歌手、专辑和时间轴变化可以分别模拟。避免提交个人路径、账号信息、真实歌词或媒体文件。
2. 先确定[状态所有者](ARCHITECTURE.md)，修改对应模块。新增共享契约字段时提供缺失值默认行为，并检查主项目与后端对该源文件的引用。
3. 异步任务传递生命周期令牌，在结果落地前核对请求或播放轮次。绘制回调只取现有快照和纹理，避免等待网络或创建新的会话监听器。
4. 检查旧配置及枚举值，再生成并验证实际测试包。修改源代码或提交后重新构建，确保包、版本和内嵌后端取自同一次构建。

## 常见入口

- 增加控制命令时检查 Plugin、IOverlayCommands、PlaybackService、BackendClient 和 MediaTransport 的对应关系。
- 调整队列匹配时查看 Core/PlaylistSnapshot、PlaylistNormalization 和 Playlists/QueuePlanning 的相关测试。
- 调整依赖加载时同时验证 Plugin.DisposeAsync 和成品加载上下文回收。
