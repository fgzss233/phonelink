package com.github.digitallyrefined.androidipcamera.helpers

import android.media.MediaCodecList
import android.media.MediaFormat
import android.util.Log

/**
 * 设备 AVC 硬编能力查询：仅用于 desiredSize 的分辨率上限（caps()）。手机端不做 H.264
 * 硬编——主管线由 ImageReader 直排丢弃消费 + PC 侧副屏编码承担。
 */
object H264HardwareEncoder {

    private const val TAG = "H264HardwareEncoder"

    /** Cached AVC encoder capabilities, queried once. Makes sizing device-agnostic. */
    data class Caps(val maxW: Int, val maxH: Int)

    @Volatile private var cachedCaps: Caps? = null

    /** Query the device's AVC hardware encoder for its real limits (cached). */
    fun caps(): Caps {
        cachedCaps?.let { return it }
        val fallback = Caps(1920, 1080)
        val found = try {
            MediaCodecList(MediaCodecList.REGULAR_CODECS).codecInfos.asSequence()
                .filter { it.isEncoder && it.supportedTypes.any { t -> t.equals(MediaFormat.MIMETYPE_VIDEO_AVC, true) } }
                .mapNotNull { it.getCapabilitiesForType(MediaFormat.MIMETYPE_VIDEO_AVC).videoCapabilities }
                .map {
                    Caps(it.supportedWidths.upper, it.supportedHeights.upper)
                }
                // Prefer the encoder advertising the largest frame so we don't undercut HW.
                .maxByOrNull { it.maxW.toLong() * it.maxH }
        } catch (e: Exception) { Log.w(TAG, "caps query failed: ${e.message}"); null }
        val c = found ?: fallback
        cachedCaps = c
        Log.i(TAG, "AVC encoder caps ${c.maxW}x${c.maxH}")
        return c
    }
}
