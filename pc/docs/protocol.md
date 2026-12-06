# PhoneLink 传输协议规范

> 权威来源：PC 端 `E:\phone\phonelink-pc\source\PhoneLink`（MergeClient/ControlClient/SpeakerChannel）与
> 手机端 `E:\phone\phonelink-apk\source`（StreamingService/ControlChannel）。
> 字段以两端代码为准；协议变更须回写本文。

## 1. 通道总览（五通道）

| 端口 | 方向 | 用途 | 握手（先出牌→回牌） | 帧类型 |
|---|---|---|---|---|
| 54346 | reverse（手机拨入 PC） | 音频 | `PhoneLink1` → `PhoneLink2` | 2=PCM |
| 54347 | reverse（手机拨入 PC） | 视频 | `PhoneLink1` → `PhoneLink2` | 1=JPEG |
| 54348 | reverse（手机拨入 PC） | 控制 | `PhoneLink3` → `PhoneLink4` | 换行 JSON（无帧头） |
| 54349 | forward（PC 拨入手机） | 喇叭外放 | `PhoneLink5` → `PhoneLink6` | 4=PCM |
| 54350 | forward（PC 拨入手机） | 副屏 | `PhoneLink7` → `PhoneLink8` | 5=H264 |

- **端口为手机端编译期常量**（MergedStreamSender/ControlChannel/SpeakerPlayer/DisplayChannel）。
  PC 端虽有配置项，但改端口必须两端同步重建，否则断链。
- reverse 通道：PC `TcpListener` 监听 127.0.0.1，经 `adb reverse tcp:P tcp:P` 使手机可拨入；
  adb 守护每 3s 重放 reverse（半死隧道治愈），单通道粒度按"该通道未连接"才 remove+re-add（命令带 -s）。
- forward 通道：PC 主动 `Connect(127.0.0.1, P)`（经 `adb forward`），PC 先发握手串，等待对端回串。
- 手机端两条监听通道（54349/54350，forward 方向）只绑 127.0.0.1（纯 USB 回环形态）；
  reverse 三通道是手机拨出到 PC 的 127.0.0.1 监听。
- 传输刻意明文（纯 USB 回环；无线形态丢事件率高，同步靠周期探针兜底，推荐 USB）。

## 2. 帧格式（54346/54347/54349/54350 通用）

```
偏移  长度  说明
0     4    帧总长 N（含本头 13B，大端 uint32）；合法区间 [9, 上限]
4     1    类型：1=JPEG(视频) 2=PCM(音频) 4=PCM(喇叭) 5=H264(副屏)
5     8    PTS（大端 uint64；喇叭/副屏通道=微秒，音视频通道=纳秒。当前所有接收方都不消费 PTS）
13    N-9  载荷
```

- 音频载荷：44100Hz / 16bit / 单声道 / 小端 PCM（手机端产出）。
- 喇叭载荷：48000Hz / 16bit / 双声道 / 小端 PCM（PC 端点音量标量已乘入）。
- 未知类型整帧跳过（向前兼容；PC 端首次出现记一条日志，手机端静默跳过）。
- 单帧上限：音/视频/副屏 8MB；喇叭 4MB（且载荷不得超手机端环形缓冲 ~750ms，超限断连重连）。

## 3. 控制通道（54348，换行分隔 UTF-8 JSON）

握手：手机发 `PhoneLink3`，PC 回 `PhoneLink4`（2s 读超时防半开挂住 accept）。
此后双向每行一条 JSON。PC→手机命令自动注入自增 `id`，手机回 `{"v":1,"ack":<id>,"ok":<bool>}`；
PC 侧 3s 无 ack 记日志放弃（周期探针静默）。未知命令 ack ok:false。

### 3.1 手机→PC 事件

| 事件 | 触发 | 字段 |
|---|---|---|
| `hello` | 接入即发 | `{"v":1,"hello":{"proto":1,"lens":[{id,facing,label,flash}],"state":{camera,mic,torch,lens,rotate,battery,thermal,speaker,screen}}}`（PC 采纳 state 的 camera/mic/torch/lens/rotate 五字段，其余为展示） |
| `state` | 任何变化后（总发） | `{"v":1,"event":"state","camera":bool,"mic":bool,"torch":bool,"lens":"…","rotate":int,"battery":{level,charging},"thermal":int,"speaker":bool,"screen":bool}` |
| `user` | 手机端用户改动（全量快照；断线期缓存重连补发） | camera/mic/speaker/screen/torch/lens/rotate + battery/thermal；"控制手机"卡为单字段变体 `{"v":1,"event":"user","scrcpy":true}` |
| `params` | PC 发 params.get 后 | `{"v":1,"event":"params","params":{"zoom":"1.0","exposure":"0","focus_distance":"-1","resolution":"low","fps":"30","rotate":int}}` |
| `health` | 30s 周期 + 热状态推送 API29+ | `{"v":1,"event":"health","battery":{…},"thermal":int}` |

- `battery` = `{level:int, charging:bool, tempC:int}` 对象（旧版裸 int 兼容）；`tempC` = 电池温度 °C 整数
  （-1=不可得；旧端缺失时 PC 显示"温度 —"）；`thermal` = int 枚举
  （Android PowerManager thermal status：0=NONE 1=LIGHT 2=MODERATE 3=SEVERE 4=CRITICAL 5=EMERGENCY 6=SHUTDOWN）。
- `camera` = streamVideoOn && captureRunning（镜头切换 1-2s 重启空窗如实报 false）。
- `lens` 可能是 "front"/"back"/裸物理 id/"logical:physical"——PC 用 hello.lens 归一后比较。
- `rotate` 90° 量化 0/90/180/270。`focus_distance "-1"` = 自动挡。
- 麦克风与喇叭可共存：双开合法，PC 不做互斥仲裁（同开时回声由手机端治理栈兜底）。
- 副屏关闭上行：DisplayActivity onClosed / startScreen 静默拦截 / startActivity 抛异常三条路径 →
  `notifyStreamState(userInitiated=true)`（user 事件携带 screen:false）——PC 据此更新期望，
  避免对已停监听的 54350 死循环重拨。
- 54350 握手尺寸行：PC 握手成功后**立即**发送 `"{encW}x{encH}\n"`（编码分辨率，偶数对齐）；
  手机端在握手中开 8s 读窗解析，作为解码器 configure 的宽高——无此行则拒绝配置解码器
  （黑屏重试），迟到的行会击穿帧流（断连重连兜底）。PC 必须先于编码器初始化完成发送。

### 3.2 PC→手机命令

| 命令 | 载荷 | 说明 |
|---|---|---|
| `sync` | `{camera,mic,speaker,torch,lens,rotate}` | 全量期望状态（hello 后/设置变更后）；手机端缺省值全 false（fail-closed） |
| `camera.set` | `{on}` | 只停合并流视频（TCP 保持） |
| `mic.set` | `{on}` | 彻底停采（隐私灯灭） |
| `torch.set` | `{on}` | 手电；**手机端无条件回全量 state 快照（周期探针的依据；前置镜头拒绝路径也回快照）** |
| `rotate.default` | — | 将手机端当前角度存为默认角度：换镜头/推流启动回到此角度；手机端 toast 反馈 |
| `toast.show` | `{text≤500}` | 手机端提示（即时 Toast + heads-up 横幅） |
| `cam.param` | `{key,value}` | 白名单：zoom/exposure/focus_distance/resolution/fps/aec（aec 值 "1"/"0" 写手机端 audio_echo_cancel pref 并切换采集源/喇叭 usage；fps 经 MJPEG invalidateXform 即时生效） |
| `params.get` | — | 触发 `params` 快照回包（滑条初值回填） |
| `screen.start/stop` | — | 副屏会话：start → 手机拉起 DisplayActivity（全屏 SurfaceView 硬解）并启动 54350 监听；stop → 关闭。**息屏/权限缺失时 ColorOS 会静默拦截后台拉起**（手机端 600ms 延迟验证 → 状态归位 + 上行 + 授权 toast）；PC 重连 hello 时期望开则重发 start |
| `record.set` | {mode,on} | 已废弃：手机端一律回 ack ok:false（废弃回归保障） |
| `lens.switch` / `rotate.set` / `state.get` | — | 不存在的命令：镜头/旋转期望全走 sync 字段；状态探针走 torch.set |

### 3.3 收敛语义

1. `user` 事件 → PC 立即按字段更新期望（SetDesired*，幂等；镜头切换重启空窗 15s 内的
   camera=false 不采纳——周期探针回包也是 user 事件，守卫防"重启中"误翻转；
   守卫只在真实镜头变更时武装，等值回包不刷新）。
2. `state` 事件 → 仅显示；与期望持续相反 **>5s**（镜头字段 15s 守卫）→ 采纳实际值；
   采纳 defer 设上限防看门狗无限顺延。
3. 重连：hello.state=接入瞬间全量快照 → **非脏字段按守卫采纳**（快照优先；麦/喇双开合法，
   不做互斥规整）→ 脏字段（PC 断连期改过的期望）仍以 PC 收敛 → `sync` 全量对齐。
4. 周期探针：控制通道连接时每 ~5s 发同值 `torch.set`，手机端无条件回全量快照，
   使五字段+健康周期性可比对——隧道丢事件时 ≤10s 收敛。

## 4. golden 测试向量

`vectors/golden_replay.py` + `vectors/golden.json`：帧格式解析/握手字符串/控制 JSON 三类向量。
运行：`python vectors/golden_replay.py`（全过=exit 0）。向量新增：向 vectors/golden.json 追加
条目（schema 见文件头注释）。
