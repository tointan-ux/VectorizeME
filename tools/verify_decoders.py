#!/usr/bin/env python3
"""Check the in-repo decoders against PIL on every format they claim to support.

PIL writes the fixtures and PIL also provides the reference pixels, so the comparison is
"your decode vs an independent decode of the same file" -- not "your decode vs the pixels you
started with", which would hide an encoder/decoder pair that agrees on the same mistake.

Usage: verify_decoders.py <path-to-vme-cli> [--keep]
Exit code 1 if any format exceeds the tolerance.
"""
import io
import os
import subprocess
import sys
import tempfile

import numpy as np
from PIL import Image

# Calibrated: the decoders measure mean 0.00-0.02 and max 3 against PIL. These limits leave room for
# IDCT and chroma-upsampling differences while still catching a real regression.
MAX_MEAN = 0.05
MAX_PIXEL = 6


def source_images():
    """Deterministic fixtures: hard edges, a ramp, transparency, and flat colour."""
    w = h = 160
    rgb = np.zeros((h, w, 3), np.uint8)
    for y in range(h):
        for x in range(w):
            if x < 40:
                rgb[y, x] = (220, 40, 50)
            elif x < 80:
                rgb[y, x] = (40, 160, 70)
            elif x < 120:
                rgb[y, x] = (30, 60, 200)
            else:
                t = y / (h - 1)
                rgb[y, x] = (int(20 + 200 * t), int(10 + 120 * t), 90)
    # a few hard-edged blocks so a blur cannot hide
    rgb[20:50, 20:60] = (255, 255, 255)
    rgb[100:140, 110:150] = (0, 0, 0)

    rgba = np.dstack([rgb, np.full((h, w), 255, np.uint8)])
    yy, xx = np.mgrid[0:h, 0:w]
    d = np.sqrt((xx - w / 2) ** 2 + (yy - h / 2) ** 2)
    rgba[..., 3] = np.clip((90 - d) * 6, 0, 255).astype(np.uint8)   # soft circular alpha

    gray = np.asarray(Image.fromarray(rgb).convert("L"))

    return {
        "rgb": Image.fromarray(rgb, "RGB"),
        "rgba": Image.fromarray(rgba, "RGBA"),
        "gray": Image.fromarray(gray, "L"),
        "palette": Image.fromarray(rgb, "RGB").quantize(colors=16),
    }


def fixtures(tmp):
    """name -> path, for each format/subsumpling/quality we support."""
    src = source_images()
    out = {}
    expected = {}          # fixtures whose reference PIL cannot express (16-bit, hand-built headers)

    def save(img, name, **kw):
        p = os.path.join(tmp, name)
        img.save(p, **kw)
        out[name] = p

    rgb, rgba, gray, pal = src["rgb"], src["rgba"], src["gray"], src["palette"]

    save(rgb, "rgb.png")
    save(rgba, "alpha.png")
    save(gray, "gray.png")
    save(pal, "palette.png")
    save(rgb, "rgb.bmp")
    save(rgba, "alpha32.bmp")
    save(pal, "palette8.bmp")

    # packed sub-byte depths: PIL picks 1/2/4 bpp from the palette size, and 1-bit for mode "1"
    save(rgb.quantize(colors=2), "palette1.png")
    save(rgb.quantize(colors=4), "palette2.png")
    save(rgb.quantize(colors=16), "palette4.png")
    save(gray.convert("1"), "gray1.png")

    # palette with real transparency, and a 16-bit grayscale sample
    ptrans = pal.copy()
    ptrans.info["transparency"] = 0
    save(ptrans, "palette_trns.png", transparency=0)
    ramp = np.tile(np.arange(0, 256, 8, dtype=np.uint16).reshape(1, -1) * 257, (16, 32))
    # Image.frombytes, not fromarray(..., "I;16"): the mode argument moved in Pillow 13 and is gone
    # from some builds, which made this line fail only on CI.
    g16 = Image.frombytes("I;16", (ramp.shape[1], ramp.shape[0]), ramp.astype("<u2").tobytes())
    save(g16, "gray16.png")
    expected["gray16.png"] = np.dstack([(ramp >> 8).astype(np.uint8)] * 3)   # 8-bit preview of a 16-bit sample

    for sub, tag in ((0, "444"), (1, "422"), (2, "420")):
        for q in (85, 95):
            save(rgb, f"base_{tag}_q{q}.jpg", quality=q, subsampling=sub)
            save(rgb, f"prog_{tag}_q{q}.jpg", quality=q, subsampling=sub, progressive=True)
    save(gray, "base_gray_q90.jpg", quality=90)
    save(gray, "prog_gray_q90.jpg", quality=90, progressive=True)
    return out, expected


def v4_alpha_bmp(path):
    """A BITMAPV4HEADER bitmap with BI_BITFIELDS and a real alpha mask.

    PIL cannot write one (it emits a 40-byte header and drops alpha), so this is built by hand. The
    expected pixels are therefore the values written here, not PIL's reading — which is the point: the
    alpha-mask path gets exercised rather than assumed.
    """
    import struct

    w = h = 32
    px = np.zeros((h, w, 4), np.uint8)
    yy, xx = np.mgrid[0:h, 0:w]
    px[..., 0] = (xx * 8) % 256
    px[..., 1] = (yy * 8) % 256
    px[..., 2] = 128
    px[..., 3] = np.clip((xx - w / 2) * 16 + 128, 0, 255)     # real alpha ramp

    row = w * 4
    bgra = px[..., [2, 1, 0, 3]]                               # BMP is little-endian BGRA
    pixels = bytearray()
    for y in range(h - 1, -1, -1):                            # bottom-up
        line = bgra[y].tobytes()
        pixels += line + b"\x00" * ((4 - row % 4) % 4)

    dib = struct.pack("<IiiHHIIiiII", 108, w, h, 1, 32, 3, len(pixels), 2835, 2835, 0, 0)
    masks = struct.pack("<IIII", 0x00FF0000, 0x0000FF00, 0x000000FF, 0xFF000000)
    cstype = struct.pack("<I", 0x73524742)                    # 'sRGB'
    endpoints = b"\x00" * 36
    gamma = struct.pack("<III", 0, 0, 0)
    header = dib + masks + cstype + endpoints + gamma
    header = header[:108]
    header = header + b"\x00" * (108 - len(header))
    file_header = b"BM" + struct.pack("<IHHI", 14 + 108 + len(pixels), 0, 0, 14 + 108)

    open(path, "wb").write(file_header + header + bytes(pixels))
    return px


def main():
    if len(sys.argv) < 2:
        print("usage: verify_decoders.py <path-to-vme-cli>", file=sys.stderr)
        return 2
    cli = os.path.abspath(sys.argv[1])
    if not os.path.exists(cli):
        print(f"CLI not found: {cli}", file=sys.stderr)
        return 2

    tmp = tempfile.mkdtemp(prefix="vme-decoders-")
    files, expected = fixtures(tmp)

    print(f"{'fixture':<20}{'mean':>8}{'max':>6}   verdict")
    failures = 0
    for name, path in sorted(files.items()):
        out = os.path.join(tmp, name + ".decoded.png")
        r = subprocess.run([cli, "convert", path, out], capture_output=True, text=True)
        if r.returncode != 0:
            print(f"{name:<20}{'-':>8}{'-':>6}   FAILED: {(r.stdout + r.stderr).strip()[:70]}")
            failures += 1
            continue

        if name in expected:
            ref = expected[name].astype(int)
        else:
            ref = Image.open(path)
            ref = np.asarray(ref.convert("RGBA" if name in ("alpha.png", "alpha32.bmp") else "RGB")).astype(int)
        got = Image.open(out)
        got = np.asarray(got.convert("RGBA" if ref.shape[2] == 4 else "RGB")).astype(int)

        if ref.shape != got.shape:
            print(f"{name:<20}{'-':>8}{'-':>6}   FAILED: shape {got.shape} != {ref.shape}")
            failures += 1
            continue

        err = np.abs(ref - got)
        mean, mx = err.mean(), err.max()
        ok = mean <= MAX_MEAN and mx <= MAX_PIXEL
        failures += 0 if ok else 1
        print(f"{name:<20}{mean:8.3f}{mx:6d}   {'ok' if ok else 'OVER TOLERANCE'}")

    # crafted BITMAPV4 with a real alpha mask (PIL cannot write one): ground truth is the array written
    name = "v4alpha.bmp"
    v4path = os.path.join(tmp, name)
    expect = v4_alpha_bmp(v4path)
    out = v4path + ".decoded.png"
    r = subprocess.run([cli, "convert", v4path, out], capture_output=True, text=True)
    if r.returncode != 0:
        print(f"{name:<20}{'-':>8}{'-':>6}   FAILED: {(r.stdout + r.stderr).strip()[:70]}")
        failures += 1
    else:
        got = np.asarray(Image.open(out).convert("RGBA")).astype(int)
        if got.shape != expect.shape:
            print(f"{name:<20}{'-':>8}{'-':>6}   FAILED: shape {got.shape} != {expect.shape}")
            failures += 1
        else:
            err = np.abs(expect.astype(int) - got)
            mean, mx = err.mean(), err.max()
            ok = mean <= MAX_MEAN and mx <= MAX_PIXEL
            failures += 0 if ok else 1
            print(f"{name:<20}{mean:8.3f}{mx:6d}   {'ok' if ok else 'OVER TOLERANCE'}"
                  "  (hand-built V4 header, alpha mask)")
            files[name] = v4path

    print()
    if failures:
        print(f"verify_decoders: FAIL ({failures} of {len(files)} fixtures)")
        return 1
    print(f"verify_decoders: PASS ({len(files)} fixtures, mean<={MAX_MEAN}, max<={MAX_PIXEL})")
    return 0


if __name__ == "__main__":
    sys.exit(main())
