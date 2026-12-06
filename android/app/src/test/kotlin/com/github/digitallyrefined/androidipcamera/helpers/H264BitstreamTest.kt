package com.github.digitallyrefined.androidipcamera.helpers

import org.junit.Assert.assertEquals
import org.junit.Test

class H264BitstreamTest {
    private val sps = bytes(0x67, 0x64, 0x00, 0x1f)
    private val pps = bytes(0x68, 0xee, 0x3c, 0x80)
    private val idr = bytes(0x65, 0x11, 0x22, 0x33)

    @Test
    fun `scans NAL types across mixed 3 and 4 byte start codes`() {
        val input = concat(bytes(0, 0, 1), sps, bytes(0, 0, 0, 1), pps, bytes(0, 0, 1), idr)

        val ranges = H264Bitstream.nalRanges(input)

        assertEquals(listOf(7, 8, 5), ranges.map { it.type })
        assertEquals(listOf(3, 4, 3), ranges.map { it.startCodeLength })
    }

    @Test
    fun `range boundaries exclude the start code and stop at the next one`() {
        val input = concat(bytes(0, 0, 0, 1), sps, bytes(0, 0, 1), pps)

        val ranges = H264Bitstream.nalRanges(input)

        // first NAL payload starts right after the 4-byte code; ends where the next code begins
        assertEquals(4 to 8, ranges[0].start to ranges[0].end)
        assertEquals(0, ranges[0].startCodeStart)
        // second NAL payload starts after its 3-byte code; runs to end of input
        assertEquals(11 to 15, ranges[1].start to ranges[1].end)
        assertEquals(8, ranges[1].startCodeStart)
    }

    @Test
    fun `range extraction matches how DisplayActivity slices SPS and PPS`() {
        // Production (DisplayActivity.extractSpsPps) copies startCodeStart..end so the csd bytes
        // keep their Annex-B start code; the bare payload lives at start..end.
        val input = concat(bytes(0, 0, 0, 1), sps, bytes(0, 0, 1), pps)

        val ranges = H264Bitstream.nalRanges(input)

        assertArrayEquals(concat(bytes(0, 0, 0, 1), sps), input.copyOfRange(ranges[0].startCodeStart, ranges[0].end))
        assertArrayEquals(concat(bytes(0, 0, 1), pps), input.copyOfRange(ranges[1].startCodeStart, ranges[1].end))
        assertArrayEquals(sps, input.copyOfRange(ranges[0].start, ranges[0].end))
        assertArrayEquals(pps, input.copyOfRange(ranges[1].start, ranges[1].end))
    }

    @Test
    fun `malformed input yields an empty list`() {
        // no start code
        assertEquals(emptyList<H264Bitstream.NalRange>(), H264Bitstream.nalRanges(bytes(0x67, 1, 2, 3)))
        // forbidden_zero_bit set in NAL header
        assertEquals(emptyList<H264Bitstream.NalRange>(), H264Bitstream.nalRanges(bytes(0, 0, 1, 0xE7)))
        // nal_unit_type 0 is invalid
        assertEquals(emptyList<H264Bitstream.NalRange>(), H264Bitstream.nalRanges(bytes(0, 0, 1, 0x00, 1)))
        // non-zero garbage before the leading start code
        assertEquals(emptyList<H264Bitstream.NalRange>(), H264Bitstream.nalRanges(concat(bytes(0x55), bytes(0, 0, 1), sps)))
        // empty
        assertEquals(emptyList<H264Bitstream.NalRange>(), H264Bitstream.nalRanges(byteArrayOf()))
    }

    private fun assertArrayEquals(expected: ByteArray, actual: ByteArray) =
        assertEquals(expected.toList(), actual.toList())

    private fun bytes(vararg values: Int): ByteArray = ByteArray(values.size) { values[it].toByte() }

    private fun concat(vararg arrays: ByteArray): ByteArray {
        val result = ByteArray(arrays.sumOf { it.size })
        var offset = 0
        for (array in arrays) {
            array.copyInto(result, offset)
            offset += array.size
        }
        return result
    }
}
