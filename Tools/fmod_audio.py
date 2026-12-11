"""Inspect local audio through the FMOD library bundled with STAGE TOUR."""

import ctypes
from pathlib import Path


FMOD_VERSION = 0x00020314
FMOD_OUTPUTTYPE_NOSOUND = 2
FMOD_ACCURATETIME = 0x00004000
FMOD_TIMEUNIT_PCM = 2
FMOD_ERR_FORMAT = 19
FMOD_DLL = Path("StageTour_Data/Plugins/x86_64/fmodstudio.dll")


class AudioInspector:
    """Reuse one silent FMOD system for optional local duration probes."""

    def __init__(self, game_root):
        self.library = Path(game_root) / FMOD_DLL
        self.api = None
        self.system = ctypes.c_void_p()

    def __enter__(self):
        return self

    def __exit__(self, *_):
        self.close()

    def _call(self, name, *args):
        status = getattr(self.api, f"FMOD_{name}")(*args)
        if status == FMOD_ERR_FORMAT:
            raise ValueError("The bundled FMOD decoder could not read this audio format")
        if status:
            raise ValueError(f"FMOD_{name} failed with result {status}")

    def _open(self):
        if self.system:
            return
        if not hasattr(ctypes, "WinDLL"):
            raise ValueError("The bundled STAGE TOUR audio inspector requires 64-bit Windows")
        try:
            self.api = ctypes.WinDLL(str(self.library.resolve(strict=True)))
        except OSError as error:
            raise ValueError(f"Could not load the game's FMOD library: {self.library}") from error

        handle = ctypes.c_void_p
        pointer = ctypes.POINTER
        unsigned = ctypes.c_uint
        integer = ctypes.c_int
        functions = {
            "System_Create": (pointer(handle), unsigned),
            "System_SetOutput": (handle, integer),
            "System_Init": (handle, integer, unsigned, handle),
            "System_CreateStream": (handle, ctypes.c_char_p, unsigned, handle, pointer(handle)),
            "System_Release": (handle,),
            "Sound_GetLength": (handle, pointer(unsigned), unsigned),
            "Sound_GetDefaults": (handle, pointer(ctypes.c_float), pointer(integer)),
            "Sound_Release": (handle,),
        }
        for name, arguments in functions.items():
            function = getattr(self.api, f"FMOD_{name}")
            function.argtypes = arguments
            function.restype = integer

        try:
            self._call("System_Create", ctypes.byref(self.system), FMOD_VERSION)
            self._call("System_SetOutput", self.system, FMOD_OUTPUTTYPE_NOSOUND)
            self._call("System_Init", self.system, 8, 0, None)
        except BaseException:
            self.close()
            raise

    def close(self):
        system = self.system
        self.system = ctypes.c_void_p()
        if system:
            self._call("System_Release", system)

    def duration_us(self, path):
        file = Path(path).resolve(strict=True)
        if not file.is_file():
            raise ValueError(f"Choose a local audio file: {file}")
        self._open()

        sound = ctypes.c_void_p()
        try:
            self._call("System_CreateStream", self.system, str(file).encode("utf-8"),
                       FMOD_ACCURATETIME, None, ctypes.byref(sound))
            frames = ctypes.c_uint()
            sample_rate = ctypes.c_float()
            self._call("Sound_GetLength", sound, ctypes.byref(frames), FMOD_TIMEUNIT_PCM)
            self._call("Sound_GetDefaults", sound, ctypes.byref(sample_rate), None)
            if not frames.value or not sample_rate.value > 0:
                raise ValueError("FMOD returned an empty audio stream")
            return round(frames.value * 1_000_000 / sample_rate.value)
        finally:
            if sound:
                self._call("Sound_Release", sound)

    def duration_ms(self, path):
        return round(self.duration_us(path) / 1000)
