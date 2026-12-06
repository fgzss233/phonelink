package com.github.digitallyrefined.androidipcamera.helpers

/**
 * A live camera backend feeding the encoders, plus basic controls.
 *  - CameraXCapture  — the global/modern default (works across phones; ImageAnalysis + on-screen preview).
 *  - Camera1Capture  — legacy fallback reaching 1920×1080 on old HALs where CameraX caps at 720p.
 * The service auto-picks one by hardware level (or a manual override) and talks to it through here.
 */
interface CaptureBackend {
    val ready: Boolean get() = true        // CameraX overrides (async bind); Camera1 is ready after start()
    /**
     * True only when THIS camera can drive the flash unit. Auxiliary lenses (ultra-wide, depth)
     * report no flash unit on many multi-lens phones — the caller must then route the torch
     * through a flash-capable camera instead of assuming setTorch() did anything.
     */
    val hasFlashUnit: Boolean get() = true
    fun getTorch(): Boolean
    fun setTorch(on: Boolean)
    fun setExposure(ev: Int)
    fun setZoom(ratio: Float)
    /**
     * Manual focus. [distance] in 0f..1f is a normalized fixed focus distance
     * (0f = far/infinity, 1f = nearest). A negative value returns the camera to
     * continuous autofocus. Backends apply this on a best-effort basis.
     */
    fun setManualFocus(distance: Float)
    fun stop()
}
