"""Slippers: a simple prompt page in front of ComfyUI. This computer only."""
import filecmp
import io
import json
import os
import random
import re
import shutil
import subprocess
import sys
import threading
import time
import urllib.error
import urllib.parse
import urllib.request
import webbrowser
from http.server import BaseHTTPRequestHandler, ThreadingHTTPServer

from PIL import Image

sys.path.insert(0, os.path.dirname(os.path.abspath(__file__)))  # the bundled Python doesn't add this itself
from improve import CONFIG, NAMES, TEXT_MODEL, WITH, fix_spelling, improve
from spelling import fix
from titles import title
from tuning import BY_ID, FIELDS, TEXT_MODELS, Tuning, is_fast, launch_args
from understand import understand

HERE = os.path.dirname(os.path.abspath(__file__))
COMFY_ROOT = CONFIG.get("comfyui_folder") or os.path.join(os.path.dirname(HERE), "ComfyUI_windows_portable")
SUBFOLDER = "image-maker"
OUTPUT = os.path.join(COMFY_ROOT, "ComfyUI", "output")
OUT_DIR = os.path.join(OUTPUT, SUBFOLDER)
KEEP = 30  # pictures kept automatically; the oldest goes when a new one arrives
# Where the Save button puts copies. These are never removed. It's a plain folder on this computer, even when
# Windows has moved its own Pictures folder into OneDrive. Set "saved_folder" in config.json to use another.
SAVED = CONFIG.get("saved_folder") or os.path.join(os.path.expanduser("~"), "Pictures", "Slippers")
SETTINGS = os.path.join(HERE, "settings.json")
COMFY = "http://127.0.0.1:8188/api"
PORT = 8190
HOSTS = {f"127.0.0.1:{PORT}", f"localhost:{PORT}"}
ORIGINS = {f"http://{h}" for h in HOSTS}
PICKED = CONFIG.get("models") or {}  # the files chosen in setup, by what they're for
DRAW = PICKED.get("draw") or "flux-2-klein-base-4b.safetensors"
FAST = is_fast(DRAW)
VAE = PICKED.get("vae") or "flux2-vae.safetensors"
UPSCALER = PICKED.get("sharpen", "RealESRGAN_x4plus.safetensors")  # optional; used for sharper enlarging when present
UPSCALER_PATH = os.path.join(COMFY_ROOT, "ComfyUI", "models", "upscale_models", UPSCALER)
# Pictures are named relative to ComfyUI's output folder: "x.png" or "image-maker/x.png".
NAME_RE = re.compile(r'^(?:' + SUBFOLDER + r'/)?[^/\\:*?"<>|\x00-\x1f]+\.png$', re.I)

comfy_child = None  # ComfyUI, when this program started it
comfy_log = None
started_with = None  # the launch options in use
notice = None  # something the page should say once
tuning = Tuning(CONFIG.get("tuned_for") or "auto", FAST, PICKED.get("text"))
if PICKED.get("text") and PICKED["text"] not in TEXT_MODELS.values():
    TEXT_MODELS["full"] = PICKED["text"]
    BY_ID["text_model"]["options"][0] = ["full", "Picked in setup"]
jobs = {}  # prompt_id -> {"state", "error", "created"}
lock = threading.Lock()


def comfy(path, data=None, timeout=15):
    body = json.dumps(data).encode() if data is not None else None
    req = urllib.request.Request(COMFY + path, body, {"Content-Type": "application/json"})
    with urllib.request.urlopen(req, timeout=timeout) as r:
        raw = r.read()
    return json.loads(raw) if raw else {}


def comfy_ready():
    try:
        comfy("/system_stats", timeout=2)
        return True
    except (OSError, ValueError):
        return False


def base_size(ratio):
    """The drawing size in the wanted shape. One megapixel is what the model draws best."""
    a, b = (int(x) for x in ratio.split(":"))
    r = a / b
    area = 1024 * 1024 * tuning.now["megapixels"]
    snap = lambda v: max(512 if tuning.now["megapixels"] >= 1 else 256, int(round(v / 16)) * 16)
    return snap((area * r) ** 0.5), snap((area / r) ** 0.5)


def text_model():
    """The chosen text model, or the other one if only that is installed."""
    first = tuning.now["text_model"]
    for k in (first, "small" if first == "full" else "full"):
        if os.path.isfile(os.path.join(COMFY_ROOT, "ComfyUI", "models", "text_encoders", TEXT_MODELS[k])):
            return TEXT_MODELS[k]
    return TEXT_MODELS[first]


def final_size(ratio, long):
    a, b = (int(x) for x in ratio.split(":"))
    if long == 4096 and a != b:
        long = 3840  # 4K is 3840 on the long side, or 4096 square
    w, h = (long, long * b / a) if a >= b else (long * a / b, long)
    return int(round(w / 2)) * 2, int(round(h / 2)) * 2


def lora_folder():
    return os.path.join(COMFY_ROOT, "ComfyUI", "models", "loras")


def loras():
    """Style files, named the way ComfyUI names them: relative to its loras folder."""
    top = lora_folder()
    return sorted((os.path.relpath(os.path.join(d, f), top) for d, _, files in os.walk(top) for f in files if f.lower().endswith(".safetensors")), key=str.lower)


def workflow(meta, source=None):
    """meta: kind, prompt, ratio, long, seed. source: earlier picture for change/resize."""
    n = lambda kind, **inputs: {"class_type": kind, "inputs": inputs}
    w, h = base_size(meta["ratio"])
    t = tuning.now
    words = meta["prompt"] or ""
    if t["lora"] and t["lora_word"] and t["lora_word"].lower() not in words.lower():
        words = t["lora_word"] + ", " + words
    g = {}
    if source:
        g["20"] = n("LoadImage", image=f"{source} [output]")
    if meta["kind"] == "resize":
        picture = ["20", 0]
    else:
        g.update({
            "1": n("UNETLoader", unet_name=DRAW, weight_dtype=t["weights"]),
            "2": n("CLIPLoader", clip_name=text_model(), type="flux2", device=t["text_device"]),
            "3": n("VAELoader", vae_name=VAE),
            "4": n("CLIPTextEncode", clip=["2", 0], text=words),
            "5": n("CLIPTextEncode", clip=["2", 0], text=t["avoid"]),
            "6": n("EmptyFlux2LatentImage", width=w, height=h, batch_size=1),
            "7": n("Flux2Scheduler", steps=t["steps"], width=w, height=h),
            "9": n("KSamplerSelect", sampler_name=t["sampler"]),
            "10": n("RandomNoise", noise_seed=meta["seed"]),
        })
        pos, neg = ["4", 0], ["5", 0]
        if meta["kind"] == "change":
            rw, rh = base_size(meta["from_ratio"])
            g["21"] = n("ImageScale", image=["20", 0], upscale_method="lanczos", width=rw, height=rh, crop="disabled")
            g["22"] = n("VAEEncode", pixels=["21", 0], vae=["3", 0])
            g["23"] = n("ReferenceLatent", conditioning=pos, latent=["22", 0])
            g["24"] = n("ReferenceLatent", conditioning=neg, latent=["22", 0])
            pos, neg = ["23", 0], ["24", 0]
        model = ["1", 0]
        if t["lora"] and t["lora_strength"]:
            if t["lora"] not in loras():
                raise ValueError(f"the style file {t['lora']} isn't in the styles folder any more, so pick another one under Advanced")
            g["14"] = n("LoraLoaderModelOnly", model=model, lora_name=t["lora"], strength_model=t["lora_strength"])
            model = ["14", 0]
        g["8"] = n("CFGGuider", model=model, positive=pos, negative=neg, cfg=t["guidance"])
        g["11"] = n("SamplerCustomAdvanced", noise=["10", 0], guider=["8", 0], sampler=["9", 0],
                    sigmas=["7", 0], latent_image=["6", 0])
        g["12"] = n("VAEDecode", samples=["11", 0], vae=["3", 0])
        if t["tile"]:
            g["12"] = n("VAEDecodeTiled", samples=["11", 0], vae=["3", 0], tile_size=t["tile"], overlap=64, temporal_size=64, temporal_overlap=8)
        picture = ["12", 0]
    if meta["long"]:
        fw, fh = final_size(meta["ratio"], meta["long"])
        if fw > w and t["sharpen"] and os.path.isfile(UPSCALER_PATH):
            g["30"] = n("UpscaleModelLoader", model_name=UPSCALER)
            g["31"] = n("ImageUpscaleWithModel", upscale_model=["30", 0], image=picture)
            picture = ["31", 0]
        g["32"] = n("ImageScale", image=picture, upscale_method="lanczos", width=fw, height=fh, crop="disabled")
        picture = ["32", 0]
    g["13"] = n("SaveImage", images=picture, filename_prefix=SUBFOLDER + "/image")
    return g


def read_meta(name):
    with Image.open(os.path.join(OUTPUT, name)) as im:
        if "image_maker" in im.info:
            return json.loads(im.info["image_maker"])
        return {"kind": None, "ratio": f"{im.width}:{im.height}", "long": None, "source": None}  # made in ComfyUI itself


def kept_settings(s):
    """Shape, size and count read from the request before its wording was improved."""
    a, b = (int(x) for x in re.fullmatch(r"(\d{1,4}):(\d{1,4})", s["ratio"]).groups())
    if not (a and b and 0.25 <= a / b <= 4):
        raise ValueError("that shape is too long or too tall")
    long = min(4096, max(512, int(s["long"]))) if s.get("long") else None
    return {"ratio": s["ratio"], "long": long, "count": min(8, max(1, int(s["count"])))}


def plan(text, source, settings=None):
    """Work out what a sentence means, given the picture it may refer to."""
    if settings:  # already worked out, and the wording is final
        want = dict(kept_settings(settings), kind="new", prompt=text, notes=[])
    else:
        want = understand(text, bool(source))
    old = read_meta(source) if source else {}
    kind = want["kind"]
    ratio = want["ratio"] or (old.get("ratio") if kind != "new" else None) or "1:1"
    long = want["long"] or (old.get("long") if kind != "new" else None)
    meta = {"kind": kind, "prompt": want["prompt"], "ratio": ratio, "long": long}
    if kind == "again":  # more versions of the same request
        if not old.get("kind"):
            raise ValueError("that picture was made in ComfyUI, so describe the change you want instead")
        source = old.get("source")
        meta.update(kind=old["kind"], prompt=old["prompt"])
        if old["kind"] == "resize":
            raise ValueError("ask for more versions of the original picture, not the enlarged one")
    if meta["kind"] == "new":
        source = None
    if source and valid(source):
        meta["from_ratio"] = read_meta(source)["ratio"]
    if source:
        if not valid(source):
            raise ValueError("the picture that one was made from has been cleared out, so describe what you want instead")
    meta["source"] = source
    meta["title"] = title(meta["prompt"] or "") if meta["kind"] == "new" else old.get("title") or title(old.get("prompt") or "")
    count = 1 if meta["kind"] == "resize" else want["count"]
    if not meta["prompt"]:
        raise ValueError("say what you'd like to see in the picture")
    fw, fh = final_size(ratio, long) if long else base_size(ratio)
    what = {"new": "New picture", "change": "Changing the last picture", "resize": "Enlarging the last picture"}[meta["kind"]]
    if count > 1:
        what = f"{count} new pictures" if meta["kind"] == "new" else f"{count} versions of that change"
    if want["kind"] == "again":
        what = f"{count} more like that"
    return meta, count, f"{what}, {fw} \u00d7 {fh}", want["notes"]


def refresh_jobs():
    with lock:
        open_ids = [k for k, v in jobs.items() if v["state"] in ("waiting", "drawing")]
    if not open_ids:
        return
    q = comfy("/queue")
    running = {x[1] for x in q.get("queue_running", [])}
    pending = {x[1] for x in q.get("queue_pending", [])}
    for pid in open_ids:
        state, err = None, None
        if pid in running:
            state = "drawing"
        elif pid in pending:
            state = "waiting"
        else:
            h = comfy("/history/" + pid).get(pid)
            if h:
                st = h.get("status", {})
                if st.get("status_str") == "success":
                    state = "done"
                    at = {m[0]: m[1].get("timestamp") for m in st.get("messages", [])}
                    start, end = at.get("execution_start"), at.get("execution_success")
                    with lock:
                        jobs[pid]["took"] = round((end - start) / 1000, 1) if start and end else None
                        jobs[pid]["files"] = [SUBFOLDER + "/" + i["filename"] for i in h["outputs"].get("13", {}).get("images", [])]
                else:
                    kinds = {m[0]: m[1] for m in st.get("messages", [])}
                    if "execution_interrupted" in kinds:
                        state = "stopped"
                    else:
                        state = "failed"
                        err = kinds.get("execution_error", {}).get("exception_message", "Unknown error")
            elif time.time() - jobs[pid]["created"] > 10:
                state = "stopped"
        if state:
            with lock:
                jobs[pid].update(state=state, error=err)
            if state == "done":
                prune()


gpu_lock = threading.Lock()
gpu_last = [0, None]


def gpu():
    """Live graphics card readings, looked up at most once a second however many tabs are open."""
    with gpu_lock:
        if time.time() - gpu_last[0] > 1:
            try:
                out = subprocess.run(
                    ["nvidia-smi", "--query-gpu=utilization.gpu,memory.used,memory.total,temperature.gpu,power.draw",
                     "--format=csv,noheader,nounits"],
                    capture_output=True, text=True, timeout=5, stdin=subprocess.DEVNULL, creationflags=subprocess.CREATE_NO_WINDOW).stdout
                values = []
                for part in out.strip().splitlines()[0].split(","):
                    try:
                        values.append(float(part))
                    except ValueError:  # a reading this card doesn't offer
                        values.append(None)
                reading = dict(zip(("load", "used", "total", "temp", "watts"), values))
            except (OSError, IndexError, subprocess.TimeoutExpired):
                reading = None
            gpu_last[:] = [time.time(), reading]
        return gpu_last[1]


def prune():
    """Keep the newest pictures and delete the oldest beyond that. Pictures a waiting request needs are left alone."""
    if not os.path.isdir(OUT_DIR):
        return
    with lock:
        needed = {v.get("source") for v in jobs.values() if v["state"] in ("waiting", "drawing")}
    found = sorted((e for e in os.scandir(OUT_DIR) if e.is_file() and re.fullmatch(r"image_\d+_\.png", e.name)),
                   key=lambda e: e.stat().st_mtime, reverse=True)
    for e in found[KEEP:]:
        if SUBFOLDER + "/" + e.name not in needed:
            try:
                os.remove(e.path)
            except OSError:
                pass  # open somewhere; it goes next time


def save_copy(name):
    """Copy one picture to the saved folder as "Paper Boat 2026-12-25.png"."""
    source = os.path.join(OUTPUT, name)
    meta = read_meta(name)
    stem = (meta.get("title") or title(meta.get("prompt") or "Picture")) + time.strftime(" %Y-%m-%d", time.localtime(os.path.getmtime(source)))
    os.makedirs(SAVED, exist_ok=True)
    with lock:
        for i in range(1, 1000):
            path = os.path.join(SAVED, stem + (f" ({i})" if i > 1 else "") + ".png")
            if not os.path.exists(path):
                shutil.copy2(source, path)
                return os.path.basename(path)
            if filecmp.cmp(source, path, shallow=False):  # already saved
                return os.path.basename(path)
    raise ValueError("there are too many saved pictures with that name")


def settings(change=None):
    try:
        with open(SETTINGS, encoding="utf-8") as f:
            now = json.load(f)
    except (OSError, ValueError):
        now = {}
    if change is not None:
        now["hide_gpu"] = bool(change.get("hide_gpu"))
        with open(SETTINGS, "w", encoding="utf-8") as f:
            json.dump(now, f)
    return {"hide_gpu": bool(now.get("hide_gpu")), "improve_with": NAMES[WITH]}


def start_comfy():
    global comfy_child, comfy_log, started_with
    if comfy_log:
        comfy_log.close()
    comfy_log = open(os.path.join(HERE, "comfyui.log"), "w", encoding="utf-8")
    started_with = launch_args(tuning.now)
    comfy_child = subprocess.Popen(
        [os.path.join(COMFY_ROOT, "python_embeded", "python.exe"), "-s", r"ComfyUI\main.py",
         "--windows-standalone-build", "--listen", "127.0.0.1", "--disable-auto-launch", *started_with],
        cwd=COMFY_ROOT, stdin=subprocess.DEVNULL, stdout=comfy_log, stderr=comfy_log, creationflags=subprocess.CREATE_NO_WINDOW)


def restart_comfy():
    if comfy_child is None:
        raise ValueError("ComfyUI was already open when Slippers started, so close both and open Slippers again")
    with lock:
        if any(v["state"] in ("waiting", "drawing") for v in jobs.values()):
            raise ValueError("a picture is still being made, so try again when it's done")
    comfy_child.terminate()
    comfy_child.wait(20)
    start_comfy()


def recover():
    """If ComfyUI stopped while starting with changed launch options, start it once more with the ones picked for this PC."""
    global notice
    with recovering:
        if not comfy_child or comfy_child.poll() is None or started_with == launch_args(tuning.best):
            return False
        tuning.use(dict(tuning.now, **{f["id"]: tuning.best[f["id"]] for f in FIELDS if f["when"] == "start"}))
        notice = "ComfyUI couldn't start with those launch options, so they were set back to the ones picked for this PC."
        start_comfy()
        return True


recovering = threading.Lock()
samplers = []


def tuning_info():
    if not samplers and comfy_ready():
        try:
            samplers.extend(comfy("/object_info/KSamplerSelect")["KSamplerSelect"]["input"]["required"]["sampler_name"][1]["options"])
            BY_ID["sampler"]["options"] = [[x, x] for x in samplers]
        except (KeyError, IndexError, TypeError, OSError):
            pass
    have = loras()
    gone = {v["lora"] for v in [tuning.now, *tuning.presets.values()]} - {"", *have}
    BY_ID["lora"]["options"] = [["", "None"]] + [[x, x[:-12]] for x in have] + [[x, x[:-12] + " (missing)"] for x in sorted(gone)]
    pc = f"{tuning.vram:g} GB of graphics memory, {tuning.ram:g} GB of RAM" if tuning.vram else f"no NVIDIA card found, {tuning.ram:g} GB of RAM"
    return {"fields": FIELDS, "now": tuning.now, "best": tuning.best, "presets": tuning.presets, "name": tuning.name, "pc": pc,
            "tier": tuning.row["name"], "tested": bool(tuning.row.get("tested")), "restart": comfy_child is not None and started_with != launch_args(tuning.now),
            "ours": comfy_child is not None}


thumbs = {}


def thumb(name):
    if name not in thumbs:
        with Image.open(os.path.join(OUTPUT, name)) as im:
            im = im.convert("RGB")
            im.thumbnail((900, 900))
            buf = io.BytesIO()
            im.save(buf, "JPEG", quality=88)
        if len(thumbs) > 200:
            thumbs.clear()
        thumbs[name] = buf.getvalue()
    return thumbs[name]


def valid(name):
    return bool(isinstance(name, str) and NAME_RE.match(name) and os.path.isfile(os.path.join(OUTPUT, name)))


def gallery():
    found = []
    for folder, prefix in ((OUTPUT, ""), (OUT_DIR, SUBFOLDER + "/")):
        if os.path.isdir(folder):
            found += [(e.stat().st_mtime, prefix + e.name) for e in os.scandir(folder)
                      if e.is_file() and NAME_RE.match(e.name)]
    return [name for _, name in sorted(found, reverse=True)[:120]]


class Handler(BaseHTTPRequestHandler):
    def log_message(self, *a):
        pass

    def send(self, code, body, ctype="application/json"):
        if not isinstance(body, bytes):
            body = json.dumps(body).encode()
        self.send_response(code)
        self.send_header("Content-Type", ctype)
        self.send_header("Content-Length", str(len(body)))
        self.send_header("Cache-Control", "no-store")
        self.send_header("X-Content-Type-Options", "nosniff")
        self.end_headers()
        self.wfile.write(body)

    def guarded(self, fn):
        # Only this page, on this computer, may use the server.
        if self.headers.get("Host") not in HOSTS:
            return self.send(403, {"error": "Not allowed"})
        origin = self.headers.get("Origin")
        if origin and origin not in ORIGINS:
            return self.send(403, {"error": "Not allowed"})
        try:
            fn()
        except urllib.error.HTTPError as e:
            self.send(502, {"error": "ComfyUI refused the request: " + e.read().decode("utf-8", "replace")[:400]})
        except (urllib.error.URLError, TimeoutError, ConnectionError):
            self.send(503, {"error": "ComfyUI isn't answering. It may still be starting."})
        except (KeyError, ValueError, TypeError, AttributeError) as e:
            self.send(400, {"error": f"I couldn't do that: {e}."})

    def do_GET(self):
        self.guarded(self.get)

    def do_POST(self):
        self.guarded(self.post)

    def get(self):
        u = urllib.parse.urlparse(self.path)
        if u.path == "/":
            with open(os.path.join(HERE, "index.html"), "rb") as f:
                return self.send(200, f.read(), "text/html; charset=utf-8")
        if u.path == "/state":
            ready = comfy_ready()
            if ready:
                refresh_jobs()
            with lock:
                snap = [dict(id=k, state=v["state"], error=v["error"], files=v.get("files", []), took=v.get("took")) for k, v in jobs.items()]
            problem = None
            if not ready and comfy_child and comfy_child.poll() is not None and not recover():
                problem = "ComfyUI couldn't start. Details are in comfyui.log, next to this program."
            return self.send(200, {"ready": ready, "jobs": snap, "problem": problem, "notice": notice})
        if u.path == "/settings":
            return self.send(200, settings())
        if u.path == "/tuning":
            return self.send(200, tuning_info())
        if u.path == "/gpu":
            return self.send(200, {"gpu": gpu()})
        if u.path == "/gallery":
            return self.send(200, {"images": gallery()})
        kind, _, name = urllib.parse.unquote(u.path).lstrip("/").partition("/")
        if kind in ("image", "thumb") and valid(name):
            if kind == "thumb":
                return self.send(200, thumb(name), "image/jpeg")
            with open(os.path.join(OUTPUT, name), "rb") as f:
                return self.send(200, f.read(), "image/png")
        self.send(404, {"error": "Not found"})

    def post(self):
        if self.headers.get("Content-Type", "").split(";")[0] != "application/json":
            return self.send(415, {"error": "Not allowed"})
        size = int(self.headers.get("Content-Length") or 0)
        if size > 100_000:
            return self.send(413, {"error": "That prompt is too long."})
        d = json.loads(self.rfile.read(size) or b"{}")
        if self.path == "/ask":
            text = str(d["text"]).strip()
            if not text:
                return self.send(400, {"error": "Type what you'd like to see first."})
            source = d.get("source") if valid(d.get("source")) else None
            meta, count, summary, notes = plan(text, source, d.get("settings"))
            if meta["long"] and tuning.now["sharpen"] and not os.path.isfile(UPSCALER_PATH):
                notes = notes + ["Enlarged without the sharpening model, so fine detail will look soft."]
            ids = []
            fixed = tuning.now["seed"]
            for i in range(count):
                m = dict(meta, seed=random.randrange(2**48) if fixed is None else fixed + i, text=text)
                body = {"prompt": workflow(m, m["source"]), "extra_data": {"extra_pnginfo": {"image_maker": m}}}
                pid = comfy("/prompt", body)["prompt_id"]
                with lock:
                    jobs[pid] = {"state": "waiting", "error": None, "created": time.time(), "source": m["source"]}
                ids.append(pid)
            return self.send(200, {"ids": ids, "summary": summary, "notes": notes})
        if self.path == "/spelling":
            text, changes = fix(str(d["text"]))
            shown = ", ".join(f"{a} \u2192 {b}" for a, b in changes[:6]) + (", and more" if len(changes) > 6 else "")
            return self.send(200, {"text": text, "changed": bool(changes), "note": f"Fixed: {shown}." if changes else "No spelling mistakes found."})
        if self.path == "/improve":
            text = str(d["text"]).strip()
            want = understand(text, valid(d.get("source")))
            if want["kind"] != "new" or not want["prompt"]:
                fixed, _ = fix_spelling(comfy, text)
                if fixed:
                    return self.send(200, {"changed": True, "text": fixed, "note": "Spelling fixed. The rest is in your own words, which works best for changes."})
                return self.send(200, {"changed": False, "note": "Left as you typed it. Changes work best in your own words."})
            better, who = improve(comfy, want["prompt"])
            if not better:
                return self.send(200, {"changed": False, "note": "Left exactly as you typed it."})
            keep = {"ratio": want["ratio"] or "1:1", "long": want["long"], "count": want["count"]}
            w, h = final_size(keep["ratio"], keep["long"]) if keep["long"] else base_size(keep["ratio"])
            many = f"{keep['count']} pictures" if keep["count"] > 1 else "1 picture"
            return self.send(200, {"changed": True, "text": better, "settings": keep, "note": f"{'Improved by ' + NAMES[who] if who != 'local' else 'Improved' if WITH == 'local' else 'Improved on this computer, because ' + NAMES[WITH] + ' was not available'}. Still {many}, {w} \u00d7 {h}. Edit it if you like."})
        if self.path == "/quit":
            self.send(200, {"comfy_stays": comfy_child is None})
            threading.Thread(target=self.server.shutdown, daemon=True).start()
            return
        if self.path == "/stop":
            with lock:
                mine = [k for k, v in jobs.items() if v["state"] in ("waiting", "drawing")]
            if mine:
                comfy("/queue", {"delete": mine})
                running = {x[1] for x in comfy("/queue").get("queue_running", [])}
                for pid in running.intersection(mine):
                    comfy("/interrupt", {"prompt_id": pid})
            return self.send(200, {"stopped": len(mine)})
        if self.path == "/settings":
            return self.send(200, settings(d))
        if self.path == "/tuning":
            global notice
            notice = None
            tuning.use(d["values"], d.get("name"))
            TEXT_MODEL[0] = text_model()
            return self.send(200, tuning_info())
        if self.path == "/preset":
            if d.get("delete"):
                tuning.drop(d["name"])
            else:
                tuning.keep(d["name"], d["values"])
            return self.send(200, tuning_info())
        if self.path == "/restart":
            restart_comfy()
            return self.send(200, {"restarting": True})
        if self.path == "/save":
            if not valid(d.get("name")):
                return self.send(404, {"error": "That picture isn't there any more."})
            return self.send(200, {"saved": save_copy(d["name"])})
        if self.path == "/open-folder":
            folder = lora_folder() if d.get("which") == "styles" else SAVED
            os.makedirs(folder, exist_ok=True)
            os.startfile(folder)
            return self.send(200, {})
        self.send(404, {"error": "Not found"})


class Server(ThreadingHTTPServer):
    allow_reuse_address = False  # on Windows, reuse would let two copies share the port
    daemon_threads = True


def main():
    TEXT_MODEL[0] = text_model()
    if sys.stdout is None:  # started without a window
        sys.stdout = sys.stderr = open(os.path.join(HERE, "slippers.log"), "w", encoding="utf-8", buffering=1)
    try:
        server = Server(("127.0.0.1", PORT), Handler)
    except OSError:
        print("Slippers is already running, or something else is using its address.")
        if "--no-browser" not in sys.argv:
            webbrowser.open(f"http://127.0.0.1:{PORT}")
        return
    if comfy_ready():
        print("Using the ComfyUI that is already running.")
    else:
        print("Starting ComfyUI...")
        start_comfy()
    prune()
    print(f"Slippers: http://127.0.0.1:{PORT}   (use Quit on the page to stop)")
    if "--no-browser" not in sys.argv:
        webbrowser.open(f"http://127.0.0.1:{PORT}")
    try:
        server.serve_forever()
    except KeyboardInterrupt:
        pass
    finally:
        if comfy_child:
            comfy_child.terminate()


if __name__ == "__main__":
    main()
