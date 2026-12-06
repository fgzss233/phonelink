# PhoneLink

一根 USB 线，把 Android 手机变成 Windows 电脑的**摄像头、麦克风和音箱**。

PhoneLink 由配对的 Windows 客户端与 Android 客户端组成：USB 连接、专用 TCP 协议传输，配合三个系统级组件（VB-Cable 虚拟声卡、UnityCapture 虚拟摄像头、VDD 虚拟显示器），把手机的能力"嫁接"给电脑——视频会议软件里直接选用手机镜头与麦克风，还能反向把电脑声音交给手机外放、用键鼠操控手机、把手机当第二块显示器。

## 功能一览

| 功能 | 方向 | 说明 |
|---|---|---|
| 麦克风 | 手机 → 电脑 | 手机采集声音，落地为 Windows 录音设备 **PhoneLink Mic** |
| 摄像头 | 手机 → 电脑 | 手机相机作为虚拟摄像头 **Unity Video Capture**；前 / 后镜头切换、旋转、分辨率与帧率可调 |
| 音箱 | 电脑 → 手机 | 电脑的声音送到手机外放；可锁定采集声源 |
| 控制手机 | 电脑 → 手机 | 内置 scrcpy，键鼠直接操控手机屏幕 |
| 拓展屏 | 电脑 → 手机 | 手机当 Windows 的第二块显示器 |
| 桌面共享 | 电脑 → 视频软件 | 桌面任意区域作为摄像头画面发给视频通话对方 |

## 工作原理

手机与电脑通过 USB（adb 通道）建立音频 / 视频 / 控制三条 TCP 连接（端口可在设置中修改），音视频为自研轻量协议（视频 H.264 / MJPEG，音频 32 位 IEEE float PCM）。三个系统级组件各司其职：

```
手机麦克风 ─USB→ PC 落地播放 ─→ VB-CABLE 虚拟声卡 ─→ 录音设备 "PhoneLink Mic"
手机相机   ─USB→ PC 解码     ─→ UnityCapture 虚拟摄像头 ─→ 会议软件选用
电脑声音   ─USB→ 手机 AudioTrack 外放
电脑屏幕   ─USB→ VDD 虚拟显示器 + 手机渲染（仅显示）
```

- **VB-CABLE**（VB-Audio）：虚拟音频跳线。PC 把手机送来的声音写入它的播放端，Windows 内部一条虚拟线把声音接到录音端，对上层软件表现为一个录音设备。
- **UnityCapture**：DirectShow 虚拟摄像头滤镜，PC 端把手机相机画面喂给它。
- **VDD**（Virtual Display Driver）：IddCx 虚拟显示器，配合桌面复制把电脑画面推给手机。
- **scrcpy**：内置于 PC 端，负责镜像与触控注入。

## 环境要求

- Windows 10（1903 及以上，x64）或 Windows 11；安装与驱动配置需要管理员权限（.NET 运行时已内置，无需另装）
- Android 8.0（API 26）及以上，需开启 USB 调试
- 一根支持数据传输的 USB 线

## 下载与安装

从 [Releases](../../releases) 下载两个文件：

1. **PhoneLink-Setup-x64-x.x.exe** —— PC 端安装器（含 .NET 自包含运行时与所需工具）
2. **PhoneLink-x.x.apk** —— Android 客户端

安装要点：

- PC 安装器会部署虚拟显示器与虚拟摄像头驱动；**VB-Cable** 虚拟声卡以官方原版安装器原封捆绑，首次启动 PhoneLink 时引导你在官方窗口中亲自确认安装。
- 手机端安装后：设置 → 开发者选项 → 打开 USB 调试，插线并在手机上授权。

## 快速上手

1. 用 USB 线连接手机与电脑（手机上允许 USB 调试授权）。
2. 打开两端 App，PC 主界面会显示设备状态。
3. 按需点亮控制卡：麦克风 / 摄像头 / 音箱 / 控制手机 / 拓展屏。
4. 在微信、QQ 等软件的设备列表中选择：录音设备 **PhoneLink Mic**、视频设备 **Unity Video Capture**。

## 从源码构建

**PC 端**（.NET 8 SDK，版本见 `pc/source/global.json`）：

```bash
dotnet build -c Release pc/source/PhoneLink
```

**Android 端**（JDK 21 + Android SDK）：

```bash
cd android
./gradlew assembleDebug
```

## 已知限制

- 未购买代码签名证书：Windows SmartScreen 可能提示"未知发布者"，选择"仍要运行"即可。
- 拓展屏的开关等价于插拔一块显示器，Windows 桌面布局会随之重排。
- 需要 USB 数据线连接（ADB 通道），暂不支持纯无线连接。

## 许可与致谢

本项目以 [MIT License](LICENSE) 开源；构建与随包分发的第三方组件（驱动、工具、字体、库）许可详见 [THIRD-PARTY-LICENSES.md](THIRD-PARTY-LICENSES.md)。

特别致谢以下项目——没有它们就没有 PhoneLink：

- [android-ip-camera](https://github.com/DigitallyRefined/android-ip-camera) —— Android 端最初基于此项目修改
- [Owlmic](https://github.com/diveshpatil9104/owlmic) 与 [AndroidMic](https://github.com/teamclouday/AndroidMic) —— "手机当麦克风"的设计灵感与算法参考
- [scrcpy](https://github.com/Genymobile/scrcpy) · [VB-CABLE](https://vb-audio.com/Cable/) · [UnityCapture](https://github.com/schellingb/UnityCapture) · [Virtual Display Driver](https://github.com/VirtualDrivers/Virtual-Display-Driver) · [NAudio](https://github.com/naudio/NAudio)

---

PhoneLink 仅供个人学习研究使用，请遵守所在地法律法规。
