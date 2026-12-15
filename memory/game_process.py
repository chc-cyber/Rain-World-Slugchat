"""Validate and wait for the Windows process announced by the native mod."""

from contextlib import contextmanager
import ctypes as ct
from ctypes import wintypes as win
from functools import lru_cache
from pathlib import PureWindowsPath


ALREADY_EXISTS = 183
QUERY_AND_WAIT = 0x1000 | 0x100000  # PROCESS_QUERY_LIMITED_INFORMATION | SYNCHRONIZE
WAIT_OBJECT_0 = 0
WAIT_TIMEOUT = 258
INFINITE = 0xffffffff
GAME_IMAGE = "rainworld.exe"


def _function(library, name, result, *arguments):
    function = getattr(library, name)
    function.restype = result
    function.argtypes = arguments
    return function


class _Windows:
    def __init__(self):
        kernel = ct.WinDLL("kernel32", use_last_error=True)
        dword_ref = ct.POINTER(win.DWORD)
        filetime_ref = ct.POINTER(win.FILETIME)
        self.open_process = _function(kernel, "OpenProcess", win.HANDLE, win.DWORD, win.BOOL, win.DWORD)
        self.close_handle = _function(kernel, "CloseHandle", win.BOOL, win.HANDLE)
        self.process_image = _function(kernel, "QueryFullProcessImageNameW", win.BOOL, win.HANDLE, win.DWORD,
                                       win.LPWSTR, dword_ref)
        self.process_times = _function(kernel, "GetProcessTimes", win.BOOL, win.HANDLE,
                                       filetime_ref, filetime_ref, filetime_ref, filetime_ref)
        self.wait = _function(kernel, "WaitForSingleObject", win.DWORD, win.HANDLE, win.DWORD)
        self.create_mutex = _function(kernel, "CreateMutexW", win.HANDLE, ct.c_void_p, win.BOOL, win.LPCWSTR)


@lru_cache(maxsize=1)
def _windows():
    return _Windows()


@contextmanager
def process_handle(pid):
    windows = _windows()
    handle = windows.open_process(QUERY_AND_WAIT, False, pid)
    try:
        yield handle
    finally:
        if handle:
            windows.close_handle(handle)


def _game_creation_time(handle):
    windows = _windows()
    image = ct.create_unicode_buffer(32768)
    size = win.DWORD(len(image))
    if not windows.process_image(handle, 0, image, ct.byref(size)):
        raise ct.WinError(ct.get_last_error())
    if PureWindowsPath(image.value).name.casefold() != GAME_IMAGE:
        return None
    created, exited, kernel, user = (win.FILETIME() for _ in range(4))
    if not windows.process_times(handle, ct.byref(created), ct.byref(exited), ct.byref(kernel), ct.byref(user)):
        raise ct.WinError(ct.get_last_error())
    return (created.dwHighDateTime << 32) | created.dwLowDateTime


def game_identity(pid):
    with process_handle(pid) as handle:
        if handle and _windows().wait(handle, 0) == WAIT_TIMEOUT:
            started = _game_creation_time(handle)
            if started is not None:
                return pid, started
    return None


def wait_for_game_exit(pid, started):
    with process_handle(pid) as handle:
        if not handle or _game_creation_time(handle) != started:
            return False
        result = _windows().wait(handle, INFINITE)
        if result != WAIT_OBJECT_0:
            raise ct.WinError(ct.get_last_error())
        return True


@contextmanager
def unique_watcher(name):
    windows = _windows()
    ct.set_last_error(0)
    mutex = windows.create_mutex(None, False, name)
    error = ct.get_last_error()
    if not mutex:
        raise ct.WinError(error)
    try:
        yield error != ALREADY_EXISTS
    finally:
        windows.close_handle(mutex)
