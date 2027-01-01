# 轻录 LightRec

Windows x64 区域录屏工具。支持 30 / 60 FPS、系统声音与麦克风混录，保存为 H.264 + AAC 的 MP4。

## 下载运行

从 [Releases](https://github.com/Cookie-Zalea/LightRec/releases/latest) 下载 **LightRec-x64.zip**，完整解压后运行 LightRec/LightRec.exe。适用于 Windows 10 2004 及以上版本和 Windows 11。

## 使用

- F9 框选区域，松开鼠标开始录制，再按 F9 停止并保存。
- F10 暂停或继续，Esc 取消框选。
- 单击悬浮球展开控制条，双击恢复主窗口，右键选择帧率和动画。

## 构建

主分支包含源码、图标、NAudio 依赖和许可证。先从便携包中取出 LightRec/ffmpeg.exe 放到同名目录，随后在仓库根目录运行以下命令。

```powershell
powershell.exe -NoProfile -ExecutionPolicy Bypass -File .\Source\build.ps1
```

[使用说明与第三方组件](LightRec/使用说明.txt)
