#!/usr/bin/env python3
"""Rebuild the committed Windows ICO from netwatch.svg.

Development only: install resvg_py==0.5.0, then run this script with Python 3.
"""

import struct
from pathlib import Path

from resvg_py import svg_to_bytes


def main():
    assets = Path(__file__).resolve().parent
    sizes = (16, 20, 24, 32, 40, 48, 64, 96, 128, 256)
    images = {
        size: svg_to_bytes(
            svg_path=str(assets / "netwatch.svg"),
            width=size,
            height=size,
            skip_system_fonts=True,
        )
        for size in sizes
    }

    # ICO uses a directory pointing to PNG images rendered at their actual sizes.
    directory = bytearray(struct.pack("<HHH", 0, 1, len(images)))
    offset = len(directory) + 16 * len(images)
    for size, image in images.items():
        dimension = size % 256  # The format stores 256 as zero.
        directory.extend(
            struct.pack("<BBBBHHII", dimension, dimension, 0, 0, 1, 32, len(image), offset)
        )
        offset += len(image)

    (assets / "netwatch.ico").write_bytes(directory + b"".join(images.values()))


if __name__ == "__main__":
    main()
