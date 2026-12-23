#!/usr/bin/env python3
"""
Sync and compile Android Vulkan compute shaders (.comp -> .spv) for
projectFrameCut.AndroidWorker without requiring runtime shaderc.

Usage:
    python tools/compile_android_vulkan_shaders.py
    python tools/compile_android_vulkan_shaders.py --sync-only
    python tools/compile_android_vulkan_shaders.py --compiler /path/to/glslc
"""

from __future__ import annotations

import argparse
import os
import re
import shutil
import struct
import subprocess
import sys
from pathlib import Path

ROOT = Path(__file__).resolve().parents[1]
HWACCEL_ROOT = ROOT / "projectFrameCut.Render.HwAccelEngine"
RESIDENT_SHADERS_CS = HWACCEL_ROOT / "Effect" / "ResidentShaders.cs"
SHADER_DIR = HWACCEL_ROOT / "Platforms" / "Android" / "Shaders"
SHADERS = ("resident.comp", "vector_rasterizer.comp")
SPIRV_MAGIC = 0x07230203


def extract_resident_vulkan_shader() -> str:
    text = RESIDENT_SHADERS_CS.read_text(encoding="utf-8-sig")
    ext_match = re.search(r'private const string Extensions = "([^"]*)";', text)
    glsl_match = re.search(r'private const string Glsl = """\r?\n(.*?)\r?\n""";', text, re.S)
    if not ext_match or not glsl_match:
        raise RuntimeError(f"Could not parse Extensions/Glsl from {RESIDENT_SHADERS_CS}")
    extensions = ext_match.group(1).replace("\\n", "\n")
    glsl = glsl_match.group(1)
    return "#version 450\n" + extensions + glsl + "\n"


def sync_resident_shader() -> Path:
    SHADER_DIR.mkdir(parents=True, exist_ok=True)
    target = SHADER_DIR / "resident.comp"
    source = extract_resident_vulkan_shader()
    target.write_text(source, encoding="utf-8", newline="\n")
    print(f"[sync] Wrote {target.relative_to(ROOT)} ({len(source)} bytes)")
    return target


def find_compiler(explicit: str | None) -> tuple[str, str]:
    """Return (kind, executable_path) where kind is 'glslc' or 'glslangValidator'."""
    if explicit:
        path = Path(explicit)
        if not path.is_file():
            raise FileNotFoundError(f"Specified shader compiler not found: {explicit}")
        kind = "glslangValidator" if "glslang" in path.name.lower() else "glslc"
        return kind, str(path)

    for candidate in ("glslc", "glslangValidator"):
        found = shutil.which(candidate)
        if found:
            return candidate, found

    ndk_roots: list[Path] = []
    for env_name in ("ANDROID_NDK_HOME", "ANDROID_NDK_ROOT", "ANDROID_NDK", "NDK_HOME"):
        value = os.environ.get(env_name)
        if value:
            ndk_roots.append(Path(value))

    for env_name in ("ANDROID_HOME", "ANDROID_SDK_ROOT"):
        value = os.environ.get(env_name)
        if value:
            ndk_parent = Path(value) / "ndk"
            if ndk_parent.is_dir():
                ndk_roots.extend(sorted(ndk_parent.iterdir(), reverse=True))

    exe_suffix = ".exe" if os.name == "nt" else ""
    for ndk in ndk_roots:
        prebuilt = ndk / "shader-tools"
        if not prebuilt.is_dir():
            continue
        for plat in sorted(prebuilt.iterdir()):
            glslc = plat / f"glslc{exe_suffix}"
            if glslc.is_file():
                return "glslc", str(glslc)

    raise RuntimeError(
        "No SPIR-V compiler (glslc or glslangValidator) was found.\n"
        "Install the Android NDK (provides shader-tools/*/glslc) or the Vulkan SDK, "
        "set ANDROID_NDK_HOME / add glslc to PATH, or pass --compiler <path>."
    )


def validate_spirv(spv_path: Path) -> None:
    data = spv_path.read_bytes()
    if len(data) < 20 or len(data) % 4 != 0:
        raise RuntimeError(f"Invalid SPIR-V output size for {spv_path}: {len(data)} bytes")
    magic = struct.unpack_from("<I", data, 0)[0]
    if magic != SPIRV_MAGIC:
        raise RuntimeError(f"Invalid SPIR-V magic header in {spv_path}: 0x{magic:08X}")


def compile_shader(kind: str, compiler: str, src: Path, dst: Path) -> None:
    if kind == "glslc":
        cmd = [compiler, "--target-env=vulkan1.1", "-O", "-fshader-stage=compute", str(src), "-o", str(dst)]
    else:
        cmd = [compiler, "-V", "--target-env", "vulkan1.1", "-S", "comp", str(src), "-o", str(dst)]
    print(f"[compile] {' '.join(cmd)}")
    subprocess.run(cmd, check=True)
    validate_spirv(dst)
    print(f"[ok] {dst.relative_to(ROOT)} ({dst.stat().st_size} bytes)")


def main() -> int:
    parser = argparse.ArgumentParser(description="Sync and compile Android Vulkan compute shaders to SPIR-V.")
    parser.add_argument("--sync-only", action="store_true", help="Only regenerate resident.comp from ResidentShaders.cs.")
    parser.add_argument("--compiler", help="Explicit path to glslc or glslangValidator.")
    args = parser.parse_args()

    sync_resident_shader()
    if args.sync_only:
        return 0

    try:
        kind, compiler = find_compiler(args.compiler)
    except RuntimeError as exc:
        print(f"ERROR: {exc}", file=sys.stderr)
        return 1

    print(f"[info] Using {kind}: {compiler}")
    for name in SHADERS:
        src = SHADER_DIR / name
        if not src.is_file():
            print(f"ERROR: Missing shader source: {src}", file=sys.stderr)
            return 1
        dst = src.with_suffix(".comp.spv")
        compile_shader(kind, compiler, src, dst)

    print("[done] All Android Vulkan shaders compiled successfully.")
    return 0


if __name__ == "__main__":
    raise SystemExit(main())
