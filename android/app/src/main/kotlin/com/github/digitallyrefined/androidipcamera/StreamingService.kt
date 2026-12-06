package com.github.digitallyrefined.androidipcamera

import android.Manifest
import android.app.Notification
import android.app.NotificationChannel
import android.app.NotificationManager
import android.app.PendingIntent
import android.content.BroadcastReceiver
import android.content.Context
import android.content.Intent
import android.content.IntentFilter
import android.content.pm.PackageManager
import android.content.pm.ServiceInfo
import android.graphics.BitmapFactory
import android.graphics.ImageFormat
import android.view.Surface
import android.hardware.Camera
import android.hardware.camera2.CameraCharacteristics
import android.hardware.camera2.CameraManager
import android.media.AudioDeviceCallback
import android.media.AudioDeviceInfo
import android.media.AudioManager
import android.media.ImageReader
import android.os.Binder
import android.os.Build
import android.os.Handler
import android.os.HandlerThread
import android.os.IBinder
import android.os.Looper
import android.util.Log
import android.util.Size
import android.widget.Toast
import androidx.camera.core.Preview
import androidx.core.app.NotificationCompat
import androidx.core.content.ContextCompat
import androidx.lifecycle.LifecycleService
import androidx.lifecycle.lifecycleScope
import androidx.preference.PreferenceManager
import com.github.digitallyrefined.androidipcamera.helpers.*
import kotlinx.coroutines.Dispatchers
import kotlinx.coroutines.isActive
import kotlinx.coroutines.launch
import kotlinx.coroutines.sync.Mutex
import kotlinx.coroutines.sync.withLock
import java.util.Locale
import java.util.concurrent.CountDownLatch
import java.util.concurrent.TimeUnit

/**
 * Two backends behind CaptureBackend, auto-picked by hardware level (override via api pref):
 *   CameraX (global default) — ImageAnalysis YUV -> encoder + ImageCapture full-res stills.
 *   Camera1 (LEGACY HALs)    — preview -> GL pipe -> surface encoder; 1920×1080.
 * Full-res still from the live camera is concurrent; the other camera is captured by switching and
 * back (single HAL → one camera open at a time). Resolution is user-selectable.
 */
@Suppress("DEPRECATION")
class StreamingService : LifecycleService() {

    private val binder = LocalBinder()
    /** PhoneLink 合并流：单连接同时送视频 JPEG + 麦克风 PCM。 */
    @Volatile private var mergedStreamSender: MergedStreamSender? = null
    /** PhoneLink 控制通道（第三条持久 TCP 54348）：命令下行 + 事件/能力上行，与媒体连接并行存活。 */
    @Volatile private var controlChannel: ControlChannel? = null
    /** PhoneLink 喇叭播放器（第 4 条通道 54349）：PC 声音外放，与媒体连接并行存活。 */
    @Volatile private var speakerPlayer: SpeakerPlayer? = null
    /** 回声治理：CallMode（MODE_IN_COMMUNICATION+通信路由钉内置扬声器，算法参考 Owlmic）。
     *  麦/喇共存场景给系统 AEC 最佳参考路径；残留由手机端
     *  EchoSuppressor 兜底（EchoSupport.kt）。耳机插拔经 AudioDeviceCallback 即时重估。 */
    private var callMode: CallMode? = null
    private var audioDeviceCallback: AudioDeviceCallback? = null
    /** 健康周期上报协程（30s）与热状态监听（推送式）。 */
    @Volatile private var healthTickerJob: kotlinx.coroutines.Job? = null
    private var thermalRegistered = false
    private var thermalListener: android.os.PowerManager.OnThermalStatusChangedListener? = null
    @Volatile private var lastThermalStatus = 0
    private val mainHandler = Handler(Looper.getMainLooper())

    // Streaming encoders (initialized when server is created)
    private var mjpegStreamingEncoder: MjpegStreamingEncoder? = null
    private val encoders: List<StreamingEncoder>
        get() = listOfNotNull(mjpegStreamingEncoder)

    @Volatile private var glPipe: CameraGlPipe? = null          // Camera1 屏显预览 GL 管线
    /** Camera1 屏显预览目标（MainActivity TextureView 的 Surface+像素尺寸）。 */
    @Volatile var camera1ScreenSurface: Surface? = null
        private set
    @Volatile var camera1ScreenW = 0
        private set
    @Volatile var camera1ScreenH = 0
        private set
    @Volatile private var backend: CaptureBackend? = null   // CameraXCapture (default) or Camera1Capture (legacy)
    @Volatile private var captureRunning = false
    /**
     * True while the camera is open *only* to keep the torch lit. The camera is otherwise opened on
     * demand, so without this the torch would die the moment the last viewer left — and a blanket
     * "don't release while the torch is on" guard would leak a camera session that nothing closes.
     */
    @Volatile private var cameraHeldForTorch = false
    /** True while the torch is lit through [setDeviceTorch] (CameraManager.setTorchMode) rather
     *  than the streaming camera's own session. Tracked so it can be released on shutdown — unlike
     *  session-bound torch, a setTorchMode torch survives process death. */
    @Volatile private var deviceTorchOn = false

    @Volatile private var frontFacing = false             // false = back camera (read across threads)
    @Volatile private var selectedCameraId: String? = null

    private var currentSurfaceProvider: Preview.SurfaceProvider? = null

    private val cameraMutex = Mutex()
    /** 主线程（预览/去抖）与控制读线程（sync/cam.param→applyCameraHardware）并发读写，须 @Volatile。 */
    @Volatile private var pendingStartJob: kotlinx.coroutines.Job? = null
    private val pendingStartLock = Any()   // 控制读线程与主线程并发 cancel+launch 的原子性
    private var torchVerifyJob: kotlinx.coroutines.Job? = null

    var onClientConnected: (() -> Unit)? = null
    var onClientDisconnected: (() -> Unit)? = null
    var onLog: ((String) -> Unit)? = null

    private val notificationChannelReceiver = object : BroadcastReceiver() {
        override fun onReceive(context: Context?, intent: Intent?) {
            if (Build.VERSION.SDK_INT >= Build.VERSION_CODES.P &&
                intent?.action == NotificationManager.ACTION_NOTIFICATION_CHANNEL_BLOCK_STATE_CHANGED) {
                val channelId = intent.getStringExtra(NotificationManager.EXTRA_NOTIFICATION_CHANNEL_ID)
                if (channelId == CHANNEL_ID) {
                    val channel = getSystemService(NotificationManager::class.java).getNotificationChannel(CHANNEL_ID)
                    if (channel != null && channel.importance == NotificationManager.IMPORTANCE_NONE) handleStopService()
                }
            }
        }
    }

    companion object {
        private const val TAG = "StreamingService"
        private const val NOTIFICATION_ID = 1
        private const val NOTIF_ALERT_ID = 2
        const val CHANNEL_ID = "streaming_service_channel"
        /** heads-up 提醒通道（PC 发起动作的手机端提示）。 */
        private const val CHANNEL_ALERT_ID = "phonelink_alerts"
        private const val PREF_CAMERA_ID = "camera_id"
        /** 手电开关持久化键（"on"/"off"）。 */
        private const val PREF_CAMERA_TORCH = "camera_torch"
        /** 方向默认角度（长按旋转卡/PC rotate.default）：每次相机启动/换镜头回到此角度（量化值）。 */
        private const val PREF_ROTATE_DEFAULT = "rotate_default_angle"
        /** CameraX grace period for its first analysis frame; if none arrives the session never
         *  configured and the service falls back to the Camera1 backend. */
        private const val CAMERAX_FRAME_GRACE_MS = 8_000L
        const val ACTION_STOP_SERVICE = "com.github.digitallyrefined.androidipcamera.STOP_SERVICE"
        const val ACTION_RESTART_NOTIFICATION = "com.github.digitallyrefined.androidipcamera.RESTART_NOTIFICATION"
        const val ACTION_START_SERVER = "com.github.digitallyrefined.androidipcamera.START_SERVER"
        /** 副屏手动手关（调试/无 PC 命令路径时的入口；screen.start/stop 命令同路径）。 */
        const val ACTION_START_DISPLAY = "com.github.digitallyrefined.androidipcamera.START_DISPLAY"
        const val ACTION_STOP_DISPLAY = "com.github.digitallyrefined.androidipcamera.STOP_DISPLAY"
    }

    inner class LocalBinder : Binder() { fun getService(): StreamingService = this@StreamingService }

    override fun onBind(intent: Intent): IBinder { super.onBind(intent); return binder }

    override fun onStartCommand(intent: Intent?, flags: Int, startId: Int): Int {
        when (intent?.action) {
            ACTION_STOP_SERVICE -> { handleStopService(); return START_NOT_STICKY }
            ACTION_RESTART_NOTIFICATION -> startForegroundService()
            ACTION_START_DISPLAY -> startScreen()
            ACTION_STOP_DISPLAY -> stopScreen()
            // Cold start with no activity bound (e.g. system restart of the sticky service): the activity normally
            // calls startStreamingServer() after binding, so start it here instead.
            ACTION_START_SERVER -> startStreamingServer()
        }
        // A null intent means the system re-created this START_STICKY service after killing the
        // process. Nothing starts the server in that path — no activity binds, and onCreate() only
        // posts the notification — so the service comes back looking healthy (foreground
        // notification, camera available) with nothing listening on the port. startStreamingServer()
        // early-returns when the socket is already open, so this is safe to reach on any path.
        if (intent == null) startStreamingServer()
        return super.onStartCommand(intent, flags, startId)
    }

    private fun handleStopService() {
        // 副屏 Activity 不接收 CLOSE_APP 广播——不显式关会把用户留在死流黑屏上
        DisplayActivity.finishIfShowing()
        sendBroadcast(Intent("com.github.digitallyrefined.androidipcamera.CLOSE_APP").setPackage(packageName))
        stopForeground(true); stopSelf()
    }

    override fun onCreate() {
        super.onCreate()
        startForegroundService()
        // 进程启动=所有服务关闭——清除手电自恢复位，并熄灭
        // 可能残留的系统手电（setTorchMode 是系统级状态，进程死亡不会自动熄灭）。
        try {
            PreferenceManager.getDefaultSharedPreferences(this)
                .edit().putString(PREF_CAMERA_TORCH, "off").apply()
            val cm = getSystemService(Context.CAMERA_SERVICE) as android.hardware.camera2.CameraManager
            for (id in cm.cameraIdList) {
                val c = cm.getCameraCharacteristics(id)
                if (c.get(android.hardware.camera2.CameraCharacteristics.FLASH_INFO_AVAILABLE) == true) {
                    try { cm.setTorchMode(id, false) } catch (_: Exception) {}
                }
            }
        } catch (e: Exception) { Log.w(TAG, "startup torch cleanup: ${e.message}") }
        val prefs = PreferenceManager.getDefaultSharedPreferences(this)
        val savedCameraId = prefs.getString(PREF_CAMERA_ID, null)
        if (savedCameraId != null) {
            // resolveCamera maps "1:3" → the openable camera ID (e.g. "3") and correct facing
            val resolved = resolveCamera(savedCameraId)
            if (resolved != null) {
                frontFacing = resolved.first
                selectedCameraId = resolved.second
            } else {
                frontFacing = cameraIdMatchesFacing(savedCameraId, true) == true
                selectedCameraId = savedCameraId.takeIf { cameraIdMatchesFacing(it, frontFacing) == true }
            }
        } else {
            frontFacing = false
            selectedCameraId = null
        }
        if (Build.VERSION.SDK_INT >= Build.VERSION_CODES.P) {
            registerReceiver(notificationChannelReceiver,
                IntentFilter(NotificationManager.ACTION_NOTIFICATION_CHANNEL_BLOCK_STATE_CHANGED))
        } else if (Build.VERSION.SDK_INT >= Build.VERSION_CODES.O) {
            startNotificationChannelCheckFallback()
        }
    }

    /** 系统内存压力双向更新（压力棘轮防固化：OOM 只升不降会让 jpeg 质量永久降档）。 */
    override fun onTrimMemory(level: Int) {
        super.onTrimMemory(level)
        DeviceMemoryHelper.onTrimMemory(level)
    }

    private fun startNotificationChannelCheckFallback() {
        lifecycleScope.launch(Dispatchers.Main) {
            while (isActive) {
                val channel = getSystemService(NotificationManager::class.java).getNotificationChannel(CHANNEL_ID)
                if (channel != null && channel.importance == NotificationManager.IMPORTANCE_NONE) { handleStopService(); break }
                kotlinx.coroutines.delay(5000)
            }
        }
    }

    override fun onDestroy() {
        super.onDestroy()
        if (Build.VERSION.SDK_INT >= Build.VERSION_CODES.P)
            try { unregisterReceiver(notificationChannelReceiver) } catch (_: Exception) {}
        // The service is going away, so the torch has nothing left to keep the camera open for;
        // clearing this first stops the guard in stopCameraLocked() from leaking the session.
        // onDestroy 直调（主线程销毁期，lifecycleScope 即将取消，异步版不会执行）。
        // 副屏 Activity 与伴生接线随服务退出解除（静态引用指向本实例，不清=泄漏已销毁的 service）
        DisplayActivity.invalidateSession()
        DisplayActivity.finishIfShowing()
        DisplayActivity.onClosed = null
        cameraHeldForTorch = false
        stopCameraLocked()
        releaseCallMode()
        stopMergedStream()
        stopControlChannel()
        stopSpeakerPlayer()
        healthTickerJob?.cancel()
        healthTickerJob = null
        // 热状态监听注销（service 重建时避免监听器累积持有旧实例）
        if (thermalRegistered && Build.VERSION.SDK_INT >= Build.VERSION_CODES.Q) {
            try {
                thermalListener?.let { listener ->
                    (getSystemService(Context.POWER_SERVICE) as android.os.PowerManager)
                        .removeThermalStatusListener(listener)
                }
            } catch (_: Exception) {}
            thermalListener = null
            thermalRegistered = false
        }
        // A setTorchMode torch outlives the process — release it explicitly or the LED burns
        // forever after the service is stopped.
        if (deviceTorchOn) setDeviceTorch(false)
        // 总线线程随服务实例退出（否则服务 stop→start 循环每轮泄漏一条常驻 looper 线程）
        cameraBusThread?.quitSafely()
        cameraBusThread = null
    }

    private fun startForegroundService() {
        if (Build.VERSION.SDK_INT >= Build.VERSION_CODES.O) {
            getSystemService(NotificationManager::class.java)
                .createNotificationChannel(NotificationChannel(CHANNEL_ID, getString(R.string.notif_channel_name), NotificationManager.IMPORTANCE_LOW))
        }
        val contentPI = PendingIntent.getActivity(this, 0,
            Intent(this, com.github.digitallyrefined.androidipcamera.activities.MainActivity::class.java), PendingIntent.FLAG_IMMUTABLE)
        val stopPI = PendingIntent.getService(this, 1,
            Intent(this, StreamingService::class.java).setAction(ACTION_STOP_SERVICE), PendingIntent.FLAG_IMMUTABLE)
        val restartPI = PendingIntent.getService(this, 2,
            Intent(this, StreamingService::class.java).setAction(ACTION_RESTART_NOTIFICATION), PendingIntent.FLAG_IMMUTABLE)
        val notification: Notification = NotificationCompat.Builder(this, CHANNEL_ID)
            .setContentTitle(getString(R.string.notif_title_streaming))
            .setContentText(getString(R.string.notif_text_running))
            .setSmallIcon(R.drawable.ic_notification)
            .setLargeIcon(BitmapFactory.decodeResource(resources, R.mipmap.ic_launcher))
            .setContentIntent(contentPI)
            .addAction(R.drawable.ic_notification, getString(R.string.cd_exit_app), stopPI)
            .setDeleteIntent(restartPI)
            .setOngoing(true)
            .build()
        // FGS 类型按麦克风授权自适应（targetSdk 34 行为）：
        // Android 14 对 while-in-use 类型做运行时权限校验——UI 把 RECORD_AUDIO 当可选权限
        // （拒绝只弹 toast 继续运行），无麦克风权限却声明 CAMERA|MICROPHONE 时
        // startForeground 即抛 SecurityException。无麦克风权限→只声明 CAMERA。
        if (Build.VERSION.SDK_INT >= Build.VERSION_CODES.Q) {
            val micGranted = ContextCompat.checkSelfPermission(this, Manifest.permission.RECORD_AUDIO) == PackageManager.PERMISSION_GRANTED
            var types = ServiceInfo.FOREGROUND_SERVICE_TYPE_CAMERA
            if (micGranted) types = types or ServiceInfo.FOREGROUND_SERVICE_TYPE_MICROPHONE
            try {
                startForeground(NOTIFICATION_ID, notification, types)
            } catch (e: Exception) {
                Log.w(TAG, "startForeground(typed) failed (${e.message}) — retry camera-only")
                try {
                    startForeground(NOTIFICATION_ID, notification, ServiceInfo.FOREGROUND_SERVICE_TYPE_CAMERA)
                } catch (e2: Exception) {
                    // 末级回退同样受 Android 14 类型校验（两参重载=按 manifest 类型逐个校验）：
                    // CAMERA 权限被撤销时全部失败——stopSelf 优雅退出，防 START_STICKY 崩溃循环
                    Log.e(TAG, "startForeground all variants failed (${e2.message}) — stopping service")
                    stopSelf()
                }
            }
        } else startForeground(NOTIFICATION_ID, notification)
    }

    /** heads-up 横幅（用户关通知则静默失败，Toast 由调用方补）。 */
    private fun showHeadsUp(text: String) {
        try {
            val nm = getSystemService(NotificationManager::class.java)
            if (Build.VERSION.SDK_INT >= Build.VERSION_CODES.O) {
                nm.createNotificationChannel(NotificationChannel(CHANNEL_ALERT_ID,
                    getString(R.string.notif_channel_alerts), NotificationManager.IMPORTANCE_HIGH))
            }
            val n = NotificationCompat.Builder(this, CHANNEL_ALERT_ID)
                .setContentTitle("PhoneLink")
                .setContentText(text)
                .setSmallIcon(R.drawable.ic_notification)
                .setPriority(NotificationCompat.PRIORITY_HIGH)
                .setAutoCancel(true)
                .build()
            nm.notify(NOTIF_ALERT_ID, n)
        } catch (e: Exception) { Log.w(TAG, "heads-up: ${e.message}") }
    }

    /** Toast 主线程安全弹出（Service 无 runOnUiThread）。 */
    private fun showToast(text: String) {
        mainHandler.post {
            try { Toast.makeText(this, text, Toast.LENGTH_LONG).show() } catch (_: Exception) {}
        }
    }

    // MainActivity attaches PreviewView here; camera restarts when a surface is set while streaming.
    fun setPreviewSurface(surfaceProvider: Preview.SurfaceProvider?) {
        currentSurfaceProvider = surfaceProvider
        // camera off = 不为屏显预览单独保活硬件（彻底关硬件语义）
        val shouldRun = streamVideoOn &&
            (encoders.any { it.hasClients() } || currentSurfaceProvider != null)
        if (shouldRun) {
            debouncedStartCamera()
        } else {
            launchMain {
                cameraMutex.withLock { stopCameraLocked() }
                bridgeTorchAcrossIdle()
            }
        }
    }
    fun hasActiveClients() = encoders.any { it.hasClients() }
    /** Camera1 后端是否在跑（MainActivity 据此切换 GL 直渲 TextureView）。 */
    val isCamera1Active: Boolean
        get() = backend is Camera1Capture && captureRunning
    fun switchCamera() {
        selectCamera(!frontFacing, null)
        PreferenceManager.getDefaultSharedPreferences(this).edit()
            .putString(PREF_CAMERA_ID, camId())
            .apply()
        if (captureRunning) debouncedStartCamera(force = true)
    }

    // ---------------- server lifecycle (TLS cert + on-demand camera) ----------------

    fun startStreamingServer() {
        try {
            initServer()
        } catch (e: Exception) { Log.e(TAG, "start server: ${e.message}") }
    }

    private fun initServer() {
        if (mjpegStreamingEncoder == null) {
            // 严格 adb 有线；MJPEG 编码器只服务 PhoneLink 合并流。
            mjpegStreamingEncoder = MjpegStreamingEncoder(this) { Log.i(TAG, "MJPEG: $it"); onLog?.invoke(it) }
        }
        startMergedStreamIfEnabled()
        startControlChannel()
        startSpeakerPlayer()
        initCallMode()
        startHealthReporting()
    }

    // ---------------- 回声治理编排（EchoSupport.kt CallMode 生命周期） ----------------

    /** 建 CallMode 并注册耳机插拔监听（Owlmic MediaMsg.OutputChanged 的等价物）：插耳机
     *  退出通信模式（耳机无声学回环，不需要）、拔耳机重进——均不重启任何流。 */
    private fun initCallMode() {
        if (callMode != null) return
        callMode = CallMode(this)
        val cb = object : AudioDeviceCallback() {
            override fun onAudioDevicesAdded(addedDevices: Array<out AudioDeviceInfo>) = updateCallMode()
            override fun onAudioDevicesRemoved(removedDevices: Array<out AudioDeviceInfo>) = updateCallMode()
        }
        (getSystemService(Context.AUDIO_SERVICE) as AudioManager).registerAudioDeviceCallback(cb, mainHandler)
        audioDeviceCallback = cb
        updateCallMode()
    }

    /** 按当前有效状态重估通信模式：麦克风回声消除∧喇叭同开∧无耳机 → MODE_IN_COMMUNICATION。 */
    private fun updateCallMode() {
        val s = mergedStreamSender
        val micIsolated = s != null && s.echoCancel && streamMicOn && !s.audioPaused
        callMode?.update(micIsolated, streamSpeakerOn)
    }

    private fun releaseCallMode() {
        audioDeviceCallback?.let { cb ->
            try {
                (getSystemService(Context.AUDIO_SERVICE) as AudioManager).unregisterAudioDeviceCallback(cb)
            } catch (_: Exception) {}
        }
        audioDeviceCallback = null
        callMode?.release()
        callMode = null
    }

    // ---------------- 喇叭通道（54349）与健康上报 ----------------

    private fun startSpeakerPlayer() {
        if (speakerPlayer != null) return
        val player = SpeakerPlayer { msg -> Log.i(TAG, "Speaker: $msg"); onLog?.invoke(msg) }
        // 播放门=PC 期望镜像（streamSpeakerOn 启动默认关，由 sync 收敛）
        player.playbackEnabled = streamSpeakerOn
        speakerPlayer = player
        player.start()
    }

    private fun stopSpeakerPlayer() {
        speakerPlayer?.stop()
        speakerPlayer = null
    }

    /** 电量快照（health/state 事件共享）。tempC=电池温度 °C 整数（-1=不可得）：
     *  PC 温度 chip 的真值源——thermal 枚举只表达"是否过热"，不表达具体温度。 */
    private fun batteryJson(): org.json.JSONObject {
        val bm = getSystemService(Context.BATTERY_SERVICE) as android.os.BatteryManager
        val level = bm.getIntProperty(android.os.BatteryManager.BATTERY_PROPERTY_CAPACITY)
        // 与 MainActivity.batterySnapshot 同源：ACTION_BATTERY_CHANGED 粘性广播的 EXTRA_TEMPERATURE（0.1°C）
        val intent = try { registerReceiver(null, android.content.IntentFilter(Intent.ACTION_BATTERY_CHANGED)) } catch (_: Exception) { null }
        val tenths = intent?.getIntExtra(android.os.BatteryManager.EXTRA_TEMPERATURE, Int.MIN_VALUE) ?: Int.MIN_VALUE
        val tempC = if (tenths in 1..900) tenths / 10 else -1
        return org.json.JSONObject()
            .put("level", if (level in 0..100) level else -1)
            .put("charging", bm.isCharging)
            .put("tempC", tempC)
    }

    /** 热状态：A10+（API29）有真值；更低版本无该 API，恒 0（NONE）。 */
    private fun thermalStatus(): Int =
        if (Build.VERSION.SDK_INT >= Build.VERSION_CODES.Q) {
            try {
                (getSystemService(Context.POWER_SERVICE) as android.os.PowerManager).currentThermalStatus
            } catch (_: Exception) { 0 }
        } else 0

    /** 30s 周期健康上报 + 热状态推送注册（变化即发）。 */
    private fun startHealthReporting() {
        if (Build.VERSION.SDK_INT >= Build.VERSION_CODES.Q && !thermalRegistered) {
            try {
                val pm = getSystemService(Context.POWER_SERVICE) as android.os.PowerManager
                lastThermalStatus = pm.currentThermalStatus
                val listener = android.os.PowerManager.OnThermalStatusChangedListener { status ->
                    Log.i(TAG, "thermal: $lastThermalStatus → $status")
                    lastThermalStatus = status
                    if (controlChannel?.isConnected() == true) sendHealth()
                }
                pm.addThermalStatusListener(ContextCompat.getMainExecutor(this), listener)
                thermalRegistered = true
                thermalListener = listener
            } catch (e: Exception) { Log.w(TAG, "thermal listener: ${e.message}") }
        }
        if (healthTickerJob != null) return
        healthTickerJob = lifecycleScope.launch(Dispatchers.IO) {
            while (isActive) {
                kotlinx.coroutines.delay(30_000)
                try {
                    if (controlChannel?.isConnected() == true) {
                        // 电量距上次"已上报"值累计 ≥5% 或热状态变化才发（防事件风暴）。基线只在
                        // 真上报时前移：每 tick 无条件刷新会把 1%/30s 的渐变放电永远归零，
                        // 从满电放到空也不触发一次
                        val b = batteryJson()
                        val t = thermalStatus()
                        val level = b.optInt("level", -1)
                        val changed = (level >= 0 && kotlin.math.abs(level - lastBatteryReported) >= 5) || t != lastThermalStatus
                        lastThermalStatus = t
                        if (changed) {
                            if (level >= 0) lastBatteryReported = level
                            sendHealth()
                        }
                    }
                } catch (e: Exception) { Log.w(TAG, "health tick: ${e.message}") }
            }
        }
    }

    @Volatile private var lastBatteryReported = -1

    private fun sendHealth() {
        controlChannel?.send(org.json.JSONObject()
            .put("v", 1)
            .put("event", "health")
            .put("battery", batteryJson())
            .put("thermal", thermalStatus()))
    }

    // ---------------- PhoneLink 控制通道 ----------------

    /** 生效状态（进程启动一律关闭；PC 在线时由 PC 期望状态收敛，
    *  手机端主动改动即改这里并上行 user 事件）。 */
    @Volatile private var streamVideoOn = false
    @Volatile private var streamMicOn = false
    /** 喇叭期望（PC 主有、双向同步；卡片点击=开关请求，user 事件回写 PC 收敛）。
    *  进程启动默认关（用户规则：重启后所有服务关闭），由 PC sync 收敛。 */
    @Volatile var streamSpeakerOn = false
    /** 副屏会话进行中（DisplayActivity 存活且 54350 通道已建）。 */
    @Volatile var screenExtendOn = false
        private set

    /** 手机端状态变化回调（原生 UI 刷新按钮态；后台线程回调，UI 侧自行切线程）。 */
    var onStreamStateChanged: (() -> Unit)? = null

    /** 断线期最后一条 user 事件缓存（全量快照，新事件覆盖旧值；重连后补发）。 */
    @Volatile private var pendingUserEvent: org.json.JSONObject? = null

    /** 控制通道与媒体连接并行存活：手机 App 服务活着，命令就可达（摄像头停了也能再开）。 */
    private fun startControlChannel() {
        if (controlChannel != null) return
        val channel = ControlChannel(
            lensProvider = { lensCapabilitiesJson() },
            stateProvider = { currentStateJson() },
            onCommand = { msg -> handleControlMessage(msg) },
            onLog = { msg -> Log.i(TAG, "Control: $msg"); onLog?.invoke(msg) },
            onConnected = { resendPendingUserEvent() }
        )
        controlChannel = channel
        channel.start()
    }

    private fun stopControlChannel() {
        controlChannel?.stop()
        controlChannel = null
    }

    /** hello 能力上报：镜头列表（id/facing/label/hasFlash）。PC 依赖它识别镜头朝向/闪光灯
     *  能力（前置禁闪光灯、换镜头标签）；缩放等细节能力 PC 走 params.get 探针。
     *  id=CameraManager 逻辑 id，与本服务 camId() 同源。 */
    private fun lensCapabilitiesJson(): org.json.JSONArray = try {
        val cm = getSystemService(Context.CAMERA_SERVICE) as android.hardware.camera2.CameraManager
        org.json.JSONArray().apply {
            for (id in cm.cameraIdList) {
                val c = cm.getCameraCharacteristics(id)
                val facing = when (c.get(android.hardware.camera2.CameraCharacteristics.LENS_FACING)) {
                    android.hardware.camera2.CameraMetadata.LENS_FACING_FRONT -> "front"
                    android.hardware.camera2.CameraMetadata.LENS_FACING_BACK -> "back"
                    else -> "external"
                }
                val hasFlash = c.get(android.hardware.camera2.CameraCharacteristics.FLASH_INFO_AVAILABLE) == true
                val label = (when (facing) {
                    "front" -> "前置"; "back" -> "后置"; else -> "外接"
                }) + " 镜头 " + id
                put(org.json.JSONObject()
                    .put("id", id)
                    .put("facing", facing)
                    .put("label", label)
                    .put("flash", hasFlash))
            }
        }
    } catch (e: Exception) {
        Log.w(TAG, "lens caps: " + e.message)
        org.json.JSONArray()
    }

    /** 控制通道命令分发（对齐 PC 端 LinkCore 期望状态模型；PC 会全量 sync 收敛状态）。 */
    private fun handleControlMessage(msg: org.json.JSONObject): Boolean = try {
        when (msg.optString("cmd")) {
            "sync" -> {
                // 缺省 false（fail-closed）：与"进程启动一律关闭"自洽；旧 PC 不带字段不会
                // 意外点亮硬件。字段缺失/错型只导致该项维持现状，由 PC 下一轮 sync 收敛。
                streamVideoOn = msg.optBoolean("camera", false)
                streamMicOn = msg.optBoolean("mic", false)
                streamSpeakerOn = msg.optBoolean("speaker", false)
                val torch = msg.optBoolean("torch", false)
                val lens = msg.optString("lens", "")
                val rotate = msg.optInt("rotate", -1)
                mergedStreamSender?.let { s ->
                    if (streamVideoOn) s.resumeVideo() else s.pauseVideo()
                    if (streamMicOn) s.resumeAudio() else s.pauseAudio()
                }
                applyCameraHardware()
                applySpeakerDesired()
                val torchState = PreferenceManager.getDefaultSharedPreferences(this)
                    .getString(PREF_CAMERA_TORCH, "off") == "on"
                if (torch != torchState) handleRemoteControl("torch", if (torch) "on" else "off", originUser = false)
                if (lens.isNotBlank() && !lensMatchesCurrent(lens)) handleRemoteControl("camera", lens, originUser = false)
                // sync 应用旋转（90° 量化、按镜头持久化；与当前相同则跳过防无谓重启）
                if (rotate >= 0 && rotate % 90 == 0 && rotate != currentRotation()) {
                    handleRemoteControl("rotate", rotate.toString(), originUser = false)
                }
                sendStateEvent()
                true
            }
            "camera.set" -> {
                streamVideoOn = msg.optBoolean("on", true)
                // 与 sync / userSetCamera 一致：摘/挂 MJPEG sink，否则暂停后重开不出帧
                mergedStreamSender?.let { if (streamVideoOn) it.resumeVideo() else it.pauseVideo() }
                applyCameraHardware()
                sendStateEvent()
                true
            }
            "mic.set" -> {
                streamMicOn = msg.optBoolean("on", true)
                // mic off = 彻底停采（pauseAudio 的 audioLoop 暂停分支释放 AudioRecord，隐私灯灭）
                mergedStreamSender?.let { if (streamMicOn) it.resumeAudio() else it.pauseAudio() }
                updateCallMode()
                sendStateEvent()
                true
            }
            "torch.set" -> {
                // PC 下发：originUser=false 只发 state（handleRemoteControl 内部上报）
                handleRemoteControl("torch", if (msg.optBoolean("on", false)) "on" else "off", originUser = false)
                true
            }
            "rotate.default" -> {
                // PC 长按旋转卡：把手机端当前角度存为默认（反馈=toast；startCamera 启动时回填）
                val angle = quantizedRotation(readRotatePref())
                PreferenceManager.getDefaultSharedPreferences(this).edit()
                    .putInt(PREF_ROTATE_DEFAULT, angle).apply()
                Log.i(TAG, "rotate default = $angle (by PC)")
                showToast(getString(R.string.toast_rotate_default, angle))
                sendStateEvent()
                true
            }
            "toast.show" -> {
                // 两级提示：即时 Toast + 高优先级横幅（用户关通知则横幅静默失败）
                val text = msg.optString("text", "").take(500)
                if (text.isNotBlank()) { showToast(text); showHeadsUp(text); true } else false
            }
            "record.set" -> {
                // record.set/recording 已废弃：手机端零参与。
                // 旧 PC 发到此分支 → ControlChannel 统一回执 ack ok:false，旧 PC 按失败路径放弃。
                Log.w(TAG, "Control: record.set is deprecated since 0.21.0 (ignored)")
                false
            }
            "cam.param" -> {
                // 相机专业控制下行（透传现成 handleRemoteControl；键白名单）。
                // fps 变更需相机重启才生效（MjpegStreamingEncoder 只持久化）。
                val key = msg.optString("key", "")
                val value = msg.optString("value", "")
                if (key in setOf("zoom", "exposure", "focus_distance", "resolution", "fps", "aec") && value.isNotBlank()) {
                    if (key == "aec") {
                        // 手机端回声消除有效值（PC 计算 设置∧喇叭∧麦克风 下发）
                        val on = value == "1" || value == "true"
                        PreferenceManager.getDefaultSharedPreferences(this)
                            .edit().putBoolean("audio_echo_cancel", on).apply()
                        mergedStreamSender?.applyEchoCancel(on)
                        updateCallMode()   // 通信模式跟随回声消除有效值进出
                    } else {
                        handleRemoteControl(key, value, originUser = false)
                        if (key == "fps") debouncedStartCamera()
                    }
                    sendStateEvent()
                    true
                } else false
            }
            "params.get" -> {
                // 参数当前值快照（PC 滑条初值回填；按镜头 pref，缺失回默认）
                val prefs = PreferenceManager.getDefaultSharedPreferences(this)
                val id = camId()
                val phys = id.substringAfter(':', id)
                fun prefStr(vararg keys: String): String? {
                    for (k in keys) if (prefs.contains(k)) return prefs.getString(k, null)
                    return null
                }
                val params = org.json.JSONObject()
                    .put("zoom", prefStr("zoom_$id", "zoom_$phys") ?: "1.0")
                    .put("exposure", prefStr("exposure_$id", "exposure_$phys") ?: "0")
                    .put("focus_distance", prefStr("focus_$id", "focus_$phys") ?: "-1")
                    .put("resolution", prefs.getString("camera_resolution", "low") ?: "low")
                    .put("fps", prefs.getString("stream_fps", "30") ?: "30")
                    .put("rotate", currentRotation())
                controlChannel?.send(org.json.JSONObject()
                    .put("v", 1)
                    .put("event", "params")
                    .put("params", params))
                true
            }
            "screen.start" -> {
                startScreen()
                sendStateEvent()
                true
            }
            "screen.stop" -> {
                stopScreen()
                sendStateEvent()
                true
            }
            else -> {
                Log.w(TAG, "Control: unknown cmd '${msg.optString("cmd")}'")
                false
            }
        }
    } catch (e: Exception) {
        Log.e(TAG, "Control: command dispatch failed", e)
        false
    }

    /** 期望镜头是否就是当前镜头（容忍 "back"↔裸物理 id、"1:3"↔"3" 等表示差）。 */
    private fun lensMatchesCurrent(lens: String): Boolean {
        val current = camId()
        return when (lens.lowercase()) {
            "front" -> frontFacing
            "back" -> !frontFacing
            else -> lens == current ||
                current.startsWith("$lens:") ||
                current.substringAfter(':', current) == lens.substringAfter(':', lens)
        }
    }

    /** 手机端实际状态上行（PC 的 UI/看门狗据此显示）。torch/lens/rotate/录制/健康读当前真实值。 */
    private fun sendStateEvent() {
        val prefs = PreferenceManager.getDefaultSharedPreferences(this)
        val torch = prefs.getString(PREF_CAMERA_TORCH, "off") == "on"
        val event = org.json.JSONObject()
            .put("v", 1)
            .put("event", "state")
            .put("camera", streamVideoOn && captureRunning)
            .put("mic", streamMicOn)
            .put("torch", torch)
            .put("lens", camId())
            .put("rotate", currentRotation())
            .put("battery", batteryJson())
            .put("thermal", thermalStatus())
            .put("speaker", isSpeakerOn())
            .put("screen", screenExtendOn)
        controlChannel?.send(event)
        onStreamStateChanged?.invoke()
    }

    // ---------------- 手机端主动控制（原生 UI / 网页后台 → PC 同步） ----------------

    /** 手机端主动开关摄像头：期望落地=彻底关硬件（与 camera.set 同路径），
     *  改动后上行 user 事件，PC 端据此同步期望状态。 */
    fun userSetCamera(on: Boolean) {
        streamVideoOn = on
        mergedStreamSender?.let { if (on) it.resumeVideo() else it.pauseVideo() }
        applyCameraHardware()
        Log.i(TAG, "user: camera ${if (on) "on" else "off"}")
        notifyStreamState(userInitiated = true)
    }

    /** 手机端主动开关麦克风：彻底停采（AudioRecord 释放、隐私灯灭）。
     *  麦/喇共存：回声由手机端治理栈兜底
     *  （EchoSupport CallMode+EchoSuppressor）。 */
    fun userSetMic(on: Boolean) {
        streamMicOn = on
        mergedStreamSender?.let { if (on) it.resumeAudio() else it.pauseAudio() }
        Log.i(TAG, "user: mic ${if (on) "on" else "off"}")
        updateCallMode()
        notifyStreamState(userInitiated = true)
    }

    /** 手机端闪光灯开关（走 handleRemoteControl：含 setTorchMode 独立手电与 cameraHeldForTorch 保护）。 */
    fun userToggleTorch() {
        val next = !isTorchOn()
        handleRemoteControl("torch", if (next) "on" else "off")
    }

    /** 喇叭开关：=PC 期望的请求（user 事件回写，PC SetDesiredSpeaker 收敛）；
     *  本地播放门只是 PC 期望的镜像执行。
     *  麦/喇共存——updateCallMode 在 applySpeakerDesired 内重估。 */
    fun userSetSpeaker(on: Boolean) {
        streamSpeakerOn = on
        applySpeakerDesired()
        Log.i(TAG, "user: speaker ${if (on) "on" else "off"}")
        notifyStreamState(userInitiated = true)
    }

    fun isSpeakerOn(): Boolean = streamSpeakerOn

    /** 控制通道是否已接入（PC 在线）。等待 pill 的真值源：推流与否（相机 sink）是另一件事——
     *  仅开麦克风/喇叭时相机链无 sink，但控制通道照常接入、功能一切正常。 */
    fun isControlConnected(): Boolean = controlChannel?.isConnected() == true

    /** 副屏模式开关：本地先落地（start/stop），user 事件回写 PC 期望收敛。 */
    fun userSetScreen(on: Boolean) {
        if (on) startScreen() else stopScreen()
        Log.i(TAG, "user: screen ${if (on) "on" else "off"}")
        notifyStreamState(userInitiated = true)
    }

    /** 控制手机请求：user 事件上行，PC 侧拉起 scrcpy。 */
    fun userRequestScrcpy() {
        try {
            controlChannel?.send(org.json.JSONObject()
                .put("v", 1)
                .put("event", "user")
                .put("scrcpy", true))
            Log.i(TAG, "user: scrcpy requested")
        } catch (e: Exception) { Log.w(TAG, "scrcpy request: ${e.message}") }
    }

    /** 主屏状态件读数：镜头朝向、实测帧率。 */
    fun isFrontLens(): Boolean = frontFacing
    fun streamFps(): Int = mergedStreamSender?.measuredFps ?: 0

    // ---------------- 副屏（screen.start/stop 命令与手动动作共用路径） ----------------

    /** 拉起副屏 Activity。Android 10+ 后台启动 Activity 受限：需"显示在其他应用上层"
    *  权限（用户一次性授权）。ColorOS 在息屏时会静默拦截（不抛异常）→ 延迟 600ms 验证
    *  是否真的拉起，失败则归位状态并弹授权指引。 */
    private fun startScreen() {
        if (screenExtendOn && DisplayActivity.isShowing) return   // 双入口去重（手机卡/PC 命令）
        val intent = Intent(this, DisplayActivity::class.java)
            .addFlags(Intent.FLAG_ACTIVITY_NEW_TASK)
        DisplayActivity.onClosed = {
            // 用户返回键/系统回收关闭副屏：状态归位并上行 user 事件（PC 据此更新 ScreenOn
            // 期望——缺上行会让 PC 副屏卡恒"开"并对已停监听的 54350 死循环重拨）
            screenExtendOn = false
            notifyStreamState(userInitiated = true)
        }
        try {
            startActivity(intent)
            screenExtendOn = true
        } catch (e: Exception) {
            Log.w(TAG, "screen.start blocked: ${e.message}")
            showToast(getString(R.string.prompt_screen_overlay))
            screenExtendOn = false
            notifyStreamState(userInitiated = true)   // 拉起失败同样上行，PC 期望同步归位
        }
        lifecycleScope.launch(Dispatchers.Main) {
            kotlinx.coroutines.delay(600)
            if (screenExtendOn && !DisplayActivity.isShowing) {
                // 静默拦截（息屏/权限缺失）：归位 + 授权指引 + 上行（PC 期望同步归位）
                screenExtendOn = false
                Log.w(TAG, "screen.start silently blocked (overlay/foreground gate)")
                showToast(getString(R.string.prompt_screen_overlay))
                notifyStreamState(userInitiated = true)
            }
        }
        onStreamStateChanged?.invoke()
    }

    private fun stopScreen() {
        // 先失效会话：dying 实例的 onDestroy 不再清理接线/回发 onClosed（关闭意图已由
        // 调用方落地，回发是冗余 echo；快速 stop→start 时也不会拆掉新会话的台）
        DisplayActivity.invalidateSession()
        DisplayActivity.finishIfShowing()
        screenExtendOn = false
        onStreamStateChanged?.invoke()
    }

    /** 手机端切换镜头（前后摄轮换）。switchCamera 本身不发事件，这里补上：
    * 否则原生按钮换镜头 PC 永远不知道，下一轮 sync 会把镜头切回去。 */
    fun userSwitchLens() {
        switchCamera()
        notifyStreamState(userInitiated = true)
    }

    /** 手机端旋转镜头：循环 0°→90°→180°→270°。走 handleRemoteControl("rotate") 现成路径
    *  （按镜头持久化 + GL 管线/MJPEG 即时生效；该分支内含 notifyStreamState 上报）。
    *  点按为临时调整：下次相机启动/换镜头回到默认角度（长按保存）。 */
    fun userRotate() {
        val next = (quantizedRotation(readRotatePref()) + 90) % 360
        handleRemoteControl("rotate", next.toString())
    }

    /** 长按旋转卡：把当前量化角度存为默认角度（PC rotate.default 同路径的 user 入口）。
     *  默认角在每次相机启动/换镜头时回填（startCamera 播种）；点按旋转仍即时生效。 */
    fun userSetDefaultRotate() {
        val angle = quantizedRotation(readRotatePref())
        PreferenceManager.getDefaultSharedPreferences(this).edit()
            .putInt(PREF_ROTATE_DEFAULT, angle).apply()
        Log.i(TAG, "user: rotate default = $angle")
        showToast(getString(R.string.toast_rotate_default, angle))
        notifyStreamState(userInitiated = true)
    }

    fun isStreamCameraOn(): Boolean = streamVideoOn
    fun isStreamMicOn(): Boolean = streamMicOn
    fun isTorchOn(): Boolean = PreferenceManager.getDefaultSharedPreferences(this)
        .getString(PREF_CAMERA_TORCH, "off") == "on"
    fun currentLensId(): String = camId()

    /** 当前旋转角（90° 量化值，与 GL 管线/H264 实际生效的一致）。 */
    fun currentRotation(): Int = quantizedRotation(readRotatePref())

    /** CameraX 帧校正量（"转多少度图才正"）：PreviewView 据此自动摆正预览、编码器
     *  故意忽略（PC=原始帧+rotate）——手机预览与 PC 同向需视图变换抵消它。Camera1=0。 */
    fun cameraFrameRotation(): Int = (backend as? CameraXCapture)?.frameRotationDegrees ?: 0

    /** hello/state/user 事件共用的当前生效状态快照（camera=期望∧实际，与 state 同语义）。 */
    private fun currentStateJson(): org.json.JSONObject = org.json.JSONObject()
        .put("camera", streamVideoOn && captureRunning)
        .put("mic", streamMicOn)
        .put("torch", isTorchOn())
        .put("lens", currentLensId())
        .put("rotate", currentRotation())
        .put("battery", batteryJson())
        .put("thermal", thermalStatus())
        .put("speaker", isSpeakerOn())
        .put("screen", screenExtendOn)

    /**
     * 状态广播：state 事件总是发（PC 仅显示，不动期望状态——镜头切换的相机重启空窗
     * 由此上报，不会污染期望）；user 事件仅手机端主动改动时发（PC 据此更新期望状态
     * 并持久化）。控制通道命令（PC 下发）走 userInitiated=false，避免回声。
     */
    private fun notifyStreamState(userInitiated: Boolean) {
        sendStateEvent()   // 内部已触发 onStreamStateChanged
        if (userInitiated) {
            val user = org.json.JSONObject()
                .put("v", 1)
                .put("event", "user")
                .put("camera", streamVideoOn)
                .put("mic", streamMicOn)
                .put("speaker", streamSpeakerOn)
                .put("screen", screenExtendOn)
                .put("torch", isTorchOn())
                .put("lens", currentLensId())
                .put("rotate", currentRotation())
                .put("battery", batteryJson())
                .put("thermal", thermalStatus())
            // 断线期不丢 user（防 adb reverse 隧道换线吞事件）：缓存最后一条，
            // 重连 onConnected 后补发；在线时直接发并作废陈旧缓存。
            if (controlChannel?.isConnected() == true) {
                pendingUserEvent = null
                controlChannel?.send(user)
            } else {
                pendingUserEvent = user
                Log.i(TAG, "Control: offline, user event cached for resend")
            }
        }
    }

    /** 控制通道重连（hello 已发）后补发断线期缓存的最后一条 user 事件。 */
    private fun resendPendingUserEvent() {
        val cached = pendingUserEvent ?: return
        pendingUserEvent = null
        Log.i(TAG, "Control: resending user event cached while offline")
        controlChannel?.send(cached)
    }

    /** PhoneLink 合并流（单连接视频+音频）。连接/断开回调驱动摄像头按需启停。 */
    private fun startMergedStreamIfEnabled() {
        val prefs = PreferenceManager.getDefaultSharedPreferences(this)
        val enabled = prefs.getBoolean(MergedStreamSender.PREF_ENABLED, true)
        Log.i(TAG, "Probe: merged stream pref enabled=$enabled")
        if (!enabled) return
        if (mergedStreamSender != null) return
        val sender = MergedStreamSender(
            this,
            mjpegStreamingEncoder,
            onConnected = { handleClientConnected() },
            onDisconnected = { handleClientDisconnected() },
            onLog = { msg -> Log.i(TAG, "MergedStream: $msg"); onLog?.invoke(msg) }
        )
        mergedStreamSender = sender
        // 回声消除：默认开（防回环常开，PC 无设置项）；旧配置若显式存过 false 仍尊重
        sender.echoCancel = prefs.getBoolean("audio_echo_cancel", true)
        // 发送器默认 video/audio 均"未暂停"；进程启动一律全关，须在 start() 前对齐，
        // 否则 audioLoop 立刻起 AudioRecord（隐私灯亮而界面显示麦克风关）
        if (!streamVideoOn) sender.pauseVideo()
        if (!streamMicOn) sender.pauseAudio()
        sender.start()
    }

    private fun stopMergedStream() {
        mergedStreamSender?.stop()
        mergedStreamSender = null
    }

    /** A stream client connected: make sure the camera runs in a configuration that serves it. */
    private fun handleClientConnected() {
        launchMain {
            Log.i(TAG, "Probe: stream client connected")
            onClientConnected?.invoke()
            if (captureRunning) {
                debouncedStartCamera()
            } else {
                startCameraIfNeeded()
            }
        }
    }

    private fun handleClientDisconnected() {
        launchMain {
            Log.i(TAG, "Probe: stream client disconnected")
            onClientDisconnected?.invoke()
            if (!hasActiveClients()) {
                // Reload/idle: keep the LED lit across the session gap before the
                // shed-restart tears the streaming camera down.
                bridgeTorchAcrossIdle()
                if (currentSurfaceProvider == null) {
                    // Last client gone and no on-screen preview: nothing consumes frames
                    // — release the camera instead of
                    // keeping a client-less session burning the privacy LED. Reconnect
                    // restarts on demand via handleClientConnected.
                    synchronized(pendingStartLock) {
                        pendingStartJob?.cancel()
                        pendingStartJob = lifecycleScope.launch(Dispatchers.Main) {
                            kotlinx.coroutines.delay(300)
                            if (!captureRunning) return@launch   // camera stopped meanwhile
                            if (encoders.any { it.hasClients() } || currentSurfaceProvider != null) return@launch
                            if (cameraHeldForTorch) return@launch   // 手电自持会话例外
                            cameraMutex.withLock { stopCameraLocked() }
                        }
                    }
                } else if (glPipe != null) {
                    // 预览在位且最后一个观看者刚离开：shed 掉 GL 管线，回到纯预览配置
                    // （走一次防抖重启）。纯预览态（无管线可 shed）不重启，
                    // 否则合并流每 3s 重试拨号都会引发相机重启循环。
                    debouncedStartCamera()
                }
            } else if (captureRunning) {
                debouncedStartCamera()
            }
        }
    }

    private fun launchMain(block: suspend () -> Unit) { lifecycleScope.launch(Dispatchers.Main) { block() } }

    // ---------------- camera ----------------

    private fun allPermissionsGranted() =
        ContextCompat.checkSelfPermission(baseContext, Manifest.permission.CAMERA) == PackageManager.PERMISSION_GRANTED

    private fun camId(): String = selectedCameraId ?: if (frontFacing) "front" else "back"

    private data class CameraToken(val logicalId: String, val physicalId: String?)

    private fun parseCameraToken(cameraId: String): CameraToken {
        val logicalId = cameraId.substringBefore(':')
        val physicalId = cameraId.substringAfter(':', "").takeIf { it.isNotBlank() }
        return CameraToken(logicalId, physicalId)
    }

    private fun cameraIdMatchesFacing(cameraId: String, front: Boolean): Boolean? = try {
        val cm = getSystemService(Context.CAMERA_SERVICE) as CameraManager
        val token = parseCameraToken(cameraId)

        // If the logical ID is not in the camera list, it might be a physical ID
        // Try to find which logical camera it belongs to
        val actualLogicalId = if (cm.cameraIdList.contains(token.logicalId)) {
            token.logicalId
        } else {
            // Search for the logical camera that has this physical ID
            cm.cameraIdList.firstOrNull { logicalId ->
                try {
                    if (Build.VERSION.SDK_INT >= Build.VERSION_CODES.P) {
                        cm.getCameraCharacteristics(logicalId).physicalCameraIds.contains(token.logicalId)
                    } else false
                } catch (_: Throwable) { false }
            } ?: token.logicalId
        }

        if (!cm.cameraIdList.contains(actualLogicalId)) {
            null
        } else {
            val want = if (front) CameraCharacteristics.LENS_FACING_FRONT else CameraCharacteristics.LENS_FACING_BACK
            val ch = cm.getCameraCharacteristics(actualLogicalId)
            val actualPhysicalId = if (token.physicalId != null) {
                token.physicalId
            } else if (actualLogicalId != token.logicalId) {
                // The original value was a physical ID, use it as the physical ID
                token.logicalId
            } else {
                null
            }
            // On older devices, physical IDs might be valid camera IDs themselves
            val hasPhysicalCameraIds = Build.VERSION.SDK_INT >= Build.VERSION_CODES.P &&
                ch.physicalCameraIds.contains(actualPhysicalId)
            val physicalMatches = actualPhysicalId == null ||
                hasPhysicalCameraIds ||
                cm.cameraIdList.contains(actualPhysicalId)
            physicalMatches && ch.get(CameraCharacteristics.LENS_FACING) == want
        }
    } catch (_: Throwable) {
        null
    }

    private fun firstCameraIdForFacing(front: Boolean): String? = try {
        val cm = getSystemService(Context.CAMERA_SERVICE) as CameraManager
        val want = if (front) CameraCharacteristics.LENS_FACING_FRONT else CameraCharacteristics.LENS_FACING_BACK
        cm.cameraIdList.firstOrNull { cm.getCameraCharacteristics(it).get(CameraCharacteristics.LENS_FACING) == want }
    } catch (_: Exception) {
        null
    }

    private fun selectCamera(front: Boolean, cameraId: String?) {
        frontFacing = front
        selectedCameraId = cameraId
            ?.takeIf { cameraIdMatchesFacing(it, front) == true }
            ?: selectedCameraId?.takeIf { cameraIdMatchesFacing(it, front) == true }
            ?: firstCameraIdForFacing(front)
    }

    private fun camera1IndexForFacing(front: Boolean): Int {
        val want = if (front) Camera.CameraInfo.CAMERA_FACING_FRONT else Camera.CameraInfo.CAMERA_FACING_BACK
        val info = Camera.CameraInfo()
        for (i in 0 until Camera.getNumberOfCameras()) { Camera.getCameraInfo(i, info); if (info.facing == want) return i }
        return 0
    }

    private fun camera1IndexForSelectedOrFacing(front: Boolean): Int {
        val selected = selectedCameraId?.toIntOrNull()
        return if (selected != null && selected in 0 until Camera.getNumberOfCameras()) {
            selected
        } else {
            camera1IndexForFacing(front)
        }
    }

    /** Is the current camera a LEGACY Camera2 HAL? (CameraX caps low there → use Camera1 for 1080p.) */
    private fun isLegacy(): Boolean = try {
        val cm = getSystemService(Context.CAMERA_SERVICE) as CameraManager
        val want = if (frontFacing) CameraCharacteristics.LENS_FACING_FRONT else CameraCharacteristics.LENS_FACING_BACK
        val id = selectedCameraId
            ?.let { parseCameraToken(it).logicalId }
            ?.takeIf { it in cm.cameraIdList }
            ?: cm.cameraIdList.firstOrNull { cameraId ->
                try {
                    cm.getCameraCharacteristics(cameraId).get(CameraCharacteristics.LENS_FACING) == want
                } catch (_: Exception) {
                    false
                }
            }
            ?: cm.cameraIdList.first()
        cm.getCameraCharacteristics(id).get(CameraCharacteristics.INFO_SUPPORTED_HARDWARE_LEVEL) ==
            CameraCharacteristics.INFO_SUPPORTED_HARDWARE_LEVEL_LEGACY
    } catch (e: Exception) {
        Log.w(TAG, "isLegacy check failed, defaulting to false (camerax)", e)
        false
    }

    private fun chooseApi(): String =
        when (val pref = PreferenceManager.getDefaultSharedPreferences(this).getString("capture_api", "auto") ?: "auto") {
            "camerax", "camera1" -> pref
            else -> if (isLegacy()) "camera1" else "camerax"
        }

    /** Desired stream size from the resolution pref; "auto" → 1080p target (the device gives its best ≤ that). */
    private fun desiredSize(): Size {
        val caps = H264HardwareEncoder.caps()
        val prefs = PreferenceManager.getDefaultSharedPreferences(this)
        val streamRes = prefs.getString("stream_res", "auto") ?: "auto"
        if (streamRes == "auto") {
            val quality = prefs.getString("camera_resolution", "low") ?: "low"
            val target = when (quality) {
                "high" -> Size(1280, 720)
                "medium" -> Size(960, 720)
                "low" -> Size(800, 600)
                else -> Size(800, 600)
            }
            return Size(minOf(target.width, caps.maxW), minOf(target.height, caps.maxH))
        }
        val m = Regex("(\\d+)x(\\d+)").find(streamRes)
        val w = m?.groupValues?.get(1)?.toIntOrNull() ?: 1920
        val h = m?.groupValues?.get(2)?.toIntOrNull() ?: 1080
        return Size(minOf(w, caps.maxW), minOf(h, caps.maxH))
    }

    private suspend fun startCameraIfNeeded() { if (!captureRunning) startCamera() }

    /** 摄像头期望落地=彻底关硬件。off → stopCamera（后端/GL 管线/编码器全释放，
     *  屏显预览一并停，隐私灯灭）；on → 按需重启。手电自持会话（cameraHeldForTorch）例外：
     *  闪光灯是明确的硬件使用意图，stopCamera 自身会跳过。 */
    private fun applyCameraHardware() {
        if (streamVideoOn) {
            if (cameraHeldForTorch || captureRunning) return
            debouncedStartCamera()
        } else {
            // 先释放再桥接：setDeviceTorch 在相机占用闪光灯期间会 CAMERA_IN_USE 失败，
            // "释放前桥接"接不住 LED 而 pref 仍 on。释放后相机已全关（预览也只是黑
            // Surface），设备通道桥接无条件可行——bridgeTorchAcrossIdle 的"预览在位即
            // 跳过"守卫只适用于相机继续运行的断连路径，此处直调设备通道
            launchMain {
                cameraMutex.withLock { stopCameraLocked() }
                if (PreferenceManager.getDefaultSharedPreferences(this)
                        .getString(PREF_CAMERA_TORCH, "off") == "on") {
                    setDeviceTorch(true)
                }
            }
        }
    }

    /** 喇叭期望落地=播放门镜像 PC 期望（非本地授权；卡片点击经 user 事件回写 PC）。 */
    private fun applySpeakerDesired() {
        speakerPlayer?.playbackEnabled = streamSpeakerOn
        updateCallMode()
        Log.i(TAG, "speaker desired=$streamSpeakerOn")
    }

    /**
     * Debounced camera restart. Coalesces rapid [startCamera] calls (e.g. when a settings
     * change fires both a resolution and a camera-restart broadcast) into a single restart
     * after [delayMs]. Immediate restarts (force=true) bypass the debounce.
     */
    private fun debouncedStartCamera(force: Boolean = false, delayMs: Long = 300) {
        // 控制读线程与主线程都会到这里：cancel+launch 必须原子（裸并发会孤儿化一个
        // 已启动的 job，它稍后仍会跑一次 startCamera=重启风暴）
        if (force) {
            synchronized(pendingStartLock) {
                pendingStartJob?.cancel()
                pendingStartJob = lifecycleScope.launch(Dispatchers.Main) { startCamera(force = true) }
            }
            return
        }
        synchronized(pendingStartLock) {
            pendingStartJob?.cancel()
            pendingStartJob = lifecycleScope.launch(Dispatchers.Main) {
                kotlinx.coroutines.delay(delayMs)
                startCamera()
            }
        }
    }

    private suspend fun startCamera(force: Boolean = false) = cameraMutex.withLock {
        Log.i(TAG, "startCamera() called. force=$force, selectedCameraId=$selectedCameraId, frontFacing=$frontFacing, currentSurfaceProvider=$currentSurfaceProvider, captureRunning=$captureRunning")
        if (!allPermissionsGranted()) {
            Log.w(TAG, "startCamera bypassed: permissions not granted")
            return@withLock
        }
        val hasClients = encoders.any { it.hasClients() }
        if (!force && !hasClients && currentSurfaceProvider == null) {
            Log.i(TAG, "startCamera bypassed: no force, no clients, and preview surface is null")
            return@withLock
        }
        // camera off = 硬件必须保持关闭（彻底关硬件语义）；手电自持例外（torch 是
        // 明确的硬件使用意图，cameraHeldForTorch 会话由 torch 处理器自行管理）。
        if (!streamVideoOn && !cameraHeldForTorch) {
            Log.i(TAG, "startCamera bypassed: camera desired off (full hardware release)")
            return@withLock
        }
        // An explicit restart must always be able to tear down the current session — even one the
        // torch is holding open. Otherwise the flag permanently neuters stopCamera(), the old
        // backend leaks (its HAL device stays claimed), and on single-HAL devices every later
        // camera open fails until process death. Restore the hold after a successful start.
        val resumeTorchHold = cameraHeldForTorch
        cameraHeldForTorch = false
        stopCameraLocked()   // 已持 cameraMutex（本函数 withLock 内），直调内部版
        try {
            val want = desiredSize()
            val prefs = PreferenceManager.getDefaultSharedPreferences(this)
            // If no camera id has been resolved yet (fresh process / the UI never sent a camera
            // control), pin the facing-default to a real Camera2 id. Otherwise `camId()` falls back
            // to "back"/"front" and every per-camera pref (rotate/zoom/exposure/...) is written and
            // read under a placeholder key, while `/info.json` lensSettings looks them up by the real
            // camera id — so on page refresh those values appear reset to defaults.
            if (selectedCameraId == null) {
                firstCameraIdForFacing(frontFacing)?.let { resolved ->
                    selectedCameraId = resolved
                    prefs.edit().putString(PREF_CAMERA_ID, camId()).apply()
                }
            }
            // 方向默认角度（长按旋转卡/PC rotate.default）：启动/换镜头回填默认角——点按
            // 旋转为临时调整。必须在后端构建前写入：Camera1 的 GL 管线构建时读一次旋转
            // pref，构建后补写=预览与流方向分叉到下次重启
            val defAngle = prefs.getInt(PREF_ROTATE_DEFAULT, Int.MIN_VALUE)
            if (defAngle != Int.MIN_VALUE) {
                val cur = camId()
                val curPhys = cur.substringAfter(':', cur)
                prefs.edit().putInt("camera_rotate_$cur", defAngle).apply()
                if (curPhys.isNotBlank() && curPhys != cur) prefs.edit().putInt("camera_rotate_$curPhys", defAngle).apply()
            }
            val camxUnusable = prefs.getBoolean("camera2_unusable", false)
            // The on-phone preview is only wired to CameraX, so the idle/preview-only state is
            // ALWAYS CameraX — its Preview use case renders even on devices whose Camera2 session
            // never configures ImageAnalysis/ImageCapture. The backend choice only matters when
            // frames are actually needed (clients / snapshot in flight): then honor the
            // API preference and the known-bad-Camera2 flag, which route to the Camera1 backend.
            val needsFrames = encoders.any { it.hasClients() }
            val useCamera1 = needsFrames && (chooseApi() == "camera1" || camxUnusable)
            if (useCamera1) {
                if (camxUnusable) {
                    Log.i(TAG, "Camera2 known unusable on this device and frames are needed — using Camera1 backend")
                }
                startCamera1Backend(want)
            } else {
                startCameraXBackend(want)
                // CameraX can bind without the session ever configuring (e.g. "Unable to configure
                // camera ... TimeoutException") — no analysis frames ever arrive. Detect that and fall
                // back to the Camera1 backend so streaming and snapshots keep working on such devices.
                if (needsFrames && !waitForCameraXFrame()) {
                    Log.w(TAG, "CameraX bound but no frames within ${CAMERAX_FRAME_GRACE_MS}ms — Camera2 session config failed on this device; falling back to Camera1")
                    stopCameraLocked()
                    // Remember the device is Camera2-broken (not the API preference) so the CameraX
                    // on-phone preview can come back once frames are no longer needed, while future
                    // frame-needing starts go straight to Camera1 without another 8s wait.
                    prefs.edit().putBoolean("camera2_unusable", true).apply()
                    startCamera1Backend(want)
                }
            }
            // Persist the active camera id so encoders and helpers can read per-camera prefs
            try {
                prefs.edit().putString(PREF_CAMERA_ID, camId()).apply()
            } catch (_: Exception) {}

            captureRunning = true
            cameraBackgroundRetryIssued = false   // 开成功了：下一轮失格可再自救一次
            encoders.forEach { it.start() }
            // Still no viewers? The camera is open purely to keep the torch lit.
            if (resumeTorchHold && !hasActiveClients() && currentSurfaceProvider == null) {
                cameraHeldForTorch = true
            }
            // enableTorch can silently lose the race with a settling HAL; confirm it stuck.
            scheduleVerifyTorchRestored()
            // Apply stored camera-level controls (exposure/zoom/focus) to the backend.
            // CameraX binding is asynchronous; retry in a background coroutine until ready.
            lifecycleScope.launch(Dispatchers.IO) {
                var attempts = 0
                while (attempts < 40) {
                    val b = backend
                    if (b == null) break
                    try {
                        if (b.ready) {
                            launchMain { try { applyStored(b) } catch (_: Exception) {} }
                            break
                        }
                    } catch (_: Exception) {}
                    attempts++
                    try { kotlinx.coroutines.delay(200) } catch (_: Exception) { break }
                }
            }
        } catch (e: Exception) {
            Log.e(TAG, "startCamera failed", e)
            stopCameraLocked()
            // start 失败时手电自持标志无人回收会永久屏蔽 applyCameraHardware 的 on 路径：
            // captureRunning=false 说明会话没建起来，回滚 hold 让下一次开灯/开相机可重试。
            if (!captureRunning) cameraHeldForTorch = false
            // Android 11+ while-in-use 限制：非前台起的服务（START_STICKY 被 ColorOS 等杀后
            // 系统后台重启、或后台被拉起）开摄像头会被拒——权限是"已授予"但相机 open 抛
            // SecurityException。自救一次：把主界面拉回前台恢复前台资格，稍后强制重试；
            // 单发防循环（重试成功才复位标志）。拉起依赖后台启动 Activity 豁免——本应用
            // 副屏功能已需要"显示在其他应用上层"授权（SAW），天然持有该豁免。
            if (Build.VERSION.SDK_INT >= Build.VERSION_CODES.R && !cameraBackgroundRetryIssued) {
                cameraBackgroundRetryIssued = true
                Log.w(TAG, "camera open denied (while-in-use?) — bringing app to foreground and retrying once")
                launchMain {
                    showHeadsUp(getString(R.string.toast_camera_background_retry))
                    try {
                        startActivity(android.content.Intent(
                            this@StreamingService,
                            com.github.digitallyrefined.androidipcamera.activities.MainActivity::class.java
                        ).addFlags(
                            android.content.Intent.FLAG_ACTIVITY_NEW_TASK or
                                android.content.Intent.FLAG_ACTIVITY_SINGLE_TOP
                        ))
                    } catch (bie: Exception) { Log.w(TAG, "bring-to-front failed: ${bie.message}") }
                    kotlinx.coroutines.delay(1500)
                    debouncedStartCamera(force = true, delayMs = 0)
                }
            }
        }
    }

    /** while-in-use 后台自救已发出（成功开相机后复位，保证每轮失败最多自救一次）。 */
    private var cameraBackgroundRetryIssued = false

    /** True once the CameraX backend has delivered an analysis frame (i.e. the session configured —
     *  some HALs bind without ever configuring, which produces no frames at all). */
    private suspend fun waitForCameraXFrame(): Boolean {
        val b = backend
        if (b !is CameraXCapture) return true
        var waited = 0L
        while (!b.hasProducedFrame && waited < CAMERAX_FRAME_GRACE_MS) {
            kotlinx.coroutines.delay(100)
            waited += 100
        }
        return b.hasProducedFrame
    }

    /** Camera1 事件总线线程：Camera.open 在哪个 looper 线程调用，全部相机回调（预览/AF/拍照）
     *  就投递到哪个 looper。总线线程隔离使主线程重活（副屏启动/解码器初始化等）
     *  卡顿不影响推流帧交付。线程随服务存续，不退出。 */
    private var cameraBusThread: HandlerThread? = null
    private fun cameraBusHandler(): Handler {
        val t = cameraBusThread ?: HandlerThread("Camera1Bus").apply { start() }
            .also { cameraBusThread = it }
        return Handler(t.looper)
    }

    private fun startCamera1Backend(want: Size) {
        // 相机构建/open 必须发生在总线线程上（looper 归属由此决定）；主线程经闩锁同步等待。
        val done = CountDownLatch(1)
        val failure = arrayOfNulls<Exception>(1)
        cameraBusHandler().post {
            try {
                startCamera1BackendOnBus(want)
            } catch (e: Exception) {
                failure[0] = e
            }
            done.countDown()
        }
        if (!done.await(8, TimeUnit.SECONDS)) {
            throw RuntimeException("camera bus start timeout")
        }
        failure[0]?.let { throw it }
    }

    private fun startCamera1BackendOnBus(want: Size) {
        // Camera1：preview callback → MJPEG（PC 主流）。
        // 屏显预览：主管线恒为"丢弃消费"（GL→ImageReader 直排，HAL 稳定出帧，
        // 不随屏幕进出而抖动）；屏幕 Surface 走可换副输出 setSecondaryOutput——挂/摘屏只切
        // 副输出，绝不重启相机（修复可见性翻转↔surface 摘挂↔相机重启的抖动循环=黑屏/卡顿）。
        val cap = Camera1Capture(camera1IndexForSelectedOrFacing(frontFacing), want.width, want.height)
        // 构建即登记（open 已发生在构造器里）：newDrainPipe/挂副输出/cap.start 任一步
        // 抛出时，startCamera 的 catch → stopCameraLocked 都能摸到 backend 释放 HAL
        backend = cap
        val mjpeg = mjpegStreamingEncoder?.takeIf { it.hasClients() }
        if (mjpeg != null) {
            cap.setPreviewFrameCallback { nv21 ->
                mjpeg.processNv21Frame(nv21, cap.chosenW, cap.chosenH)
            }
        }
        val capSize = Size(cap.chosenW, cap.chosenH)
        newDrainPipe(capSize)
        camera1ScreenSurface?.takeIf { it.isValid }?.let {
            val w = if (camera1ScreenW > 0) camera1ScreenW else cap.chosenW
            val h = if (camera1ScreenH > 0) camera1ScreenH else cap.chosenH
            val ok = glPipe?.setSecondaryOutput(it, w, h, 30) ?: false
            Log.i(TAG, "camera1 screen preview secondary attach " + w + "x" + h + ": " + ok)
        }
        cap.start(glPipe!!.surfaceTexture)
        Log.i(TAG, "stream ${camId()} api=camera1 ${cap.chosenW}x${cap.chosenH} screen=${camera1ScreenSurface?.isValid == true}")
    }


    /** 丢弃消费管线：GL 输出由 ImageReader 直排消费（acquire 即 close）。
     *  走 ImageReader 而非 H264 硬编码会话：丢弃编码器与副屏解码等其它 codec 用户争抢硬编码器时
     *  相机 HAL 会整体停摆，且常量编码是纯 CPU 浪费。 */
    private fun newDrainPipe(cameraSize: Size) {
        val fps = (PreferenceManager.getDefaultSharedPreferences(this).getString("stream_fps", "30") ?: "30")
            .toIntOrNull() ?: 30
        val reader = ImageReader.newInstance(
            cameraSize.width, cameraSize.height, ImageFormat.PRIVATE, 3
        )
        val drainThread = HandlerThread("MjpegDrain").apply { start() }
        reader.setOnImageAvailableListener({ r ->
            try { r.acquireLatestImage()?.close() } catch (_: Exception) {}
        }, Handler(drainThread.looper))
        glPipe = CameraGlPipe(reader.surface, cameraSize.width, cameraSize.height, fps.coerceIn(1, 60)).also {
            it.mirror = readMirrorPref()
            it.rotation = quantizedRotation(readRotatePref())
            // contain 呈现的取景基准：相机帧真实尺寸。drawFrame 据此对副输出按旋转后形状
            // 等比居中留黑（屏显预览与 PC 端 contain 一致）；主管线是丢弃消费，尺寸同源无影响
            it.frameWidth = cameraSize.width
            it.frameHeight = cameraSize.height
            it.onStopped = {
                try { reader.close() } catch (_: Exception) {}
                drainThread.quitSafely()
            }
            it.start()
            it.setCameraBufferSize(cameraSize.width, cameraSize.height)
        }
    }

    /** MainActivity 屏显 Surface 进出（TextureView）：只切换 GL 副输出，不重启相机。
     *  w/h=屏幕视图真实像素——GL 副输出按它设视口（传 0 = 视口 0×0 = 全黑，已踩坑）。 */
    fun setCamera1ScreenSurface(surface: Surface?, w: Int = 0, h: Int = 0) {
        if (camera1ScreenSurface === surface && camera1ScreenW == w && camera1ScreenH == h) return
        camera1ScreenSurface = surface
        camera1ScreenW = w
        camera1ScreenH = h
        val gl = glPipe ?: return   // 管线未建（相机未跑）时仅记忆，启动时自动附带
        val target = surface?.takeIf { it.isValid }
        val ok = gl.setSecondaryOutput(target, w, h, 30)
        Log.i(TAG, "camera1 screen preview secondary " +
            (if (target != null) "attach " + w + "x" + h else "detach") + ": " + ok)
        if (target != null && !ok) {
            // 1s 超时未挂上：回滚记忆让 MainActivity 的补挂条件（surface==null）下轮重试，
            // 否则 camera1ScreenSurface 非空挡住补挂=屏显黑到 TextureView 销毁重建
            camera1ScreenSurface = null
        }
    }

    private fun startCameraXBackend(want: Size) {
        // CameraX → ImageAnalysis YUV → MJPEG（合并流）+ 屏显 Preview。
        backend = CameraXCapture(
            this, this, frontFacing, selectedCameraId, want,
            if (currentSurfaceProvider != null) currentSurfaceProvider else null
        ) { img ->
            try {
                val activeEncoders = encoders.filter { it.hasClients() }
                if (activeEncoders.isNotEmpty()) {
                    activeEncoders.forEach { it.processFrame(img) }
                }
            } catch (e: OutOfMemoryError) {
                Log.e(TAG, "ImageAnalysis OOM — dropping frame: ${e.message}")
                DeviceMemoryHelper.updateMemoryPressure(android.content.ComponentCallbacks2.TRIM_MEMORY_RUNNING_CRITICAL)
                try { System.gc() } catch (_: Exception) {}
            } finally {
                img.close()
            }
        }.also { it.start() }
        Log.i(TAG, "stream ${camId()} api=camerax")
    }

    /** stopCamera 收进 cameraMutex + 主线程：与 startCamera 互斥，堵住拆旧建新间隙的并发交错
     *  （否则最坏交错=backend 清空后 startCamera 写 captureRunning=true → "显示在推但零帧"
     *  且 startCameraIfNeeded 被短路不自愈；glPipe 被并发置空 → bus 线程 NPE）。
     *  startCamera 持锁期间内部仍直调 stopCameraLocked()（同线程持锁，不重复加锁）。 */
    private fun releaseCameraAsync() {
        launchMain { cameraMutex.withLock { stopCameraLocked() } }
    }

    private fun stopCameraLocked() {
        // Single choke point for every on-demand release path (last viewer left, preview hidden,
        // stream reconfigured). The torch-off handler clears the flag before calling in, so it is
        // the one caller that can still close a torch-held session.
        if (cameraHeldForTorch) return
        val closeStart = System.currentTimeMillis()
        backend?.stop(); backend = null
        val closeDuration = System.currentTimeMillis() - closeStart
        if (closeDuration > 1000) {
            Log.w(TAG, "Camera close took ${closeDuration}ms — HAL is slow to release resources")
        }
        glPipe?.stop(); glPipe = null
        encoders.forEach { it.stop() }
        captureRunning = false
    }

    private fun readMirrorPref(): Boolean {
        val prefs = PreferenceManager.getDefaultSharedPreferences(this)
        val id = camId()
        val phys = id.substringAfter(':', id)
        return when {
            prefs.contains("mirror_$id") -> prefs.getString("mirror_$id", null)?.toBoolean() ?: false
            prefs.contains("mirror_$phys") -> prefs.getString("mirror_$phys", null)?.toBoolean() ?: false
            else -> false
        }
    }

    /** Per-camera rotate= knob (token then physical id fallback). Consumers apply their own
     *  quantisation: the byte-buffer H264 encoder snaps to 90° (YUV rotate cost) and the GL pipe
     *  only acts on 90° multiples. Returns the raw stored angle. */
    private fun readRotatePref(): Int {
        val prefs = PreferenceManager.getDefaultSharedPreferences(this)
        val id = camId()
        val phys = id.substringAfter(':', id)
        return when {
            prefs.contains("camera_rotate_$id") -> prefs.getInt("camera_rotate_$id", 0)
            prefs.contains("camera_rotate_$phys") -> prefs.getInt("camera_rotate_$phys", 0)
            else -> 0
        }
    }

    /** Quantise a rotation to the nearest 90°, matching the H.264 byte-buffer encoder's snapping
     *  (the raw value is persisted verbatim for the MJPEG pipeline, which rotates arbitrary angles). */
    private fun quantizedRotation(angle: Int): Int {
        val norm = ((angle % 360) + 360) % 360
        return ((norm + 45) / 90 * 90) % 360
    }


    private fun applyStored(b: CaptureBackend) {
        val p = PreferenceManager.getDefaultSharedPreferences(this)
        // The torch is device-level, not per-camera, so it is restored ahead of the early return
        // below — the per-camera settings need a resolved camera id, the torch does not.
        if (p.getString(PREF_CAMERA_TORCH, "off") == "on") {
            b.setTorch(true)
            // The active lens may not own the flash unit (ultra-wide/depth); anchor the torch to
            // the flash-capable rear camera instead so a lens switch never strands the state.
            if (!b.hasFlashUnit) setDeviceTorch(true)
        }
        val id = camId()
        val phys = id.substringAfter(':', id)
        // Prefer token-specific prefs, fallback to physical id prefs
        val exposure = when {
            p.contains("exposure_$id") -> p.getString("exposure_$id", null)
            p.contains("exposure_$phys") -> p.getString("exposure_$phys", null)
            else -> null
        }
        exposure?.toIntOrNull()?.let { b.setExposure(it) }

        val zoom = when {
            p.contains("zoom_$id") -> p.getString("zoom_$id", null)
            p.contains("zoom_$phys") -> p.getString("zoom_$phys", null)
            else -> null
        }
        zoom?.toFloatOrNull()?.let { b.setZoom(it) }

        val focus = when {
            p.contains("focus_$id") -> p.getString("focus_$id", null)
            p.contains("focus_$phys") -> p.getString("focus_$phys", null)
            else -> null
        }
        focus?.toFloatOrNull()?.let { b.setManualFocus(it) }
    }

    /** Rear camera id that owns the flash unit (usually the main lens). Auxiliary rear lenses on
     *  multi-camera phones often report no flash unit, yet physically share this one. */
    private fun flashAnchorCameraId(): String? = try {
        val cm = getSystemService(Context.CAMERA_SERVICE) as CameraManager
        cm.cameraIdList.firstOrNull { id ->
            try {
                val ch = cm.getCameraCharacteristics(id)
                ch.get(CameraCharacteristics.FLASH_INFO_AVAILABLE) == true &&
                    ch.get(CameraCharacteristics.LENS_FACING) != CameraCharacteristics.LENS_FACING_FRONT
            } catch (_: Exception) { false }
        }
    } catch (_: Exception) { null }

    /**
     * Torch through [CameraManager.setTorchMode] — works with NO camera session open, so it keeps
     * the LED lit while a flash-less lens (ultra-wide/depth) is streaming or while the camera
     * restarts between lens switches. Returns false if the platform rejected it.
     */
    private fun setDeviceTorch(on: Boolean): Boolean {
        deviceTorchOn = try {
            val id = flashAnchorCameraId() ?: return false
            (getSystemService(Context.CAMERA_SERVICE) as CameraManager).setTorchMode(id, on)
            on
        } catch (e: Exception) {
            // Releasing the device torch while the camera session owns the flash
            // is expected to fail with CAMERA_IN_USE — not a real error.
            val msg = e.message ?: ""
            if (!( !on && msg.contains("CAMERA_IN_USE"))) {
                Log.w(TAG, "device torch($on): $msg")
            }
            false
        }
        return deviceTorchOn
    }

    /**
     * Going idle (last viewer left, no on-phone preview)? Hand the torch to the device channel
     * BEFORE/AS the streaming session closes: [CameraManager.setTorchMode] needs no camera open,
     * so a page reload or preview-off no longer takes the LED down with the session. The post-start
     * verifier ([scheduleVerifyTorchRestored]) reclaims it for the next stream.
     */
    private fun bridgeTorchAcrossIdle() {
        if (hasActiveClients() || currentSurfaceProvider != null) return
        if (PreferenceManager.getDefaultSharedPreferences(this)
                .getString(PREF_CAMERA_TORCH, "off") != "on") return
        setDeviceTorch(true)
    }

    /**
     * Torch restoration is best-effort at start time — enableTorch can fail while the HAL is still
     * settling after a bind, and opening any camera can strip a device-channel torch. Re-check
     * briefly and re-apply until it sticks, the user toggles it off, or the camera stops again.
     */
    private fun scheduleVerifyTorchRestored() {
        if (PreferenceManager.getDefaultSharedPreferences(this)
                .getString(PREF_CAMERA_TORCH, "off") != "on") {
            if (deviceTorchOn) setDeviceTorch(false)
            return
        }
        torchVerifyJob?.cancel()
        torchVerifyJob = lifecycleScope.launch(Dispatchers.Main) {
            // enableTorch reports failure ASYNC via its future (which flips getTorch() back to
            // false), so the state must survive several consecutive checks before it is trusted.
            var confirmed = 0
            repeat(16) {
                kotlinx.coroutines.delay(250)
                if (!captureRunning) return@launch
                val b = backend
                when (PreferenceManager.getDefaultSharedPreferences(this@StreamingService)
                        .getString(PREF_CAMERA_TORCH, "off")) {
                    "on" -> if (b?.hasFlashUnit == true) {
                        if (b.getTorch()) {
                            confirmed++
                            if (confirmed == 1) {
                                // Session owns the LED now; drop any lingering device-channel
                                // claim so the two mechanisms can't fight over one flash unit.
                                if (deviceTorchOn) setDeviceTorch(false)
                            } else if (confirmed >= 4) {
                                return@launch
                            }
                        } else {
                            confirmed = 0
                            b.setTorch(true)
                        }
                    } else {
                        // Device channel has no queryable state; re-arm through the settle window
                        // in case the framework stripped it while a camera was opening.
                        confirmed++
                        setDeviceTorch(true)
                        if (confirmed >= 8) return@launch
                    }
                    "off" -> {
                        if (deviceTorchOn) setDeviceTorch(false)
                        return@launch
                    }
                    else -> return@launch
                }
            }
        }
    }

    /** camera= argument. Accepts "front"/"back"/"toggle" or a Camera2 id ("0","1",…). */
    private fun resolveCamera(value: String): Pair<Boolean, String?>? = when {
        value.equals("front", true) -> true to firstCameraIdForFacing(true)
        value.equals("back", true) -> false to firstCameraIdForFacing(false)
        value.equals("toggle", true) -> {
            val front = !frontFacing
            front to firstCameraIdForFacing(front)
        }
        else -> try {
            val cm = getSystemService(Context.CAMERA_SERVICE) as CameraManager
            val token = parseCameraToken(value)

            // If the logical ID is not in the camera list, it might be a physical ID
            // Try to find which logical camera it belongs to
            val actualLogicalId = if (cm.cameraIdList.contains(token.logicalId)) {
                token.logicalId
            } else {
                // Search for the logical camera that has this physical ID
                cm.cameraIdList.firstOrNull { logicalId ->
                    try {
                        if (Build.VERSION.SDK_INT >= Build.VERSION_CODES.P) {
                            cm.getCameraCharacteristics(logicalId).physicalCameraIds.contains(token.logicalId)
                        } else false
                    } catch (_: Throwable) { false }
                } ?: token.logicalId
            }

            if (cm.cameraIdList.contains(actualLogicalId)) {
                val ch = cm.getCameraCharacteristics(actualLogicalId)
                val actualPhysicalId = if (token.physicalId != null) {
                    token.physicalId
                } else if (actualLogicalId != token.logicalId) {
                    // The original value was a physical ID, use it as the physical ID
                    token.logicalId
                } else {
                    null
                }

                val hasPhysicalCameraIds = Build.VERSION.SDK_INT >= Build.VERSION_CODES.P &&
                    ch.physicalCameraIds.contains(actualPhysicalId)
                if (actualPhysicalId != null && !hasPhysicalCameraIds) {
                    null
                } else {
                    // On older devices, the physical camera is also a top-level camera ID;
                    // use it directly so CameraX can open it without physical-camera routing.
                    val finalCameraId = if (actualPhysicalId != null && cm.cameraIdList.contains(actualPhysicalId)) {
                        actualPhysicalId
                    } else if (actualPhysicalId != null) {
                        "$actualLogicalId:$actualPhysicalId"
                    } else {
                        actualLogicalId
                    }
                    when (ch.get(CameraCharacteristics.LENS_FACING)) {
                        CameraCharacteristics.LENS_FACING_FRONT -> true to finalCameraId
                        CameraCharacteristics.LENS_FACING_BACK -> false to finalCameraId
                        else -> null
                    }
                }
            } else {
                null
            }
        } catch (_: Throwable) { null }
    }

    // ---------------- controls ----------------

    /** @Synchronized：多控制来源（sync/user/cam.param 并发）按序执行 per-key 分支。
     *  originUser=true（默认）=手机侧用户改动（原生 UI）→ 上行 user 事件；
     *  false=PC 下发命令的执行路径 → 只发 state，不产生 user 回声。 */
    @Synchronized
    private fun handleRemoteControl(key: String, value: String, originUser: Boolean = true) {
        val prefs = PreferenceManager.getDefaultSharedPreferences(this)
        // Use the stored camera preference key when persisting per-camera settings so
        // reads from params.get (which uses the saved `camera_id`) match.
        val storedCameraPref = prefs.getString(PREF_CAMERA_ID, null)
        val id = storedCameraPref ?: camId()
        // physical id fallback (if id is "logical:physical" this extracts physical)
        val physicalId = id.substringAfter(':', id)
        when (key) {
            "torch" -> {
                // "实亮"判定必须综合双机制：后端持闪（有闪光单元镜头）+ 设备通道持闪
                // （无闪光单元镜头经 flash-anchor 亮灯，applyStored/bridgeTorchAcrossIdle）。
                // 单看 backend.getTorch() 会把设备通道亮着的灯误判为灭——关灯命令被下面的
                // 同值 no-op 吞掉、手机卡 toggle 恒反向 = "关不掉闪光"。
                // 不并入 pref：pref=on 而 LED 灭（setTorchMode 可能失败过）时需允许重试点亮。
                val current = (backend?.getTorch() == true) || deviceTorchOn
                val next = when (value.lowercase()) {
                    "on" -> true
                    "off" -> false
                    "toggle" -> !current
                    else -> return
                }
                // 前置镜头无闪光单元——直接拒绝（PC 端闪光灯卡同步置灰）。拒绝也必须回
                // state 快照：PC 的周期探针/看门狗意图辨别建立在"torch.set 一律回全量快照"
                // 上，静默 return 会让"期望开灯+当前前置"场景的收敛比对永久收不到回包。
                if (next && frontFacing) {
                    Log.w(TAG, "torch rejected: front camera has no flash unit")
                    notifyStreamState(userInitiated = originUser)
                    return
                }
                // 同值 no-op（周期探针 torch.set 同值）：只回 state 快照，不写 pref 不碰闪光灯
                // 硬件——相机关状态下系统侧闪光灯链路不需要周期性 setTorchMode 调用。
                // no-op 门按"实际+pref"双源：off 方向若 pref 仍 on（enableTorch 异步失败
                // 已把实际灯拉灭），必须走完整 off 流程清 pref/释放自持会话，
                // 否则 cameraHeldForTorch 会话无限自持且同值命令永远无法收敛
                if (next == current && !(next == false && isTorchOn())) {
                    notifyStreamState(userInitiated = originUser)
                    return
                }
                // Persist before opening the camera: applyStored() reads this pref while the
                // backend is being set up, which is what makes the torch survive the camera
                // restarts that happen every time a stream starts or stops.
                prefs.edit().putString(PREF_CAMERA_TORCH, if (next) "on" else "off").apply()
                launchMain {
                    if (next && !captureRunning) {
                        // Nothing is streaming, so there is no backend to talk to. Open the camera
                        // just for the torch and record that this session is ours to close.
                        cameraHeldForTorch = true
                        startCamera(force = true)
                    }
                    backend?.setTorch(next)
                    // The active lens may not own the flash unit (ultra-wide/depth) — drive the
                    // torch through the flash-capable rear camera instead so it still lights.
                    // On "off" always clear the device channel too: a lens switch can have moved
                    // the torch between mechanisms.
                    if (backend?.hasFlashUnit != true || !next) setDeviceTorch(next)
                    if (!next && cameraHeldForTorch) {
                        cameraHeldForTorch = false
                        // 摄像头期望关时即便主页预览在位也彻底关硬件（预览转黑）——
                        // 否则"主页开灯→关灯"相机会在黑屏后面一直开着
                        if (!hasActiveClients() && (currentSurfaceProvider == null || !streamVideoOn)) {
                            cameraMutex.withLock { stopCameraLocked() }
                        }
                    }
                    notifyStreamState(userInitiated = originUser)
                }
            }
            "exposure" -> {
                val ev = value.toIntOrNull() ?: return
                prefs.edit().putString("exposure_$id", ev.toString()).apply()
                if (physicalId.isNotBlank() && physicalId != id) prefs.edit().putString("exposure_$physicalId", ev.toString()).apply()
                launchMain { backend?.setExposure(ev) }
            }
            "zoom" -> {
                val z = value.toFloatOrNull() ?: return
                val zStr = String.format(Locale.US, "%.1f", z)
                prefs.edit().putString("zoom_$id", zStr).apply()
                if (physicalId.isNotBlank() && physicalId != id) prefs.edit().putString("zoom_$physicalId", zStr).apply()
                launchMain { backend?.setZoom(z) }
            }
            "focus_distance" -> {
                val f = value.toFloatOrNull() ?: return
                if (f < 0f) {
                    prefs.edit().remove("focus_$id").apply()
                    if (physicalId.isNotBlank() && physicalId != id) prefs.edit().remove("focus_$physicalId").apply()
                } else {
                    prefs.edit().putString("focus_$id", f.coerceIn(0f, 1f).toString()).apply()
                    if (physicalId.isNotBlank() && physicalId != id) prefs.edit().putString("focus_$physicalId", f.coerceIn(0f, 1f).toString()).apply()
                }
                launchMain { backend?.setManualFocus(f) }
            }
            "camera" -> {
                val target = resolveCamera(value) ?: return
                selectCamera(target.first, target.second)
                // Persist the canonical camera id (what camId() will return) so per-camera
                // preferences are stored/loaded under the same key format.
                prefs.edit()
                    .putString(PREF_CAMERA_ID, camId())
                    .apply()
                launchMain {
                    if (captureRunning) {
                        debouncedStartCamera(force = true)
                        // 手电不在此直补旧 backend：restart 拆旧建新后 applyStored() 按
                        // PREF_CAMERA_TORCH pref 恢复（keepTorchOn 直调作用在被拆实例上是竞态）
                    }
                    notifyStreamState(userInitiated = originUser)
                }
            }
            "resolution" -> {
                if (value in listOf("low", "medium", "high")) {
                    prefs.edit().putString("camera_resolution", value).apply()
                    debouncedStartCamera()
                } else if (value == "auto" || value == "max" || Regex("\\d+x\\d+").matches(value)) {
                    prefs.edit().putString("stream_res", if (value == "max") "auto" else value).apply()
                    debouncedStartCamera()
                }
            }
            "rotate" -> {
                val angle = value.toIntOrNull() ?: return
                // normalize to 0..359
                val norm = ((angle % 360) + 360) % 360
                // Persist rotate per-camera
                prefs.edit().putInt("camera_rotate_$id", norm).apply()
                if (physicalId.isNotBlank() && physicalId != id) prefs.edit().putInt("camera_rotate_$physicalId", norm).apply()
                // H.264 only supports 90° steps (the raw value is persisted verbatim for the MJPEG
                // pipeline, which rotates arbitrary angles). Apply the quantised value live to the
                // GL pipe so it snaps to the same steps the byte-buffer encoder uses.
                val q = quantizedRotation(norm)
                glPipe?.rotation = q
                // 直接置脏 MJPEG 变换缓存（下一帧生效，零重启零闪断）；prefs 监听器仅作旁路。
                mjpegStreamingEncoder?.invalidateXform("rotate=$norm")
                notifyStreamState(userInitiated = originUser)
            }
        }

        // Delegate to encoders for codec-specific controls
        encoders.forEach { encoder ->
            if (encoder.handleRemoteControl(key, value)) {
                return // Command was handled by an encoder
            }
        }
    }
}
