package com.github.digitallyrefined.androidipcamera.helpers

import android.graphics.SurfaceTexture
import android.hardware.Camera
import android.util.Log
import kotlin.math.abs

/**
 * Legacy backend. Camera1 reaches true 1920×1080 preview on old HALs (where CameraX caps at 720p).
 */
@Suppress("DEPRECATION")
class Camera1Capture(private val cameraId: Int, targetW: Int, targetH: Int) : CaptureBackend {
    private val camera: Camera = openWithRetry(cameraId)
    @Volatile var chosenW = targetW; private set
    @Volatile var chosenH = targetH; private set

    private var previewBuffers: Array<ByteArray>? = null
    private var onPreviewFrame: ((ByteArray) -> Unit)? = null
    @Volatile private var torchEnabled = false
    /** This lens can only drive the flash if the HAL advertises FLASH_MODE_TORCH. */
    override val hasFlashUnit: Boolean

    init {
        camera.parameters.supportedPreviewSizes?.let { sizes ->
            val pick = sizes.firstOrNull { it.width == targetW && it.height == targetH }
                ?: sizes.minByOrNull { abs(it.width * it.height - targetW * targetH) }
            pick?.let { chosenW = it.width; chosenH = it.height }
        }
        hasFlashUnit = try {
            camera.parameters.supportedFlashModes?.contains(Camera.Parameters.FLASH_MODE_TORCH) == true
        } catch (_: Exception) { false }
    }

    fun start(st: SurfaceTexture, fps: Int = 30) {
        val p = camera.parameters
        p.setPreviewSize(chosenW, chosenH)
        p.supportedPreviewFpsRange?.let { ranges ->
            val want = fps * 1000
            (ranges.filter { it[1] >= want }.minByOrNull { it[0] } ?: ranges.maxByOrNull { it[1] })
                ?.let { p.setPreviewFpsRange(it[0], it[1]) }
        }
        listOf(Camera.Parameters.FOCUS_MODE_CONTINUOUS_VIDEO,
               Camera.Parameters.FOCUS_MODE_CONTINUOUS_PICTURE,
               Camera.Parameters.FOCUS_MODE_AUTO)
            .firstOrNull { p.supportedFocusModes?.contains(it) == true }?.let { p.focusMode = it }
        if (p.supportedWhiteBalance?.contains(Camera.Parameters.WHITE_BALANCE_AUTO) == true)
            p.whiteBalance = Camera.Parameters.WHITE_BALANCE_AUTO
        camera.parameters = p
        camera.setPreviewTexture(st)
        camera.startPreview()
        Log.i(TAG, "Camera1[$cameraId] preview ${chosenW}x$chosenH focus=${p.focusMode}")
    }

    /** NV21 preview frames for MJPEG when the GL pipe feeds H.264 only. */
    fun setPreviewFrameCallback(callback: ((ByteArray) -> Unit)?) {
        onPreviewFrame = callback
        if (callback == null) {
            try { camera.setPreviewCallbackWithBuffer(null) } catch (_: Exception) {}
            previewBuffers = null
            return
        }
        val bufferSize = chosenW * chosenH * 3 / 2
        previewBuffers = Array(3) { ByteArray(bufferSize) }
        camera.setPreviewCallbackWithBuffer { data, cam ->
            onPreviewFrame?.invoke(data)
            cam.addCallbackBuffer(data)
        }
        previewBuffers?.forEach { camera.addCallbackBuffer(it) }
    }

    override fun getTorch(): Boolean = torchEnabled
    override fun setTorch(on: Boolean) = live { p ->
        // Lenses without a flash unit (ultra-wide/depth) must report OFF even when asked for ON,
        // so the service knows to route the torch through a flash-capable camera instead.
        torchEnabled = on && hasFlashUnit
        if (!hasFlashUnit) return@live
        p.flashMode = if (on) Camera.Parameters.FLASH_MODE_TORCH else Camera.Parameters.FLASH_MODE_OFF
    }
    override fun setExposure(ev: Int) = live { p ->
        val lo = p.minExposureCompensation; val hi = p.maxExposureCompensation
        if (lo != hi) p.exposureCompensation = ev.coerceIn(lo, hi)
    }
    override fun setZoom(ratio: Float) = live { p ->
        if (p.isZoomSupported) {
            val want = (ratio * 100).toInt(); val r = p.zoomRatios
            if (r != null) p.zoom = r.indices.minByOrNull { abs(r[it] - want) } ?: 0
        }
    }
    /**
     * Best-effort manual focus. The Camera1 API has no focus-distance control, so this only maps to
     * coarse modes (no gradation across the 0..1 range): [distance] < 0 restores continuous AF;
     * ~0 uses INFINITY (far); any other value uses FIXED — the lens' fixed factory position (often
     * hyperfocal/infinity), not the current AF position — where the hardware supports it.
     */
    override fun setManualFocus(distance: Float) = live { p ->
        val modes = p.supportedFocusModes
        if (distance < 0f) {
            listOf(Camera.Parameters.FOCUS_MODE_CONTINUOUS_VIDEO, Camera.Parameters.FOCUS_MODE_CONTINUOUS_PICTURE)
                .firstOrNull { modes?.contains(it) == true }?.let { p.focusMode = it }
        } else {
            val mode = when {
                distance <= 0.05f && modes?.contains(Camera.Parameters.FOCUS_MODE_INFINITY) == true ->
                    Camera.Parameters.FOCUS_MODE_INFINITY
                modes?.contains(Camera.Parameters.FOCUS_MODE_FIXED) == true ->
                    Camera.Parameters.FOCUS_MODE_FIXED
                modes?.contains(Camera.Parameters.FOCUS_MODE_INFINITY) == true ->
                    Camera.Parameters.FOCUS_MODE_INFINITY
                else -> null
            }
            mode?.let { p.focusMode = it }
        }
    }

    private fun live(block: (Camera.Parameters) -> Unit) {
        try { val p = camera.parameters; block(p); camera.parameters = p } catch (_: Exception) {}
    }

    override fun stop() {
        setPreviewFrameCallback(null)
        try { camera.stopPreview() } catch (_: Exception) {}
        try { camera.release() } catch (_: Exception) {}
    }

    companion object {
        private const val TAG = "Camera1Capture"

        private fun openWithRetry(id: Int): Camera {
            var last: Exception? = null
            // Give the HAL a beat to fully tear down the previous client's device. Reopening too fast
            // can hand back a handle whose preview lock never re-acquires, so preview restart fails
            // with "attempt to use a locked camera from a different process".
            try { Thread.sleep(OPEN_SETTLE_MS) } catch (_: Exception) {}
            repeat(5) { try { return Camera.open(id) } catch (e: Exception) { last = e; Thread.sleep(250) } }
            throw last ?: RuntimeException("Camera.open($id) failed")
        }

        private const val OPEN_SETTLE_MS = 400L
    }
}
