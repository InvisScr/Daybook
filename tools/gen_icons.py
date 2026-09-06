#!/usr/bin/env python3
"""Regenerate the whole icon set from the master artwork.

Run from anywhere:

    python3 tools/gen_icons.py

Everything is derived from assets/icons/daybook-icon-master-1254.png. Never
generate a size from one of the smaller PNGs — the 512 would be an upscale of a
128 and visibly soft.

Two variants are produced. Below about 48px the sun's rays are thinner than a
pixel and scale down into coloured noise around the letter, so the small
variant zooms past the ray tips. It rebuilds the rounded tile afterwards rather
than leaving the crop full-bleed: without that the silhouette changes and it
stops reading as the same icon as the one on the window.

Requires Pillow. Writes both assets/icons (the source set) and Daybook/Assets
(the two the application embeds). Keep unrelated files out of Daybook/Assets —
the csproj includes that directory wholesale as AvaloniaResource, so anything
sitting there is compiled into the binary.
"""

import io
import struct
from pathlib import Path

from PIL import Image, ImageDraw

REPO = Path(__file__).resolve().parent.parent
MASTER = REPO / "assets" / "icons" / "daybook-icon-master-1254.png"

# Measured off the master's own alpha channel, so the rebuilt tile matches the
# artwork rather than approximating it. Re-measure these if the master changes.
MARGIN = 34 / 1254      # transparent border around the tile
RADIUS_OF_TILE = 0.205  # corner radius as a fraction of the tile itself
CROP = 0.15             # how far past the ray tips the small variant zooms

# Full artwork from 48 up, cropped below it, where the rays cannot survive.
ICO_PLAN = [(16, "small"), (32, "small"), (48, "full"),
            (64, "full"), (128, "full"), (256, "full")]

PNG_SIZES = [16, 32, 64, 128, 512]

master = Image.open(MASTER).convert("RGBA")
W, H = master.size
if W != H:
    raise SystemExit(f"master must be square, got {W}x{H}")


def full(size):
    return master.resize((size, size), Image.LANCZOS)


def small(size):
    """Zoomed past the ray tips, with the tile's rounding and margin rebuilt."""
    inset = int(W * CROP)
    content = master.crop((inset, inset, W - inset, W - inset))

    margin = int(round(size * MARGIN))
    side = size - 2 * margin
    content = content.resize((side, side), Image.LANCZOS)

    # Masked before the downscale so the corners stay antialiased at 16px.
    mask = Image.new("L", (side, side), 0)
    ImageDraw.Draw(mask).rounded_rectangle(
        (0, 0, side - 1, side - 1), radius=int(side * RADIUS_OF_TILE), fill=255
    )
    content.putalpha(mask)

    out = Image.new("RGBA", (size, size), (0, 0, 0, 0))
    out.alpha_composite(content, (margin, margin))
    return out


VARIANTS = {"full": full, "small": small}


def write_ico(path, entries):
    """Write a multi-resolution .ico, each entry PNG-compressed.

    Written by hand because neither obvious tool does what is needed here:
    Pillow's ICO writer downsamples a single image for every entry, so the
    small variant cannot be used for only some of them, and ImageMagick stores
    entries as uncompressed BMP — 256 KB for the 256px entry alone.
    """
    blobs = []
    for _, image in entries:
        buf = io.BytesIO()
        image.save(buf, format="PNG", optimize=True)
        blobs.append(buf.getvalue())

    # ICONDIR, then a 16-byte ICONDIRENTRY each, then the image data.
    offset = 6 + 16 * len(entries)
    out = bytearray(struct.pack("<HHH", 0, 1, len(entries)))

    for (size, _), blob in zip(entries, blobs):
        # The dimension fields are one byte, so 256 is stored as 0.
        dim = 0 if size >= 256 else size
        out += struct.pack("<BBBBHHII", dim, dim, 0, 0, 1, 32, len(blob), offset)
        offset += len(blob)

    for blob in blobs:
        out += blob

    path.write_bytes(bytes(out))
    print(f"  {path.relative_to(REPO)} ({len(out) / 1024:.0f} KB)")


def main():
    icons = REPO / "assets" / "icons"
    embedded = REPO / "Daybook" / "Assets"

    print("full-artwork PNGs:")
    for n in PNG_SIZES:
        path = icons / f"daybook-icon-{n}.png"
        full(n).save(path, optimize=True)
        print(f"  {path.relative_to(REPO)}")

    print("cropped variant:")
    for path in (icons / "daybook-icon-small-128.png",
                 embedded / "daybook-icon-small-128.png"):
        small(128).save(path, optimize=True)
        print(f"  {path.relative_to(REPO)}")

    print("embedded full-artwork PNG:")
    full(128).save(embedded / "daybook-icon-128.png", optimize=True)
    print(f"  {(embedded / 'daybook-icon-128.png').relative_to(REPO)}")

    entries = [(n, VARIANTS[which](n)) for n, which in ICO_PLAN]
    print("icons ({}):".format(", ".join(f"{n}={w}" for n, w in ICO_PLAN)))
    for path in (icons / "daybook.ico", embedded / "daybook.ico"):
        write_ico(path, entries)


if __name__ == "__main__":
    main()
