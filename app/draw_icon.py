"""Draws the Slippers icon: python draw_icon.py Slippers.ico preview.png"""
import math, random, sys
from PIL import Image, ImageDraw, ImageFilter
N = 1500
def slipper(small):
    """One slipper seen from above, toe toward the viewer, on its own canvas."""
    random.seed(7); W, H = 620, 1000
    im = Image.new("RGBA", (W, H)); d = ImageDraw.Draw(im); cx = W / 2
    def fur(x, y, rx, ry, light, n, length, width):
        base = (232, 74, 146) if not light else (255, 128, 184)
        d.ellipse((x-rx, y-ry, x+rx, y+ry), fill=base)
        for i in range(n):                       # tufts, from the rim inward so the middle ones sit on top
            r = 1 - (i / n) ** 1.6; a = random.uniform(0, 2 * math.pi)
            px, py = x + math.cos(a) * rx * r, y + math.sin(a) * ry * r
            b = a + random.uniform(-.5, .5); L = length * random.uniform(.6, 1.15)
            c = random.choice([(255, 105, 172), (255, 134, 190), (255, 160, 206), (246, 88, 158), (255, 184, 219)])
            q = b + math.pi / 2; w = width * random.uniform(.7, 1.1)
            d.polygon([(px+math.cos(q)*w, py+math.sin(q)*w), (px-math.cos(q)*w, py-math.sin(q)*w), (px+math.cos(b)*L, py+math.sin(b)*L)], fill=c)
    k = .55 if small else 1
    fur(cx, 330, 205, 250, False, int(900*k), 62, 15 / k)                       # heel and sides
    d.ellipse((cx-140, 130, cx+140, 620), fill=(176, 40, 104)); d.ellipse((cx-122, 158, cx+122, 640), fill=(255, 214, 231))
    fur(cx, 660, 240, 235, True, int(1500*k), 68, 16 / k)                       # the fluffy toe
    r = 88 if small else 70
    for s in (-1, 1):                                                           # googly eyes, not quite agreeing
        ex, ey = cx + s * (r + 12), 610 + (0 if s < 0 else -14)
        d.ellipse((ex-r-9, ey-r-9, ex+r+9, ey+r+9), fill=(120, 24, 72)); d.ellipse((ex-r, ey-r, ex+r, ey+r), fill="white")
        p = r * .52; qx, qy = ex + (.34 if s < 0 else -.1) * r, ey + (.3 if s < 0 else -.32) * r
        d.ellipse((qx-p, qy-p, qx+p, qy+p), fill=(24, 18, 28)); d.ellipse((qx-p*.5, qy-p*.65, qx-p*.0, qy-p*.15), fill="white")
    if not small:
        d.arc((cx-72, 690, cx+72, 800), 15, 165, fill=(130, 24, 78), width=17)
        d.rounded_rectangle((cx-20, 786, cx+20, 826), 9, fill="white", outline=(130, 24, 78), width=7)
    return im
def icon(small):
    out = Image.new("RGBA", (N, N)); one = slipper(small)
    for im, ang, x in ((one, -9, 494), (one.transpose(Image.FLIP_LEFT_RIGHT), 9, 1006)):
        im = im.resize((int(620*.93), int(1000*.93)), Image.LANCZOS).rotate(ang, Image.BICUBIC, expand=True)
        out.alpha_composite(im, (max(0, x - im.width // 2), max(0, (N - im.height) // 2 + 8))) if x - im.width//2 >= 0 else out.alpha_composite(im.crop((im.width//2 - x, 0, im.width, im.height)), (0, max(0, (N-im.height)//2+8)))
    b = out.getbbox(); out = out.crop(b); m = max(out.size); sq = Image.new("RGBA", (m, m)); sq.alpha_composite(out, ((m-out.width)//2, (m-out.height)//2))
    return sq
big, little = icon(False), icon(True)
sizes = [256, 128, 64, 48, 40, 32, 24, 20, 16]
im = {s: (big if s >= 64 else little).resize((s, s), Image.LANCZOS) for s in sizes}
im[256].save(sys.argv[1], format="ICO", sizes=[(s, s) for s in sizes], append_images=[im[s] for s in sizes[1:]])
sheet = Image.new("RGB", (900, 560))
for row, bg in enumerate(((243, 243, 243), (32, 32, 32))):
    ImageDraw.Draw(sheet).rectangle((0, row*280, 900, row*280+280), fill=bg); x = 10
    for s in sizes: sheet.paste(im[s], (x, row*280+12), im[s]); x += s + 14
sheet.save(sys.argv[2])
