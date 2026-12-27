"""Current-user Windows DPAPI. No account names in paths or cleartext temp files."""
import ctypes as ct
from ctypes import wintypes as win
import json
import os
from pathlib import Path
from tempfile import NamedTemporaryFile

HOME = Path(os.environ["LOCALAPPDATA"]) / "WindowsCalendar.RemindersProbe"
REGIONS = {"CN": "中国大陆", "US": "美国"}


class Blob(ct.Structure):
    _fields_ = [("size", win.DWORD), ("data", ct.c_void_p)]

    @classmethod
    def of(cls, data):
        return cls(len(data), ct.cast(ct.c_char_p(data), ct.c_void_p))


def protect(region, raw, *, decrypt=False):
    """Bind each ciphertext to its role as well as the Windows user."""
    if region not in REGIONS:
        raise ValueError()
    crypt = ct.WinDLL("crypt32", use_last_error=True)
    func = crypt.CryptUnprotectData if decrypt else crypt.CryptProtectData
    ptr = ct.POINTER(Blob)
    func.argtypes = [ptr, ct.c_void_p, ptr, ct.c_void_p, ct.c_void_p, win.DWORD, ptr]
    func.restype = win.BOOL
    data = Blob.of(raw)
    context = Blob.of(("RemindersProbe.v1." + region).encode("ascii"))
    result = Blob()
    # CRYPTPROTECT_UI_FORBIDDEN, without CRYPTPROTECT_LOCAL_MACHINE.
    if not func(ct.byref(data), None, ct.byref(context), None, None, 1, ct.byref(result)):
        raise ct.WinError(ct.get_last_error())
    try:
        return ct.string_at(result.data, result.size)
    finally:
        ct.memset(result.data, 0, result.size)
        free = ct.WinDLL("kernel32").LocalFree
        free.argtypes = [ct.c_void_p]
        free.restype = ct.c_void_p
        free(result.data)


def write_atomic(path, payload):
    path.parent.mkdir(parents=True, exist_ok=True)
    temp = NamedTemporaryFile(dir=path.parent, delete=False)
    try:
        with temp:
            temp.write(payload)
            temp.flush()
            os.fsync(temp.fileno())
        os.replace(temp.name, path)
    finally:
        Path(temp.name).unlink(missing_ok=True)


def session_file(region):
    if region not in REGIONS:
        raise ValueError()
    return HOME / f"{region}.dpapi"


def save(region, state):
    raw = json.dumps(state, ensure_ascii=False).encode("utf-8")
    sealed = protect(region, raw)
    if protect(region, sealed, decrypt=True) != raw:
        raise ValueError()
    write_atomic(session_file(region), sealed)


def load(region):
    return json.loads(protect(region, session_file(region).read_bytes(), decrypt=True))
