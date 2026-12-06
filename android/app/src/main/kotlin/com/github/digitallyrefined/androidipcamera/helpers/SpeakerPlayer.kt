package com.github.digitallyrefined.androidipcamera.helpers

import android.media.AudioAttributes
import android.media.AudioFormat
import android.media.AudioTimestamp
import android.media.AudioTrack
import android.os.Process
import android.util.Log
import java.io.IOException
import java.io.InputStream
import java.net.InetAddress
import java.net.InetSocketAddress
import java.net.ServerSocket
import java.net.Socket
import kotlin.concurrent.thread

/**
 * PhoneLink 喇叭播放器（第 4 条通道 54349）：**手机监听**，PC 经 adb forward 拨入，
 * 手机外放 PC 系统声音。
 *
 * 协议：握手 PC 发 "PhoneLink5" / 手机回 "PhoneLink6"（拨号方先出牌惯例）；
 * 帧格式与媒体通道一致 [4B 大端 totalLen][1B type=4][8B 大端 PTS 微秒][payload]，
 * payload = 48kHz/双声道/16-bit PCM，totalLen = 9 + payload.size。未知类型整帧跳过。
 *
 * 双线程：读线程（socket → 环形缓冲）+ 播线程（环形缓冲 → 低延迟 AudioTrack）。
 * 延迟控制三件：
 * ①启动闸门：环形缓冲攒到目标水位才起播；目标基准 20ms，仅硬件欠载/频繁闭闸时抬升
 *   （上限 60ms），连续 20s 干净回落——USB 链路抖动小，不按 Wi-Fi 的余量留缓冲；
 * ②写闸滞回+超限裁剪：水位跌破 1/4 目标暂停喂轨、回升到 3/4 续喂（环形 FIFO 不跳读，
 *   续喂处波形严格连续=零咔哒）；积压 > 目标+40ms 丢最旧跳回目标；
 * ③PC 停发 >2s → 清空缓冲重新走启动闸门。AudioTrack 走 PERFORMANCE_MODE_LOW_LATENCY
 *   （FastMixer，缓冲 1024 帧≈21ms）；慢漂移（双端晶振 ppm 差）由 ±0.4% 软件线性插值
 *   吸收，不碰 playbackRate（会让音轨掉出 FastTrack）；残余断点由下一 chunk 头 2ms 淡入兜底。
 *
 * AudioTrack 仅在 PC 会话连通期间存在：断连即释放，不留常驻音轨空转。
 * 生命周期：服务建立时 start（监听随即就绪）、销毁时 stop；PC 断开自动回到 accept 等待。
 * 线程体外层必须兜底 catch（异常=杀进程铁律）。
 */
class SpeakerPlayer(
    private val onLog: (String) -> Unit
) {
    companion object {
        private const val TAG = "SpeakerPlayer"
        const val PORT = 54349
        private const val HANDSHAKE_IN = "PhoneLink5"    // PC（拨号方）先出牌
        private const val HANDSHAKE_OUT = "PhoneLink6"   // 手机（监听方）应答
        private const val TYPE_AUDIO = 4
        private const val SAMPLE_RATE = 48000
        private const val CHANNELS = 2
        private const val BYTES_PER_MS = SAMPLE_RATE * CHANNELS * 2 / 1000   // 192 B/ms
        /** USB 低延迟自适应目标水位：基准 20ms，仅发生欠载/抖动时抬升（上限 60ms），稳定 20s 后回落。 */
        private const val BASE_TARGET_MS = 20
        private const val MAX_TARGET_MS = 60
        private const val EXCESS_MS = 40
        /** 5ms 消费粒度（240 帧 = 960B），贴合 FastMixer 256 帧 HAL burst。 */
        private const val CHUNK_FRAMES = 240
        private const val CHUNK_BYTES = CHUNK_FRAMES * 4
        /** AudioTrack 期望有效缓冲帧数：1024 帧 ≈ 21.3ms（4×256 burst），兼顾极低延迟与抗微抖。 */
        private const val TRACK_TARGET_FRAMES = 1024
        private const val HANDSHAKE_TIMEOUT_MS = 3000
        /** PC 停发超过此时长 → 清空缓冲重新走启动闸门（旧数据拖着延迟没有意义）。 */
        private const val STALL_REBASE_MS = 2000L
    }

    @Volatile private var running = false
    @Volatile private var listener: ServerSocket? = null
    private var acceptThread: Thread? = null
    private var player: Thread? = null
    @Volatile private var sock: Socket? = null
    private val connLock = Any()
    /** 手机端本地播放门：false=停消费+静音（连接保持，PC 推流不受影响）。期望值由
     *  StreamingService 依 PC sync 写入，本类只持内存态。 */
    @Volatile var playbackEnabled = true

    // 环形缓冲（读线程写、播线程读，同一把锁）
    private val lock = Any()
    private val ring = ByteArray(BYTES_PER_MS * (MAX_TARGET_MS + EXCESS_MS + 300))
    private var readPos = 0
    private var writePos = 0
    private var buffered = 0
    @Volatile private var lastDataAtMs = 0L
    /** 播放线程下一 chunk 头部淡入请求（裁剪/溢出丢弃点由读线程置位）。
     *  AtomicBoolean 消费（getAndSet）防"先读后清"纳秒窗丢一次 2ms 淡入。 */
    private val pendingFade = java.util.concurrent.atomic.AtomicBoolean(false)
    /** 探针：5 秒窗口接收字节计数，playLoop 打印 recv 速率/缓冲水位/闸门状态。 */
    @Volatile var statRecvBytes = 0L
    @Volatile private var statWindowStart = 0L

    /** 喇叭恒走 MEDIA+MUSIC（媒体音量流）：VOICE_COMMUNICATION usage 会被 Android 归入
     *  通话音频，音量键劫持到默认极低的通话音量流=音量极小。MEDIA 播放时系统 AEC
     *  参考信号可能不覆盖本音轨——回声由手机端治理栈兜底（EchoSupport.kt）：本类每块
     *  上报外放电平到 [EchoLink.farEnd]，CallMode（StreamingService 编排）进入通信模式
     *  给系统 AEC 参考路径，残留由 EchoSuppressor 压制。 */
    /** PC 会话是否在握手连通状态（accept 线程写）。仅会话存在期间才建/播放 AudioTrack：
     *  常驻音轨会让一条 VoIP FastMixer 轨空转（可能劫持音量键到通话音量、阻止音频 HAL 休眠）。 */
    private val sessionUp = java.util.concurrent.atomic.AtomicBoolean(false)

    fun start() {
        if (running) return
        running = true
        acceptThread = thread(name = "SpeakerIn", isDaemon = true) { acceptLoop() }
        player = thread(name = "SpeakerOut", isDaemon = true) { playLoop() }
    }

    fun stop() {
        running = false
        // close() 解开阻塞中的 accept/read（interrupt 对 socket 读写无效）
        try { listener?.close() } catch (_: IOException) {}
        try { sock?.close() } catch (_: IOException) {}
        acceptThread?.interrupt()
        try { acceptThread?.join(2000) } catch (_: InterruptedException) { Thread.currentThread().interrupt() }
        player?.interrupt()
        try { player?.join(2000) } catch (_: InterruptedException) { Thread.currentThread().interrupt() }
        // join 超时兜底再关一次（listener 由 accept 线程赋值，stop 抢先可能读到 null）
        try { listener?.close() } catch (_: IOException) {}
        synchronized(lock) { buffered = 0; readPos = 0; writePos = 0 }
        log("stopped")
    }

    private fun log(msg: String) {
        Log.i(TAG, msg)
        onLog(msg)
    }


    // ---------------- 接受循环：监听 54349，单连接逐次接入 ----------------

    private fun acceptLoop() {
        try { Process.setThreadPriority(Process.THREAD_PRIORITY_AUDIO) } catch (_: Exception) {}
        try {
            val server = ServerSocket()
            server.reuseAddress = true
            // 只绑回环：可达性由 adb forward（adbd 在设备本机拨 127.0.0.1）保证；
            // 绑全接口会把 54349 暴露给局域网（握手 token 是源码公开常量，无鉴权价值）
            server.bind(InetSocketAddress(InetAddress.getByName("127.0.0.1"), PORT))
            listener = server
            if (!running) { try { server.close() } catch (_: IOException) {}; return }   // start→stop 毫秒窗防端口泄漏
            log("listening on 127.0.0.1:$PORT")
            while (running) {
                val socket = try { server.accept() } catch (e: IOException) {
                    if (running) log("accept ended: ${e.message}")
                    break
                }
                try {
                    socket.tcpNoDelay = true
                    synchronized(connLock) { sock = socket }   // 握手前登记：stop() 可关在途连接（否则 join 干等 2s）
                    if (handshake(socket)) {
                        synchronized(connLock) { sock = socket }
                        sessionUp.set(true)
                        log("connected")
                        parseFrames(socket.getInputStream())
                    }
                } catch (e: Exception) {
                    if (running) log("session error (${e.javaClass.simpleName}): ${e.message}")
                } finally {
                    synchronized(connLock) { if (sock === socket) sock = null }
                    try { socket.close() } catch (_: IOException) {}
                    // 断连即整段会话结束：清环形并通知播线程重新走启动闸门（primed/淡入/重采样相位
                    // 全部重对），不能留 lastDataAtMs=0 关掉 STALL_REBASE 后让 primed 残留到下一连接
                    synchronized(lock) { buffered = 0; readPos = 0; writePos = 0; lastDataAtMs = 0L }
                    sessionUp.set(false)
                    if (running) log("disconnected, waiting for PC")
                }
            }
        } catch (e: Exception) {
            // 兜底：线程异常不得外逃杀进程
            if (running) log("accept loop exited: ${e.message}")
        }
    }

    /** 监听方握手：读 PC 的 PhoneLink5，回 PhoneLink6。失败返回 false 并关闭连接。 */
    private fun handshake(socket: Socket): Boolean {
        socket.soTimeout = HANDSHAKE_TIMEOUT_MS
        val expected = HANDSHAKE_IN.toByteArray(Charsets.US_ASCII)
        val got = ByteArray(expected.size)
        val input = socket.getInputStream()
        var read = 0
        while (read < got.size) {
            val n = input.read(got, read, got.size - read)
            if (n < 0) return false
            read += n
        }
        if (!got.contentEquals(expected)) {
            log("handshake token mismatch")
            return false
        }
        socket.getOutputStream().apply {
            write(HANDSHAKE_OUT.toByteArray(Charsets.US_ASCII))
            flush()
        }
        socket.soTimeout = 0
        return true
    }

    // ---------------- 读：帧解析入环 ----------------

    private fun parseFrames(input: InputStream) {
        val header = ByteArray(13)   // 4B len + 1B type + 8B pts
        while (running) {
            if (!readFully(input, header, header.size)) return
            val total = ((header[0].toInt() and 0xFF) shl 24) or ((header[1].toInt() and 0xFF) shl 16) or
                ((header[2].toInt() and 0xFF) shl 8) or (header[3].toInt() and 0xFF)
            if (total < 9 || total > 4 * 1024 * 1024) throw IOException("bad frame len $total")
            if (header[4].toInt() == TYPE_AUDIO && total - 9 > ring.size) {
                // 环形缓冲只放得下 ~400ms；超限"音频"帧会让读写指针永久失步（丢弃不可解），断开重连
                throw IOException("audio frame ${total - 9}B exceeds ring ${ring.size}")
            }
            if (header[4].toInt() != TYPE_AUDIO) {
                skipFully(input, total - 9)   // 未知类型整帧跳过（前向兼容）
                continue
            }
            val payload = ByteArray(total - 9)
            if (!readFully(input, payload, payload.size)) return
            // 非 4 字节倍数（畸形流）会令 16bit 立体声相位永久错位、AudioTrack write 报
            // ERROR_BAD_VALUE 杀播放线程——丢弃该帧保相位
            if (payload.size % 4 != 0) {
                log("dropping non-aligned audio frame ${payload.size}B")
                continue
            }
            // 接收计数与播放门无关（门关丢帧不算 recv 会失真）
            statRecvBytes += payload.size
            // 播放门关闭：丢弃数据保连接（延迟不累积），AudioTrack 静音
            if (!playbackEnabled) continue
            synchronized(lock) {
                // 容量兜底：环形不够放时丢最旧（正常 5-20ms 帧远小于缓冲）；丢弃点=波形断点，请求淡入
                val overflow = payload.size - (ring.size - buffered)
                if (overflow > 0) {
                    discardLocked(overflow)
                    pendingFade.set(true)
                }
                // 两段 arraycopy 写环（逐字节 % 循环在 192B/ms 下是每秒数十万次取模）
                val first = minOf(payload.size, ring.size - writePos)
                System.arraycopy(payload, 0, ring, writePos, first)
                if (payload.size > first) System.arraycopy(payload, first, ring, 0, payload.size - first)
                writePos = (writePos + payload.size) % ring.size
                buffered += payload.size
                lastDataAtMs = android.os.SystemClock.elapsedRealtime()
            }
        }
    }

    private fun readFully(input: InputStream, buf: ByteArray, count: Int): Boolean {
        var off = 0
        while (off < count) {
            val n = input.read(buf, off, count - off)
            if (n < 0) return false
            off += n
        }
        return true
    }

    private fun skipFully(input: InputStream, count: Int) {
        val sink = ByteArray(8192)
        var skipped = 0
        while (skipped < count) {
            val n = input.read(sink, 0, minOf(sink.size, count - skipped))
            if (n < 0) throw IOException("stream closed during skip")
            skipped += n
        }
    }

    /** 须持 lock。 */
    private fun discardLocked(bytes: Int) {
        val n = minOf(bytes, buffered)
        readPos = (readPos + n) % ring.size
        buffered -= n
    }

    // ---------------- 播线程：低延迟 AudioTrack (FastMixer) + 软件漂移微调 ----------------

    /** 按 usage 构建低延迟音轨（MEDIA+MUSIC）。
     *  PERFORMANCE_MODE_LOW_LATENCY（minSdk 26 原生支持）走 FastMixer，
     *  并用 setBufferSizeInFrames 把有效排队水位压到 ~21ms；全程不调 playbackRate 以保住 FastTrack。 */
    private fun buildTrack(): AudioTrack {
        val minBuf = AudioTrack.getMinBufferSize(
            SAMPLE_RATE, AudioFormat.CHANNEL_OUT_STEREO, AudioFormat.ENCODING_PCM_16BIT)
        if (minBuf <= 0) throw IOException("AudioTrack unavailable")
        val reqBuf = maxOf(minBuf, BYTES_PER_MS * 20)
        val track = AudioTrack.Builder()
            .setAudioAttributes(
                AudioAttributes.Builder()
                    .setUsage(AudioAttributes.USAGE_MEDIA)
                    .setContentType(AudioAttributes.CONTENT_TYPE_MUSIC)
                    .build()
            )
            .setAudioFormat(
                AudioFormat.Builder()
                    .setSampleRate(SAMPLE_RATE)
                    .setChannelMask(AudioFormat.CHANNEL_OUT_STEREO)
                    .setEncoding(AudioFormat.ENCODING_PCM_16BIT)
                    .build()
            )
            .setBufferSizeInBytes(reqBuf)
            .setTransferMode(AudioTrack.MODE_STREAM)
            .setPerformanceMode(AudioTrack.PERFORMANCE_MODE_LOW_LATENCY)
            .build()
        val capFrames = track.bufferCapacityInFrames
        if (capFrames > 0) {
            val wantFrames = TRACK_TARGET_FRAMES.coerceIn(minOf(512, capFrames), capFrames)
            val actual = track.setBufferSizeInFrames(wantFrames)
            if (actual < 0) log("setBufferSizeInFrames($wantFrames) returned $actual")
        }
        val effFrames = track.bufferSizeInFrames
        val perfStr = when (track.performanceMode) {
            AudioTrack.PERFORMANCE_MODE_LOW_LATENCY -> "LOW_LATENCY"
            AudioTrack.PERFORMANCE_MODE_POWER_SAVING -> "POWER_SAVING"
            else -> "NONE"
        }
        log("track built: perf=$perfStr buf=${effFrames}/${capFrames}f (${effFrames * 1000 / SAMPLE_RATE}ms) minBuf=${minBuf / BYTES_PER_MS}ms")
        return track
    }

    /** 断点淡入：欠载恢复/裁剪丢弃后的第一个 chunk 波形硬切=咔哒声。对 chunk 头部
     *  fadeFrames 帧线性升压（2ms），把咔哒变成不可闻的微降。16-bit LE 双声道逐帧缩放。
     *  须在播放线程调用。 */
    private fun fadeInPlace(buf: ByteArray, byteLen: Int, fadeFrames: Int) {
        val f = minOf(fadeFrames, byteLen / 4)
        if (f <= 0) return
        for (i in 0 until f) {
            val g = (i + 1).toFloat() / f
            val o = i * 4
            for (c in 0..1) {
                val hi = buf[o + c * 2 + 1].toInt()
                val s = (hi shl 8) or (buf[o + c * 2].toInt() and 0xFF)
                val v = (s * g).toInt().coerceIn(-32768, 32767)
                buf[o + c * 2] = (v and 0xFF).toByte()
                buf[o + c * 2 + 1] = ((v shr 8) and 0xFF).toByte()
            }
        }
    }

    /** 须持 lock：从环形缓冲偷看 byteLen 字节到 dst（不推进 readPos）。 */
    private fun peekRingLocked(dst: ByteArray, byteLen: Int) {
        val tail = ring.size - readPos
        if (byteLen <= tail) {
            System.arraycopy(ring, readPos, dst, 0, byteLen)
        } else {
            System.arraycopy(ring, readPos, dst, 0, tail)
            System.arraycopy(ring, 0, dst, tail, byteLen - tail)
        }
    }

    /** 须持 lock：推进读指针消费 byteLen 字节。 */
    private fun advanceRingLocked(byteLen: Int) {
        readPos = (readPos + byteLen) % ring.size
        buffered -= byteLen
    }

    private fun releaseTrack(t: AudioTrack?) {
        try { t?.pause() } catch (_: Exception) {}
        try { t?.flush() } catch (_: Exception) {}
        try { t?.release() } catch (_: Exception) {}
    }

    private fun playLoop() {
        try { Process.setThreadPriority(Process.THREAD_PRIORITY_URGENT_AUDIO) } catch (_: Exception) {}
        // 会话级异常不退出线程——退出=无声但连接正常，直到进程重启才恢复。任何异常 →
        // 释放音轨 + 500ms 后重建续播；仅 stop() 的 InterruptedException 按退出处理。
        // track 提到外层：所有退出路径（含 return / OOM / play() 抛出）都经 finally 释放，
        // 否则 FastMixer 原生音轨泄漏。
        var track: AudioTrack? = null
        try {
            while (running) {
                try {
                    var primed = false
                    var seenSession = false
                    val outChunk = ByteArray(CHUNK_BYTES)          // 5ms 输出块（240 帧 = 960B）
                    val inScratch = ByteArray((CHUNK_FRAMES + 4) * 4) // 线性插值输入暂存（最多 244 帧）
                    val audioTs = AudioTimestamp()
                    statWindowStart = android.os.SystemClock.elapsedRealtime()
                    var feeding = true
                    var targetMs = BASE_TARGET_MS
                    var steerAtMs = 0L
                    var ratio = 1.0
                    var resampPhase = 0.0
                    var writtenFrames = 0L
                    var lastUnderrunCount = 0
                    var lastAdaptiveEventMs = statWindowStart
                    var primedAtMs = 0L
                    var gateCloseCount = 0
                    var gateWindowStartMs = statWindowStart

                    while (running) {
                        // 无会话（PC 未连/已断）：不持音轨，50ms 低频等待即可
                        if (!sessionUp.get()) {
                            if (track != null) { releaseTrack(track); track = null; log("session down, track released") }
                            if (seenSession) {
                                // 会话结束 → 下一会话重新走启动闸门（primed/淡入/重采样相位全部重对）
                                primed = false; feeding = true; targetMs = BASE_TARGET_MS
                                resampPhase = 0.0; ratio = 1.0; writtenFrames = 0L
                                seenSession = false
                            }
                            try { Thread.sleep(50) } catch (_: InterruptedException) { break }
                            continue
                        }
                        seenSession = true
                        // 首建音轨（环形缓冲 continuity 由闸门重对）。
                        // 失败退避重试而非退出线程——退出=无声但连接正常，直到进程重启才恢复
                        if (track == null) {
                            releaseTrack(track)
                            track = null
                            val t = try {
                                val built = buildTrack()
                                try { built.play() } catch (e: Exception) { releaseTrack(built); throw e }
                                built
                            } catch (e: Exception) {
                                log("track build failed, retry in 1s: ${e.message}")
                                try { Thread.sleep(1000) } catch (_: InterruptedException) { break }
                                continue
                            }
                            track = t
                            pendingFade.set(true)
                            ratio = 1.0
                            resampPhase = 0.0
                            steerAtMs = 0L
                            writtenFrames = 0L
                            lastUnderrunCount = t.underrunCount
                            lastAdaptiveEventMs = android.os.SystemClock.elapsedRealtime()
                        }
                        val t = track   // 上一分支已保证非空（数据流分析智能转换）
                        val nowMs = android.os.SystemClock.elapsedRealtime()

                    // 自适应水位监控：启动首 1.5s 为空音轨填管宽限期（不误抬）；稳态欠载抬档，连续 20s 零欠载回落 20ms
                    val curUnderruns = t.underrunCount
                    val inStartupGrace = !primed || (nowMs - primedAtMs < 1500L)
                    if (inStartupGrace) {
                        lastUnderrunCount = curUnderruns
                    } else if (curUnderruns > lastUnderrunCount) {
                        val delta = curUnderruns - lastUnderrunCount
                        lastUnderrunCount = curUnderruns
                        lastAdaptiveEventMs = nowMs
                        if (targetMs < MAX_TARGET_MS) {
                            targetMs = minOf(MAX_TARGET_MS, targetMs + 10)
                            log("adaptive target ↑ ${targetMs}ms (hw underrun +$delta, total=$curUnderruns)")
                        }
                    } else if (primed && targetMs > BASE_TARGET_MS && nowMs - lastAdaptiveEventMs >= 20_000L) {
                        targetMs = maxOf(BASE_TARGET_MS, targetMs - 5)
                        lastAdaptiveEventMs = nowMs
                        log("adaptive target ↓ ${targetMs}ms (20s clean)")
                    }

                    // 探针：5 秒窗口打印接收速率 / 环形水位 / 硬件排队延迟 / 欠载数 / 漂移比
                    if (nowMs - statWindowStart >= 5000) {
                        val recv = statRecvBytes; statRecvBytes = 0
                        val bufMs: Int
                        synchronized(lock) { bufMs = buffered / BYTES_PER_MS }
                        val hwQMs = if (t.getTimestamp(audioTs) && writtenFrames >= audioTs.framePosition) {
                            ((writtenFrames - audioTs.framePosition) * 1000L / SAMPLE_RATE).toInt()
                        } else -1
                        val totalEst = if (hwQMs >= 0) "${bufMs + hwQMs}ms" else "n/a"
                        log("stat: recv=${recv / 1024}KB/5s ring=${bufMs}ms/${targetMs}ms hwQ=${hwQMs}ms estPhone=$totalEst underrun=$curUnderruns ratio=${"%.4f".format(ratio)}")
                        statWindowStart = nowMs
                    }

                    var outBytes = 0
                    var levelMs = 0
                    var gateJustClosed = false
                    val gateUnderMs = maxOf(5, targetMs / 4)
                    val gateResumeMs = maxOf(12, targetMs * 3 / 4)

                    synchronized(lock) {
                        var avail = buffered
                        // PC 停发超时：清空重对闸（重新走启动闸门）
                        if (lastDataAtMs != 0L && nowMs - lastDataAtMs > STALL_REBASE_MS) {
                            buffered = 0; readPos = 0; writePos = 0; avail = 0; lastDataAtMs = 0L
                            primed = false
                            feeding = true
                            targetMs = BASE_TARGET_MS
                            resampPhase = 0.0
                            pendingFade.set(true)
                        }
                        if (!primed && avail >= BYTES_PER_MS * targetMs) {
                            // 启动闸门：裁掉超出目标的积压后起播（丢弃点=波形断点，请求淡入）
                            discardLocked(avail - BYTES_PER_MS * targetMs)
                            avail = buffered
                            primed = true
                            primedAtMs = nowMs
                            feeding = true
                            resampPhase = 0.0
                            pendingFade.set(true)
                        }
                        if (primed && avail > BYTES_PER_MS * (targetMs + EXCESS_MS)) {
                            // 超限裁剪：跳回目标（积压永不累积）
                            discardLocked(avail - BYTES_PER_MS * targetMs)
                            avail = buffered
                            resampPhase = 0.0
                            pendingFade.set(true)
                        }
                        // 写闸滞回：跌破 gateUnderMs 暂停喂轨、回升到 gateResumeMs 续喂（波形严格连续）
                        if (primed) {
                            if (feeding && avail / BYTES_PER_MS < gateUnderMs) {
                                feeding = false
                                gateJustClosed = true
                            } else if (!feeding && avail / BYTES_PER_MS >= gateResumeMs) {
                                feeding = true
                            }
                        }
                        if (primed && feeding && avail >= 8) {
                            val fastPass = kotlin.math.abs(ratio - 1.0) < 0.0002 && resampPhase < 1e-6
                            if (fastPass) {
                                val takeBytes = minOf(CHUNK_BYTES, (avail / 4) * 4)
                                if (takeBytes > 0) {
                                    peekRingLocked(outChunk, takeBytes)
                                    advanceRingLocked(takeBytes)
                                    outBytes = takeBytes
                                    resampPhase = 0.0
                                }
                            } else {
                                // 纯软件线性插值漂移微调（±0.4%）：不碰 AudioTrack.playbackRate，保住 FastMixer
                                val availFrames = avail / 4
                                val maxInFrames = minOf(availFrames, inScratch.size / 4)
                                if (maxInFrames >= 2) {
                                    peekRingLocked(inScratch, maxInFrames * 4)
                                    var p = resampPhase
                                    var outF = 0
                                    while (outF < CHUNK_FRAMES) {
                                        val idx = p.toInt()
                                        if (idx + 1 >= maxInFrames) break
                                        val frac = p - idx
                                        val o0 = idx * 4
                                        val o1 = o0 + 4
                                        val dst = outF * 4
                                        // L 声道
                                        val l0 = (inScratch[o0 + 1].toInt() shl 8) or (inScratch[o0].toInt() and 0xFF)
                                        val l1 = (inScratch[o1 + 1].toInt() shl 8) or (inScratch[o1].toInt() and 0xFF)
                                        val lv = (l0 + (l1 - l0) * frac).toInt().coerceIn(-32768, 32767)
                                        outChunk[dst] = (lv and 0xFF).toByte()
                                        outChunk[dst + 1] = ((lv shr 8) and 0xFF).toByte()
                                        // R 声道
                                        val r0 = (inScratch[o0 + 3].toInt() shl 8) or (inScratch[o0 + 2].toInt() and 0xFF)
                                        val r1 = (inScratch[o1 + 3].toInt() shl 8) or (inScratch[o1 + 2].toInt() and 0xFF)
                                        val rv = (r0 + (r1 - r0) * frac).toInt().coerceIn(-32768, 32767)
                                        outChunk[dst + 2] = (rv and 0xFF).toByte()
                                        outChunk[dst + 3] = ((rv shr 8) and 0xFF).toByte()
                                        p += ratio
                                        outF++
                                    }
                                    if (outF > 0) {
                                        val consumed = p.toInt().coerceAtMost(maxInFrames)
                                        advanceRingLocked(consumed * 4)
                                        resampPhase = p - consumed
                                        outBytes = outF * 4
                                    }
                                }
                            }
                        }
                        levelMs = buffered / BYTES_PER_MS
                    }

                    if (gateJustClosed && !inStartupGrace) {
                        lastAdaptiveEventMs = nowMs
                        if (nowMs - gateWindowStartMs > 10_000L) {
                            gateWindowStartMs = nowMs
                            gateCloseCount = 1
                        } else if (++gateCloseCount >= 2 && targetMs < MAX_TARGET_MS) {
                            gateCloseCount = 0
                            targetMs = minOf(MAX_TARGET_MS, targetMs + 10)
                            log("adaptive target ↑ ${targetMs}ms (frequent gate close)")
                        }
                    }

                    if (outBytes > 0) {
                        if (pendingFade.getAndSet(false)) {
                            fadeInPlace(outChunk, outBytes, 96)   // 2ms@48k
                        }
                        val played = t.write(outChunk, 0, outBytes, AudioTrack.WRITE_BLOCKING)
                        if (played < 0) throw IOException("AudioTrack write $played")
                        writtenFrames += played / 4
                        // 外放参考电平上报（EchoSupport.FarEnd）：麦克风侧 EchoSuppressor 由此得知
                        // "手机刚外放了多响"，外放∧麦克风同开时把拾回的回声压掉（EchoSupport.kt）
                        if (played > 0) EchoLink.farEnd.played(levelDbLe(outChunk, played))
                    } else {
                        // 闸闭回补期/未起播：短睡 2ms 及时续喂
                        try { Thread.sleep(2) } catch (_: InterruptedException) { break }
                    }

                    // 漂移微调舵（100ms 一拍）：水位偏离 targetMs 时按 ±0.4% 软件重采样平滑回中
                    if (primed && outBytes > 0 && nowMs - steerAtMs >= 100) {
                        steerAtMs = nowMs
                        val raw = 1.0 + (levelMs - targetMs) * 0.00008
                        ratio = raw.coerceIn(0.996, 1.004)
                    }
                }

                } catch (_: InterruptedException) {
                    return   // stop() 打断=正常退出
                } catch (e: OutOfMemoryError) {
                    log("playback OOM — rebuild in 1s")
                    releaseTrack(track); track = null
                    try { Thread.sleep(1000) } catch (_: InterruptedException) { return }
                } catch (e: Exception) {
                    // 会话级异常：释放音轨 + 重建续播，绝不退出线程
                    log("playback session error: ${e.message} — rebuilding in 500ms")
                    releaseTrack(track); track = null
                    try { Thread.sleep(500) } catch (_: InterruptedException) { return }
                }
            }   // while (running) 自愈外环
        } finally {
            releaseTrack(track)
        }
    }
}
