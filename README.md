# png2tiny

Windows 本地 PNG 批量压缩工具，支持 16～256 色和无损压缩、等比缩放、自定义画布（透明或白底）。

在 [Releases](../../releases/latest) 下载并运行 `png2tiny.exe`。首次压缩需联网下载压缩组件，之后可离线使用。结果保存在原图旁的「PNG压缩」文件夹。

适用于 Windows 10 / 11 x64，需要 .NET Framework 4.8。在 Windows PowerShell 中运行 `.\build.ps1` 可构建 `dist\png2tiny.exe`。

压缩组件由上游提供。[oxipng（MIT）](https://github.com/oxipng/oxipng) · [pngquant（GPL-3.0-or-later）](https://github.com/kornelski/pngquant)
