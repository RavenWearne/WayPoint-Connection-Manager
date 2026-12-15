"""Build WayPoint's small multi-resolution Windows icon using only Python stdlib."""

from __future__ import annotations

import math
import pathlib
import struct
import zlib


def png_chunk(kind: bytes, data: bytes) -> bytes:
    return struct.pack(">I", len(data)) + kind + data + struct.pack(">I", zlib.crc32(kind + data) & 0xFFFFFFFF)


def rgba_png(size: int) -> bytes:
    pixels = bytearray()
    scale = 4

    def segment_distance(px: float, py: float, ax: float, ay: float, bx: float, by: float) -> float:
        vx, vy = bx - ax, by - ay
        t = max(0.0, min(1.0, ((px - ax) * vx + (py - ay) * vy) / (vx * vx + vy * vy)))
        return math.hypot(px - (ax + t * vx), py - (ay + t * vy))

    for y in range(size):
        pixels.append(0)  # PNG filter: None
        for x in range(size):
            tile_hits = 0
            w_hits = 0
            samples = scale * scale
            for sy in range(scale):
                for sx in range(scale):
                    px = (x + (sx + 0.5) / scale) / size
                    py = (y + (sy + 0.5) / scale) / size
                    edge = min(px, py, 1 - px, 1 - py)
                    radius = 0.22
                    inside_tile = edge > 0.055 and not (
                        px < radius and py < radius and math.hypot(px - radius, py - radius) > radius - 0.055
                    ) and not (
                        px > 1 - radius and py < radius and math.hypot(px - (1 - radius), py - radius) > radius - 0.055
                    ) and not (
                        px < radius and py > 1 - radius and math.hypot(px - radius, py - (1 - radius)) > radius - 0.055
                    ) and not (
                        px > 1 - radius and py > 1 - radius and math.hypot(px - (1 - radius), py - (1 - radius)) > radius - 0.055
                    )
                    # A folded four-stroke W gives the mark a custom, legible silhouette.
                    w_segments = (
                        ((0.20, 0.20), (0.34, 0.76)),
                        ((0.34, 0.76), (0.50, 0.28)),
                        ((0.50, 0.28), (0.66, 0.76)),
                        ((0.66, 0.76), (0.80, 0.20)),
                    )
                    inside_w = min(segment_distance(px, py, *start, *end) for start, end in w_segments) < 0.075
                    if inside_tile:
                        tile_hits += 1
                        w_hits += int(inside_w)
            coverage = tile_hits / samples
            if coverage == 0:
                pixels.extend((0, 0, 0, 0))
            else:
                # Deep indigo glass tile with a luminous cyan-to-blue ribbon W.
                w_ratio = w_hits / tile_hits
                base = (14, 25, 43)
                blend = min(1.0, max(0.0, 0.42 * px + 0.58 * py))
                accent = tuple(round(a * (1 - blend) + b * blend) for a, b in zip((49, 220, 245), (39, 104, 246)))
                rgb = tuple(round(base[i] * (1 - w_ratio) + accent[i] * w_ratio) for i in range(3))
                rim = min((x + 1) / size, (y + 1) / size, (size - x) / size, (size - y) / size) < 0.07
                if rim and w_ratio < 0.01:
                    rgb = (53, 81, 113)
                pixels.extend((*rgb, min(255, int(coverage * 255))))
    header = struct.pack(">IIBBBBB", size, size, 8, 6, 0, 0, 0)
    return b"\x89PNG\r\n\x1a\n" + png_chunk(b"IHDR", header) + png_chunk(b"IDAT", zlib.compress(bytes(pixels), 9)) + png_chunk(b"IEND", b"")


def main() -> None:
    output = pathlib.Path(__file__).resolve().parents[1] / "assets" / "waypoint.ico"
    output.parent.mkdir(parents=True, exist_ok=True)
    sizes = (16, 24, 32, 48, 64, 128, 256)
    images = [(size, rgba_png(size)) for size in sizes]
    offset = 6 + 16 * len(images)
    directory = bytearray(struct.pack("<HHH", 0, 1, len(images)))
    payload = bytearray()
    for size, image in images:
        directory.extend(struct.pack("<BBBBHHII", size if size < 256 else 0, size if size < 256 else 0, 0, 0, 1, 32, len(image), offset))
        payload.extend(image)
        offset += len(image)
    output.write_bytes(directory + payload)
    print(f"Wrote {output} ({output.stat().st_size:,} bytes)")


if __name__ == "__main__":
    main()
