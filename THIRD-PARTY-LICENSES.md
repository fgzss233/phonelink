# 第三方组件许可（THIRD-PARTY LICENSES）

PhoneLink 自身以 MIT 许可开源（见 [LICENSE](LICENSE)）。构建与分发过程中使用 / 捆绑了以下第三方组件；**随安装包分发的组件，其许可英文原文**统一保存在 [`pc/installer/licenses/`](pc/installer/licenses/)（法律效力以原文为准）。

## 一、随安装包分发的组件

| 组件 | 作者 / 项目 | 用途 | 许可 |
|---|---|---|---|
| VB-CABLE | Vincent Burel（VB-Audio） | 虚拟音频跳线（"PhoneLink Mic" 的载体） | Donationware EULA：官方原版安装包原封（AS IS）捆绑，由用户在官方窗口自行确认安装；许可原文见 licenses |
| scrcpy 5.0.1 | Genymobile | PC 端控制手机（镜像 + 键鼠注入） | Apache-2.0（其内嵌的 FFmpeg 为 LGPL-2.1、SDL 为 zlib、libusb 为 LGPL） |
| Android platform-tools（adb）37.0.1 | Google / AOSP | USB 设备连接 | Apache-2.0 |
| Virtual Display Driver 11.30.4.434 | VirtualDrivers（MttVDD） | 虚拟显示器（拓展屏功能） | MIT |
| nefcon 1.17.40 | Nefarius | 驱动安装命令行工具 | MIT |
| UnityCapture | Bernhard Schelling | DirectShow 虚拟摄像头滤镜 | zlib 风格许可 |

## 二、PC 端 NuGet 依赖（随应用分发）

| 组件 | 作者 | 许可 |
|---|---|---|
| NAudio 2.2.1 | Mark Heath | MIT |
| Vortice.Direct3D11 / Direct2D1 / MediaFoundation 3.6.2 | Amer Koleci | MIT |

## 三、应用内嵌字体

| 字体 | 作者 / 来源 | 许可 |
|---|---|---|
| Public Sans（400 / 500 / 600） | U.S. Web Design System（18F） | SIL Open Font License 1.1 |
| JetBrains Mono（400 / 500） | JetBrains | SIL Open Font License 1.1 |

## 四、Android 端 Gradle 依赖

AndroidX、Material Components、Kotlin 标准库与协程等 —— Apache-2.0。

## 五、上游项目（特别鸣谢）

- [android-ip-camera](https://github.com/DigitallyRefined/android-ip-camera)（DigitallyRefined，MIT）—— Android 端最初基于该项目修改，原 MIT 许可证保留于 [`android/LICENSE`](android/LICENSE)。
- [Owlmic](https://github.com/diveshpatil9104/owlmic)（MIT，Copyright (c) 2026 Divesh Patil）—— PC 端音频漂移校正播放缓冲（PlayoutBuffer）与手机端回声抑制（EchoSupport）包含改编自该项目的代码；算法出处已在对应源文件注释署名。

> 两个上游项目均为 MIT 许可证。依据 MIT 条款，其版权声明与许可文本随本文件保留。
