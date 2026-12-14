"""Runs every check listed in tests/tests.json.

Usage: python tests/run.py [--strict] [--only TEXT]

Each entry is either {"name", "cmd": [...], "cwd"?, "requires"?: [tools]}
or {"name", "cxx": [sources], "include"?: [dirs], "libs"?: [windows libs]}, which is compiled as C++20 and run.
An entry whose tools are missing is reported as SKIP. With --strict a skip fails the run,
unless the entry sets "optional": "reason it may be unavailable".
"""
import argparse
import json
import os
import pathlib
import shutil
import subprocess
import sys
import tempfile

ROOT = pathlib.Path(__file__).resolve().parent.parent
TIMEOUT = 900


def find_msvc():
    base = os.environ.get("ProgramFiles(x86)")
    vswhere = pathlib.Path(base or "", "Microsoft Visual Studio", "Installer", "vswhere.exe")
    if not base or not vswhere.is_file():
        return None
    found = subprocess.run(
        [str(vswhere), "-latest", "-products", "*", "-find", r"VC\Auxiliary\Build\vcvars64.bat"],
        capture_output=True, text=True).stdout.strip()
    return found.splitlines()[0] if found else None


def run(cmd, cwd, shell=False):
    env = {**os.environ, "PYTHONDONTWRITEBYTECODE": "1", "PYTHONUTF8": "1"}
    done = subprocess.run(cmd, cwd=cwd, shell=shell, env=env, timeout=TIMEOUT,
                          stdout=subprocess.PIPE, stderr=subprocess.STDOUT,
                          text=True, encoding="utf-8", errors="replace")
    return done.returncode, done.stdout


def run_cxx(step):
    sources = [str(ROOT / s) for s in step["cxx"]]
    includes = [str(ROOT / i) for i in step.get("include", [])]
    compiler = shutil.which("g++") or shutil.which("clang++")
    with tempfile.TemporaryDirectory() as tmp:
        exe = str(pathlib.Path(tmp, "check.exe"))
        if compiler:
            cmd = [compiler, "-std=c++20", "-O2", "-Wall", "-Wextra", "-Werror", "-pthread"]
            code, out = run(cmd + [f"-I{i}" for i in includes] + sources + ["-o", exe], tmp)
        else:
            vcvars = find_msvc()
            if not vcvars:
                return None, "needs g++, clang++ or MSVC"
            flags = ["/nologo", "/std:c++20", "/O2", "/W4", "/WX", "/EHsc", "/permissive-", "/utf-8"]
            args = flags + [f"/I{i}" for i in includes] + sources + [f"/Fe{exe}"] + step.get("libs", [])
            line = f'call "{vcvars}" >nul && cl ' + " ".join(f'"{a}"' for a in args)
            code, out = run(line, tmp, shell=True)
        return run([exe], ROOT) if code == 0 else (code, out)


def run_step(step):
    missing = [t for t in step.get("requires", []) if not shutil.which(t)]
    if missing:
        return None, "missing " + ", ".join(missing)
    if "cxx" in step:
        return run_cxx(step)
    cmd = list(step["cmd"])
    if cmd[0] == "python":
        cmd[0] = sys.executable
    else:
        found = shutil.which(cmd[0])
        if not found:
            return None, "missing " + cmd[0]
        cmd[0] = found
    return run(cmd, ROOT / step.get("cwd", "."))


def main():
    parser = argparse.ArgumentParser()
    parser.add_argument("--strict", action="store_true")
    parser.add_argument("--only", default="")
    options = parser.parse_args()
    failed = 0
    for step in json.loads((ROOT / "tests" / "tests.json").read_text(encoding="utf-8")):
        if options.only not in step["name"]:
            continue
        try:
            code, out = run_step(step)
        except subprocess.TimeoutExpired:
            code, out = 1, f"timed out after {TIMEOUT} s"
        if code is None:
            bad = options.strict and not step.get("optional")
            print(f"{'FAIL' if bad else 'SKIP'}  {step['name']} ({out})")
            failed += bad
        elif code:
            print(f"FAIL  {step['name']}\n{out}")
            failed += 1
        else:
            print(f"PASS  {step['name']}")
    return 1 if failed else 0


if __name__ == "__main__":
    sys.exit(main())
