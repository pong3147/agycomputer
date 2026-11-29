#!/usr/bin/env python3
"""
Thin compatibility shim forwarding legacy server.py invocations
to the native .NET 10 Window2 ComputerUseServer.exe binary.
"""
import os
import subprocess
import sys

BIN_PATH = os.path.join(os.path.dirname(os.path.abspath(__file__)), "bin", "ComputerUseServer.exe")


def main():
    if not os.path.exists(BIN_PATH):
        sys.stderr.write(f"ComputerUseServer.exe not found at {BIN_PATH}\n")
        sys.exit(1)
    cmd = [BIN_PATH] + sys.argv[1:]
    proc = subprocess.run(cmd)
    sys.exit(proc.returncode)


if __name__ == "__main__":
    main()
