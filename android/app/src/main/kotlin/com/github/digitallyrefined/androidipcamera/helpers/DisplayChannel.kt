package com.github.digitallyrefined.androidipcamera.helpers

import android.util.Log
import java.io.IOException
import java.io.InputStream
import java.net.InetSocketAddress
import java.net.ServerSocket
import java.net.Socket
import kotlin.concurrent.thread

/**
 * PhoneLink 副屏通道（第 5 条通道 54350）：**手机监听**，PC 经 adb forward 拨入
 * 推 H.264 拓展屏画面。握手 PC 发 "PhoneLink7" / 手机回 "PhoneLink8"；
 * 帧格式 [4B 大端 totalLen][1B type=5][8B 大端 PTS 微秒][payload=H.264 Annex-B 访问单元]，
 * totalLen = 9 + payload.size。未知类型整帧跳过。
 *
 * 生命周期：由 screen.start/stop 命令驱动（与 DisplayActivity 同生共死）——
 * 副屏不开时通道不存在（PC 侧拨号失败重试是 PC 的职责）。
 * 单连接逐次接入；断开自动回 accept。线程体外层兜底 catch（异常=杀进程铁律）。
 */
class DisplayChannel(
    private val onAccessUnit: (data: ByteArray, isKey: Boolean, ptsUs: Long) -> Unit,
    private val onLog: (String) -> Unit,
    /** 消费端（本机）屏幕物理分辨率 "WxH"（横向归一）：握手后上报 PC，PC 据此对齐 VDD
     *  桌面分辨率（避免平板/手机原生分辨率被 1080p 上采样拉糊）。 */
    private val screenReport: String? = null,
    /** 连接态变化回调（true=已握手连通，false=已断开）：用于准确控制"等待画面"遮罩，避免把 PC 静止屏零推帧误判为卡顿。 */
    private val onConnectionChanged: (Boolean) -> Unit = {}
) {
    companion object {
        private const val TAG = "DisplayChannel"
        const val PORT = 54350
        private const val HANDSHAKE_IN = "PhoneLink7"    // PC（拨号方）先出牌
        private const val HANDSHAKE_OUT = "PhoneLink8"   // 手机（监听方）应答
        private const val TYPE_VIDEO = 5
        private const val MAX_FRAME = 8 * 1024 * 1024
    }

    @Volatile private var running = false
    @Volatile private var listener: ServerSocket? = null
    private var acceptThread: Thread? = null
    @Volatile private var sock: Socket? = null

    /** PC 编码分辨率（握手后 PC 补发 "WxH" 尺寸行；无此行则保持 0×0，解码器配置被跳过）。
     *  每次连接握手前清零——新 PC 未补发 WxH 时不得沿用上一连接的旧尺寸配解码器。 */
    @Volatile var streamWidth: Int = 0
        private set
    @Volatile var streamHeight: Int = 0
        private set

    fun start() {
        if (running) return
        running = true
        acceptThread = thread(name = "DisplayIn", isDaemon = true) { acceptLoop() }
    }

    fun stop() {
        running = false
        try { listener?.close() } catch (_: IOException) {}
        try { sock?.close() } catch (_: IOException) {}
        acceptThread?.interrupt()
        try { acceptThread?.join(2000) } catch (_: InterruptedException) { Thread.currentThread().interrupt() }
        // join 超时兜底再关一次（listener 由 accept 线程赋值，stop 抢先可能读到 null）
        try { listener?.close() } catch (_: IOException) {}
        log("stopped")
    }

    private fun log(msg: String) {
        Log.i(TAG, msg)
        onLog(msg)
    }

    private fun acceptLoop() {
        try {
            val server = ServerSocket()
            server.reuseAddress = true
            // 只绑回环：可达性由 adb forward 保证；绑全接口会把 54350 暴露给局域网
            server.bind(InetSocketAddress(java.net.InetAddress.getByName("127.0.0.1"), PORT))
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
                        log("connected")
                        onConnectionChanged(true)
                        parseFrames(socket.getInputStream())
                    }
                } catch (e: Exception) {
                    if (running) log("session error (${e.javaClass.simpleName}): ${e.message}")
                } finally {
                    var wasConnected = false
                    synchronized(connLock) {
                        if (sock === socket) {
                            sock = null
                            wasConnected = true
                        }
                    }
                    try { socket.close() } catch (_: IOException) {}
                    if (wasConnected) onConnectionChanged(false)
                    if (running) log("disconnected, waiting for PC")
                }
            }
        } catch (e: Exception) {
            if (running) log("accept loop exited: ${e.message}")
        }
    }

    private val connLock = Any()

    private fun handshake(socket: Socket): Boolean {
        socket.soTimeout = 3000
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
        // 屏幕分辨率上报：紧跟应答发送，PC 在推流前读取并对齐 VDD
        if (screenReport != null) {
            socket.getOutputStream().apply {
                write("SCREEN $screenReport\n".toByteArray(Charsets.US_ASCII))
                flush()
            }
        }
        // 握手后 PC 补发编码分辨率 WxH 行（c2 解码器配置需要真实宽高）。
        // 读窗 8s：PC 侧编码器初始化可能耗时数秒，行到达即返回；无此行 → 超时回退 0×0。
        streamWidth = 0
        streamHeight = 0   // 跨连接残留清零（旧尺寸配新会话=解码器按错尺寸配置）
        try {
            socket.soTimeout = 8000
            val sb = StringBuilder()
            while (sb.length < 64) {   // 限长：畸形流不得无限堆积
                val c = input.read()
                if (c < 0) return false   // EOF=尺寸行未完成：按握手失败处理（不误发 connected）
                if (c == '\n'.code) break
                if (c != '\r'.code) sb.append(c.toChar())
            }
            val m = Regex("(\\d+)x(\\d+)").find(sb.toString())
            if (m != null) {
                streamWidth = m.groupValues[1].toInt()
                streamHeight = m.groupValues[2].toInt()
                log("stream size ${streamWidth}x${streamHeight}")
            }
        } catch (_: Exception) { }
        socket.soTimeout = 0
        return true
    }

    private fun parseFrames(input: InputStream) {
        val header = ByteArray(13)   // 4B len + 1B type + 8B pts
        while (running) {
            if (!readFully(input, header, header.size)) return
            val total = ((header[0].toInt() and 0xFF) shl 24) or ((header[1].toInt() and 0xFF) shl 16) or
                ((header[2].toInt() and 0xFF) shl 8) or (header[3].toInt() and 0xFF)
            if (total < 9 || total > MAX_FRAME) throw IOException("bad frame len $total")
            if (header[4].toInt() != TYPE_VIDEO) {
                skipFully(input, total - 9)
                continue
            }
            val payload = ByteArray(total - 9)
            if (!readFully(input, payload, payload.size)) return
            val ptsUs = System.nanoTime() / 1000
            val isKey = containsAvcKeyNal(payload)
            onAccessUnit(payload, isKey, ptsUs)
        }
    }

    /** 快速关键帧判别：SPS(7)/IDR(5) 在场即视为关键帧（配置用，不求精确）。 */
    private fun containsAvcKeyNal(au: ByteArray): Boolean {
        val ranges = H264Bitstream.nalRanges(au)
        for (r in ranges) if (r.type == 5 || r.type == 7) return true
        return false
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
        val sink = ByteArray(16384)
        var skipped = 0
        while (skipped < count) {
            val n = input.read(sink, 0, minOf(sink.size, count - skipped))
            if (n < 0) throw IOException("stream closed during skip")
            skipped += n
        }
    }
}
