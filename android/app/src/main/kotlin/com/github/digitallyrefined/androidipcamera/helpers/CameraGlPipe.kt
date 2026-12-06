package com.github.digitallyrefined.androidipcamera.helpers

import android.graphics.SurfaceTexture
import android.opengl.EGL14
import android.opengl.EGLConfig
import android.opengl.EGLContext
import android.opengl.EGLDisplay
import android.opengl.EGLExt
import android.opengl.EGLSurface
import android.opengl.GLES11Ext
import android.opengl.GLES20
import android.util.Log
import android.view.Surface
import java.nio.ByteBuffer
import java.nio.ByteOrder
import java.nio.FloatBuffer
import java.util.concurrent.CountDownLatch
import java.util.concurrent.atomic.AtomicBoolean

/**
 * Zero-copy camera→encoder bridge for the Camera1 backend. Camera1 renders into a SurfaceTexture
 * (which the LEGACY HAL drives fine), a GL thread draws it into the encoder's input Surface — no CPU
 * copy, so the HW encoder sustains 1080p30. Hand [surfaceTexture] to Camera1.setPreviewTexture.
 */
class CameraGlPipe(
    private val encoderSurface: Surface,
    val width: Int,
    val height: Int,
    targetFps: Int
) {
    private var thread: Thread? = null
    @Volatile private var running = true
    private val ready = CountDownLatch(1)
    private val frameAvailable = AtomicBoolean(false)
    private val frameRateLimiter = FrameRateLimiter(targetFps)

    private var eglDisplay: EGLDisplay = EGL14.EGL_NO_DISPLAY
    private var eglContext: EGLContext = EGL14.EGL_NO_CONTEXT
    private var eglSurface: EGLSurface = EGL14.EGL_NO_SURFACE
    private var eglConfig: EGLConfig? = null

    /** Optional second output the same frames are drawn into (e.g. on-screen TextureView preview). */
    private class SecondaryOutput(val surface: Surface, val width: Int, val height: Int, fps: Int) {
        val limiter = FrameRateLimiter(fps)
        var eglSurface: EGLSurface = EGL14.EGL_NO_SURFACE
    }
    private class SecondaryRequest(val output: SecondaryOutput?) {
        val done = CountDownLatch(1)
        @Volatile var attached = false
    }
    private var secondary: SecondaryOutput? = null
    private val secondaryRequest = java.util.concurrent.atomic.AtomicReference<SecondaryRequest?>()
    private var texId = 0
    private var program = 0
    private var aPos = 0; private var aTex = 0; private var uST = 0; private var uMirror = 0
    @Volatile var mirror = false
    /** Clockwise rotation (degrees) applied to the camera frame. This is the only rotation source:
     *  the surface transform's sensor orientation is deliberately ignored (quantised to 90° steps). */
    @Volatile var rotation: Int = 0
    @Volatile var frameWidth: Int = 0
    @Volatile var frameHeight: Int = 0
    lateinit var surfaceTexture: SurfaceTexture
        private set

    private val quad = ByteBuffer.allocateDirect(16 * 4).order(ByteOrder.nativeOrder()).asFloatBuffer().apply {
        put(floatArrayOf(-1f,-1f, 0f,0f,  1f,-1f, 1f,0f,  -1f,1f, 0f,1f,  1f,1f, 1f,1f)); position(0)
    }
    private val rotatedQuad = ByteBuffer.allocateDirect(16 * 4).order(ByteOrder.nativeOrder()).asFloatBuffer()
    private val stMatrix = FloatArray(16)
    private val quadScratch = FloatArray(16)

    fun start() {
        thread = Thread({ run() }, "CameraGlPipe").apply { start() }
        ready.await()   // init 异常路径 run() 内也 countDown，不会永久挂起
    }

    private fun run() {
        try {
            initEgl()
            texId = createOesTexture()
            program = buildProgram()
            // SurfaceTexture's transform contains the camera's sensor orientation. Ignore it and
            // keep only the standard GL vertical flip, so the picture is never auto-rotated by the
            // sensor — only [rotation] turns it.
            System.arraycopy(GL_FLIP_ONLY, 0, stMatrix, 0, GL_FLIP_ONLY.size)
            // Letterbox bars must be opaque black（contain 显示的黑边）；默认清屏色是透明黑，
            // 会让副输出透出舞台底色而不是纯黑边
            GLES20.glClearColor(0f, 0f, 0f, 1f)
            surfaceTexture = SurfaceTexture(texId).also { it.setDefaultBufferSize(width, height) }
            surfaceTexture.setOnFrameAvailableListener { frameAvailable.set(true) }
            ready.countDown()
            while (running) {
                applySecondaryRequest()
                if (frameAvailable.compareAndSet(true, false)) {
                    surfaceTexture.updateTexImage()
                    val timestamp = surfaceTexture.timestamp.takeIf { it > 0L } ?: System.nanoTime()
                    val sec = secondary
                    val mainDue = frameRateLimiter.shouldEmit(timestamp)
                    val secondaryDue = sec != null && sec.limiter.shouldEmit(timestamp)
                    if (mainDue) {
                        drawFrame(width, height)
                        EGLExt.eglPresentationTimeANDROID(eglDisplay, eglSurface, timestamp)
                        EGL14.eglSwapBuffers(eglDisplay, eglSurface)
                    }
                    if (sec != null && secondaryDue) {
                        EGL14.eglMakeCurrent(eglDisplay, sec.eglSurface, sec.eglSurface, eglContext)
                        drawFrame(sec.width, sec.height)
                        EGLExt.eglPresentationTimeANDROID(eglDisplay, sec.eglSurface, timestamp)
                        EGL14.eglSwapBuffers(eglDisplay, sec.eglSurface)
                        EGL14.eglMakeCurrent(eglDisplay, eglSurface, eglSurface, eglContext)
                    }
                } else {
                    Thread.sleep(2)
                }
            }
        } catch (e: Exception) {
            Log.e(TAG, "GL loop: " + e.message)
            if (ready.count > 0) ready.countDown()
            fatalError = true
        } finally {
            releaseSecondary()
            secondaryRequest.getAndSet(null)?.done?.countDown()
            // 异常退出也通知持有方（onStopped 幂等：service 侧关 reader/退线程可重复触发），
            // 否则 SurfaceTexture 停止消费连坐 HAL 停帧 → MJPEG 一起冻结且无人重启
            if (fatalError) { try { onStopped?.invoke() } catch (_: Exception) {} }
            // 启动失败（surfaceTexture 未建/建坏）正常走完整释放；运行期异常退出保留
            // surfaceTexture——它由 service 交给 Camera1 作预览目标，此处释放会让 HAL 出帧
            // 终止、MJPEG 冻结（持有方 stop 路径自行管理其生命周期）
            releaseEgl(releasePreviewTarget = !fatalError)
        }
    }
    private var fatalError = false

    /**
     * Starts (or with null, stops) drawing every frame into a second encoder [surface] of
     * [w]×[h] at up to [fps]. Blocks until the GL thread has switched, so after a stop the caller
     * may release the surface. Returns whether a [surface] is now being drawn into; no-op (false)
     * once the pipe has stopped.
     */
    fun setSecondaryOutput(surface: Surface?, w: Int = 0, h: Int = 0, fps: Int = 0): Boolean {
        if (!running) return false
        val request = SecondaryRequest(surface?.let { SecondaryOutput(it, w, h, fps) })
        secondaryRequest.getAndSet(request)?.done?.countDown()
        if (!request.done.await(1, java.util.concurrent.TimeUnit.SECONDS)) {
            Log.w(TAG, "GL thread did not apply the secondary output change in time")
        }
        return request.attached
    }

    private fun applySecondaryRequest() {
        val request = secondaryRequest.getAndSet(null) ?: return
        try {
            releaseSecondary()
            val output = request.output ?: return
            try {
                output.eglSurface = EGL14.eglCreateWindowSurface(eglDisplay, eglConfig, output.surface,
                    intArrayOf(EGL14.EGL_NONE), 0)
                if (output.eglSurface == EGL14.EGL_NO_SURFACE) {
                    Log.e(TAG, "Could not create the secondary EGL surface")
                } else {
                    secondary = output
                    request.attached = true
                }
            } catch (e: Exception) {
                // TextureView 摘挂竞态下 Surface 可能已失效：IllegalArgumentException 等不得外逃
                // 杀 GL 循环（循环退出会连带释放 surfaceTexture=相机预览目标，MJPEG 停摆）
                Log.e(TAG, "secondary surface create failed (stale surface?): " + e.message)
            }
        } finally {
            request.done.countDown()
        }
    }

    private fun releaseSecondary() {
        val sec = secondary ?: return
        secondary = null
        if (sec.eglSurface != EGL14.EGL_NO_SURFACE) {
            EGL14.eglMakeCurrent(eglDisplay, eglSurface, eglSurface, eglContext)
            EGL14.eglDestroySurface(eglDisplay, sec.eglSurface)
        }
    }

    private fun drawFrame(outW: Int, outH: Int) {
        GLES20.glClear(GLES20.GL_COLOR_BUFFER_BIT)
        GLES20.glUseProgram(program)
        GLES20.glViewport(0, 0, outW, outH)

        val rot = ((rotation % 360) + 360) % 360
        // Use externally-provided frame dimensions (from CameraX Preview use case) to
        // letterbox when the camera output aspect ratio differs from the pipe surface.
        var fw = frameWidth; var fh = frameHeight
        if (fw > 0 && fh > 0) {
            // The quad is rotated [rot]° below, so the drawn content dimensions are swapped
            // for right-angle rotations — letterbox against the rotated shape.
            if (rot == 90 || rot == 270) {
                val t = fw; fw = fh; fh = t
            }
            val outAspect = outW.toFloat() / outH.toFloat()
            val frameAspect = fw.toFloat() / fh.toFloat()
            var vpW = outW; var vpH = outH; var vpX = 0; var vpY = 0
            if (outAspect > frameAspect) {
                vpW = (outH * frameAspect).toInt()
                vpX = (outW - vpW) / 2
            } else {
                vpH = (outW / frameAspect).toInt()
                vpY = (outH - vpH) / 2
            }
            if (vpW < 1) vpW = 1; if (vpH < 1) vpH = 1
            GLES20.glViewport(vpX, vpY, vpW, vpH)
        }

        // When rotation is a non-zero multiple of 90°, build a scratch buffer with the
        // quad's positions rotated clockwise about the origin (texture coords untouched).
        val buf: FloatBuffer
        if (rot == 90 || rot == 180 || rot == 270) {
            val src = quadScratch   // 预分配：旋转帧路径每帧 new 64B 垃圾在 24-30fps 下累积
            quad.rewind()
            quad.get(src)
            quad.position(0)
            val q = rotatedQuad
            q.rewind()
            for (i in 0 until 4) {
                val x = src[i * 4]
                val y = src[i * 4 + 1]
                val u = src[i * 4 + 2]
                val v = src[i * 4 + 3]
                val (nx, ny) = when (rot) {
                    90 -> y to -x
                    180 -> -x to -y
                    270 -> -y to x
                    else -> x to y
                }
                q.put(nx); q.put(ny); q.put(u); q.put(v)
            }
            q.position(0)
            buf = q
        } else {
            quad.position(0)
            buf = quad
        }

        buf.position(0)
        GLES20.glVertexAttribPointer(aPos, 2, GLES20.GL_FLOAT, false, 16, buf)
        GLES20.glEnableVertexAttribArray(aPos)
        buf.position(2)
        GLES20.glVertexAttribPointer(aTex, 2, GLES20.GL_FLOAT, false, 16, buf)
        GLES20.glEnableVertexAttribArray(aTex)
        GLES20.glUniformMatrix4fv(uST, 1, false, stMatrix, 0)
        GLES20.glUniform1f(uMirror, if (mirror) 1f else 0f)
        GLES20.glActiveTexture(GLES20.GL_TEXTURE0)
        GLES20.glBindTexture(GLES11Ext.GL_TEXTURE_EXTERNAL_OES, texId)
        GLES20.glDrawArrays(GLES20.GL_TRIANGLE_STRIP, 0, 4)
    }

    private fun initEgl() {
        eglDisplay = EGL14.eglGetDisplay(EGL14.EGL_DEFAULT_DISPLAY)
        val ver = IntArray(2)
        EGL14.eglInitialize(eglDisplay, ver, 0, ver, 1)
        val cfg = arrayOfNulls<EGLConfig>(1); val num = IntArray(1)
        val attrib = intArrayOf(
            EGL14.EGL_RED_SIZE, 8, EGL14.EGL_GREEN_SIZE, 8, EGL14.EGL_BLUE_SIZE, 8,
            EGL14.EGL_RENDERABLE_TYPE, EGL14.EGL_OPENGL_ES2_BIT,
            EGLExt.EGL_RECORDABLE_ANDROID, 1, EGL14.EGL_NONE
        )
        EGL14.eglChooseConfig(eglDisplay, attrib, 0, cfg, 0, 1, num, 0)
        eglConfig = cfg[0]
        eglContext = EGL14.eglCreateContext(eglDisplay, cfg[0], EGL14.EGL_NO_CONTEXT,
            intArrayOf(EGL14.EGL_CONTEXT_CLIENT_VERSION, 2, EGL14.EGL_NONE), 0)
        eglSurface = EGL14.eglCreateWindowSurface(eglDisplay, cfg[0], encoderSurface,
            intArrayOf(EGL14.EGL_NONE), 0)
        EGL14.eglMakeCurrent(eglDisplay, eglSurface, eglSurface, eglContext)
    }

    private fun createOesTexture(): Int {
        val t = IntArray(1); GLES20.glGenTextures(1, t, 0)
        GLES20.glBindTexture(GLES11Ext.GL_TEXTURE_EXTERNAL_OES, t[0])
        GLES20.glTexParameteri(GLES11Ext.GL_TEXTURE_EXTERNAL_OES, GLES20.GL_TEXTURE_MIN_FILTER, GLES20.GL_LINEAR)
        GLES20.glTexParameteri(GLES11Ext.GL_TEXTURE_EXTERNAL_OES, GLES20.GL_TEXTURE_MAG_FILTER, GLES20.GL_LINEAR)
        GLES20.glTexParameteri(GLES11Ext.GL_TEXTURE_EXTERNAL_OES, GLES20.GL_TEXTURE_WRAP_S, GLES20.GL_CLAMP_TO_EDGE)
        GLES20.glTexParameteri(GLES11Ext.GL_TEXTURE_EXTERNAL_OES, GLES20.GL_TEXTURE_WRAP_T, GLES20.GL_CLAMP_TO_EDGE)
        return t[0]
    }

    private fun buildProgram(): Int {
        val vs = "attribute vec4 aPos; attribute vec4 aTex; uniform mat4 uST; varying vec2 vTex;\n" +
                 "void main(){ gl_Position = aPos; vTex = (uST * aTex).xy; }"
        val fs = "#extension GL_OES_EGL_image_external : require\n" +
                 "precision mediump float; varying vec2 vTex; uniform samplerExternalOES sTex; uniform float uMirror;\n" +
                 "void main(){ vec2 tc = vec2(mix(vTex.x, 1.0 - vTex.x, uMirror), vTex.y); gl_FragColor = texture2D(sTex, tc); }"
        val p = GLES20.glCreateProgram()
        GLES20.glAttachShader(p, compile(GLES20.GL_VERTEX_SHADER, vs))
        GLES20.glAttachShader(p, compile(GLES20.GL_FRAGMENT_SHADER, fs))
        GLES20.glLinkProgram(p)
        aPos = GLES20.glGetAttribLocation(p, "aPos")
        aTex = GLES20.glGetAttribLocation(p, "aTex")
        uST = GLES20.glGetUniformLocation(p, "uST")
        uMirror = GLES20.glGetUniformLocation(p, "uMirror")
        return p
    }

    private fun compile(type: Int, src: String): Int {
        val s = GLES20.glCreateShader(type); GLES20.glShaderSource(s, src); GLES20.glCompileShader(s)
        val ok = IntArray(1); GLES20.glGetShaderiv(s, GLES20.GL_COMPILE_STATUS, ok, 0)
        if (ok[0] == 0) Log.e(TAG, "shader: " + GLES20.glGetShaderInfoLog(s))
        return s
    }

    private fun releaseEgl(releasePreviewTarget: Boolean = true) {
        if (releasePreviewTarget) {
            try { if (::surfaceTexture.isInitialized) surfaceTexture.release() } catch (_: Exception) {}
        }
        if (eglDisplay != EGL14.EGL_NO_DISPLAY) {
            EGL14.eglMakeCurrent(eglDisplay, EGL14.EGL_NO_SURFACE, EGL14.EGL_NO_SURFACE, EGL14.EGL_NO_CONTEXT)
            if (eglSurface != EGL14.EGL_NO_SURFACE) EGL14.eglDestroySurface(eglDisplay, eglSurface)
            if (eglContext != EGL14.EGL_NO_CONTEXT) EGL14.eglDestroyContext(eglDisplay, eglContext)
            EGL14.eglTerminate(eglDisplay)
        }
    }

    fun stop() {
        running = false
        try { thread?.join(500) } catch (_: Exception) {}
        frameRateLimiter.reset()
        // 管线停渲=不再有人画进编码器输入 Surface：通知持有方释放绑定的资源（ImageReader 等）。
        try { onStopped?.invoke() } catch (_: Exception) {}
    }

    /** 渲染循环停止回调（stop() 末尾触发），供持有方释放输出 Surface 等资源。 */
    @Volatile var onStopped: (() -> Unit)? = null

    /** Sizes the camera's buffers to the negotiated resolution so the camera renders at the
     *  selected stream size rather than the pipe-construction placeholder. */
    fun setCameraBufferSize(w: Int, h: Int) {
        surfaceTexture.setDefaultBufferSize(w, h)
        frameWidth = w
        frameHeight = h
    }


    companion object {
        private const val TAG = "CameraGlPipe"

        /** Standard GL vertical flip; SurfaceTexture always applies this regardless of camera. */
        private val GL_FLIP_ONLY = floatArrayOf(
            1f, 0f, 0f, 0f,
            0f, -1f, 0f, 0f,
            0f, 0f, 1f, 0f,
            0f, 1f, 0f, 1f
        )
    }
}
