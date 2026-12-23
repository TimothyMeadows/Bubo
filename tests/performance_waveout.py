"""Explicit Windows playback device for the live performance test harnesses."""

import ctypes
from ctypes import wintypes
import os


MAX_BUFFER_FRAMES = 4096
BUFFER_SLOTS = 3
FRAME_BYTES = 2
TIME_SAMPLES = 2
TIME_BYTES = 4
WHDR_DONE = 1
WHDR_INQUEUE = 16
SYSTEM32_ONLY = 0x00000800


class WaveFormat(ctypes.Structure):
    _pack_ = 1
    _fields_ = [("format", wintypes.WORD), ("channels", wintypes.WORD),
                ("rate", wintypes.DWORD), ("byte_rate", wintypes.DWORD),
                ("frame_bytes", wintypes.WORD), ("bits", wintypes.WORD),
                ("extra_bytes", wintypes.WORD)]


class WaveOutCaps(ctypes.Structure):
    _fields_ = [("manufacturer", wintypes.WORD), ("product", wintypes.WORD),
                ("driver_version", wintypes.UINT), ("name", wintypes.WCHAR * 32),
                ("formats", wintypes.DWORD), ("channels", wintypes.WORD),
                ("reserved", wintypes.WORD), ("support", wintypes.DWORD)]


class WaveHeader(ctypes.Structure):
    _fields_ = [("samples", ctypes.c_void_p), ("length", wintypes.DWORD),
                ("recorded", wintypes.DWORD), ("user", ctypes.c_size_t),
                ("flags", wintypes.DWORD), ("loops", wintypes.DWORD),
                ("next", ctypes.c_void_p), ("reserved", ctypes.c_size_t)]


class MmTime(ctypes.Structure):
    # The leading DWORD aliases the samples and byte members of the 8-byte union.
    _fields_ = [("kind", wintypes.UINT), ("value", wintypes.DWORD), ("padding", wintypes.DWORD)]


def _api():
    library = ctypes.WinDLL("winmm.dll", winmode=SYSTEM32_ONLY)
    handle = ctypes.c_void_p
    uint = wintypes.UINT
    header = ctypes.POINTER(WaveHeader)
    arguments = {
        "waveOutGetNumDevs": [],
        "waveOutGetDevCapsW": [ctypes.c_size_t, ctypes.POINTER(WaveOutCaps), uint],
        "waveOutGetID": [handle, ctypes.POINTER(uint)],
        "waveOutOpen": [ctypes.POINTER(handle), uint, ctypes.POINTER(WaveFormat),
                        ctypes.c_size_t, ctypes.c_size_t, wintypes.DWORD],
        "waveOutPause": [handle],
        "waveOutRestart": [handle],
        "waveOutPrepareHeader": [handle, header, uint],
        "waveOutWrite": [handle, header, uint],
        "waveOutUnprepareHeader": [handle, header, uint],
        "waveOutGetPosition": [handle, ctypes.POINTER(MmTime), uint],
        "waveOutReset": [handle],
        "waveOutClose": [handle],
        "waveOutGetErrorTextW": [uint, wintypes.LPWSTR, uint],
    }
    for name, signature in arguments.items():
        function = getattr(library, name)
        function.argtypes = signature
        function.restype = uint
    return library


# Keep even a failed reset/close's native header and PCM buffers alive for the
# lifetime of the test process. Remove a sink only after the driver closes it.
_live_outputs = set()


class WaveOut:
    """Single-threaded bounded mono PCM playback with a real WinMM stream cursor."""

    def __init__(self, rate, device_index):
        if os.name != "nt":
            raise OSError("WinMM playback requires Windows.")
        if type(rate) is not int or not 8_000 <= rate <= 96_000:
            raise ValueError("The playback sample rate must be within the admitted 8–96 kHz range.")
        if type(device_index) is not int or device_index < 0:
            raise ValueError("Select an explicit nonnegative WinMM device index.")

        self._api = _api()
        self._handle = ctypes.c_void_p()
        self._slots = []
        self._submitted = 0
        self._position = 0
        if device_index >= self._api.waveOutGetNumDevs():
            raise ValueError(f"WinMM playback device {device_index} is unavailable.")
        caps = WaveOutCaps()
        self._call("waveOutGetDevCapsW", device_index, ctypes.byref(caps), ctypes.sizeof(caps))
        pcm = WaveFormat(1, 1, rate, rate * FRAME_BYTES, FRAME_BYTES, 16, 0)
        self._call("waveOutOpen", ctypes.byref(self._handle), device_index, ctypes.byref(pcm), 0, 0, 0)
        _live_outputs.add(self)
        try:
            self._call("waveOutPause", self._handle)
            opened_index = wintypes.UINT()
            self._call("waveOutGetID", self._handle, ctypes.byref(opened_index))
            opened_caps = WaveOutCaps()
            self._call("waveOutGetDevCapsW", self._handle.value, ctypes.byref(opened_caps), ctypes.sizeof(opened_caps))
            fields = ("manufacturer", "product", "driver_version", "name")
            if (opened_index.value != device_index or not opened_caps.name or
                    any(getattr(caps, field) != getattr(opened_caps, field) for field in fields)):
                raise OSError("The opened WinMM output no longer matches the selected endpoint.")
            self.identity = {"api": "winmm-waveout", "endpointIndex": opened_index.value,
                             "endpointName": opened_caps.name, "rate": rate}
        except OSError as error:
            try:
                self.close()
            except OSError as cleanup:
                error.add_note(str(cleanup))
            raise

    def _call(self, name, *arguments):
        result = getattr(self._api, name)(*arguments)
        if result:
            message = ctypes.create_unicode_buffer(256)
            result_text = self._api.waveOutGetErrorTextW(result, message, len(message))
            detail = f" ({message.value})" if not result_text and message.value else ""
            raise OSError(f"{name} failed with MMRESULT {result}{detail}.")

    def _require_open(self):
        if not self._handle.value:
            raise OSError("The WinMM playback device is closed.")

    def _retire_done(self, reset=False):
        for slot in self._slots[:]:
            header, _samples = slot
            if not header.flags & WHDR_INQUEUE and (reset or header.flags & WHDR_DONE):
                self._call("waveOutUnprepareHeader", self._handle, ctypes.byref(header), ctypes.sizeof(header))
                self._slots.remove(slot)

    @property
    def available(self):
        self._require_open()
        self._retire_done()
        return len(self._slots) < BUFFER_SLOTS

    def submit(self, samples):
        """Queue a block of finite normalized mono samples as signed PCM16."""
        count = len(samples)
        if not 0 < count <= MAX_BUFFER_FRAMES:
            raise ValueError(f"A playback buffer must have 1 to {MAX_BUFFER_FRAMES} frames.")
        if self._submitted + count > 0xFFFFFFFF // FRAME_BYTES:
            raise ValueError("The stream would exceed the WinMM position counter.")
        if not self.available:
            raise BufferError("All WinMM playback buffer slots are in use.")
        pcm = (ctypes.c_int16 * count)()
        for index, value in enumerate(samples):
            if type(value) not in (int, float) or not -1 <= value <= 1:
                raise ValueError("Playback samples must be finite and within [-1, 1].")
            pcm[index] = min(32767, round(value * 32768))
        header = WaveHeader(ctypes.addressof(pcm), ctypes.sizeof(pcm))
        size = ctypes.sizeof(header)
        self._call("waveOutPrepareHeader", self._handle, ctypes.byref(header), size)
        self._slots.append((header, pcm))
        self._call("waveOutWrite", self._handle, ctypes.byref(header), size)
        self._submitted += count

    def position(self):
        """Return device-reported stream frames, rejecting imprecise time formats."""
        self._require_open()
        timestamp = MmTime(TIME_SAMPLES)
        self._call("waveOutGetPosition", self._handle, ctypes.byref(timestamp), ctypes.sizeof(timestamp))
        if timestamp.kind == TIME_SAMPLES:
            position = timestamp.value
        elif timestamp.kind == TIME_BYTES and timestamp.value % FRAME_BYTES == 0:
            position = timestamp.value // FRAME_BYTES
        else:
            raise OSError(f"WinMM returned non-frame-aligned position type {timestamp.kind}.")
        if not self._position <= position <= self._submitted:
            raise OSError("WinMM position regressed or exceeded the submitted stream.")
        self._position = position
        return position

    def start(self):
        self._require_open()
        self._call("waveOutRestart", self._handle)

    def _reset(self):
        self._call("waveOutReset", self._handle)
        self._retire_done(reset=True)
        if self._slots:
            raise OSError("WinMM reset left playback buffers in use.")
        self._submitted = self._position = 0

    def stop(self):
        """Return the pre-reset cursor and retire the playback queue."""
        self._require_open()
        self._call("waveOutPause", self._handle)
        position = self.position()
        header_in_queue = any(header.flags & WHDR_INQUEUE for header, _ in self._slots)
        self._reset()
        self._call("waveOutPause", self._handle)
        self.position()  # A reset stream accepts only a zero device cursor.
        return position, header_in_queue

    def close(self):
        if self._handle.value:
            self._reset()
            self._call("waveOutClose", self._handle)
            self._handle = ctypes.c_void_p()
            _live_outputs.remove(self)

    def __enter__(self):
        return self

    def __exit__(self, kind, error, traceback):
        try:
            self.close()
        except OSError as cleanup:
            if error is None:
                raise
            error.add_note(str(cleanup))
