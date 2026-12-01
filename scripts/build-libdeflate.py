#!/usr/bin/env python3
# SPDX-License-Identifier: Apache-2.0
# Copyright 2026 TrueToneCap contributors
"""Build the deflate.dll that ships in src/TrueToneCap.Core/Resources/.

libdeflate is the optional native backend for the PNG/TIFF "Smallest" preset
(see src/TrueToneCap.Core/Encoding/DeflateZlib.cs). The app falls back to the
built-in zlib-ng when this DLL is missing or fails its self-check, so this
recipe is deliberately small and has no third-party dependencies.

Usage
-----
    git clone --depth 1 --branch v1.27 https://github.com/ebiggers/libdeflate.git <workdir>
    py scripts/build-libdeflate.py --workdir <workdir>

Output
------
    <builddir>/Release/deflate.dll

Then copy it to src/TrueToneCap.Core/Resources/deflate.dll, recompute the
SHA256/sizeBytes in Resources/tools-manifest.json, and rerun the relevant
unit/encoding suites.
"""
import argparse
import hashlib
import os
import shutil
import subprocess
import sys


def _sha256(path):
    h = hashlib.sha256()
    with open(path, "rb") as f:
        for chunk in iter(lambda: f.read(1024 * 1024), b""):
            h.update(chunk)
    return h.hexdigest()


def main():
    ap = argparse.ArgumentParser()
    ap.add_argument("--workdir", default=os.path.join(os.environ.get("TEMP", "."), "libdeflate-src"),
                    help="path to a libdeflate source checkout")
    ap.add_argument("--builddir", default=None,
                    help="build directory (default: <workdir>/build-msvc)")
    ap.add_argument("--configure-only", action="store_true")
    ap.add_argument("--build-only", action="store_true")
    args = ap.parse_args()

    src = os.path.abspath(args.workdir)
    header = os.path.join(src, "libdeflate.h")
    if not os.path.isfile(header):
        raise SystemExit("[FATAL] %s does not look like a libdeflate checkout" % src)

    version = None
    with open(header, "r", encoding="utf-8", errors="replace") as f:
        for line in f:
            if "LIBDEFLATE_VERSION_STRING" in line and '"' in line:
                version = line.split('"')[1]
                break
    if not version:
        raise SystemExit("[FATAL] LIBDEFLATE_VERSION_STRING not found in libdeflate.h")

    cmake = shutil.which("cmake")
    if cmake is None:
        raise SystemExit("[FATAL] cmake not found on PATH")

    build = os.path.abspath(args.builddir or os.path.join(src, "build-msvc"))
    os.makedirs(build, exist_ok=True)

    configure = [
        cmake, "-S", src, "-B", build,
        "-G", "Visual Studio 18 2026", "-A", "x64",
        "-DLIBDEFLATE_BUILD_SHARED_LIB=ON",
        "-DLIBDEFLATE_BUILD_STATIC_LIB=OFF",
        "-DLIBDEFLATE_BUILD_PROGRAMS=OFF",
        "-DLIBDEFLATE_BUILD_TESTS=OFF",
    ]
    if not args.build_only:
        print(">>> " + " ".join(configure))
        if subprocess.call(configure) != 0:
            raise SystemExit("[FATAL] configure failed")
        print("[OK] configure (libdeflate %s)" % version)
    if args.configure_only:
        return 0

    build_cmd = [cmake, "--build", build, "--config", "Release",
                 "--target", "libdeflate_shared", "--parallel"]
    print(">>> " + " ".join(build_cmd))
    if subprocess.call(build_cmd) != 0:
        raise SystemExit("[FATAL] build failed")

    dll = os.path.join(build, "Release", "deflate.dll")
    if not os.path.isfile(dll):
        raise SystemExit("[FATAL] build reported success but %s is missing" % dll)
    print("[OK] deflate.dll %s (%d bytes)" % (dll, os.path.getsize(dll)))
    print("     version %s" % version)
    print("     sha256  %s" % _sha256(dll))
    return 0


if __name__ == "__main__":
    sys.exit(main())
