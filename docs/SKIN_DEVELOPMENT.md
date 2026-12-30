# 皮肤开发

Windows/Skins 下的 OverlayPalette 提供主题颜色和状态，CardSurface 负责通用卡片、背景和过渡。MusicOverlayWindow 创建主题实例，负责布局、绘制顺序、裁剪和输入区域。

## 现有主题

浅色、暗色、自定义、透明歌词和网易云红黑使用通用卡片逻辑。Gemini、DeepSeek、Claude、Gpt 和 Jokebear 分别有独立的 IOverlaySkin 实现。五个独立绘制器与通用样式合计对应十套主题。

## 新建一个带装饰的主题

1. 在 Configuration.cs 的 OverlayThemeStyle 末尾追加固定数值，保留旧配置含义。在设置窗口和 OverlayPalette 添加对应选项与配色。
2. 在 Windows/Skins 下创建主题目录并实现 IOverlaySkin。DrawCard 绘制卡片底层，DrawOrnaments 依据本帧黑胶位置、镜像、缩放、折叠进度及透明度绘制装饰。共用同一实例以保留动画连续性。
3. 在 MusicOverlayWindow 的 skins 表注册。控件、歌词与黑胶继续使用共享组件。只在确实需要独立图形时增加 VectorIconRenderer 的主题绘制路径。
4. 对随包图片，在主项目中声明嵌入资源并在资源所有者中处理加载失败及释放。把预期资源加入 PackageChecks。不要在 DrawCard 或 DrawOrnaments 内逐帧读取文件。
5. 通过 [BM-008 和 BM-009](TESTING.md) 检查展开、迷你、镜像、缩放、边缘裁剪和鼠标命中。逐帧动画使用传入的时间和进度，保持暂停切换及窗口重新打开时的连贯性。

常见定位方法是先切回浅色主题。所有主题都有偏移时先看 OverlayLayout 和共享组件，只有一个主题偏移时先看该主题的坐标换算与资源边距。
