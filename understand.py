"""Turns a plain request into settings: shape, size, how many, and new picture vs change."""
import re

RATIOS = {"1:1", "3:2", "2:3", "4:3", "3:4", "5:4", "4:5", "16:9", "9:16", "16:10", "10:16",
          "21:9", "9:21", "2:1", "1:2", "17:22", "22:17"}
WORDS = {"one": 1, "two": 2, "three": 3, "four": 4, "five": 5, "six": 6, "seven": 7, "eight": 8, "a few": 4,
         "a couple": 2, "a couple of": 2, "several": 4, "some": 4,
         "a dozen": 12, "a dozen of": 12}
NUM = r"(\d{1,2}|" + "|".join(sorted(WORDS, key=len, reverse=True)) + ")"
PIC = r"(?:images?|pictures?|pics?|photos?|versions?|variations?|options?|illustrations?|drawings?|renders?|wallpapers?)"
SPEC = (r"(?:more|different|new|other|square|portrait|landscape|vertical|horizontal|wide|widescreen|tall|small|large|big|"
        r"4k|8k|2k|uhd|hd|1080p|1440p|\d{1,2}:\d{1,2}|\d{3,4}\s*[x×]\s*\d{3,4}|(?:flyer|letter)[- ]?(?:sized?|shaped?)?|"
        r"(?:phone|mobile|desktop|computer)),?")
PIC_END = PIC + r"\b(?=\s*(?:$|[,.;]|(?:of|with|showing|for|in|at|please)\b))"  # "wide photo of", not "wide photo frame"
LEAD = (r"(?:(?:hey|ok|okay|please|now|then|and|also|can you|could you|would you|i want you to|let's)[\s,]+)*")
NEW = re.compile(LEAD + r"(?:give me|make me|make (?:a|an|another|some|\d)\b|create|generate|draw|show me|new\b|start over|"
                 r"i want (?:a|an)\b|i'd like (?:a|an)\b|(?:a|an|the|some)\b|" + PIC + r" of\b)", re.I)
CHANGE = re.compile(LEAD + r"(?:make (?:it|this|that|them|him|her|his|its|their|the|everything)\b|change|add|remove|take (?:out|away|off)|"
                    r"get rid|delete|replace|swap|turn|put|move|give (?:it|this|that|him|her|them|the)\b|zoom|crop|extend|"
                    r"more\b|less\b|bigger|smaller|darker|brighter|warmer|cooler|same\b|without|with\b|no\b|instead|"
                    r"try\b|use\b|set\b|keep\b|fix\b|let it|have (?:it|him|her|them|the)\b|in (?:a|the) style)", re.I)
FILLER = re.compile(r"^(?:make|give|turn|now|please|can|you|me|it|this|that|in|at|to|as|a|an|the|and|do|with|same|again|another|more|"
                    r"of|for|into|versions?|images?|pictures?|variations?|options?|resolution|aspect|ratio|format|size|shape|quality|different|high|res|\W)*$", re.I)


def understand(text, has_picture):
    """Returns dict(kind, prompt, ratio, long, count, notes). kind: new | change | resize | again."""
    t = " ".join(text.split())
    is_new, is_change = bool(NEW.match(t)), bool(CHANGE.match(t))
    ratio = long = None
    count, notes = None, []

    def cut(pattern, s):
        return re.sub(pattern, " ", s, flags=re.I)

    # How many. "4 images of a cat" counts pictures; "4 cats" does not.
    verb = r"(?:give me|make me|make|do|create|generate|draw|show me|try|i want)"
    again = has_picture and re.match(LEAD + r"(?:" + verb + r"\s+)?(?:another(?: one)?|" + NUM + r"(?:\s+more)?)"
                                     r"(?:\s+(?:like (?:this|that|it)|of (?:this|that|these|those|it)|please))*[\s.!]*$", t, re.I)
    for pattern in (
        r"(?<![:x×\d])\b" + NUM + r"\s+(?=(?:" + SPEC + r"\s+)*(?:" + PIC + r"|backgrounds?)\b)",     # 4 images of a cat
        r"^" + LEAD + verb + r"\s+" + NUM + r"\s+(?:more\s+)?of\s+",                # do 3 of a red fox
        r"[\s,]+[x×]\s?" + NUM + r"[\s.!]*$",                                       # a red fox x3
        r"(?<!in)(?<!zoom)(?<!out)[\s,]+" + NUM + r"\s+times[\s.!]*$",               # make it night 3 times
    ):
        m = re.search(r"\b" + NUM + r"\b", t, re.I) if again else re.search(pattern, t, re.I)
        if again and not m:
            count, t = 1, ""
            break
        if m:
            word = m[1].lower()
            count = int(word) if word.isdigit() else WORDS[word]
            rest = t[m.end():]
            t = "" if again else t[:m.start()] + " " + rest
            t = re.sub(r"[\s,]+(?:(?:more|different|new|other)\s+)*" + PIC + r"(?:\s+please)?[\s.!]*$", "", t, flags=re.I) if t.strip() and re.fullmatch(r"\s*(?:(?:more|different|new|other)\s+)*" + PIC + r"(?:\s+please)?[\s.!]*", rest, re.I) and t[:m.start()].strip() else t
            if count > 8:
                notes.append("I make up to 8 at a time.")
            count = max(1, min(8, count))
            break
    # Exact pixels, such as 1920x1080
    m = re.search(r"\b(\d{3,4})\s*[x×]\s*(\d{3,4})\b(?:\s*(?:px|pixels?))?", t, re.I)
    if m:
        w, h = int(m[1]), int(m[2])
        ratio, long = f"{w}:{h}", max(w, h)
        t = t.replace(m[0], " ")
    for m in re.finditer(r"\b(\d{1,2})\s*(?::|x|by)\s*(\d{1,2})\b(?:\s*(?:aspect ratio|aspect|ratio))?", t, re.I):
        if f"{m[1]}:{m[2]}" in RATIOS:
            ratio = f"{m[1]}:{m[2]}"
            t = t.replace(m[0], " ", 1)
            break
    if not ratio:
        fmt = r"(?:\s+(?:image|picture|pic|photo|format|orientation|shape|mode|aspect ratio|version|crop))"
        for pattern, r in (
            (r"\b(?:phone|mobile) (?:wallpapers?|backgrounds?)\b|\bstory format\b", "9:16"),
            (r"\b(?:desktop|computer) (?:wallpapers?|backgrounds?)\b|\bwide ?screen\b", "16:9"),
            (r"\b(?:flyer|letter)[- ](?:sized?|shaped?|format)\b|\bflyer(?=\s+" + PIC_END + r")", "17:22"),
            (r"\bsquare(?=\s+" + PIC_END + r")|\bsquare" + fmt + r"\b|\b(?:in|as a|make it) square\b", "1:1"),
            (r"\b(?:portrait|vertical)" + fmt.replace("image|picture|pic|photo|", "") + r"\b|\b(?:vertical|tall)(?=\s+" + PIC_END + r")|\b(?:make it|in) (?:portrait|vertical)\b", "2:3"),
            (r"\blandscape" + fmt.replace("image|picture|pic|photo|", "") + r"\b|\b(?:horizontal|wide)(?=\s+" + PIC_END + r")|\b(?:make it|in) (?:landscape|horizontal|wide)\b(?! \w+ing)", "3:2"),
        ):
            m = re.search(pattern, t, re.I)
            if m:
                ratio = r
                keep = " make it " if re.match(r"make it", m[0], re.I) else " "
                t = t.replace(m[0], keep, 1)
                break
    if not long:
        for pattern, px, note in (
            (r"\b8k\b", 4096, "8K is more than this laptop can sensibly do, so this is 4K."),
            (r"\b(?:4k|uhd|ultra hd)\b", 4096, None),
            (r"\b(?:2k|1440p|qhd)\b", 2048, None),
            (r"\b(?:1080p|full hd)\b", 1920, None),
        ):
            if re.search(pattern, t, re.I):
                long = px
                t = cut(pattern + r"(?:\s+(?:resolution|res|quality))?", t)
                if note:
                    notes.append(note)
                break
    if long and long > 4096:
        long = 4096
        notes.append("4096 pixels is the longest side I make.")
    if ratio:
        a, b = (int(x) for x in ratio.split(":"))
        if not 1 / 3 <= a / b <= 3:
            ratio = "3:1" if a > b else "1:3"
            notes.append("That shape is too narrow for the model, so I used 3:1.")

    t = " ".join(t.split()).strip(" ,.;")
    empty = bool(FILLER.match(t))
    if has_picture and not is_new and is_change or (has_picture and empty):
        kind = "change"
        if empty:
            kind = "resize" if long and not ratio else ("change" if ratio else "again")
    elif has_picture and not is_new and len(t.split()) <= 4 and not re.match(verb, " ".join(text.split()), re.I):
        kind = "change"
    else:
        kind = "new"
    prompt = t
    if kind == "new":
        lead = LEAD + (r"(?:(?:give me|make me|make|create|generate|draw|show me|i want|i'd like|start over(?: with)?)\s+)?")
        prompt = re.sub("^" + lead, "", prompt, flags=re.I)
        prompt = re.sub(r"^(?:(?:a|an|the|some|new|another|different|other|more)\s+)*(?:images?|pictures?|pics?|versions?|variations?|options?)\s+(?:of|with|showing)\s+",
                        "", prompt, flags=re.I)
        prompt = re.sub(r"^(?:a|an)\s+(?=(?:a|an|the)\s)", "", prompt, flags=re.I).strip(" ,")
        prompt = re.sub(r"^of\s+", "", prompt, flags=re.I)
    elif kind == "change" and empty:
        prompt = "Extend the scene naturally to fill the new frame. Keep the subject, style, colors and lighting the same."
    return {"kind": kind, "prompt": prompt, "ratio": ratio, "long": long, "count": count or 1, "notes": notes}


if __name__ == "__main__":
    T = [  # text, has_picture, kind, prompt, ratio, long, count
        ("give me a 1:1 4k image of a red fox in snow", False, "new", "a red fox in snow", "1:1", 4096, 1),
        ("Give me a 1:1 4K image of a red fox", True, "new", "a red fox", "1:1", 4096, 1),
        ("make it night time", True, "change", "make it night time", None, None, 1),
        ("now make the sky green", True, "change", "now make the sky green", None, None, 1),
        ("make it 4k", True, "resize", None, None, 4096, 1),
        ("4k please", True, "resize", None, None, 4096, 1),
        ("make it 16:9", True, "change", None, "16:9", None, 1),
        ("give me 4 images of a castle", False, "new", "a castle", None, None, 4),
        ("three different versions of a logo sketch", False, "new", "a logo sketch", None, None, 3),
        ("give me 3 cats on a sofa", False, "new", "3 cats on a sofa", None, None, 1),
        ("give me 4 more versions", True, "again", None, None, None, 4),
        ("a mountain landscape at dawn", False, "new", "a mountain landscape at dawn", None, None, 1),
        ("a crowded town square", True, "new", "a crowded town square", None, None, 1),
        ("photo of a workshop, 1920x1080", False, "new", "photo of a workshop", "1920:1080", 1920, 1),
        ("make a phone wallpaper of a forest", True, "new", None, "9:16", None, 1),
        ("make it square", True, "change", None, "1:1", None, 1),
        ("make it wide", True, "change", None, "3:2", None, 1),
        ("sunset lighting", True, "change", "sunset lighting", None, None, 1),
        ("a clock showing 10:30", False, "new", "a clock showing 10:30", None, None, 1),
        ("create an illustration of a robot", False, "new", "an illustration of a robot", None, None, 1),
        ("add a hat and make it 4k", True, "change", None, None, 4096, 1),
        ("remove the plant", True, "change", "remove the plant", None, None, 1),
        ("give me 2 square images of a small robot", False, "new", "a small robot", "1:1", None, 2),
        ("Give me 4 flyer-size illustrations of a brick mill city", False, "new", "illustrations of a brick mill city", "17:22", None, 4),
        ("give me two 16:9 4k images of a lighthouse", False, "new", "a lighthouse", "16:9", 4096, 2),
        ("4 more versions", True, "again", None, None, None, 4),
        ("3 phone wallpapers of the ocean", False, "new", "the ocean", "9:16", None, 3),
        ("Desktop wallpaper of a misty fantasy valley", False, "new", "a misty fantasy valley", "16:9", None, 1),
        ("two people holding a wide photo frame", False, "new", "two people holding a wide photo frame", None, None, 1),
        ("make 3 vertical pictures of a waterfall", True, "new", "a waterfall", "2:3", None, 3),
        ("a red fox, 3 versions", False, "new", "a red fox", None, None, 3),
        ("a red fox x3", False, "new", "a red fox", None, None, 3),
        ("do 3 of a red fox", True, "new", "a red fox", None, None, 3),
        ("give me 5 of a red fox", False, "new", "a red fox", None, None, 5),
        ("make it night, 3 versions", True, "change", "make it night", None, None, 3),
        ("make it night 3 times", True, "change", "make it night", None, None, 3),
        ("3 more", True, "again", None, None, None, 3),
        ("do 4", True, "again", None, None, None, 4),
        ("give me two more like this", True, "again", None, None, None, 2),
        ("another one", True, "again", None, None, None, 1),
        ("give me 3 foxes", False, "new", "3 foxes", None, None, 1),
        ("a robot with 2 arms", True, "new", "a robot with 2 arms", None, None, 1),
        ("give me 12 images of a fox", False, "new", "a fox", None, None, 8),
        ("a dozen pictures of a fox", False, "new", "a fox", None, None, 8),
        ("add 2 birds", True, "change", "add 2 birds", None, None, 1),
        ("make it night", True, "change", "make it night", None, None, 1),
        ("Give me 2 square images of a small robot watering a plant, flat illustration", False, "new", "a small robot watering a plant, flat illustration", "1:1", None, 2),
        ("Give me 2 flyer-size backgrounds with soft green shapes", False, "new", "backgrounds with soft green shapes", "17:22", None, 2),
        ("3 images of a dog, oil painting picture", False, "new", "a dog, oil painting picture", None, None, 3),
        ("make it night", False, "new", None, None, None, 1),
    ]
    bad = 0
    for text, has, *want in T:
        r = understand(text, has)
        got = [r["kind"], r["prompt"], r["ratio"], r["long"], r["count"]]
        if any(w != g for i, (w, g) in enumerate(zip(want, got)) if not (i == 1 and w is None)):
            bad += 1
            print("WRONG", repr(text), "\n   want", want, "\n   got ", got)
    print(f"{len(T) - bad} of {len(T)} requests understood correctly")
