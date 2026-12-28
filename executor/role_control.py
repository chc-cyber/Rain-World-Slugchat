"""Give each seat on a native bridge one MCP writer at a time."""

from functools import wraps
import os


def _claim_seat(port, slot):
    if os.name == "nt":
        import ctypes
        from ctypes import wintypes

        kernel = ctypes.WinDLL("kernel32", use_last_error=True)
        kernel.CreateMutexW.argtypes = (ctypes.c_void_p, wintypes.BOOL, wintypes.LPCWSTR)
        kernel.CreateMutexW.restype = wintypes.HANDLE
        kernel.CloseHandle.argtypes = (wintypes.HANDLE,)
        kernel.ReleaseMutex.argtypes = (wintypes.HANDLE,)
        handle = kernel.CreateMutexW(None, True, f"Local\\RainWorldSlugchatActor-{port}-slot-{slot}")
        error = ctypes.get_last_error()
        if not handle:
            raise ctypes.WinError(error)
        if error == 183:  # ERROR_ALREADY_EXISTS
            kernel.CloseHandle(handle)
            return None

        def release():
            kernel.ReleaseMutex(handle)
            kernel.CloseHandle(handle)

        return release

    import fcntl
    from pathlib import Path
    from tempfile import gettempdir

    lock = (Path(gettempdir()) / f"rain-world-slugchat-actor-{port}-slot-{slot}.lock").open("ab")
    try:
        fcntl.flock(lock.fileno(), fcntl.LOCK_EX | fcntl.LOCK_NB)
    except BlockingIOError:
        lock.close()
        return None
    except OSError:
        lock.close()
        raise
    return lock.close


class RoleControl:
    def __init__(self, port, slot):
        self.port = port
        self.slot = slot
        self.release_claim = None
        self.active_calls = 0
        self.accepted = False
        self.releasing = False

    def claim(self):
        if self.releasing:
            return "actor_releasing"
        if self.release_claim is None:
            self.release_claim = _claim_seat(self.port, self.slot)
            if self.release_claim is None:
                return "actor_in_use"
        return None

    async def write(self, tool, *args, **kwargs):
        if reason := self.claim():
            return {"status": "rejected", "reason": reason}
        self.active_calls += 1
        try:
            result = await tool(*args, **kwargs)
            if result.get("status") not in {"rejected", "unavailable", "not_bound"}:
                self.accepted = True
            return result
        finally:
            self.active_calls -= 1
            if not self.active_calls and not self.accepted:
                self.close()

    async def release(self, tool, *args, **kwargs):
        if self.active_calls or self.releasing:
            return {"status": "rejected", "reason": "actor_tools_in_flight"}
        self.releasing = True
        try:
            result = await tool(*args, **kwargs)
            if result.get("status") in {"released", "not_bound"}:
                self.close()
            return result
        finally:
            self.releasing = False

    def close(self):
        if self.release_claim is not None:
            self.release_claim()
            self.release_claim = None
        self.accepted = False


def control_actor_tool(tool, current_control, *, release=False):
    @wraps(tool)
    async def controlled(*args, **kwargs):
        control = current_control()
        if control is None:
            return await tool(*args, **kwargs)
        operation = control.release if release else control.write
        return await operation(tool, *args, **kwargs)

    return controlled
