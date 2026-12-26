"""Fix spelling: an ordinary offline dictionary check. It only swaps misspelled words, and never adds or rewrites anything."""
import os
import re
import sys

sys.path.insert(0, os.path.join(os.path.dirname(os.path.abspath(__file__)), "lib"))
from spellchecker import SpellChecker

# Words the dictionary may not know, or that matter most here, so close misspellings land on them.
KNOWN = """image images picture pictures photo photos wallpaper wallpapers flyer flyers illustration illustrations poster
square portrait landscape widescreen background backgrounds variation variations version versions
isometric watercolor watercolour photorealistic hyperrealistic cinematic bokeh steampunk cyberpunk anime chibi pixel voxel
lowpoly sci fi vaporwave retro minimalist closeup backlit moped raccoon raccoons selfie skyline coworking makerspace neon
tech app apps emoji emojis meme memes drone drones laptop laptops smartphone smartphones robot robots hoodie sneakers ramen sushi
taco latte barista startup startups incubator accelerator nonprofit fundraiser signage logo logos website online wifi esports gamer
sunflare macro fisheye tilt shift telephoto grayscale monochrome pastel gradient vector clipart sticker papercraft origami claymation
lego diorama synthwave noir gothic baroque impressionist cubist ukiyo manga cartoon doodle graffiti mural mecha android cyborg
kaiju goblin orc elf elves wizard dungeon biome bioluminescent holographic iridescent translucent matte glossy""".split()
SLANG = {"nite": "night", "thru": "through", "lite": "light", "pls": "please", "plz": "please", "alot": "a lot", "racoon": "raccoon", "racoons": "raccoons"}
_checker = None


def checker():
    global _checker
    if _checker is None:
        _checker = SpellChecker(language="en", distance=2)
        _checker.word_frequency.load_words(KNOWN * 200)
    return _checker


def fix(text):
    """Returns (text, [(was, now), ...]). Text in quotation marks, names and anything with digits stay as typed."""
    c, changes = checker(), []
    quoted = [m.span() for m in re.finditer(r'"[^"]*"|\u201c[^\u201d]*\u201d', text)]
    everything_caps = text.isupper()

    def swap(m):
        w, low = m[0], m[0].lower()
        if any(a <= m.start() < b for a, b in quoted) or len(w) < 3:
            return w
        first = not text[:m.start()].strip() or re.search(r"[.!?]\s*$", text[:m.start()])
        if w[0].isupper() and not first and not everything_caps:  # probably a name
            return w
        if low in SLANG:
            new = SLANG[low]
        elif low in c or re.sub(r"['\u2019]s?$", "", low) in c or "'" in w or "\u2019" in w:
            return w
        elif low.endswith("z") and low[:-1] + "s" in c:  # birdz
            new = low[:-1] + "s"
        elif low.endswith("s") and low[:-1] in c and re.search(r"(?:s|x|sh|ch)$", low[:-1]):  # foxs
            new = low[:-1] + "es"
        else:
            # Swapped letters are the most common typo, so "laek" means "lake" before it means "lack".
            swapped = [x for x in c.candidates(low) or () if sorted(x) == sorted(low)]
            new = max(swapped, key=c.word_usage_frequency) if swapped else c.correction(low)
        if not new or new == low:
            return w
        new = new.upper() if w.isupper() else new.capitalize() if w[0].isupper() else new
        changes.append((w, new))
        return new

    return re.sub(r"(?<![\w@#/.])[^\W\d_]+(?:['\u2019][^\W\d_]+)?(?![\w@])", swap, text), changes
