#!/usr/bin/env python3
"""
Thin compatibility shim forwarding legacy server.py invocations
to the native .NET 10 Window2 ComputerUseServer.exe binary.
"""
import os
import subprocess
import sys

BIN_PATH = os.path.join(os.path.dirname(os.path.abspath(__file__)), "bin", "ComputerUseServer.exe")


def build_child_env() -> dict[str, str]:
    env = os.environ.copy()
    if not env.get("DOTNET_ROOT"):
        user_dotnet = os.path.expanduser("~/.dotnet")
        netcore_dir = os.path.join(user_dotnet, "shared", "Microsoft.NETCore.App")
        if os.path.isdir(netcore_dir):
            try:
                if any(name.startswith("10.") for name in os.listdir(netcore_dir)):
                    env["DOTNET_ROOT"] = user_dotnet
            except OSError:
                pass
    return env


def main():
    if not os.path.exists(BIN_PATH):
        sys.stderr.write(f"ComputerUseServer.exe not found at {BIN_PATH}\n")
        sys.exit(1)
    cmd = [BIN_PATH] + sys.argv[1:]
    proc = subprocess.run(cmd, env=build_child_env())
    sys.exit(proc.returncode)


if __name__ == "__main__":
    main()
