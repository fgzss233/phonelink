package com.github.digitallyrefined.androidipcamera.activities

import android.Manifest
import android.annotation.SuppressLint
import android.content.BroadcastReceiver
import android.content.ComponentName
import android.content.Context
import android.content.Intent
import android.content.IntentFilter
import android.content.ServiceConnection
import android.content.pm.PackageManager
import android.net.Uri
import android.os.BatteryManager
import android.os.Build
import android.os.Bundle
import android.os.IBinder
import android.util.Log
import android.view.Surface
import android.view.View
import android.view.WindowManager
import android.widget.ImageView
import android.widget.Toast
import androidx.appcompat.app.AppCompatActivity
import androidx.camera.view.PreviewView
import androidx.core.app.ActivityCompat
import androidx.core.content.ContextCompat
import com.github.digitallyrefined.androidipcamera.R
import com.github.digitallyrefined.androidipcamera.StreamingService
import com.github.digitallyrefined.androidipcamera.databinding.ActivityMainBinding

/**
 * 竖排版主屏：顶行状态 pill → 视频舞台（取景/状态 pill/电量温度 chips）
 * → 控制卡（2 列 4 行 8 卡：开关×5+动作×3）。
 * 控件改动路由既有 userSet 系列/notifyStreamState 路径（改动上行 user 事件，PC 端同步）。
 * 横屏（layout-land）复用同一套 ID 与逻辑，旋转重建后从 service 真值回填。
 */
class MainActivity : AppCompatActivity() {
    private lateinit var viewBinding: ActivityMainBinding
    private var streamingService: StreamingService? = null
    private var isBound = false
    // Camera1 GL 预览的 Surface 包装：同一 SurfaceTexture 只建一枚（反复 new 包装=原生句柄泄漏）
    private var camera1Wrapper: Surface? = null
    private var camera1WrapperSt: android.graphics.SurfaceTexture? = null

    private val connection = object : ServiceConnection {
        override fun onServiceConnected(className: ComponentName, service: IBinder) {
            val binder = service as StreamingService.LocalBinder
            streamingService = binder.getService()
            isBound = true

            streamingService?.onLog = { message ->
                Log.i(TAG, "Service: $message")
            }
            // 观看者连/断不经过 sendStateEvent，单独回调驱动整屏刷新（接入计数/链路条/pill 两态）
            streamingService?.onClientConnected = { runOnUiThread { refreshUi() } }
            streamingService?.onClientDisconnected = { runOnUiThread { refreshUi() } }

            // Initialize Server
            streamingService?.startStreamingServer()

            // 状态变化（含 PC 端同步下来的）实时刷新整屏状态件
            streamingService?.onStreamStateChanged = {
                runOnUiThread { refreshUi() }
            }
            refreshUi()   // 绑定完成即初绘（否则冷启动状态件一直空白）
        }

        override fun onServiceDisconnected(arg0: ComponentName) {
            isBound = false
            streamingService = null
            // 服务进程重建再绑后 previewSurfaceBound 仍为 true，
            // applyScreenMode 的 isBound && !previewSurfaceBound 恒 false——手机取景黑屏
            // 到下次 onPause/onResume。复位让重绑走一次。
            previewSurfaceBound = false
            // 安卓 16：服务进程被系统杀掉重建（ notification 还在=服务活着，
            // 但本 Activity 的绑定连接已死且永不自动恢复）→ streamingService=null →
            // 全部控制卡经 streamingService?. 静默失效+状态恒"等待 PC 接入"。
            // 死连接是常态不是异常：onServiceDisconnected 后立刻重新 bindService。
            rebindService()
        }
    }

    /** 死绑定自愈：onServiceDisconnected / refreshUi 发现 service=null 时重绑。
     *  bindService 幂等（系统去重同一连接），不会造成多重绑定。 */
    private fun rebindService() {
        val intent = Intent(this, StreamingService::class.java)
        try {
            bindService(intent, connection, Context.BIND_AUTO_CREATE)
            startForegroundService(intent)   // BIND_AUTO_CREATE 只建不启 FGS：服务死后仅靠绑定
                                              // 拉起的实例无通知=startForegroundService 的 5s 期限
                                              // 会炸；先确保服务以 FGS 形态存在再绑。
        } catch (e: Exception) {
            Log.w(TAG, "rebindService failed: ${e.message}")
        }
    }

    /** 点按时的懒自愈：service 在场直接返回；不在场→触发重绑并提示（本次点按不生效，
     *  onServiceConnected 后刷新，再点即通）。返回 null=调用方放弃本次动作。 */
    private fun ensureService(): StreamingService? {
        streamingService?.let { return it }
        rebindService()
        Toast.makeText(this, R.string.toast_service_reconnecting, Toast.LENGTH_SHORT).show()
        return null
    }

    private val closeAppReceiver = object : BroadcastReceiver() {
        override fun onReceive(context: Context?, intent: Intent?) {
            if (intent?.action == "com.github.digitallyrefined.androidipcamera.CLOSE_APP") {
                finishAndRemoveTask()
            }
        }
    }

    @SuppressLint("SetTextI18n")
    override fun onCreate(savedInstanceState: Bundle?) {
        super.onCreate(savedInstanceState)
        viewBinding = ActivityMainBinding.inflate(layoutInflater)
        setContentView(viewBinding.root)

        // 预览必须走 TextureView 实现（COMPATIBLE）：舞台按规格做 14dp 圆角裁切（clipToOutline），
        // SurfaceView（PERFORMANCE）是独立窗口层不参与视图裁切，在圆角裁切下整块变黑
        viewBinding.viewFinder.implementationMode = PreviewView.ImplementationMode.COMPATIBLE
        // 预览与 PC 端一致=完整 contain 呈现（FILL_CENTER 会裁切画面）
        viewBinding.viewFinder.scaleType = PreviewView.ScaleType.FIT_CENTER

        // 预览框圆角与 PC 一致（显式 14dp outline 裁切，GL/相机路径都生效）
        val corner = 14 * resources.displayMetrics.density
        val roundOutline = object : android.view.ViewOutlineProvider() {
            override fun getOutline(view: View, outline: android.graphics.Outline) =
                outline.setRoundRect(0, 0, view.width, view.height, corner)
        }
        for (v in listOf(viewBinding.viewFinder, viewBinding.viewFinderGl)) {
            v.outlineProvider = roundOutline
            v.clipToOutline = true
        }

        // Camera1 回退路径的屏显预览——TextureView Surface 交给 GL 管线直渲
        viewBinding.viewFinderGl.surfaceTextureListener = object : android.view.TextureView.SurfaceTextureListener {
            override fun onSurfaceTextureAvailable(st: android.graphics.SurfaceTexture, w: Int, h: Int) {
                attachCamera1Preview(st, w, h)
            }
            override fun onSurfaceTextureSizeChanged(st: android.graphics.SurfaceTexture, w: Int, h: Int) {
                // 尺寸变化走同一条挂载路径：同一 SurfaceTexture 复用包装，新宽高传给 GL 副输出
                attachCamera1Preview(st, w, h)
            }
            override fun onSurfaceTextureDestroyed(st: android.graphics.SurfaceTexture): Boolean {
                detachCamera1Preview()
                try { camera1Wrapper?.release() } catch (_: Exception) {}
                camera1Wrapper = null
                camera1WrapperSt = null
                return true
            }
            override fun onSurfaceTextureUpdated(st: android.graphics.SurfaceTexture) {}
        }

        supportActionBar?.hide()
        applySystemBars()

        if (!allPermissionsGranted()) {
            val toRequest = (REQUIRED_PERMISSIONS + OPTIONAL_PERMISSIONS).distinct().toTypedArray()
            ActivityCompat.requestPermissions(this, toRequest, REQUEST_CODE_PERMISSIONS)
        } else {
            startService()
        }

        ContextCompat.registerReceiver(this, closeAppReceiver, IntentFilter("com.github.digitallyrefined.androidipcamera.CLOSE_APP"), ContextCompat.RECEIVER_NOT_EXPORTED)

        // 控制卡：2×2 大卡整卡点按（路由既有 user 路径，改动上行 user 事件）。
        // 每卡先 ensureService()：绑定死连接（服务被杀重建）下点按即静默无效——
        // ensureService 现场重绑并提示，等 onServiceConnected 回调后自然生效。
        viewBinding.cardCam.setOnClickListener {
            ensureService() ?: return@setOnClickListener
            streamingService?.userSetCamera(streamingService?.isStreamCameraOn() != true)
            refreshUi()
        }
        viewBinding.cardMic.setOnClickListener {
            ensureService() ?: return@setOnClickListener
            streamingService?.userSetMic(streamingService?.isStreamMicOn() != true)
            refreshUi()
        }
        viewBinding.cardTorch.setOnClickListener {
            ensureService() ?: return@setOnClickListener
            streamingService?.userToggleTorch()
            refreshUi()
        }
        viewBinding.cardLens.setOnClickListener {
            ensureService() ?: return@setOnClickListener
            streamingService?.userSwitchLens()
            refreshUi()
        }
        // 第三排大卡：喇叭外放（整卡点按开关）与旋转（整卡 +90 循环）
        viewBinding.cardSpeaker.setOnClickListener {
            ensureService() ?: return@setOnClickListener
            streamingService?.userSetSpeaker(streamingService?.isSpeakerOn() != true)
            refreshUi()
        }
        viewBinding.cardRotate.setOnClickListener {
            ensureService() ?: return@setOnClickListener
            streamingService?.userRotate()
            refreshUi()
        }

        // 控制手机（→PC 拉起 scrcpy）与副屏模式（↔PC 期望同步）卡片
        viewBinding.cardCtrl.setOnClickListener {
            streamingService?.userRequestScrcpy()
            // 点击反馈"启动中…"，4s 后回落（scrcpy 在 PC 侧拉起，手机端无回执）。
            // 先撤上一次未触发的回调——连点时旧定时器会把新一轮
            // "启动中…"提前打回"scrcpy"。
            ctrlFallback?.let { viewBinding.cardCtrl.removeCallbacks(it) }
            viewBinding.tvCtrlState.text = getString(R.string.ctrl_starting)
            viewBinding.tvCtrlState.setTextColor(ContextCompat.getColor(this, R.color.ink2))
            val fallback = Runnable {
                viewBinding.tvCtrlState.text = "scrcpy"
                viewBinding.tvCtrlState.setTextColor(ContextCompat.getColor(this, R.color.ink3))
                ctrlFallback = null
            }
            ctrlFallback = fallback
            viewBinding.cardCtrl.postDelayed(fallback, 4000)
            refreshUi()
        }
        viewBinding.cardScreen.setOnClickListener {
            streamingService?.userSetScreen(streamingService?.screenExtendOn != true)
            refreshUi()
        }
        // 长按旋转卡=将当前角度设为默认角度（PC rotate.default 同语义；换镜头/推流启动回到此角度）
        viewBinding.cardRotate.setOnLongClickListener {
            streamingService?.userSetDefaultRotate()
            refreshUi()
            true
        }

        refreshUi()

        // 每秒刷新动态状态件（实测 fps / 电量 / 温度 / 接入计数 / 链路条）
        tickHandler.postDelayed(tickRunnable, 1000)
    }

    private val tickHandler = android.os.Handler(android.os.Looper.getMainLooper())
    private val tickRunnable = object : Runnable {
        override fun run() {
            refreshUi()
            tickHandler.postDelayed(this, 1000)
        }
    }

    // ---------------- 状态刷新（全部从 service 真值回填，旋转重建同样走这里） ----------------

    /** Camera1 GL 预览挂载：SurfaceTexture 更换才重建并释放旧包装；同枚包装尺寸变化直接重挂。 */
    private fun attachCamera1Preview(st: android.graphics.SurfaceTexture, w: Int, h: Int) {
        if (camera1WrapperSt !== st) {
            try { camera1Wrapper?.release() } catch (_: Exception) {}
            camera1Wrapper = Surface(st)
            camera1WrapperSt = st
        }
        camera1Wrapper?.let { streamingService?.setCamera1ScreenSurface(it, w, h) }
    }

    private fun detachCamera1Preview() {
        streamingService?.setCamera1ScreenSurface(null)
    }

    /** 整屏状态件刷新：顶行 pill / 舞台（fps pill·chips·徽章·链路条）/ 服务卡 / 控制卡 / 快捷卡。 */
    @SuppressLint("SetTextI18n")
    private fun refreshUi() {
        val s = streamingService
        if (s == null) {
            // 每秒 tick 都会走到这里：死绑定自愈入口（服务被系统杀-重建后连接不会自动回来）
            rebindService()
            return
        }
        val streaming = s.hasActiveClients()

        // Camera1 回退路径预览切换——GL 直渲 TextureView（PreviewView 在 Camera1 路径下会冻结）
        val camera1 = s.isCamera1Active
        viewBinding.viewFinderGl.visibility = if (camera1) View.VISIBLE else View.GONE
        viewBinding.viewFinder.visibility = if (camera1) View.INVISIBLE else View.VISIBLE
        // 相机期望关（"直接黑屏"语义，与 PC 端一致）：硬件已彻底释放，
        // 黑屏遮罩盖住 PreviewView 残留的最后一帧，不再误导"相机仍在使用"；
        // 期望开时瞬态重启窗（换镜头等）不遮罩——末帧保留到新会话首帧到达
        viewBinding.stageBlack.visibility =
            if (s.isStreamCameraOn()) View.GONE else View.VISIBLE
        if (camera1) {
            // 补挂：TextureView 复用同一 SurfaceTexture 时不再触发 available 回调
            // （关→开相机后副输出无人挂=画面停在最后一帧），这里按需主动补挂一次
            val glw = viewBinding.viewFinderGl.width
            val glh = viewBinding.viewFinderGl.height
            if (streamingService?.camera1ScreenSurface == null &&
                viewBinding.viewFinderGl.isAvailable && glw > 0 && glh > 0) {
                attachCamera1Preview(viewBinding.viewFinderGl.surfaceTexture!!, glw, glh)
            }
        } else {
            detachCamera1Preview()
        }

        // 控制卡头部等待 pill（仅非推流显示；推流态由舞台 fps pill 承担）。
        //    双态：控制通道活=PC 已接入（绿点）——仅开麦/喇时相机链无 sink 但通道在，不算等待；
        //    控制通道断=真等待（灰点）。
        if (streaming) {
            viewBinding.statusPill.visibility = View.GONE
        } else {
            viewBinding.statusPill.visibility = View.VISIBLE
            val pcConnected = s.isControlConnected()
            if (pcConnected) {
                viewBinding.pillDot.setBackgroundResource(R.drawable.dot_ok)
                viewBinding.tvStatusPill.text = getString(R.string.pc_connected)
            } else {
                viewBinding.pillDot.setBackgroundResource(R.drawable.dot_dim)
                viewBinding.tvStatusPill.text = getString(R.string.waiting_pc)
            }
        }

        // 舞台：左上镜头 chip（非推流）/fps pill（推流）、右上电量/温度 chips、链路细条
        val lensShort = if (s.isFrontLens()) getString(R.string.lens_front) else getString(R.string.lens_back)
        viewBinding.chipLens.visibility = if (streaming) View.GONE else View.VISIBLE
        viewBinding.tvLensChip.text = lensShort

        if (streaming) {
            viewBinding.pillFps.visibility = View.VISIBLE
            val fps = s.streamFps()
            viewBinding.tvFps.text = if (fps > 0) getString(R.string.streaming_fps, fps)
                else getString(R.string.streaming_active)
            // fps 圆点状态化：恒绿让"推流中但 0fps 卡顿"看起来仍健康
            viewBinding.fpsDot.setBackgroundResource(if (fps > 0) R.drawable.dot_ok else R.drawable.dot_dim)
        } else {
            viewBinding.pillFps.visibility = View.INVISIBLE
        }

        val (level, charging, tempC) = batterySnapshot()
        viewBinding.tvBattery.text = if (level in 0..100) {
            (if (charging) "⚡" else "") + "$level%"
        } else "--%"
        viewBinding.chipTemp.visibility = if (tempC != null) View.VISIBLE else View.GONE
        tempC?.let { viewBinding.tvTemp.text = "${it}°C" }


        // 控制卡：开=accent 12% 底+45% 描边+accent 图标/状态字
        val speakerOn = s.isSpeakerOn()
        paintBigk(viewBinding.cardCam, viewBinding.icCamBig, viewBinding.tvCamState, s.isStreamCameraOn())
        paintBigk(viewBinding.cardMic, viewBinding.icMicBig, viewBinding.tvMicState, s.isStreamMicOn())
        paintBigk(viewBinding.cardTorch, viewBinding.icTorchBig, viewBinding.tvTorchState, s.isTorchOn())
        viewBinding.tvLensState.text = lensShort
        paintBigk(viewBinding.cardSpeaker, viewBinding.icSpeakerBig, viewBinding.tvSpeakerState, speakerOn)
        paintRotateCard(viewBinding.icRotateBig, viewBinding.tvRotateState)
        applyViewFinderRotation()
        paintBigk(viewBinding.cardScreen, viewBinding.icScreenBig, viewBinding.tvScreenState, s.screenExtendOn)

        applyScreenMode(streaming)
    }

    /** 大卡态：开=accent 12% 底+45% 描边+accent 图标/状态字；关=浮层底+描线+灰。
     *  关态用选择器 bg_bigcard_sel（开关卡按压反馈）。
     *  仅状态变化时重设背景——每秒 tick 重设会打断进行中的按压视觉。 */
    private fun paintBigk(card: View, icon: ImageView, state: android.widget.TextView, on: Boolean) {
        val res = if (on) R.drawable.bg_bigcard_on else R.drawable.bg_bigcard_sel
        if (card.tag != res) {
            card.setBackgroundResource(res)
            card.tag = res
        }
        icon.setColorFilter(ContextCompat.getColor(this, if (on) R.color.accent else R.color.ink2))
        state.text = getString(if (on) R.string.state_on else R.string.state_off)
        state.setTextColor(ContextCompat.getColor(this, if (on) R.color.accent else R.color.ink3))
    }

    /** 旋转卡：点按=+90（看预览确认方向），长按=设默认角度；按压亮态由
     *  bg_action_card 选择器承载（按住亮、松手即灭）。度数不上卡——方向反馈在预览画面。 */
    private fun paintRotateCard(icon: ImageView, state: android.widget.TextView) {
        icon.setColorFilter(ContextCompat.getColor(this, R.color.ink2))
        state.text = ""
        state.visibility = View.INVISIBLE
    }

    /** 预览旋转变换：Camera1 走 GL 管线带内旋转（帧已带角度，视图恒 0° 不叠加）。
     *  CameraX 侧 PC 收的是**原始传感器帧+rotate**（编码器故意忽略 rotationDegrees），
     *  而 PreviewView 自动按校正量摆正（前置还默认镜像）——视图变换须抵消校正量
     *  （后摄 −corr / 前摄 +corr 并镜像翻转），手机预览才与 PC 严格同向。
     *  90/270° 内容纵横比翻转，按容器做 contain 缩放（与 GL letterbox 同语义）。 */
    private fun applyViewFinderRotation() {
        val v = viewBinding.viewFinder
        val svc = streamingService
        if (v.width == 0 || v.height == 0 || svc == null) return
        if (svc.isCamera1Active) {
            v.rotation = 0f
            v.scaleX = 1f
            v.scaleY = 1f
            return
        }
        val rotate = svc.currentRotation()
        val corr = svc.cameraFrameRotation()
        val front = svc.isFrontLens()
        val angle = (if (front) rotate + corr else rotate - corr).let { ((it % 360) + 360) % 360 }
        val s = if (angle == 90 || angle == 270) {
            minOf(v.width.toFloat() / v.height, v.height.toFloat() / v.width)
        } else 1f
        v.rotation = angle.toFloat()
        if (front) {
            v.scaleX = -s   // 抵消 PreviewView 的前置镜像，与 PC 不镜像的流一致
            v.scaleY = s
        } else {
            v.scaleX = s
            v.scaleY = s
        }
    }

    /** 屏幕模式（M-1）：推流中=亮屏+保留取景；空闲=取景+允许休眠。预览只在状态翻转时重绑
     *  （setPreviewSurface 每次调用都会走 debouncedStartCamera，1s tick 里重复绑定=相机重启循环）。 */
    private var previewSurfaceBound = false
    /** cardCtrl"启动中…"回落回调（连点先撤旧回调，防提前回落） */
    private var ctrlFallback: Runnable? = null

    private fun applyScreenMode(streaming: Boolean) {
        if (streaming) {
            window.addFlags(WindowManager.LayoutParams.FLAG_KEEP_SCREEN_ON)
        } else {
            window.clearFlags(WindowManager.LayoutParams.FLAG_KEEP_SCREEN_ON)
        }
        if (isBound && !previewSurfaceBound) {
            streamingService?.setPreviewSurface(viewBinding.viewFinder.surfaceProvider)
            previewSurfaceBound = true
        }
    }

    /** 电量（level, charging）与温度——ACTION_BATTERY_CHANGED sticky 广播一次读取，10s 缓存
     *  （1s tick 下避免每 tick 重复 registerReceiver(null) 系统服务查询）。 */
    private var batteryCache: Pair<Long, Triple<Int, Boolean, Int?>?>? = null

    private fun batterySnapshot(): Triple<Int, Boolean, Int?> {
        val cached = batteryCache
        if (cached != null && android.os.SystemClock.elapsedRealtime() - cached.first < 10_000) {
            return cached.second!!
        }
        val bm = getSystemService(Context.BATTERY_SERVICE) as BatteryManager
        val level = bm.getIntProperty(BatteryManager.BATTERY_PROPERTY_CAPACITY)
        val intent = try { registerReceiver(null, IntentFilter(Intent.ACTION_BATTERY_CHANGED)) } catch (_: Exception) { null }
        val charging = intent?.let {
            val status = it.getIntExtra(BatteryManager.EXTRA_STATUS, -1)
            status == BatteryManager.BATTERY_STATUS_CHARGING ||
                status == BatteryManager.BATTERY_STATUS_FULL
        } ?: false
        val tempC = intent?.let {
            val tenths = it.getIntExtra(BatteryManager.EXTRA_TEMPERATURE, Int.MIN_VALUE)
            if (tenths in 1..900) tenths / 10 else null
        }
        val snap = Triple(level, charging, tempC)
        batteryCache = android.os.SystemClock.elapsedRealtime() to snap
        return snap
    }

    private fun startService() {
        val intent = Intent(this, StreamingService::class.java)
        if (Build.VERSION.SDK_INT >= Build.VERSION_CODES.O) {
            startForegroundService(intent)
        } else {
            startService(intent)
        }
        bindService(intent, connection, Context.BIND_AUTO_CREATE)
    }

    /** 系统栏：两方向统一沉浸（隐藏状态/导航栏，下拉临时唤出）；旋转经 Activity 重建走到这里。 */
    private fun applySystemBars() {
        // 横屏切入刘海/挖孔区（否则 20:9 屏横屏两侧留黑条=没有全屏）
        if (Build.VERSION.SDK_INT >= Build.VERSION_CODES.P) {
            window.attributes = window.attributes.apply {
                layoutInDisplayCutoutMode =
                    android.view.WindowManager.LayoutParams.LAYOUT_IN_DISPLAY_CUTOUT_MODE_SHORT_EDGES
            }
        }
        // 竖屏也沉浸（两方向统一全屏；下拉临时唤出）
        if (Build.VERSION.SDK_INT >= Build.VERSION_CODES.R) {
            window.setDecorFitsSystemWindows(false)
            window.insetsController?.let { c ->
                c.hide(android.view.WindowInsets.Type.statusBars() or android.view.WindowInsets.Type.navigationBars())
                c.systemBarsBehavior = android.view.WindowInsetsController.BEHAVIOR_SHOW_TRANSIENT_BARS_BY_SWIPE
            }
        } else {
            @Suppress("DEPRECATION")
            window.decorView.systemUiVisibility =
                View.SYSTEM_UI_FLAG_FULLSCREEN or View.SYSTEM_UI_FLAG_HIDE_NAVIGATION or
                View.SYSTEM_UI_FLAG_IMMERSIVE_STICKY
        }
    }

    private fun checkNotificationChannelEnabled() {
        if (Build.VERSION.SDK_INT >= Build.VERSION_CODES.O) {
            val manager = getSystemService(Context.NOTIFICATION_SERVICE) as android.app.NotificationManager
            val channel = manager.getNotificationChannel(StreamingService.CHANNEL_ID)
            if (channel != null && channel.importance == android.app.NotificationManager.IMPORTANCE_NONE) {
                Toast.makeText(this, R.string.toast_notification_disabled, Toast.LENGTH_LONG).show()
                exitApp()
            }
        }
    }

    override fun onPause() {
        super.onPause()
        // 退后台停 1s tick（service null 时 refreshUi 早退，但 Handler 仍每秒醒）
        tickHandler.removeCallbacks(tickRunnable)
        previewSurfaceBound = false
        if (isBound) {
            streamingService?.setPreviewSurface(null)
            // 摘 GL 副输出：camera1+客户端在推时相机会为 PC 保活，但没必要让 GL
            // 继续往隐藏的 TextureView 渲染 30fps（回前台 refreshUi 补挂恢复）
            if (streamingService?.isCamera1Active == true) detachCamera1Preview()
        }
    }

    override fun onResume() {
        super.onResume()
        applySystemBars()
        refreshUi()
        checkNotificationChannelEnabled()
        tickHandler.removeCallbacks(tickRunnable)
        tickHandler.postDelayed(tickRunnable, 1000)
        // 回前台兜底重绑：服务被杀-重建场景（onServiceDisconnected 已自愈过）下若连接
        // 仍未恢复，再绑一次幂等无害（bindService 对同连接去重）。
        if (!isBound || streamingService == null) rebindService()
    }

    override fun onDestroy() {
        super.onDestroy()
        tickHandler.removeCallbacks(tickRunnable)
        // 清回调：service 长生命周期，不清理会在 Activity 销毁后继续触碰已分离的视图
        streamingService?.onStreamStateChanged = null
        streamingService?.onClientConnected = null
        streamingService?.onClientDisconnected = null
        streamingService?.onLog = null
        if (isBound) {
            unbindService(connection)
            isBound = false
        }
        streamingService = null
        unregisterReceiver(closeAppReceiver)
    }

    fun exitApp() {
        val stopIntent = Intent(this, StreamingService::class.java).apply {
            action = StreamingService.ACTION_STOP_SERVICE
        }
        // ACTION_STOP_SERVICE 路径已 stopSelf，无需再 stopService（双重停止纯冗余）
        startService(stopIntent)
        try {
            unbindService(connection)
        } catch (_: IllegalArgumentException) {
            // Ignore if not bound
        }
        isBound = false
        streamingService = null
        // service 的 handleStopService 会广播 CLOSE_APP → finishAndRemoveTask；
        // 权限对话框取消等无 service 路径收不到，这里兜底自退
        finishAndRemoveTask()
    }

    override fun onRequestPermissionsResult(
        requestCode: Int,
        permissions: Array<String>,
        grantResults: IntArray
    ) {
        super.onRequestPermissionsResult(requestCode, permissions, grantResults)
        if (requestCode == REQUEST_CODE_PERMISSIONS) {
            if (allPermissionsGranted()) {
                if (!hasAudioPermission()) {
                    Toast.makeText(this, R.string.toast_mic_denied, Toast.LENGTH_LONG).show()
                }
                startService()
            } else {
                androidx.appcompat.app.AlertDialog.Builder(this)
                    .setTitle(R.string.dialog_permissions_title)
                    .setMessage(R.string.dialog_permissions_message)
                    .setPositiveButton(R.string.action_settings) { _, _ ->
                        val intent = Intent(android.provider.Settings.ACTION_APPLICATION_DETAILS_SETTINGS).apply {
                            data = Uri.fromParts("package", packageName, null)
                        }
                        startActivity(intent)
                    }
                    .setOnCancelListener {
                        exitApp()
                    }
                    .show()
            }
        }

        checkNotificationChannelEnabled()
    }

    private fun allPermissionsGranted() = REQUIRED_PERMISSIONS.all {
        ContextCompat.checkSelfPermission(baseContext, it) == PackageManager.PERMISSION_GRANTED
    }
    private fun hasAudioPermission() =
        ContextCompat.checkSelfPermission(baseContext, Manifest.permission.RECORD_AUDIO) == PackageManager.PERMISSION_GRANTED

    companion object {
        private const val TAG = "MainActivity"
        private const val REQUEST_CODE_PERMISSIONS = 10
        // 必需权限只有相机：Android 13+ 把 POST_NOTIFICATIONS 也列成必需，通知被拒
        // （新系统常态）会让 allPermissionsGranted 恒 false，服务永远起不来、相机永不调用。
        // 通知作为可选权限：拒绝只影响常驻通知展示，不拦截功能。
        private val REQUIRED_PERMISSIONS = arrayOf(Manifest.permission.CAMERA)
        private val OPTIONAL_PERMISSIONS = when {
            Build.VERSION.SDK_INT >= Build.VERSION_CODES.TIRAMISU -> arrayOf(
                Manifest.permission.RECORD_AUDIO,
                Manifest.permission.POST_NOTIFICATIONS
            )
            else -> arrayOf(Manifest.permission.RECORD_AUDIO)
        }
    }
}
