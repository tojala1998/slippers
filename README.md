<img src="docs/icon.png" width="128" alt="Two pink fuzzy slippers with googly eyes">

# Slippers

A comfy front end for [ComfyUI](https://github.com/comfyanonymous/ComfyUI) on Windows. Say what you want in plain words and get a picture. No node graph.

> give me 2 wide pictures of a red fox in fresh snow
>
> make it night
>
> make it 4k

![Slippers showing a paper boat on a lake at sunrise](docs/screenshot.png)

## What it does

- **Plain requests.** Shape, size and number come from your words. You get one picture unless you ask for more.
- **Changes by asking.** "Make it night", "make it 16:9" and "another one" apply to the selected picture.
- **Sets itself up.** The first launch finds or downloads what it needs and tunes ComfyUI for your PC.
- **Starts and stops ComfyUI for you.** Close the window and it all shuts down. If ComfyUI was already open, it's left running.
- **Keeps the newest 30 pictures** and deletes the oldest after that. **Save** puts a copy in `Pictures\Slippers`, named like `Paper Boat 2026-12-25.png`. Saved copies are never deleted.
- **Fix spelling** uses an offline dictionary. **Improve** adds detail to a short request, using Claude Code, Codex or a model on your own PC.
- **GPU use, memory, temperature and power** along the top, with a box to hide them (NVIDIA only).

The pages are served to your own computer only (`127.0.0.1`).

## Set it up

You need Windows 11 and an NVIDIA graphics card. 16 GB of graphics memory is what it has been tested with. On a smaller card, setup warns you and picks memory-saving settings, which haven't been tried on real low-memory hardware yet.

1. Download this repository (**Code > Download ZIP**) and extract it somewhere with room to spare. A full install takes about 25 GB.
2. Double-click `app\build.cmd`. It makes `app\Slippers.exe` with the compiler that comes with Windows.
3. Open `app\Slippers.exe` and follow the setup. Right-click it to pin it to Start.

Setup looks for what you already have, and you choose what to use. It can fetch the rest, and nothing downloads until you press the button that shows the total size:

| What | Size | From |
|---|---|---|
| ComfyUI, portable, for NVIDIA | 2.0 GB | [Comfy-Org/ComfyUI](https://github.com/Comfy-Org/ComfyUI/releases) |
| FLUX.2 klein base 4B (picture model), or the faster 4-step version | 7.8 GB | [Comfy-Org/Flux-2-Klein-4B](https://huggingface.co/Comfy-Org/Flux-2-Klein-4B/tree/main/split_files) |
| Qwen3 4B (text model) | 8.0 GB, or 3.8 GB for small cards | same page |
| FLUX.2 VAE (finishing model) | 0.3 GB | same page |
| RealESRGAN x4plus (optional, sharper 4K) | 67 MB | [Comfy-Org/Real-ESRGAN](https://huggingface.co/Comfy-Org/Real-ESRGAN) |

Setup looks up the latest version of each one. If it can't, it uses the versions Slippers was tested with, which are listed in `app/downloads.json`. Every download is checked against its published checksum. If one is interrupted, it carries on from where it stopped.

### Use different models

For each job, setup lists every file you have that fits, along with the ones it can download. Press **Use another file** to pick one from anywhere on your PC. These work: any FLUX.2 klein 4B picture model, any Qwen3 4B text model, any FLUX.2 VAE and any sharpening model that ComfyUI can open, all as `.safetensors`. If a model goes missing later, setup opens again so you can download it or pick another.

### Updates

When Slippers opens, it asks huggingface.co and github.com whether newer versions of your models or ComfyUI are out. Nothing about you or your pictures is sent, and you can turn this off in setup. If there are any, an **Updates** button appears. It opens setup, where you choose what to update.

- An old model is removed only after the new one has downloaded and passed its check.
- ComfyUI is updated in place, so your custom nodes and models stay. If the new version doesn't start, the old one is put back.
- Slippers doesn't update itself. Download the latest copy from this page and run `app\build.cmd` again.

### Help with wording

**Improve** can use any of these. Choose in setup:

- **[Claude Code](https://claude.com/claude-code)** or **[Codex](https://github.com/openai/codex)**, if you have one installed and signed in. Your wording is sent to Anthropic or OpenAI and counts toward your usage.
- **Just this PC.** Uses the text model above. Nothing is sent anywhere.

## Advanced settings

Slippers picks ComfyUI settings to match your graphics memory and RAM. **Advanced** lets you change them: steps, guidance, sampler, seed, precision, memory mode, attention, caching and more. Save any combination as a preset and load it later. If a launch option stops ComfyUI from starting, Slippers goes back to the settings picked for your PC.

**Trained styles:** to use a LoRA you trained for FLUX.2 klein base 4B (for example with [AI Toolkit](https://github.com/ostris/ai-toolkit)), press **Advanced > Open styles folder**, put the `.safetensors` file there and pick it. You can set its strength, and its trigger word is added to your requests for you.

The rules for each size of card are in `tuning.json`. To change where Save puts copies, set `saved_folder` in `config.json`. To keep more or fewer than 30 pictures, change `KEEP` in `server.py`.

## Licence

Slippers is [MIT](LICENSE). It includes [pyspellchecker](https://github.com/barrust/pyspellchecker) (MIT, in `lib`) and Microsoft's WebView2 libraries ([their licence](app/webview2-licence/LICENSE.txt)). ComfyUI and the models aren't included and have their own licences.

Slippers is not affiliated with ComfyUI, Black Forest Labs, Microsoft or Anthropic.
