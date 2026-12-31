"""Draws icon.ico: a screen with a record light, standing on its two audio tracks. Small sizes get simpler, bolder shapes."""
import pathlib
from PIL import Image, ImageChops, ImageDraw, ImageFilter

def gradient(size, top, bottom):
    ramp = Image.linear_gradient("L").resize((size, size))
    return Image.composite(Image.new("RGB", (size, size), bottom), Image.new("RGB", (size, size), top), ramp)

def draw(px):
    n = 1024
    small = px <= 24
    def mask(shape, box, r=0):
        m = Image.new("L", (n, n)); d = ImageDraw.Draw(m)
        d.ellipse(box, fill=255) if shape == "o" else d.rounded_rectangle(box, r, fill=255)
        return m
    icon = Image.new("RGBA", (n, n))
    def paint(m, top, bottom): icon.paste(gradient(n, top, bottom), (0, 0), m)
    tile = mask("r", (24, 24, 1000, 1000), 220)
    paint(tile, (52, 60, 92), (18, 20, 36))
    screen = (120, 190, 904, 834) if small else (150, 180, 874, 640)
    paint(mask("r", screen, 90 if small else 70), (246, 248, 255), (196, 206, 236))
    edge = 84 if small else 40
    inner = (screen[0] + edge, screen[1] + edge, screen[2] - edge, screen[3] - edge)
    paint(mask("r", inner, 34), (30, 36, 62), (22, 25, 44))
    cx, cy = 512, (screen[1] + screen[3]) // 2
    r = 190 if small else 130
    if not small:
        glow = mask("o", (cx - 175, cy - 175, cx + 175, cy + 175)).filter(ImageFilter.GaussianBlur(45)).point(lambda v: v * 0.55)
        paint(ImageChops.multiply(glow, mask("r", inner, 34)), (255, 70, 80), (255, 70, 80))
    paint(mask("o", (cx - r, cy - r, cx + r, cy + r)), (255, 112, 104), (226, 32, 58))
    if not small:
        paint(mask("r", (150, 706, 874, 766), 30), (92, 214, 255), (52, 170, 240))
        paint(mask("r", (150, 806, 640, 866), 30), (255, 206, 110), (246, 168, 60))
    return icon.resize((px, px), Image.LANCZOS)

here = pathlib.Path(__file__).resolve().parent.parent
sizes = [256, 128, 64, 48, 40, 32, 24, 20, 16]
images = [draw(s) for s in sizes]
images[0].save(here / "icon.ico", sizes=[(s, s) for s in sizes], append_images=images[1:])
