"""A one-to-three-word name for a saved picture, taken from its description. Plain wording rules, no AI."""
import re

STYLE = (r"(?:photo\w*|pictures?|images?|pics?|illustrations?|drawings?|paintings?|watercolou?rs?|cartoons?|posters?|portraits?|renders?|sketch(?:es)?|"
         r"close-?ups?|(?:flat|isometric|vintage|digital|oil|pencil|travel|realistic|detailed|simple)\s+(?:\w+\s+)?(?:photo|picture|image|illustration|drawing|painting|poster|render))")
SKIP = set("a an the some my your his her their its our this that these those very really tiny small little big large huge old new "
           "beautiful pretty nice friendly cozy busy quiet calm soft".split())
STOP = set("in on at by with without beside behind under over near inside outside through across from into onto during while and or as for of to "
           "is are was were be being has have wearing holding stands stand standing sits sit sitting floats float floating rests rest resting hangs hang "
           "lies lie shows show showing featuring reading running trying set seen surrounded that who which where its".split())


CONTAINER = r"(?:bowl|cup|mug|glass|plate|pile|pair|couple|group|bunch|bouquet|row|set|collection)s?\s+of\s+"


def title(prompt):
    quoted = re.search(r"[\"\u201c]([^\"\u201d]+)[\"\u201d]", prompt)
    if quoted and 1 <= len(quoted[1].split()) <= 3:  # the words on a poster or sign name it best
        words = quoted[1].split()
    else:
        text = re.sub(r"[\"\u201c\u201d]", "", prompt).strip()
        for start in (r"(?:an?|the)\s+", STYLE + r"\s+(?:of|for|showing|with)\s+", r"(?:an?|the|some)\s+", CONTAINER):
            text = re.sub(r"^" + start, "", text, flags=re.I)
        text = re.sub(r"\b([A-Za-z])\. (?=[a-z])", r"\1 ", text)  # T. rex
        words = []
        for part in re.findall(r"[^\W\d_]+(?:['\u2019-][^\W\d_]+)*|\d+|[,.;:!?]", text):
            low = part.lower()
            if not part[0].isalnum() or low in STOP or re.search(r"\w{2}(?:ing|ed)$", low) or low in ("stuck", "full"):
                if words:
                    break
                if not low.endswith("ing"):  # "reading nook" keeps its first word
                    continue
            if low in SKIP and part != "New":
                continue
            words.append(part)
            if len(words) == 3:
                break
        if low_only(words):
            words = []
    name = " ".join(w if w.isupper() and len(w) > 1 else w[0].upper() + w[1:].lower() for w in words)
    return re.sub(r"[^\w '\u2019-]", "", name)[:40].strip() or "Picture"


def low_only(words):
    return all(w.lower() in STOP | SKIP for w in words)
