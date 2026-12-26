"""How ComfyUI is started and how pictures are drawn: settings picked for this PC, plus saved presets."""
import ctypes
import json
import os
import re
import subprocess

HERE = os.path.dirname(os.path.abspath(__file__))
STORE = os.path.join(HERE, "tuning-settings.json")  # current values and presets
TEXT_MODELS = {"full": "qwen_3_4b.safetensors", "small": "qwen_3_4b_fp4_flux2.safetensors"}

pick = lambda *pairs: [list(p) for p in pairs]
# "start" settings are given to ComfyUI when it starts, so changing one means restarting it. "draw" settings apply to the next picture.
FIELDS = [
    dict(id="lora", when="style", name="Style file", kind="choice", normal="", options=pick(("", "None")), help="A LoRA made for FLUX.2 klein base 4B, such as one trained in AI Toolkit."),
    dict(id="lora_strength", when="style", name="Strength", kind="float", low=0, high=2, step=0.05, normal=1.0, help="1 is as trained. Lower it if every picture looks the same."),
    dict(id="lora_word", when="style", name="Trigger word", kind="text", normal="", help="The word the style was trained with. It's added to your request for you."),
    dict(id="steps", when="draw", name="Steps", kind="int", low=1, high=100, normal=20, help="More steps take longer and can add detail."),
    dict(id="guidance", when="draw", name="Guidance", kind="float", low=0, high=20, normal=5.0, help="How strictly the picture follows your words. Too high looks harsh."),
    dict(id="sampler", when="draw", name="Sampler", kind="choice", normal="euler", options=pick(("euler", "euler")), help="The method used to turn noise into a picture."),
    dict(id="seed", when="draw", name="Seed", kind="seed", normal=None, help="Leave empty for a different picture each time. The same number and words give the same picture."),
    dict(id="megapixels", when="draw", name="Drawing size (megapixels)", kind="float", low=0.25, high=2, normal=1.0, help="Size before any enlarging. 1 is what the model does best. Smaller is faster and uses less memory."),
    dict(id="avoid", when="draw", name="Avoid", kind="text", normal="", help="Things you don't want, such as: blurry, text, watermark."),
    dict(id="weights", when="draw", name="Picture model precision", kind="choice", normal="default", help="fp8 uses about half the memory and can lose a little detail.",
         options=pick(("default", "Full"), ("fp8_e4m3fn", "fp8 (e4m3fn)"), ("fp8_e4m3fn_fast", "fp8 fast (e4m3fn)"), ("fp8_e5m2", "fp8 (e5m2)"))),
    dict(id="text_model", when="draw", name="Text model", kind="choice", normal="full", options=pick(("full", "Full (8 GB)"), ("small", "Small (3.8 GB)")),
         help="Reads your words. If the one you pick isn't installed, the other is used."),
    dict(id="text_device", when="draw", name="Run text model on", kind="choice", normal="default", options=pick(("default", "Automatic"), ("cpu", "Processor")), help="The processor is slower but frees graphics memory."),
    dict(id="tile", when="draw", name="Finish in tiles", kind="choice", normal=0, options=pick((0, "Off"), (512, "512"), (256, "256")), help="Finishes the picture in pieces, which uses less memory."),
    dict(id="sharpen", when="draw", name="Sharpen when enlarging", kind="bool", normal=True, help="Uses the enlarging model for 4K, if it's installed."),
    dict(id="memory", when="start", name="Memory mode", kind="choice", normal="auto", help="Automatic moves models in and out of graphics memory as needed.",
         options=pick(("auto", "Automatic"), ("highvram", "Keep models on the graphics card"), ("gpu-only", "Everything on the graphics card"), ("lowvram", "Low memory (older method)"), ("novram", "Lowest memory"), ("cpu", "Processor only (very slow)"))),
    dict(id="reserve", when="start", name="Leave free for other programs (GB)", kind="float", low=0, high=64, normal=None, help="Graphics memory ComfyUI shouldn't use. Empty means automatic."),
    dict(id="vae", when="start", name="Finishing precision", kind="choice", normal="auto", options=pick(("auto", "Automatic"), ("fp32-vae", "fp32"), ("bf16-vae", "bf16"), ("fp16-vae", "fp16 (can give black pictures)"), ("cpu-vae", "On the processor")), help="For the last step, which turns the result into pixels."),
    dict(id="text_precision", when="start", name="Text model precision", kind="choice", normal="auto", options=pick(("auto", "Automatic"), ("fp32-text-enc", "fp32"), ("bf16-text-enc", "bf16"), ("fp16-text-enc", "fp16"), ("fp8_e4m3fn-text-enc", "fp8 (e4m3fn)"), ("fp8_e5m2-text-enc", "fp8 (e5m2)")), help="Lower uses less memory."),
    dict(id="attention", when="start", name="Attention method", kind="choice", normal="auto", options=pick(("auto", "Automatic"), ("use-pytorch-cross-attention", "PyTorch"), ("use-split-cross-attention", "Split"), ("use-quad-cross-attention", "Sub-quadratic")), help="Split and sub-quadratic use less memory and are slower."),
    dict(id="cache", when="start", name="Keep earlier results", kind="choice", normal="auto", options=pick(("auto", "Automatic"), ("classic", "Classic"), ("none", "Never (uses least memory)")), help="Keeping them makes repeat requests start sooner."),
    dict(id="unload", when="start", name="Always unload models from the graphics card", kind="bool", normal=False, help="Frees graphics memory between pictures. Each picture then starts more slowly."),
    dict(id="no_async", when="start", name="Turn off background loading", kind="bool", normal=False, help="Try this if pictures fail part way."),
    dict(id="deterministic", when="start", name="Repeatable results", kind="bool", normal=False, help="Slower. Makes the same seed match more closely."),
    dict(id="fast", when="start", name="Experimental speedups", kind="bool", normal=False, help="ComfyUI calls these untested. They can lower quality or crash it."),
    dict(id="extra", when="start", name="Other launch options", kind="args", normal="", help="For example: --cuda-device 1. Performance options only."),
]
BY_ID = {f["id"]: f for f in FIELDS}
# Only these may be typed in by hand, spelled in full. ComfyUI accepts shortened names, so anything looser could
# turn on an option that opens it to the network or moves its files.
ALLOWED = set("""cuda-device default-device cuda-malloc disable-cuda-malloc force-fp32 force-fp16 fp32-unet fp64-unet bf16-unet fp16-unet
fp8_e4m3fn-unet fp8_e5m2-unet fp8_e8m0fnu-unet fp16-intermediates force-channels-last supports-fp8-compute enable-triton-backend
disable-triton-backend cache-ram cache-lru high-ram use-sage-attention use-flash-attention use-ck-attention disable-xformers
force-upcast-attention dont-upcast-attention vram-headroom disable-nvml-pressure async-offload enable-dynamic-vram disable-dynamic-vram
fast-disk disable-fast-disk disable-cuda-graphs disable-comfy-compiler force-non-blocking""".split())


def ram_gb():
    kb = ctypes.c_ulonglong()
    ctypes.windll.kernel32.GetPhysicallyInstalledSystemMemory(ctypes.byref(kb))
    return round(kb.value / 1024 / 1024, 1)


def vram_gb():
    try:
        out = subprocess.run(["nvidia-smi", "--query-gpu=memory.total", "--format=csv,noheader,nounits"], capture_output=True, text=True,
                             timeout=8, creationflags=subprocess.CREATE_NO_WINDOW).stdout
        return round(max(float(x) for x in out.split()) / 1024, 1)
    except (OSError, ValueError, subprocess.TimeoutExpired):
        return 0


def is_fast(name):
    """The quick version of FLUX.2 klein is made for 4 steps and no guidance. The base version has "base" in its name."""
    return "klein" in name.lower() and "base" not in name.lower()


def recommended(vram, ram, tier="auto", fast=False, text=None):
    with open(os.path.join(HERE, "tuning.json"), encoding="utf-8") as f:
        rules = json.load(f)
    row = next((t for t in rules["tiers"] if t["id"] == tier), None) or next(t for t in rules["tiers"] if vram >= t["min_vram"])
    values = {f["id"]: f["normal"] for f in FIELDS}
    values.update(row["settings"])
    if ram and ram < rules["low_ram"]["below"]:
        values.update(rules["low_ram"]["settings"])
    if text:  # the one picked in setup
        values["text_model"] = "small" if text == TEXT_MODELS["small"] else "full"
    if fast:
        values.update(steps=4, guidance=1.0)
    return values, row


def check(values):
    """Returns a clean copy, or raises ValueError saying what is wrong."""
    out = {}
    for f in FIELDS:
        v, name = values.get(f["id"], f["normal"]), f["name"]
        kind = f["kind"]
        if kind == "bool":
            v = bool(v)
        elif kind in ("int", "float", "seed"):
            if v in ("", None):
                if f["normal"] is not None:
                    raise ValueError(f"{name} needs a number")
                v = None
            else:
                try:
                    v = float(v) if kind == "float" else int(v)
                except (TypeError, ValueError, OverflowError):
                    raise ValueError(f"{name} needs a number") from None
                low, high = (0, 2**53 - 1) if kind == "seed" else (f["low"], f["high"])
                if not low <= v <= high:
                    raise ValueError(f"{name} must be from {low} to {high}")
        elif kind == "choice":
            if f["id"] == "sampler":
                if not re.fullmatch(r"\w{1,60}", str(v)):
                    raise ValueError(f"{name} isn't one of the choices")
            elif f["id"] == "lora":  # the file may come and go, so only its shape is checked here
                v = str(v or "")
                if v and (len(v) > 200 or not re.fullmatch(r'[^/:*?"<>|\x00-\x1f]+\.safetensors', v, re.I) or v.startswith("\\") or ".." in v.split("\\")):
                    raise ValueError(f"{name} isn't one of the choices")
            else:
                v = next((o[0] for o in f["options"] if str(o[0]) == str(v)), None)
                if v is None:
                    raise ValueError(f"{name} isn't one of the choices")
        elif kind == "text":
            v = " ".join(str(v).split())[:500]
        elif kind == "args":
            v = " ".join(str(v).split())[:300]
            for i, word in enumerate(v.split()):
                if word.startswith("-") and (word[:2] != "--" or word[2:] not in ALLOWED):
                    raise ValueError(f"{word} isn't one of the launch options allowed here")
                if not re.fullmatch(r"--[a-z0-9_-]+|\d[\d.,]*", word) or (i == 0 and word[0] != "-"):
                    raise ValueError(f"{name} should look like --name or --name number")
        out[f["id"]] = v
    return out


def launch_args(v):
    a = []
    if v["memory"] == "lowvram":
        a += ["--disable-dynamic-vram"]  # it does nothing otherwise
    if v["memory"] != "auto":
        a += ["--" + v["memory"]]
    if v["reserve"] is not None:
        a += ["--reserve-vram", str(v["reserve"])]
    a += ["--" + v[k] for k in ("vae", "text_precision", "attention") if v[k] != "auto"]
    if v["cache"] != "auto":
        a += ["--cache-" + v["cache"]]
    a += [flag for k, flag in (("unload", "--disable-smart-memory"), ("no_async", "--disable-async-offload"), ("deterministic", "--deterministic")) if v[k]]
    a += v["extra"].split()
    return a + (["--fast"] if v["fast"] else [])  # last, because it takes a list


class Tuning:
    def __init__(self, tier="auto", fast=False, text=None):
        self.vram, self.ram = vram_gb(), ram_gb()
        self.best, self.row = recommended(self.vram, self.ram, tier, fast, text)
        self.fast = fast
        try:
            with open(STORE, encoding="utf-8") as f:
                d = json.load(f)
        except (OSError, ValueError):
            d = {}
        self.presets, self.name = {}, d.get("name")
        for k, v in (d.get("presets") or {}).items():
            try:
                self.presets[str(k)] = check(v)
            except (ValueError, AttributeError):
                pass
        if d.get("values") and bool(d.get("fast")) != fast:  # those were for the other kind of picture model
            d["values"] = {k: v for k, v in d["values"].items() if k not in ("steps", "guidance")}
        try:
            self.now = check(dict(self.best, **d["values"])) if d.get("values") else dict(self.best)
        except (ValueError, TypeError):
            self.now = dict(self.best)

    def save(self):
        changed = self.now != self.best
        if not changed and not self.presets:  # nothing of your own to remember
            if os.path.exists(STORE):
                os.remove(STORE)
            return
        with open(STORE + ".new", "w", encoding="utf-8") as f:
            json.dump({"name": self.name, "fast": self.fast, "values": self.now if changed else None, "presets": self.presets}, f, indent=1)
        os.replace(STORE + ".new", STORE)

    def use(self, values, name=None):
        self.now = check(values)
        self.name = name if name in self.presets and self.presets[name] == self.now else None
        self.save()

    def keep(self, name, values):
        name = " ".join(str(name).split())[:40]
        if not name:
            raise ValueError("give the preset a name")
        if name not in self.presets and len(self.presets) >= 50:
            raise ValueError("there are already 50 presets")
        self.presets[name] = check(values)
        self.save()
        return name

    def drop(self, name):
        self.presets.pop(name, None)
        if self.name == name:
            self.name = None
        self.save()
