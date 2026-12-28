# Savitar Player

[English](README.md) · [Deutsch](README.de.md) · [Español](README.es.md) ·
[Português (Brasil)](README.pt-BR.md) · [Русский](README.ru.md) · [简体中文](README.zh-CN.md)

**为画面而生的 Windows 视频播放器。** 免费、无需账号、不收集遥测、不做推销——所有功能对所有人开放，
支持 Windows 10 和 11，x64。

Savitar Player 把大多数播放器丢给第二个程序的事情同时做掉，而且影片一直在播放：

- **Frame Generation** —— 实时生成帧，让 24 帧的影片拥有更高帧率的清晰感，而不是那种“肥皂剧”效果。
- **更锐利、更干净的画面** —— 在有用的地方做放大、去色带和抖动，并且按影片自身的分辨率处理，而不是
  播放器替你选定的折中方案。
- **适配你屏幕的 HDR** —— 亮度和黑位来自你的显示器，再用参考色阶和实时读数校准，让高光落在该落的
  地方，而不是让某个预设去猜。
- **适配房间的声音** —— 每个声道的均衡器、夜间模式，以及通过实测头相关滤波器下混的环绕声。
- **不用四处找的字幕** —— 按说出的词对齐的自动字幕；影片没有你能读的字幕时，还可以翻译成你的语言。
- **一起看** —— 在自己的局域网里共同观看：两边看到同一帧，听到同一刻。
- **导出** —— 直接从播放器写出片段和静帧，GPU 支持时使用硬件加速。

而且它会如实告诉你它在做什么：实时掉帧计数，卡顿时只给一条具体建议；错误报告会带上你的构建和
日志，文件名已经删掉；没有任何数据分析。

![Savitar Player 播放影片并打开侧边栏](https://savitar-player.pages.dev/assets/player-main.jpg)

![Savitar Player 的剪辑模式](https://savitar-player.pages.dev/assets/player-trim.jpg)

## 下载

这个仓库是播放器的下载页，不是它的源码：这里放着发布版本和更新说明，播放器的代码不在这里发布。

从 **[最新版本](../../releases/latest)** 获取安装程序或便携 zip。两者都标有大小，它们的 SHA-256 在同
一个版本的 `SHA256SUMS.txt` 里，因此你可以核对自己下载的到底是什么
（`sha256sum -c SHA256SUMS.txt`）。同样的文件、每个测试版的更新说明和画面图库都在网站上：
**<https://savitar-player.pages.dev>**。

[**Discord**](https://discord.gg/g5HzuXYPAs) 用于求助、接收版本通知、聊片子 ·
[**Ko-fi**](https://ko-fi.com/savitarmedia) 如果你愿意请一杯咖啡，它买不到任何东西，但会被记在心里。

- **安装程序** —— 不需要管理员密码，为当前用户安装；如果你希望放到 Program Files，它提供
  *Install for all users*。
- **便携 zip** —— 解压到任意位置，运行 `SavitarPlayer.exe`。无需安装。

下载目前还没有代码签名，所以 Windows SmartScreen 第一次会警告。把哈希和公布的值对一下，你就确切知道
手里是什么。

## 校验下载

下载文件还没有证书签名，所以第一次运行时 Windows SmartScreen 会警告。请先自己检查文件：

1. 从文件所在同一个版本下载 `SHA256SUMS.txt`。
2. 在 PowerShell 中运行 `Get-FileHash .\SavitarPlayer-<version>-setup.exe -Algorithm SHA256`
   （zip 文件就换成 zip 的名字），把结果和 `SHA256SUMS.txt` 中对应的一行比较。
3. 想要第二意见的话，可以把文件上传到 [VirusTotal](https://www.virustotal.com/)。新的未签名版本常
   会被一些标记所有未签名文件的扫描器报一到三个警告；SHA-256 对得上，就证明你拿到的是我们发布的
   文件。

## 压缩包里有什么

便携 zip 解压后就是播放器的全部内容。里面的 `SHA256SUMS.txt` 记录了每个文件的 SHA-256，因此可以
单独校验任何一个文件。

| 文件或文件夹 | 是什么 |
|---|---|
| `SavitarPlayer.exe` | 播放器本身。其他东西都不需要手动运行。 |
| `mpv\` | 播放引擎，自带用于控制台运行的 `mpv.com` 和它的配置。 |
| `vapoursynth\` | 画面滤镜和帧生成所写的脚本运行环境。 |
| `ffmpeg\` | 用于导出片段和静帧，以及读取文件的音频来画波形。 |
| `asr\` | 自动字幕使用的语音识别组件。 |
| `translate\` | 影片没有可读字幕时使用的翻译进程。 |
| `licenses\`、`NOTICE.txt`、`LICENSE.txt` | 每个随附组件的许可证与来源，以及播放器自己的条款。 |
| `packages\` | 播放器下载计算包、语音模型或翻译模型时创建。在那之前不存在，也从不进入 zip。 |
| `SHA256SUMS.txt` | 包内每个文件的 SHA-256。 |
| `frame-generation.vpy` | 生成画面播放时写在 mpv 旁边，结束后移除。不随包发布。 |

设置、日志和已下载的包对所有副本都放在 `%LOCALAPPDATA%\SavitarPlayer\`，所以便携 zip 和安装版共用
同一套偏好设置。

## 你的电脑需要

- Windows 11，或 1607 及以上版本的 64 位 Windows 10。仅 x64。
- 支持 DirectX 11 的显卡和较新的驱动。
- 8 GB 内存。
- 约 700 MB 可用磁盘空间。

不需要其他东西：它使用的 .NET 运行时和 Visual C++ 运行时都随播放器目录一起提供，所以无需下载 .NET，也无需安装任何运行库。

较重的画面功能都是可选的，而且从不自行开启：帧生成在任何支持 Vulkan 1.2 的显卡上都能运行，它需要的
备选计算包会在你需要时由播放器自己下载。自动字幕和翻译是单独的包，同样按需获取。

## 出问题时

- **Windows 提示已保护你的电脑。** 下载还没有签名。选择 *更多信息* → *仍要运行*，或改用便携 zip。
  把哈希和 `SHA256SUMS.txt` 对一下，比这条警告有用得多。
- **安装程序拒绝 `C:\Program Files`。** 这个目录需要的是为所有用户安装。回到账户选择页，勾选
  *Install for all users*；Windows 会询问一次权限，播放器会装到 `C:\Program Files\SavitarPlayer`。
- **包下载到了 `%LOCALAPPDATA%\SavitarPlayer\packages\compute-pack`，而不是播放器目录。** 这是正确
  行为：Program Files 里的安装对普通用户是只读的，所以播放器把包放在能写的地方。Quality 卡片会写明
  它找到的目录。
- **影片打开了，但什么也没播放。** 打开 设置 → ABOUT，按 *Report a bug*：它会附上构建、日志和
  `diagnostics.txt`，文件名已删除。同样的文件在 `%LOCALAPPDATA%\SavitarPlayer\`
  （`app.log`、`diagnostics.txt`，mpv 崩溃时还有 `dumps\`）。
- **播放器的第二个副本。** 两个窗口可以同时打开不同的影片；开关在 设置 → PLAYBACK →
  *Open multiple instances*。
- **Frame Generation 没有效果。** 它需要支持 Vulkan 1.2 的显卡；画面下方的计数器会说明机器在做什么，
  Quality 卡片会说明有没有生成器在运行。
- **直接从 zip 里运行。** 先解压：从压缩包内部运行的播放器无法在自己旁边写文件。
- **重新开始。** 设置 → RESET → *Reset to defaults & clear data* 会恢复全新安装并删除日志、缓存和已下载的包；*Delete compute pack* 只删除计算包。手动删除 `%LOCALAPPDATA%\SavitarPlayer\` 也能达到同样效果；已安装的程序在卸载前不受影响。

## 支持

- **错误报告：** [报告追踪库](../../../savitar-player-reports/issues)
- **本仓库的 Issues 已关闭。** 这里只放发布版本；请使用上面的报告追踪库或播放器里的按钮。
- **播放器自带的 Report a bug 按钮** 会附上构建和日志，文件名已删除，关于你的任何信息都不会离开这台
  电脑。

## 许可证

所有功能均可免费使用，没有任何东西在售。完整条款——`LICENSE.txt`，第 5 版——随 `SavitarPlayer.exe`
一起发布，并可在 设置 → ABOUT 中阅读。
