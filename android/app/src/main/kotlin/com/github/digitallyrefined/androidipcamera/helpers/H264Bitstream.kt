package com.github.digitallyrefined.androidipcamera.helpers

/** Annex-B NAL unit range scanning for H.264 access units. */
internal object H264Bitstream {
    data class NalRange(
        val start: Int,
        val end: Int,
        val type: Int,
        val startCodeStart: Int,
        val startCodeLength: Int
    )

    /** Non-empty only when [annexB] is well-formed Annex-B (leading start code, valid NAL headers). */
    fun nalRanges(annexB: ByteArray): List<NalRange> = annexBRanges(annexB) ?: emptyList()

    private fun annexBRanges(input: ByteArray): List<NalRange>? {
        val first = findStartCode(input, 0) ?: return null
        if (first.first > 3 || (0 until first.first).any { input[it].toInt() != 0 }) return null

        val ranges = mutableListOf<NalRange>()
        var marker: Pair<Int, Int>? = first
        while (marker != null) {
            val nalStart = marker.first + marker.second
            val next = findStartCode(input, nalStart)
            val nalEnd = next?.first ?: input.size
            if (nalEnd <= nalStart) return null
            if (!isValidNalHeader(input[nalStart])) return null
            ranges += NalRange(
                nalStart,
                nalEnd,
                input[nalStart].toInt() and 0x1f,
                marker.first,
                marker.second
            )
            marker = next
        }
        return ranges.takeIf { it.isNotEmpty() }
    }

    /** Returns (offset, startCodeLength) of the next 3- or 4-byte start code at or after [from]. */
    private fun findStartCode(input: ByteArray, from: Int): Pair<Int, Int>? {
        var i = from.coerceAtLeast(0)
        while (i + 2 < input.size) {
            if (input[i].toInt() == 0 && input[i + 1].toInt() == 0) {
                if (input[i + 2].toInt() == 1) return i to 3
                if (i + 3 < input.size && input[i + 2].toInt() == 0 && input[i + 3].toInt() == 1) {
                    return i to 4
                }
            }
            i++
        }
        return null
    }

    private fun isValidNalHeader(header: Byte): Boolean =
        (header.toInt() and 0x80) == 0 && (header.toInt() and 0x1f) in 1..31
}
