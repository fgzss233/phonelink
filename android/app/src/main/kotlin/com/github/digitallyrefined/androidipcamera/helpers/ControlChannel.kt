package com.github.digitallyrefined.androidipcamera.helpers

import android.util.Log
import org.json.JSONArray
import org.json.JSONObject
import java.io.BufferedReader
import java.io.BufferedWriter
import java.io.IOException
import java.io.InputStreamReader
import java.io.OutputStreamWriter
import java.net.InetSocketAddress
import java.net.Socket
import kotlin.concurrent.thread

/**
 * PhoneLink 控制通道（第三条持久 TCP，54348）：与媒体通道（54346/54347）并行存活，
 * 与摄像头开合无关——摄像头停了命令依然可达。
 *
 * 协议：换行分隔 UTF-8 JSON。握手 手机发 "PhoneLink3" / PC 回 "PhoneLink4"
 * （与 MergedStreamSender 的 PhoneLink1/2 家族惯例一致）。
 *
 *   手机→PC  {"v":1,"hello":{"proto":1,"lens":[...],"state":{...}}}  // 接入后立即上报能力+状态
 *           {"v":1,"ack":<id>,"ok":true}                // 对每条命令的回执
 *           {"v":1,"event":"state"|"user"|..., ...}
 *   PC→手机  {"v":1,"id":N,"cmd":"sync","camera":..,"mic":..,"speaker":..,"torch":..,"lens":"..","rotate":N}
 *           {"v":1,"id":N,"cmd":"camera.set","on":false}   // 只停视频（连接保持）
 *           {"v":1,"id":N,"cmd":"mic.set","on":false}      // 彻底停采（隐私灯灭）
 *           {"v":1,"id":N,"cmd":"torch.set","on":true}
 *           {"v":1,"id":N,"cmd":"cam.param","key":"..","value":".."}
 *
 * 重连模式复用 MergedStreamSender：3 秒退避，SocketTimeoutException（adbd 半死黑洞）500ms 快重试。
 * 命令解析/执行异常只记日志并回 ack(ok=false)，绝不退出读循环。
 */
class ControlChannel(
    private val lensProvider: () -> JSONArray,
    private val stateProvider: () -> JSONObject,   // hello 携带的当前生效状态（camera/mic/torch/lens）
    private val onCommand: (JSONObject) -> Boolean,   // 返回执行成功与否（用于 ack）
    private val onLog: (String) -> Unit,
    private val onConnected: () -> Unit = {}   // 每次连接建立（hello 已发）后回调，供 service 补发断线期缓存 user 事件
) {
    companion object {
        private const val TAG = "ControlChannel"
        const val PORT = 54348
        private const val HOST = "127.0.0.1"
        private const val HANDSHAKE_OUT = "PhoneLink3"
        private const val HANDSHAKE_IN = "PhoneLink4"
        private const val CONNECT_TIMEOUT_MS = 1500
        private const val RECONNECT_DELAY_MS = 3000L
    }

    @Volatile private var running = false
    private var worker: Thread? = null
    @Volatile private var writer: BufferedWriter? = null
    @Volatile private var sock: Socket? = null
    private val writeLock = Any()
    @Volatile private var connected = false

    fun start() {
        if (running) return
        running = true
        worker = thread(name = "ControlChannel", isDaemon = true) { runLoop() }
    }

    fun stop() {
        running = false
        // close() 是唯一能解开阻塞中 readLine() 的手段（interrupt 对 socket 读无效；
        // 不 close 则 join 必超时，泄漏持有连接的线程且旧连接仍可执行命令）
        try { sock?.close() } catch (_: IOException) {}
        val t = worker
        worker = null
        t?.interrupt()
        try { t?.join(2000) } catch (_: InterruptedException) { Thread.currentThread().interrupt() }
        // 发送队列线程也一并回收（service 重建时避免闲置线程累积）
        sendExecutor.shutdownNow()
    }

    fun isConnected(): Boolean = connected

    // 上行发送队列（单线程 FIFO）：send() 可从主线程/热状态监听调用，socket 写阻塞
    // 不得卡主线程（PC 停收时 BufferedWriter.flush 会卡满缓冲）——统一丢给 IO 线程。
    private val sendExecutor = java.util.concurrent.Executors.newSingleThreadExecutor { r ->
        Thread(r, "ControlSend").apply { isDaemon = true }
    }

    /** 上行发送（事件/ack/hello）。未连接或写入失败静默放弃——控制面不阻塞媒体面。
    * 调用即返回：socket 写走内部单线程队列（主线程安全）；写任务绑定入队时的 writer，
    * 重连后旧连接排队的任务自动丢弃（不会把旧时代的行写进新 socket）。
    * execute 本体也要 try：stop() shutdown 后与 UI 线程在途 send() 并发的窄窗口会抛
    * RejectedExecutionException 杀调用线程。 */
    fun send(json: JSONObject) {
        if (!connected) return
        val line = json.toString()
        val w = synchronized(writeLock) { writer } ?: return
        try {
            sendExecutor.execute {
                try {
                    synchronized(writeLock) {
                        // 连接已切换（重连）：writer 换了新实例，旧任务丢弃
                        if (writer == null || writer !== w) return@execute
                        w.write(line)
                        w.newLine()
                        w.flush()
                    }
                } catch (_: Exception) { }
            }
        } catch (_: java.util.concurrent.RejectedExecutionException) { }
    }

    // ---------------- 连接循环 ----------------

    private fun runLoop() {
        while (running) {
            var socket: Socket? = null
            var delay = RECONNECT_DELAY_MS
            try {
                socket = connectAndHandshake { s -> sock = s }
                log("connected")
                connected = true
                // 接入即上报能力；PC 收到 hello 会立刻全量 sync 期望状态（状态收敛）
                sendHello()
                onConnected()   // hello 后补发断线期缓存的 user 事件（PC 幂等处理）
                readLoop(socket)
            } catch (_: InterruptedException) {
                break
            } catch (e: java.net.SocketTimeoutException) {
                // 握手黑洞（adbd 半死表项）：快重拨，等 PC 端治愈窗口
                if (running) log("blackhole, fast retry")
                delay = 500L
            } catch (e: Exception) {
                if (running) log("retrying (${e.javaClass.simpleName}): ${e.message}")
            } finally {
                connected = false
                synchronized(writeLock) { writer = null }
                sock = null   // 单写者线程：无条件清（登记发生在 connectAndHandshake 内部，local socket 未必赋上）
                try { socket?.close() } catch (_: IOException) {}
                // 排队中的旧写任务由 send 内的 connected 检查丢弃
            }
            if (running) {
                try { Thread.sleep(delay) } catch (_: InterruptedException) { break }
            }
        }
        log("stopped")
    }

    private fun connectAndHandshake(register: (Socket) -> Unit): Socket {
        val socket = Socket()
        socket.tcpNoDelay = true
        register(socket)   // connect/握手期即登记：stop() 能关在途连接（否则 join 干等 2s）
        try {
            socket.connect(InetSocketAddress(HOST, PORT), CONNECT_TIMEOUT_MS)
            socket.soTimeout = CONNECT_TIMEOUT_MS
            socket.getOutputStream().apply {
                write(HANDSHAKE_OUT.toByteArray(Charsets.US_ASCII))
                flush()
            }
            val expected = HANDSHAKE_IN.toByteArray(Charsets.US_ASCII)
            val got = ByteArray(expected.size)
            var read = 0
            val input = socket.getInputStream()
            while (read < got.size) {
                val n = input.read(got, read, got.size - read)
                if (n < 0) throw IOException("peer closed during handshake")
                read += n
            }
            if (!got.contentEquals(expected)) throw IOException("unexpected handshake reply")
            socket.soTimeout = 0
            synchronized(writeLock) {
                writer = BufferedWriter(OutputStreamWriter(socket.getOutputStream(), Charsets.UTF_8))
            }
            return socket
        } catch (e: Exception) {
            try { socket.close() } catch (_: IOException) {}
            throw e
        }
    }

    /** 阻塞读命令行。soTimeout=0 时 readLine 只在 close/interrupt 时返回或抛出。 */
    private fun readLoop(socket: Socket) {
        val reader = BufferedReader(InputStreamReader(socket.getInputStream(), Charsets.UTF_8))
        while (running) {
            val line = try { reader.readLine() } catch (e: Exception) {
                if (running) throw IOException("read failed: ${e.message}") else break
            } ?: break
            if (line.isBlank()) continue
            dispatch(line)
        }
    }

    private fun dispatch(line: String) {
        val msg = try { JSONObject(line) } catch (e: Exception) {
            log("unparsable line ignored: ${e.message}")
            return
        }
        val hasId = msg.has("id")
        val id = msg.optInt("id", -1)
        val ok = try { onCommand(msg) } catch (e: Exception) {
            log("command '${msg.optString("cmd")}' failed: ${e.message}")
            false
        }
        if (hasId && id >= 0) send(JSONObject().put("v", 1).put("ack", id).put("ok", ok))
    }

    private fun sendHello() {
        val hello = JSONObject()
            .put("v", 1)
            .put("hello", JSONObject()
                .put("proto", 1)
                .put("lens", lensProvider())
                .put("state", stateProvider()))
        send(hello)
    }

    private fun log(msg: String) {
        Log.i(TAG, msg)
        onLog(msg)
    }
}
