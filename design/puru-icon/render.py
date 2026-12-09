"""Rasterize the Puru SVGs with headless Edge, then build the .ico and tray PNGs with Pillow.

Usage: python render.py <icons-dir>
"""
import subprocess
import sys
import tempfile
from pathlib import Path

from PIL import Image

EDGE = r"C:\Program Files (x86)\Microsoft\Edge\Application\msedge.exe"
USER_DATA = str(Path(tempfile.gettempdir()) / "puru-icon-edge")
RENDER = 512  # render big, then downscale


def rasterize(svg: Path, out: Path) -> Image.Image:
    html = svg.with_suffix(".render.html")
    html.write_text(
        "<!DOCTYPE html><html><head><style>html,body{margin:0;background:transparent}"
        f"img{{display:block;width:{RENDER}px;height:{RENDER}px}}</style></head>"
        f"<body><img src='{svg.name}'></body></html>",
        encoding="utf-8",
    )
    subprocess.run(
        [EDGE, "--headless=new", "--disable-gpu", "--hide-scrollbars",
         f"--user-data-dir={USER_DATA}", "--default-background-color=00000000",
         f"--window-size={RENDER},{RENDER}", f"--screenshot={out}", html.as_uri()],
        check=True, capture_output=True,
    )
    html.unlink()
    return Image.open(out).convert("RGBA")


def main() -> None:
    d = Path(sys.argv[1])
    build = d / "build"
    build.mkdir(exist_ok=True)

    big = rasterize(d / "puru-icon.svg", build / "big-512.png")
    small = rasterize(d / "puru-icon-small.svg", build / "small-512.png")
    tray_w = rasterize(d / "puru-tray-white.svg", build / "tray-white-512.png")

    def at(img: Image.Image, size: int) -> Image.Image:
        return img.resize((size, size), Image.LANCZOS)

    frames = {s: at(small, s) for s in (16, 20, 24, 32)}
    frames.update({s: at(big, s) for s in (40, 48, 64, 128, 256)})
    for s, im in frames.items():
        im.save(build / f"puru-{s}.png")
    # Pillow writes one frame per size from the largest image unless given explicit frames.
    frames[256].save(
        d / "Puru.ico", format="ICO",
        sizes=[(s, s) for s in sorted(frames)],
        append_images=[frames[s] for s in sorted(frames) if s != 256],
    )

    white24 = at(tray_w, 24)
    white24.save(d / "PuruWhite.png")
    r, g, b, a = white24.split()
    black = Image.merge("RGBA", (r.point(lambda _: 0), g.point(lambda _: 0), b.point(lambda _: 0), a))
    black.save(d / "PuruBlack.png")

    ico = Image.open(d / "Puru.ico")
    print("ico sizes:", sorted(ico.info.get("sizes")))
    print("tray:", Image.open(d / "PuruWhite.png").size, Image.open(d / "PuruBlack.png").size)


if __name__ == "__main__":
    main()
