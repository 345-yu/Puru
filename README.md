<p align="center">
  <img src="design/puru-icon/puru-icon.svg" width="120" alt="Puru icon" />
</p>

<h1 align="center">Puru</h1>

<p align="center">
  A jelly-soft media flyout and taskbar widget for Windows 11.<br/>
  An unofficial modified version of <a href="https://github.com/unchihugo/FluentFlyout">FluentFlyout</a>.
</p>

<p align="center"><strong>中文</strong> | <a href="#english">English</a></p>

https://github.com/user-attachments/assets/1eaff061-2ba9-4fb6-8362-38fbaedd6e4e

---

## 简介

Puru（ぷるぷる，果冻 Q 弹的样子）是基于 [FluentFlyout](https://github.com/unchihugo/FluentFlyout) 修改的非官方版本。
原版由 unchihugo 及众多贡献者开发，以 GPL-3.0 许可开源。本项目**不是**原版的官方发行版，问题请在本仓库反馈，不要提交到原版仓库。

### 在原版之上新增的内容

- 独立的任务栏小部件：可自由拖放，靠近屏幕边缘和任务栏时分两段吸附
- 小部件与媒体弹窗之间的磁吸：拖近会吸附，落在弹窗上会被果冻式弹开，右键分离
- 媒体弹窗可拖动、吸附屏幕边缘与中心，并记住位置
- 圆形旋转封面和环绕的播放进度环
- 按钮和进度条的果冻手感；按钮、进度条、悬停高光跟随歌曲封面取色
- 跟随鼠标、沿轮廓流动的悬停光
- 可自定义的全局媒体快捷键
- 小部件可选置于全屏游戏之上；弹窗和小部件可选保持在其他窗口之上

### 与原版的其他区别

- 不连接 fluentflyout.com 做遥测、实验功能和更新检查（`FluentFlyoutApiClient.Enabled = false`）。
  例外：手动打开「更新日志」窗口时，仍会从 fluentflyout.com 读取原版的更新日志。
- 原版 GitHub 版本中 Premium 功能本就已解锁，Puru 只是隐藏了 Premium 徽章和相关提示。
  如果你喜欢这个应用，请考虑[支持原作者](https://github.com/sponsors/unchihugo)，或在 [Microsoft Store](https://apps.microsoft.com/detail/9N45NSM4TNBP) 购买原版。
- 程序名、数据目录（`%APPDATA%\Puru`）和开机启动项都与原版分开，设置互不影响（不建议两者同时运行，否则会弹出两个媒体弹窗）。

### 支持的播放器

Puru 读取 Windows 的系统媒体控件（SMTC）。在 Win+A 快速设置里能看到的歌曲，Puru 就能看到。
部分播放器需要先在其设置里打开 SMTC 开关；有的播放器不报告播放进度，此时不显示进度条。

### 从源码构建

需要 .NET 10 SDK 和 Windows 11。

```powershell
dotnet publish FluentFlyoutWPF\FluentFlyout.csproj -c "GitHub Release" -r win-x64 --self-contained true -p:Platform=x64 -o publish
```

输出目录里的 `Puru.exe` 即为程序。

### 许可与致谢

- 许可：[GPL-3.0](LICENSE)，与原版相同。原版版权归 Hugo Li（unchihugo）及各贡献者所有。
- 修改：345-yu 与 Claude，自 2026 年 12 月起，基于原版提交 `9b9f8b9`（2026-12-05）。
- 第三方库见应用「关于」页面。

---

<a id="english"></a>

## English

Puru is an unofficial modified version of [FluentFlyout](https://github.com/unchihugo/FluentFlyout) by unchihugo and contributors, licensed under GPL-3.0.
It is **not** an official FluentFlyout release. Please report issues here, not to the upstream repository.

**Added on top of FluentFlyout:** a free-floating taskbar widget with edge docking; magnetic attach between the widget and the media flyout with a jelly bounce; a draggable media flyout that snaps to edges and remembers its position; a round spinning cover with a progress ring; jelly-feel buttons and seekbar; hover highlights and a pointer-following outline glow tinted with the song's colors; user-set global media shortcuts; options to keep the widget above full-screen games.

**Other differences:** no telemetry, experiments or update checks against fluentflyout.com (opening the changelog window still loads upstream's changelog from fluentflyout.com). Premium features are already unlocked in upstream's GitHub builds; Puru only hides the Premium badges and notices. If you like the app, please consider [supporting the original author](https://github.com/sponsors/unchihugo). Puru uses its own name, data folder and autostart entry, so its settings stay apart from FluentFlyout's (running both at once shows two flyouts).

**Build:** .NET 10 SDK on Windows 11, then run the `dotnet publish` command above.

**License:** [GPL-3.0](LICENSE). Original work © Hugo Li (unchihugo) and contributors. Modifications by 345-yu and Claude since December 2026, based on upstream commit `9b9f8b9` (2026-12-05).
