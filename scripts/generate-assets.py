#!/usr/bin/env python3
"""Generate crisp anti-aliased RGBA PNG visual assets for LumiaRec Pro (pure stdlib)."""

import math
import os
import struct
import zlib

ROOT = os.path.dirname(os.path.dirname(os.path.abspath(__file__)))
ASSETS_DIR = os.path.join(ROOT, "LumiaRecPro", "Assets")

ASSETS = [
    ("StoreLogo.png", 50, 50),
    ("Square44x44Logo.png", 44, 44),
    ("Square44x44Logo.scale-200.png", 88, 88),
    ("Square71x71Logo.png", 71, 71),
    ("Square150x150Logo.png", 150, 150),
    ("Square150x150Logo.scale-200.png", 300, 300),
    ("Wide310x150Logo.png", 310, 150),
    ("Square310x310Logo.png", 310, 310),
    ("SplashScreen.png", 620, 300),
    ("BadgeLogo.png", 24, 24),
    ("BadgeLogo.scale-200.png", 48, 48),
]


def clamp(v, lo=0.0, hi=1.0):
    return lo if v < lo else (hi if v > hi else v)


def smoothstep(edge0, edge1, x):
    if edge1 == edge0:
        return 0.0
    t = clamp((x - edge0) / (edge1 - edge0))
    return t * t * (3.0 - 2.0 * t)


def blend(bg, fg, alpha):
    a = clamp(alpha)
    ia = 1.0 - a
    return (
        bg[0] * ia + fg[0] * a,
        bg[1] * ia + fg[1] * a,
        bg[2] * ia + fg[2] * a,
    )


def sd_rounded_box(px, py, bx, by, r):
    dx = abs(px) - bx + r
    dy = abs(py) - by + r
    outside = math.hypot(max(dx, 0.0), max(dy, 0.0))
    inside = min(max(dx, dy), 0.0)
    return outside + inside - r


def write_png(path, width, height, rgba_bytes):
    def chunk(tag, data):
        body = tag + data
        return struct.pack(">I", len(data)) + body + struct.pack(">I", zlib.crc32(body) & 0xFFFFFFFF)

    ihdr = struct.pack(">IIBBBBB", width, height, 8, 6, 0, 0, 0)
    stride = width * 4
    raw = bytearray((stride + 1) * height)
    for y in range(height):
        src_off = y * stride
        dst_off = y * (stride + 1)
        raw[dst_off] = 0
        raw[dst_off + 1 : dst_off + 1 + stride] = rgba_bytes[src_off : src_off + stride]

    idat = zlib.compress(bytes(raw), level=9)
    with open(path, "wb") as f:
        f.write(b"\x89PNG\r\n\x1a\n")
        f.write(chunk(b"IHDR", ihdr))
        f.write(chunk(b"IDAT", idat))
        f.write(chunk(b"IEND", b""))


def render_asset(width, height, is_wide=False):
    buf = bytearray(width * height * 4)
    cx = (width - 1) * 0.5
    cy = (height - 1) * 0.5
    unit = float(min(width, height))

    bg_outer = (9.0, 11.0, 16.0)      # #090B10
    bg_inner = (21.0, 27.0, 43.0)     # #151B2B
    ring_col = (45.0, 56.0, 79.0)     # #2D384F
    cyan_col = (0.0, 200.0, 255.0)    # #00C8FF
    bracket_col = (220.0, 230.0, 245.0)  # #DCE6F5
    rec_col = (229.0, 57.0, 53.0)     # #E53935
    rec_hi = (255.0, 111.0, 97.0)     # #FF6F61
    glow_col = (229.0, 57.0, 53.0)

    emblem_cx = cx
    emblem_cy = cy
    scale = unit * (0.42 if is_wide else 0.38)

    # Viewfinder half-size, bracket length, and stroke thickness
    vf_half = scale * 0.96
    vf_arm = scale * 0.42
    stroke = max(1.6, scale * 0.085)
    ring_r = scale * 0.62
    ring_w = max(1.3, scale * 0.065)
    dot_r = scale * 0.34
    glow_r = scale * 0.78

    max_dist = math.hypot(width * 0.5, height * 0.5)

    for y in range(height):
        row_off = y * width * 4
        dy_c = y - emblem_cy
        for x in range(width):
            dx_c = x - emblem_cx
            dist_bg = math.hypot(x - cx, y - cy)
            vig = clamp(1.0 - (dist_bg / max_dist) * 0.95)
            vig = vig * vig
            col = blend(bg_outer, bg_inner, vig * 0.85)

            dist_emblem = math.hypot(dx_c, dy_c)

            # Soft crimson studio glow behind REC core
            if dist_emblem < glow_r:
                g = (1.0 - dist_emblem / glow_r)
                col = blend(col, glow_col, g * g * 0.24)

            # Outer subtle ring (#2D384F)
            d_ring = abs(dist_emblem - ring_r) - ring_w * 0.5
            if d_ring < 1.2:
                a_ring = 1.0 - smoothstep(-0.7, 0.8, d_ring)
                col = blend(col, ring_col, a_ring * 0.95)

            # Crimson REC circle (#E53935) with specular highlight (#FF6F61)
            d_dot = dist_emblem - dot_r
            if d_dot < 1.2:
                a_dot = 1.0 - smoothstep(-0.75, 0.75, d_dot)
                hx = dx_c + dot_r * 0.28
                hy = dy_c + dot_r * 0.28
                hd = math.hypot(hx, hy) / max(dot_r, 1.0)
                spec = clamp(1.0 - hd * 0.95)
                dot_rgb = blend(rec_col, rec_hi, spec * spec * 0.55)
                col = blend(col, dot_rgb, a_dot)

            # Viewfinder L-brackets in 4 corners (#DCE6F5)
            ax = abs(dx_c)
            ay = abs(dy_c)
            # Horizontal arm near top/bottom edges of viewfinder
            d_h_arm = max(abs(ay - vf_half) - stroke * 0.5, ax - vf_half, (vf_half - vf_arm) - ax)
            # Vertical arm near left/right edges of viewfinder
            d_v_arm = max(abs(ax - vf_half) - stroke * 0.5, ay - vf_half, (vf_half - vf_arm) - ay)
            d_br = min(d_h_arm, d_v_arm)
            if d_br < 1.2:
                a_br = 1.0 - smoothstep(-0.7, 0.7, d_br)
                col = blend(col, bracket_col, a_br * 0.95)

            # Wide / Splash lateral telemetry accent bars
            if is_wide:
                bar_x = abs(dx_c)
                if scale * 1.28 <= bar_x <= scale * 2.10:
                    # 4 small waveform bars on left & right of viewfinder
                    rel_x = bar_x - scale * 1.28
                    slot = scale * 0.21
                    idx = int(rel_x / slot)
                    local_x = rel_x - idx * slot
                    if 0 <= idx < 4 and local_x < slot * 0.52:
                        heights = (0.32, 0.58, 0.42, 0.24)
                        bh = scale * heights[idx]
                        d_bar = sd_rounded_box(local_x - slot * 0.26, dy_c, slot * 0.22, bh, slot * 0.1)
                        if d_bar < 1.0:
                            a_bar = 1.0 - smoothstep(-0.7, 0.7, d_bar)
                            bar_rgb = cyan_col if idx == 1 else ring_col
                            col = blend(col, bar_rgb, a_bar * (0.85 if idx == 1 else 0.7))

            idx_px = row_off + x * 4
            buf[idx_px] = int(round(clamp(col[0], 0.0, 255.0)))
            buf[idx_px + 1] = int(round(clamp(col[1], 0.0, 255.0)))
            buf[idx_px + 2] = int(round(clamp(col[2], 0.0, 255.0)))
            buf[idx_px + 3] = 255

    return bytes(buf)


def render_badge(width, height):
    """Render monochrome white recording dot + ring (alpha-only) for W10M StatusBar BadgeLogo."""
    buf = bytearray(width * height * 4)
    cx = (width - 1) * 0.5
    cy = (height - 1) * 0.5
    unit = float(min(width, height))

    ring_r = unit * 0.40
    ring_half_w = max(0.85, unit * 0.055)
    dot_r = unit * 0.21

    for y in range(height):
        row_off = y * width * 4
        dy = y - cy
        for x in range(width):
            dx = x - cx
            dist = math.hypot(dx, dy)

            a_dot = 1.0 - smoothstep(-0.7, 0.7, dist - dot_r)
            d_ring = abs(dist - ring_r) - ring_half_w
            a_ring = 1.0 - smoothstep(-0.7, 0.7, d_ring)
            alpha = clamp(max(a_dot, a_ring))

            idx_px = row_off + x * 4
            buf[idx_px] = 255
            buf[idx_px + 1] = 255
            buf[idx_px + 2] = 255
            buf[idx_px + 3] = int(round(alpha * 255.0))

    return bytes(buf)


def main():
    os.makedirs(ASSETS_DIR, exist_ok=True)
    for name, w, h in ASSETS:
        out_path = os.path.join(ASSETS_DIR, name)
        if name.startswith("BadgeLogo"):
            rgba = render_badge(w, h)
        else:
            is_wide = w > h * 1.4
            rgba = render_asset(w, h, is_wide=is_wide)
        write_png(out_path, w, h, rgba)
        print(f"Generated {name} ({w}x{h}) -> {os.path.getsize(out_path)} bytes")


if __name__ == "__main__":
    main()
