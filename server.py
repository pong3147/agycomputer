#!/usr/bin/env python3
"""
Thin compatibility shim forwarding legacy server.py invocations
to the native .NET 10 Windows ComputerUseServer.exe binary.
"""
import ctypes
from ctypes import wintypes
import os
import signal
import subprocess
import sys

BIN_PATH = os.path.join(os.path.dirname(os.path.abspath(__file__)), "bin", "ComputerUseServer.exe")

JOB_OBJECT_EXTENDED_LIMIT_INFORMATION_CLASS = 9
JOB_OBJECT_LIMIT_KILL_ON_JOB_CLOSE = 0x00002000


class _JOBOBJECT_BASIC_LIMIT_INFORMATION(ctypes.Structure):
    _fields_ = [
        ("PerProcessUserTimeLimit", ctypes.c_int64),
        ("PerJobUserTimeLimit", ctypes.c_int64),
        ("LimitFlags", wintypes.DWORD),
        ("MinimumWorkingSetSize", ctypes.c_size_t),
        ("MaximumWorkingSetSize", ctypes.c_size_t),
        ("ActiveProcessLimit", wintypes.DWORD),
        ("Affinity", ctypes.c_size_t),
        ("PriorityClass", wintypes.DWORD),
        ("SchedulingClass", wintypes.DWORD),
    ]


class _IO_COUNTERS(ctypes.Structure):
    _fields_ = [
        ("ReadOperationCount", ctypes.c_uint64),
        ("WriteOperationCount", ctypes.c_uint64),
        ("OtherOperationCount", ctypes.c_uint64),
        ("ReadTransferCount", ctypes.c_uint64),
        ("WriteTransferCount", ctypes.c_uint64),
        ("OtherTransferCount", ctypes.c_uint64),
    ]


class _JOBOBJECT_EXTENDED_LIMIT_INFORMATION(ctypes.Structure):
    _fields_ = [
        ("BasicLimitInformation", _JOBOBJECT_BASIC_LIMIT_INFORMATION),
        ("IoInfo", _IO_COUNTERS),
        ("ProcessMemoryLimit", ctypes.c_size_t),
        ("JobMemoryLimit", ctypes.c_size_t),
        ("PeakProcessMemoryUsed", ctypes.c_size_t),
        ("PeakJobMemoryUsed", ctypes.c_size_t),
    ]


def _has_dotnet10_runtime(root: str) -> bool:
    if not root or not os.path.isdir(root):
        return False

    fxr_dir = os.path.join(root, "host", "fxr")
    netcore_dir = os.path.join(root, "shared", "Microsoft.NETCore.App")

    has_fxr = False
    if os.path.isdir(fxr_dir):
        try:
            for name in os.listdir(fxr_dir):
                major = name.split(".", 1)[0]
                if major.isascii() and major.isdigit() and int(major) >= 10:
                    has_fxr = True
                    break
        except OSError:
            pass

    has_netcore10 = False
    if os.path.isdir(netcore_dir):
        try:
            has_netcore10 = any(name.startswith("10.") for name in os.listdir(netcore_dir))
        except OSError:
            pass

    return has_fxr and has_netcore10


def build_child_env(base_env: dict[str, str] | None = None) -> dict[str, str]:
    env = dict(os.environ if base_env is None else base_env)
    if env.get("DOTNET_ROOT"):
        return env

    program_files = env.get("ProgramFiles") or env.get("PROGRAMFILES") or r"C:\Program Files"
    system_dotnet = os.path.join(program_files, "dotnet")
    if _has_dotnet10_runtime(system_dotnet):
        env["DOTNET_ROOT"] = system_dotnet
        return env

    home_dir = env.get("USERPROFILE") or os.path.expanduser("~")
    user_dotnet = os.path.join(home_dir, ".dotnet")
    if _has_dotnet10_runtime(user_dotnet):
        env["DOTNET_ROOT"] = user_dotnet

    return env


def create_kill_on_close_job():
    """Create a Windows Job Object configured with JOB_OBJECT_LIMIT_KILL_ON_JOB_CLOSE."""
    if os.name != "nt":
        return None

    kernel32 = ctypes.WinDLL("kernel32", use_last_error=True)
    kernel32.CreateJobObjectW.argtypes = [wintypes.LPVOID, wintypes.LPCWSTR]
    kernel32.CreateJobObjectW.restype = wintypes.HANDLE
    kernel32.SetInformationJobObject.argtypes = [
        wintypes.HANDLE,
        ctypes.c_int,
        wintypes.LPVOID,
        wintypes.DWORD,
    ]
    kernel32.SetInformationJobObject.restype = wintypes.BOOL
    kernel32.CloseHandle.argtypes = [wintypes.HANDLE]
    kernel32.CloseHandle.restype = wintypes.BOOL

    job = kernel32.CreateJobObjectW(None, None)
    if not job:
        err = ctypes.get_last_error()
        raise OSError(err, f"CreateJobObjectW failed (winerr={err})")

    info = _JOBOBJECT_EXTENDED_LIMIT_INFORMATION()
    info.BasicLimitInformation.LimitFlags = JOB_OBJECT_LIMIT_KILL_ON_JOB_CLOSE
    ok = kernel32.SetInformationJobObject(
        job,
        JOB_OBJECT_EXTENDED_LIMIT_INFORMATION_CLASS,
        ctypes.byref(info),
        ctypes.sizeof(info),
    )
    if not ok:
        err = ctypes.get_last_error()
        kernel32.CloseHandle(job)
        raise OSError(err, f"SetInformationJobObject failed (winerr={err})")

    return job


def assign_process_to_job(job_handle, proc: subprocess.Popen) -> bool:
    """Attach a running child Popen handle to the Job Object on Windows."""
    if os.name != "nt" or not job_handle:
        return False

    kernel32 = ctypes.WinDLL("kernel32", use_last_error=True)
    kernel32.AssignProcessToJobObject.argtypes = [wintypes.HANDLE, wintypes.HANDLE]
    kernel32.AssignProcessToJobObject.restype = wintypes.BOOL

    ok = kernel32.AssignProcessToJobObject(job_handle, wintypes.HANDLE(int(proc._handle)))
    if not ok:
        err = ctypes.get_last_error()
        # Process may have already exited before assignment
        if proc.poll() is not None:
            return False
        raise OSError(err, f"AssignProcessToJobObject failed (winerr={err})")
    return True


def close_job_handle(job_handle) -> None:
    if os.name != "nt" or not job_handle:
        return
    kernel32 = ctypes.WinDLL("kernel32", use_last_error=True)
    kernel32.CloseHandle.argtypes = [wintypes.HANDLE]
    kernel32.CloseHandle.restype = wintypes.BOOL
    kernel32.CloseHandle(job_handle)


def resolve_forward_args(argv: list[str] | None = None) -> list[str]:
    raw = sys.argv[1:] if argv is None else list(argv)
    return raw if raw else ["--mcp"]


def run_with_job(cmd: list[str], env: dict[str, str] | None = None) -> int:
    job = None
    proc = None
    try:
        if os.name == "nt":
            job = create_kill_on_close_job()

        proc = subprocess.Popen(cmd, env=env)
        if job:
            try:
                assign_process_to_job(job, proc)
            except OSError as exc:
                sys.stderr.write(f"Warning: could not assign child to Job Object: {exc}\n")

        def _graceful_stop(child: subprocess.Popen, wait_timeout: float = 2.0) -> None:
            if child.poll() is not None:
                return
            # On Windows, proc.terminate() calls TerminateProcess immediately, bypassing child
            # shutdown hooks (ReleaseAllHeldInputs). Close stdin first so the MCP server can
            # drain on EOF and release held inputs cleanly before falling back to terminate/kill.
            if child.stdin is not None:
                try:
                    child.stdin.close()
                except OSError:
                    pass
            try:
                child.wait(timeout=wait_timeout)
                return
            except subprocess.TimeoutExpired:
                pass
            try:
                child.terminate()
                child.wait(timeout=1.5)
            except Exception:
                try:
                    child.kill()
                except OSError:
                    pass

        def _handle_sigterm(signum, frame):
            if proc is not None and proc.poll() is None:
                _graceful_stop(proc, wait_timeout=2.0)

        # Register SIGTERM handler; keep SIGINT flowing into KeyboardInterrupt so Ctrl+C
        # runs graceful shutdown instead of calling TerminateProcess directly on Windows.
        sigterm = getattr(signal, "SIGTERM", None)
        if sigterm is not None:
            try:
                signal.signal(sigterm, _handle_sigterm)
            except (ValueError, OSError):
                pass

        return proc.wait()
    except KeyboardInterrupt:
        if proc is not None and proc.poll() is None:
            _graceful_stop(proc, wait_timeout=2.0)
        return 130
    finally:
        if proc is not None and proc.poll() is None:
            try:
                proc.kill()
            except OSError:
                pass
        close_job_handle(job)


def main(argv: list[str] | None = None) -> None:
    if not os.path.exists(BIN_PATH):
        sys.stderr.write(f"ComputerUseServer.exe not found at {BIN_PATH}\n")
        sys.exit(1)
    cmd = [BIN_PATH] + resolve_forward_args(argv)
    rc = run_with_job(cmd, env=build_child_env())
    sys.exit(rc)


if __name__ == "__main__":
    main()
