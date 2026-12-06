package com.github.digitallyrefined.androidipcamera.helpers

import android.app.ActivityManager
import android.content.ComponentCallbacks2
import android.content.Context

/**
 * Tracks device RAM class and system memory-pressure callbacks so encoders can
 * shrink buffers, drop frames, and avoid Bitmap work before the process is killed.
 * 压力级别双向更新：onTrimMemory（service 实现）按系统回调升降，OOM 兜底只升。
 */
object DeviceMemoryHelper {
    /** 0 = 无压力。不能拿 TRIM_MEMORY_UI_HIDDEN(20) 当"无压力"：它数值上高于
     *  RUNNING_LOW(10)，会让下方 >= 判定恒为真、jpeg 质量永久卡在最低档。 */
    const val PRESSURE_NONE = 0

    @Volatile
    var memoryPressureLevel: Int = PRESSURE_NONE

    fun updateMemoryPressure(level: Int) {
        memoryPressureLevel = level
    }

    /** 系统内存压力映射：RUNNING_LOW 及以上算"有压力"。UI_HIDDEN(20) 数值上大于
     *  RUNNING_LOW(10) 但只表示"界面退后台"，必须显式归入无压力档。 */
    fun onTrimMemory(level: Int) {
        val mapped = when {
            level == ComponentCallbacks2.TRIM_MEMORY_UI_HIDDEN -> PRESSURE_NONE
            level >= ComponentCallbacks2.TRIM_MEMORY_RUNNING_LOW -> ComponentCallbacks2.TRIM_MEMORY_RUNNING_LOW
            level >= ComponentCallbacks2.TRIM_MEMORY_RUNNING_MODERATE -> ComponentCallbacks2.TRIM_MEMORY_RUNNING_MODERATE
            else -> PRESSURE_NONE
        }
        memoryPressureLevel = mapped
    }

    fun isLowRamDevice(context: Context): Boolean {
        val am = context.getSystemService(Context.ACTIVITY_SERVICE) as ActivityManager
        return am.isLowRamDevice || am.memoryClass <= 128
    }

    fun isUnderMemoryPressure(): Boolean =
        memoryPressureLevel >= ComponentCallbacks2.TRIM_MEMORY_RUNNING_MODERATE

    fun isSevereMemoryPressure(): Boolean =
        memoryPressureLevel >= ComponentCallbacks2.TRIM_MEMORY_RUNNING_LOW

    fun mjpegJpegQuality(context: Context): Int =
        when {
            isSevereMemoryPressure() -> 60
            isLowRamDevice(context) || isUnderMemoryPressure() -> 70
            else -> 80
        }
}
