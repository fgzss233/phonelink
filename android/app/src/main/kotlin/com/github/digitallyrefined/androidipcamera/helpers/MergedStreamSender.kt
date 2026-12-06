package com.github.digitallyrefined.androidipcamera.helpers

import android.Manifest
import android.content.Context
import android.content.pm.PackageManager
import android.media.AudioFormat
import android.media.AudioRecord
import android.media.MediaRecorder
import android.media.audiofx.AcousticEchoCanceler
import android.media.audiofx.AutomaticGainControl
import android.util.Log
import androidx.core.content.ContextCompat
import java.io.IOException
import java.io.OutputStream
import java.net.InetSocketAddress
import java.net.Socket
import kotlin.concurrent.thread

/**
 * PhoneLink 合并流：视频与音频**分连接**传输（参考 AndroidMic 的音频独占通道设计）。
 *
 * - 音频连接（端口 [PORT_AUDIO]）：独占一条 TCP，只发 PCM，永不背视频大帧的队头阻塞。
 * - 视频连接（端口 [PORT_VIDEO]）：独立线程，只发最新 JPEG 帧（实时语义，旧帧丢弃）。
 *
 * 两条通道的帧格式一致：
 * ```
 * [4B 大端 totalLen][1B type][8B 大端 ptsNs][payload]     // totalLen = 9 + payload.size
 * ```
 * 音频：44100 Hz / 单声道 / 16-bit，约 5ms 一块；采集缓冲 500ms（对齐 AndroidMic 的
 * RECORD_BUFFER_MS，避免欠采样导致的发抖）。
 *
 * 摄像头按需启动：视频通道连接/断开时回调 onConnected/onDisconnected（同一条 demand
 * 路径）；音频通道不驱动摄像头。
 *
 * 控制通道暂停门（PhoneLink PC 端 camera.set/mic.set 驱动）：
 * - [pauseVideo]：摘掉 MJPEG sink（hasClients 归零 → 走与观看者离开相同的相机释放路径），
 *   TCP 连接保持拨号与存活——恢复无需重建隧道；[resumeVideo] 补挂 sink 并走 onConnected。
 * - [pauseAudio]：彻底停采——AudioRecord 释放（手机隐私指示灯灭、麦克风归属让出），
 *   且暂停期间不拨号；[resumeAudio] 重建采集并重连。代价：恢复时 ~50ms 采集冷启动。
 */
class MergedStreamSender(
    private val context: Context,
    private val mjpegEncoder: MjpegStreamingEncoder?,
    private val onConnected: () -> Unit,
    private val onDisconnected: () -> Unit,
    private val onLog: (String) -> Unit
) {
    companion object {
        private const val TAG = "MergedStreamSender"
        const val PREF_ENABLED = "merged_stream_enabled"
        const val PORT_AUDIO = 54346
        const val PORT_VIDEO = 54347

        private const val HOST = "127.0.0.1"
        private const val HANDSHAKE_OUT = "PhoneLink1"
        private const val HANDSHAKE_IN = "PhoneLink2"
        private const val TYPE_JPEG = 1
        private const val TYPE_PCM = 2

        private const val SAMPLE_RATE = 44100
        private const val CHANNELS = 1
        private const val CHUNK_BYTES = SAMPLE_RATE / 200 * CHANNELS * 2          // 5ms = 440B
        private const val RECORD_BUFFER_BYTES = SAMPLE_RATE * CHANNELS * 2        // 500ms（对齐 AndroidMic）
        private const val CONNECT_TIMEOUT_MS = 1500
        private const val RECONNECT_DELAY_MS = 3000L
        /** 采集静默看门狗阈值（对齐 Owlmic WATCHDOG_MS=500）：HAL 卡死自愈重建 AudioRecord。 */
        private const val MIC_STALL_RESTART_MS = 500L
    }

    /** 最新视频帧槽位：相机线程写、视频发送线程读，旧的直接被覆盖（实时语义）。 */
    @Volatile private var latestJpeg: ByteArray? = null
    @Volatile private var latestJpegPts: Long = 0
    private val frameSlotLock = Any()

    // ---------------- 手机端回声消除（Owlmic 三件套适配；仅采集侧） ----------------
    /** PC 下发有效值（设置∧喇叭∧麦克风）：true 时采集走 VOICE_COMMUNICATION（系统 AEC 在此
     *  源生效）+AGC 显式关闭（防泵吸，PC 增益管响度）。喇叭侧恒走 MEDIA usage
     *  （VOICE_COMMUNICATION 播放会被归入通话音量流=声音极小），部分机型 AEC 参考信号
     *  不覆盖 media 通道输出——该缺口由
     *  [EchoSuppressor]（回声抑制安全网）+[CallMode]（通信模式参考路径，StreamingService
     *  编排）兜底，见 EchoSupport.kt。 */
    @Volatile var echoCancel = false
    @Volatile private var aecRestart = false
    private var aecEffect: AcousticEchoCanceler? = null
    private var agcEffect: AutomaticGainControl? = null

    /** 残留回声抑制（Owlmic Echo.kt EchoSuppressor）：外放期间压掉系统 AEC 漏掉的部分。
     *  实例跨重连存活（耦合度是设备/环境属性，socket 重拨无需重学）；echoCancel 关时 reset。 */
    private val echo = EchoSuppressor(frameMs = 5, sampleRate = SAMPLE_RATE) { msg -> log(msg) }

    private val sink = MjpegStreamingEncoder.MjpegSink { jpeg, ptsNs ->
        val nowMs = android.os.SystemClock.elapsedRealtime()
        val gap = nowMs - lastSinkCallMs
        if (lastSinkCallMs != 0L && gap > 400) log("probe: camera frame gap ${gap}ms")
        lastSinkCallMs = nowMs
        synchronized(frameSlotLock) {
            latestJpeg = jpeg
            latestJpegPts = ptsNs
        }
    }
    @Volatile private var lastSinkCallMs = 0L

    @Volatile private var running = false
    @Volatile private var audioThread: Thread? = null
    @Volatile private var videoThread: Thread? = null
    @Volatile private var sinkRegistered = false
    /** sink 挂/摘的检查-动作序列用同一把锁串行（videoLoop finally 与控制线程 pause/resume
     *  交错时非原子会导致"已摘但未暂停"或反之，帧不再入槽直到下次重连）。 */
    private val sinkLock = Any()
    @Volatile private var videoSocketUp = false
    // 活动连接引用：stop() 用 close() 解开阻塞中的 write（interrupt 对 socket 读写无效）
    @Volatile private var audioSock: Socket? = null
    @Volatile private var videoSock: Socket? = null

    // 控制通道暂停门（PC 是状态的主人，这里只存生效值）
    @Volatile var videoPaused = false; private set
    @Volatile var audioPaused = false; private set

    /** 实测视频发送帧率（发送线程 1s 滑窗采样；无帧窗口超 2s 归零）。顶栏 pill 用。 */
    @Volatile var measuredFps: Int = 0
        private set

    fun start() {
        if (running) return
        running = true
        audioThread = thread(name = "MergedAudio", isDaemon = true) { audioLoop() }
        videoThread = thread(name = "MergedVideo", isDaemon = true) { videoLoop() }
    }

    fun stop() {
        running = false
        // close() 解开阻塞中的 socket 读写（PC 停收时 write 会卡满 TCP 缓冲，interrupt 无效）
        try { audioSock?.close() } catch (_: IOException) {}
        try { videoSock?.close() } catch (_: IOException) {}
        val a = audioThread; val v = videoThread
        audioThread = null; videoThread = null
        a?.interrupt(); v?.interrupt()
        try { a?.join(2000) } catch (_: InterruptedException) { Thread.currentThread().interrupt() }
        try { v?.join(2000) } catch (_: InterruptedException) { Thread.currentThread().interrupt() }
        synchronized(sinkLock) {
            if (sinkRegistered) { mjpegEncoder?.removeLocalSink(sink); sinkRegistered = false }
        }
    }

    // ---------------- 控制通道暂停门 ----------------

    /** 只停视频：摘 sink 走相机释放路径，连接保持。闪光灯/镜头等控制不受影响。 */
    fun pauseVideo() {
        videoPaused = true
        synchronized(sinkLock) {
            if (sinkRegistered) {
                mjpegEncoder?.removeLocalSink(sink)
                sinkRegistered = false
                onDisconnected()   // 与观看者离开同一条相机释放路径
            }
        }
        log("video paused by control channel")
    }

    fun resumeVideo() {
        videoPaused = false
        synchronized(sinkLock) {
            if (videoSocketUp && !sinkRegistered) {
                // 同 videoLoop：先注册 sink（hasClients 门）再触发按需启动
                mjpegEncoder?.addLocalSink(sink)
                sinkRegistered = true
                onConnected()      // 与观看者接入同一条按需启动路径
            }
        }
        log("video resumed by control channel")
    }

    /** 彻底停采：AudioRecord 释放（隐私灯灭），暂停期间不拨号。 */
    fun pauseAudio() {
        audioPaused = true
        log("audio paused by control channel")
    }

    fun resumeAudio() {
        audioPaused = false
        log("audio resumed by control channel")
    }


    private fun log(msg: String) {
        Log.i(TAG, msg)
        onLog(msg)
    }

    // ---------------- 音频通道（独占连接） ----------------

    private fun createAudioRecord(): AudioRecord {
        val minBuffer = AudioRecord.getMinBufferSize(SAMPLE_RATE, AudioFormat.CHANNEL_IN_MONO, AudioFormat.ENCODING_PCM_16BIT)
        if (minBuffer <= 0) throw IOException("AudioRecord unavailable")
        // 回声消除开=VOICE_COMMUNICATION 语音路径（系统 AEC 在此源生效）；个别机型初始化
        // 失败时回退 MIC（无 AEC，不阻塞音频通道）。
        val src = if (echoCancel) MediaRecorder.AudioSource.VOICE_COMMUNICATION else MediaRecorder.AudioSource.MIC
        val record = try {
            buildAudioRecord(src, minBuffer)
        } catch (e: IOException) {
            if (src == MediaRecorder.AudioSource.MIC) throw e
            log("VOICE_COMMUNICATION init failed (${e.message}) — falling back to MIC (no AEC)")
            echoCancel = false
            buildAudioRecord(MediaRecorder.AudioSource.MIC, minBuffer)
        }
        if (record.state != AudioRecord.STATE_INITIALIZED) {
            record.release()
            throw IOException("AudioRecord init failed")
        }
        return record
    }

    private fun buildAudioRecord(source: Int, minBuffer: Int): AudioRecord {
        val record = AudioRecord(
            source, SAMPLE_RATE,
            AudioFormat.CHANNEL_IN_MONO, AudioFormat.ENCODING_PCM_16BIT,
            maxOf(minBuffer * 2, RECORD_BUFFER_BYTES)
        )
        if (record.state != AudioRecord.STATE_INITIALIZED) {
            record.release()
            throw IOException("AudioRecord init failed")
        }
        return record
    }

    private fun audioLoop() {
        // 采集生命周期跟随"恢复/暂停"门：暂停即释放（隐私灯灭），恢复时重建（~50ms 冷启动）。
        // socket 断线重连不重启采集（无缝续流），只有显式暂停/恢复才动采集。
        // 采集线程提权到紧急音频档（THREAD_PRIORITY_URGENT_AUDIO）：
        // 与相机/GL/编码线程争抢时不被饿死产生周期性采集断流。
        runCatching { android.os.Process.setThreadPriority(android.os.Process.THREAD_PRIORITY_URGENT_AUDIO) }
        var record: AudioRecord? = null
        try {
            if (ContextCompat.checkSelfPermission(context, Manifest.permission.RECORD_AUDIO)
                != PackageManager.PERMISSION_GRANTED) {
                // 不得抛出：本线程未捕获异常会杀进程（默认 uncaught handler）
                log("Merged audio: microphone permission not granted, audio channel exits")
                return
            }
            val pcm = ByteArray(CHUNK_BYTES)
            while (running) {
                if (aecRestart) {
                    // AEC 切换：采集源换轨（MIC↔VOICE_COMMUNICATION），新会话重新挂 AEC
                    aecRestart = false
                    record?.let { tryStopRelease(it) }
                    record = null
                    releaseVoiceEffects()
                }
                if (audioPaused) {
                    record?.let { tryStopRelease(it) }
                    record = null
                    releaseVoiceEffects()   // 原生 AEC/AGC 随会话释放（不释放=句柄随暂停次数累积）
                    try { Thread.sleep(200) } catch (_: InterruptedException) { break }
                    continue
                }
                if (record == null) {
                    try {
                        record = createAudioRecord()
                        record.startRecording()
                        if (echoCancel) attachVoiceEffects(record)
                        log("probe: merged audio capture started (500ms buffer)")
                    } catch (e: Exception) {
                        // 瞬时失败（麦克风被别的应用短暂占用等）只退避重试，不永久杀死音频通道
                        log("Merged audio capture unavailable: ${e.message} (retrying)")
                        try { Thread.sleep(RECONNECT_DELAY_MS) } catch (_: InterruptedException) { break }
                        continue
                    }
                }
                var socket: Socket? = null
                var delay = RECONNECT_DELAY_MS
                try {
                    socket = connectAndHandshake(PORT_AUDIO) { s -> audioSock = s }
                    val out = socket.getOutputStream()
                    log("probe: merged audio connected")
                    var packets = 0L
                    var lastDataAtMs = android.os.SystemClock.elapsedRealtime()
                    // aecRestart 也在内层检查：applyEchoCancel 在健康连接期间切换时，
                    // 只查外层会等到断线/暂停才生效（AEC 切换延迟到下一次连接）
                    while (running && !audioPaused && !aecRestart) {
                        // 非阻塞读 + 500ms 静默看门狗（对齐 Owlmic WATCHDOG_MS）：HAL 卡死时采集
                        // 自愈重建，不再无限阻塞；AudioRecord 缓冲 500ms，4ms 轮询无溢出风险。
                        val rec = record ?: break   // 看门狗已置空：回外层循环重建采集
                        val n = rec.read(pcm, 0, pcm.size, AudioRecord.READ_NON_BLOCKING)
                        if (n < 0) throw IOException("AudioRecord error $n")
                        if (n > 0) {
                            // 残留回声抑制（算法参考 Owlmic MicPipeline）：外放漏进麦克风的部分
                            // 在测量/发送之前压掉。EchoSuppressor 跨采集重建存活，仅开关时 reset。
                            if (echoCancel) echo.process(pcm, n, EchoLink.farEnd.loudest()) else echo.reset()
                            writeRecord(out, TYPE_PCM, System.nanoTime(), pcm, n)
                            packets++
                            lastDataAtMs = android.os.SystemClock.elapsedRealtime()
                            if (packets % 400L == 0L) log("probe: merged audio healthy chunks=$packets")
                        } else {
                            val now = android.os.SystemClock.elapsedRealtime()
                            if (now - lastDataAtMs >= MIC_STALL_RESTART_MS) {
                                log("Merged audio capture stalled ${now - lastDataAtMs}ms — recreating AudioRecord")
                                tryStopRelease(rec)
                                record = null
                                releaseVoiceEffects()
                                break   // 外层循环重建采集（socket 顺带重连；罕见恢复路径可接受）
                            }
                            try { Thread.sleep(4) } catch (_: InterruptedException) { break }
                        }
                    }
                } catch (_: InterruptedException) {
                    break
                } catch (e: java.net.SocketTimeoutException) {
                    // 握手黑洞（adbd 半死表项）：快重拨，等 PC 端治愈窗口
                    if (running) log("Merged audio blackhole, fast retry")
                    delay = 500L
                } catch (e: Exception) {
                    if (running) log("Merged audio retrying (${e.javaClass.simpleName}): ${e.message}")
                } finally {
                    audioSock = null   // 单写者线程：无条件清（登记发生在 connectAndHandshake 内部，local socket 未必赋上）
                    try { socket?.close() } catch (_: IOException) {}
                }
                if (running && !audioPaused && !aecRestart) {
                    try { Thread.sleep(delay) } catch (_: InterruptedException) { break }
                }
            }
        } catch (_: InterruptedException) {
            // stop() 打断：直接进入清理
        } catch (e: Exception) {
            // 兜底：音频线程的任何异常都不允许外逃杀进程
            log("Merged audio loop exited: ${e.message}")
        } finally {
            record?.let { tryStopRelease(it) }
            releaseVoiceEffects()
            log("Merged audio stopped")
        }
    }

    private fun tryStopRelease(record: AudioRecord) {
        try { record.stop() } catch (_: IllegalStateException) {}
        try { record.release() } catch (_: Exception) {}
    }

    /** 算法参考 Owlmic MicPipeline 三件套：AGC 显式关闭（防泵吸，PC 侧增益管响度），
     *  AEC 挂载本采集会话（VOICE_COMMUNICATION 源才生效）。 */
    private fun attachVoiceEffects(record: AudioRecord) {
        releaseVoiceEffects()
        val session = record.audioSessionId
        if (AutomaticGainControl.isAvailable()) {
            runCatching { AutomaticGainControl.create(session)?.let { it.enabled = false; agcEffect = it } }
        }
        if (AcousticEchoCanceler.isAvailable()) {
            runCatching { AcousticEchoCanceler.create(session)?.let { it.enabled = true; aecEffect = it } }
        } else log("AEC unavailable on this device — echo cancel inactive")
        log("voice effects attached: AEC=${aecEffect != null} AGC=off")
    }

    private fun releaseVoiceEffects() {
        aecEffect?.let { runCatching { it.release() } }
        agcEffect?.let { runCatching { it.release() } }
        aecEffect = null
        agcEffect = null
    }

    /** 回声消除入口：PC 下发有效值（设置∧喇叭∧麦克风）。切换采集源，音循环就地重建
     *  （喇叭恒走 MEDIA，见类头注释）。 */
    fun applyEchoCancel(on: Boolean) {
        if (echoCancel == on) return
        echoCancel = on
        aecRestart = true
        log("echo cancel → $on (capture source switch pending)")
    }

    // ---------------- 视频通道（独立连接，最新帧） ----------------

    private fun videoLoop() {
        while (running) {
            var socket: Socket? = null
            var delay = RECONNECT_DELAY_MS
            try {
                socket = connectAndHandshake(PORT_VIDEO) { s -> videoSock = s }
                log("probe: merged video connected")
                videoSocketUp = true
                synchronized(sinkLock) {
                    if (!videoPaused && !sinkRegistered) {
                        // 先注册 sink 再 onConnected：hasClients 门在 startCamera 里读 localSinks，
                        // 反序时主线程可在注册前跑到门上=相机不启动（有连接无帧死态）
                        mjpegEncoder?.addLocalSink(sink)
                        sinkRegistered = true
                        onConnected()   // 驱动摄像头按需启动
                    }
                }
                var frames = 0L
                var fpsWindowStart = 0L
                var fpsWindowFrames = 0L
                var lastFrameAtMs = 0L
                val out = socket.getOutputStream()
                while (running) {
                    val frame = synchronized(frameSlotLock) {
                        val f = latestJpeg
                        latestJpeg = null          // 取走即清：只发新帧
                        val pts = latestJpegPts
                        if (f == null) null else f to pts
                    } ?: run {
                        // 无新帧：小睡等待（视频自然 fps 节奏）
                        try { Thread.sleep(8) } catch (_: InterruptedException) { throw IOException("stopped") }
                        null
                    }
                    if (frame != null) {
                        val writeStart = android.os.SystemClock.elapsedRealtime()
                        writeRecord(out, TYPE_JPEG, frame.second, frame.first, frame.first.size)
                        val writeMs = android.os.SystemClock.elapsedRealtime() - writeStart
                        if (writeMs > 400) log("probe: socket write stall ${writeMs}ms (${frame.first.size}B)")
                        frames++
                        fpsWindowFrames++
                        lastFrameAtMs = writeStart
                        if (frames % 200L == 0L) log("probe: merged video healthy frames=$frames")
                    }
                    // 实测发送帧率采样（1s 滑窗；停流 2s 后归零，避免 pill 显示陈旧值）
                    val nowMs = android.os.SystemClock.elapsedRealtime()
                    if (fpsWindowStart == 0L) fpsWindowStart = nowMs
                    if (nowMs - fpsWindowStart >= 1000) {
                        measuredFps = (fpsWindowFrames * 1000L / (nowMs - fpsWindowStart)).toInt()
                        fpsWindowStart = nowMs
                        fpsWindowFrames = 0
                    }
                    if (lastFrameAtMs != 0L && nowMs - lastFrameAtMs > 2000 && measuredFps != 0) {
                        measuredFps = 0
                    }
                }
            } catch (_: InterruptedException) {
                break
            } catch (e: java.net.SocketTimeoutException) {
                if (running) log("Merged video blackhole, fast retry")
                delay = 500L
            } catch (e: Exception) {
                if (running) log("Merged video retrying (${e.javaClass.simpleName}): ${e.message}")
            } finally {
                videoSocketUp = false
                synchronized(sinkLock) {
                    if (sinkRegistered) { mjpegEncoder?.removeLocalSink(sink); sinkRegistered = false }
                }
                videoSock = null   // 单写者线程：无条件清
                try { socket?.close() } catch (_: IOException) {}
                // 仅在"未暂停"时走释放路径：暂停态的相机本就该停着（pauseVideo 已处理），
                // 重拨空窗期误发 onDisconnected 无害但会打乱 demand 计数语义。
                if (!videoPaused) onDisconnected()
            }
            if (running) {
                try { Thread.sleep(delay) } catch (_: InterruptedException) { break }
            }
        }
        log("Merged video stopped")
    }

    private fun connectAndHandshake(port: Int, register: (Socket) -> Unit): Socket {
        val socket = Socket()
        socket.tcpNoDelay = true
        register(socket)   // connect/握手期即登记：stop() 能关在途连接（否则 join 干等 2s）
        try {
            socket.connect(InetSocketAddress(HOST, port), CONNECT_TIMEOUT_MS)
            socket.soTimeout = CONNECT_TIMEOUT_MS
            socket.getOutputStream().apply {
                write(HANDSHAKE_OUT.toByteArray(Charsets.US_ASCII))
                flush()
            }
            val expected = HANDSHAKE_IN.toByteArray(Charsets.US_ASCII)
            val got = ByteArray(expected.size)
            var read = 0
            while (read < got.size) {
                val n = socket.getInputStream().read(got, read, got.size - read)
                if (n < 0) throw IOException("peer closed during handshake")
                read += n
            }
            if (!got.contentEquals(expected)) throw IOException("unexpected handshake reply")
            socket.soTimeout = 0
            return socket
        } catch (e: Exception) {
            try { socket.close() } catch (_: IOException) {}
            throw e
        }
    }

    /** [4B BE totalLen][1B type][8B BE ptsNs][payload]。头部逐次就地打包（13B/帧可忽略）：
     * 共享缓冲+锁不可取——共享锁会把视频 TCP 背压传导给音频线程（分通道设计失效）。
     * payload 直接二段写出免拷贝。 */
    private fun writeRecord(out: OutputStream, type: Int, ptsNs: Long, payload: ByteArray, size: Int) {
        val total = 9 + size
        val h = ByteArray(13)
        h[0] = (total ushr 24).toByte(); h[1] = (total ushr 16).toByte()
        h[2] = (total ushr 8).toByte(); h[3] = total.toByte()
        h[4] = type.toByte()
        for (i in 0 until 8) h[12 - i] = (ptsNs ushr (i * 8)).toByte()
        out.write(h, 0, 13)
        out.write(payload, 0, size)
        out.flush()
    }
}
