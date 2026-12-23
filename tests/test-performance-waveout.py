"""Deterministic WinMM playback probe tests. No native audio API is loaded."""

import gc
from types import SimpleNamespace
import unittest
from unittest.mock import patch
import weakref

import performance_waveout as waveout


class FakeWinMm:
    HANDLE = 0x12345678

    def __init__(self):
        self.ops = []
        self.opened_index = 0
        self.opened_name = "Test speakers"
        self.paused = False
        self.cursor = (waveout.TIME_SAMPLES, 0)
        self.headers = {}
        self.write_error = self.reset_error = self.unprepare_error = 0

    def waveOutGetNumDevs(self):
        return 1

    def waveOutGetDevCapsW(self, endpoint, caps, _size):
        self.ops.append(("caps", endpoint))
        caps._obj.name = self.opened_name if endpoint == self.HANDLE else "Test speakers"
        return 0

    def waveOutOpen(self, handle, endpoint, _format, _callback, _instance, _flags):
        self.ops.append(("open", endpoint))
        handle._obj.value = self.HANDLE
        return 0

    def waveOutGetID(self, _handle, endpoint):
        endpoint._obj.value = self.opened_index
        return 0

    def waveOutPause(self, handle):
        self.ops.append(("pause", handle.value))
        self.paused = True
        return 0

    def waveOutRestart(self, handle):
        self.ops.append(("restart", handle.value))
        self.paused = False
        return 0

    def waveOutGetPosition(self, _handle, stamp, _size):
        self.ops.append(("position", self.paused))
        stamp._obj.kind, stamp._obj.value = self.cursor
        return 0

    def waveOutPrepareHeader(self, _handle, header, _size):
        self.headers[id(header._obj)] = weakref.ref(header._obj)
        return 0

    def waveOutWrite(self, _handle, header, _size):
        self.ops.append(("write", self.paused))
        if not self.write_error:
            header._obj.flags = waveout.WHDR_INQUEUE
        return self.write_error

    def waveOutReset(self, handle):
        self.ops.append(("reset", handle.value))
        if not self.reset_error:
            self.cursor = (waveout.TIME_SAMPLES, 0)
            for ref in self.headers.values():
                ref().flags = waveout.WHDR_DONE
        return self.reset_error

    def waveOutUnprepareHeader(self, handle, header, _size):
        self.ops.append(("unprepare", handle.value))
        if not self.unprepare_error:
            del self.headers[id(header._obj)]
        return self.unprepare_error

    def waveOutClose(self, handle):
        self.ops.append(("close", handle.value))
        return 0

    def waveOutGetErrorTextW(self, _result, message, _size):
        message.value = "Injected fixture failure"
        return 0


class WaveOutTests(unittest.TestCase):
    def setUp(self):
        self.api = FakeWinMm()
        self.enterContext(patch.object(waveout, "os", SimpleNamespace(name="nt")))
        self.enterContext(patch.object(waveout, "_api", return_value=self.api))

    def device(self):
        device = waveout.WaveOut(16_000, 0)
        self.addCleanup(device.close)
        return device

    def test_rejects_changed_endpoint_and_closes_only_the_opened_handle(self):
        for index, name in ((1, "Test speakers"), (0, "Another endpoint")):
            with self.subTest(index=index, name=name):
                self.api.opened_index = index
                self.api.opened_name = name
                self.api.ops.clear()
                ownership = set(waveout._live_outputs)

                with self.assertRaisesRegex(OSError, "no longer matches the selected endpoint"):
                    waveout.WaveOut(16_000, 0)

                self.assertEqual(self.api.ops, [
                    ("caps", 0), ("open", 0), ("pause", FakeWinMm.HANDLE),
                    ("caps", FakeWinMm.HANDLE), ("reset", FakeWinMm.HANDLE), ("close", FakeWinMm.HANDLE),
                ])
                self.assertEqual(waveout._live_outputs, ownership)

    def test_accepts_frame_aligned_byte_cursor_and_rejects_invalid_positions(self):
        device = self.device()
        device.submit([0] * 4)
        self.api.cursor = (waveout.TIME_BYTES, 4)
        self.assertEqual(device.position(), 2)

        for cursor, error in (
            ((waveout.TIME_BYTES, 5), "non-frame-aligned"),
            ((1, 2), "non-frame-aligned"),
            ((waveout.TIME_SAMPLES, 5), "exceeded"),
            ((waveout.TIME_SAMPLES, 1), "regressed"),
        ):
            with self.subTest(cursor=cursor):
                self.api.cursor = cursor
                with self.assertRaisesRegex(OSError, error):
                    device.position()
        self.api.cursor = (waveout.TIME_SAMPLES, 4)
        self.assertEqual(device.position(), 4)

    def test_samples_final_pause_position_and_pending_header_before_reset(self):
        device = self.device()
        device.submit([0] * 10)
        self.assertEqual(self.api.ops[-1], ("write", True))
        self.assertEqual(device.position(), 0)
        device.start()
        self.api.cursor = (waveout.TIME_SAMPLES, 3)
        self.api.ops.clear()

        self.assertEqual(device.stop(), (3, True))

        self.assertEqual(self.api.ops, [
            ("pause", FakeWinMm.HANDLE), ("position", True), ("reset", FakeWinMm.HANDLE),
            ("unprepare", FakeWinMm.HANDLE), ("pause", FakeWinMm.HANDLE), ("position", True),
        ])
        self.assertFalse(self.api.headers)
        self.assertTrue(device.available)
        self.assertEqual(device.position(), 0)

    def test_failed_write_and_cleanup_keep_buffers_until_unprepared(self):
        device = self.device()
        self.api.write_error = 1
        with self.assertRaisesRegex(OSError, "waveOutWrite failed"):
            device.submit([1, -1, 0.5, -0.5])
        [(header, pcm)] = device._slots
        header_ref, pcm_ref = weakref.ref(header), weakref.ref(pcm)
        del header, pcm

        self.api.reset_error = 1
        with self.assertRaisesRegex(OSError, "waveOutReset failed"):
            device.close()
        gc.collect()
        self.assertIsNotNone(header_ref())
        self.assertEqual(list(pcm_ref()), [32767, -32768, 16384, -16384])
        self.assertIn(device, waveout._live_outputs)
        self.assertNotIn(("unprepare", FakeWinMm.HANDLE), self.api.ops)

        self.api.reset_error = 0
        self.api.unprepare_error = 1
        with self.assertRaisesRegex(OSError, "waveOutUnprepareHeader failed"):
            device.close()
        self.assertTrue(self.api.headers)
        self.assertIsNotNone(pcm_ref())
        self.assertNotIn(("close", FakeWinMm.HANDLE), self.api.ops)

        self.api.unprepare_error = 0
        device.close()
        device.close()
        self.assertEqual(self.api.ops.count(("close", FakeWinMm.HANDLE)), 1)
        self.assertFalse(self.api.headers)
        self.assertNotIn(device, waveout._live_outputs)
        gc.collect()
        self.assertIsNone(header_ref())
        self.assertIsNone(pcm_ref())


if __name__ == "__main__":
    unittest.main(verbosity=2)
