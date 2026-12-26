"""Moves a portable ComfyUI to another released version. Run by Slippers' setup with ComfyUI's own Python:
    python update_comfy.py <ComfyUI_windows_portable> <tag>
Lines starting with "say:" and "wrong:" are shown in setup. If the new version doesn't start, the old one is put back."""
import json
import os
import subprocess
import sys
import tempfile

import pygit2

NO_WINDOW = subprocess.CREATE_NO_WINDOW


def say(words, kind="say"):
    print(f"{kind}:{words}", flush=True)


def pip(*args):
    return subprocess.run([sys.executable, "-s", "-m", "pip", "install", "--no-cache-dir", "--disable-pip-version-check", *args],
                          stdout=subprocess.DEVNULL, creationflags=NO_WINDOW).returncode == 0


def packages(repo, commit):
    """Installs what that version of ComfyUI needs. Returns False if pip couldn't.
    The sample pictures and videos for ComfyUI's own templates are left out, as they are in the portable download, because they're large."""
    with tempfile.TemporaryDirectory(prefix="slippers-") as box:
        needs, plan = os.path.join(box, "needs.txt"), os.path.join(box, "plan.json")
        with open(needs, "wb") as f:
            f.write(repo[commit.tree["requirements.txt"].id].data)
        if not pip("--dry-run", "--report", plan, "-r", needs):
            return False
        with open(plan, encoding="utf-8") as f:
            found = [x["metadata"] for x in json.load(f)["install"]]
        wanted = [f"{x['name']}=={x['version']}" for x in found if not x["name"].lower().replace("_", "-").startswith("comfyui-workflow-templates-media")]
        return not wanted or pip("--no-deps", *wanted)


def starts(root):
    try:
        return subprocess.run([sys.executable, "-s", os.path.join(root, "ComfyUI", "main.py"), "--quick-test-for-ci"], cwd=root,
                              stdout=subprocess.DEVNULL, timeout=300, creationflags=NO_WINDOW).returncode == 0
    except subprocess.TimeoutExpired:
        return False


def main(root, tag):
    pygit2.option(pygit2.GIT_OPT_SET_OWNER_VALIDATION, 0)
    try:
        repo = pygit2.Repository(os.path.join(root, "ComfyUI"))
    except pygit2.GitError:
        return say("This ComfyUI can't be updated from here, because it wasn't installed with its version history.", "wrong") or 2
    fine = pygit2.GIT_STATUS_WT_NEW | pygit2.GIT_STATUS_IGNORED
    changed = [p for p, s in repo.status(untracked_files="no").items() if s & ~fine]
    if changed:
        return say(f"ComfyUI wasn't updated, because its own files have been changed on this PC ({changed[0]}).", "wrong") or 2
    old = repo.head.peel(pygit2.Commit)
    say("Downloading the new ComfyUI")
    try:
        repo.remotes["origin"].fetch([f"+refs/tags/{tag}:refs/tags/{tag}"], depth=1, proxy=True)
        new = repo.lookup_reference(f"refs/tags/{tag}").peel(pygit2.Commit)
    except (KeyError, pygit2.GitError) as e:
        return say(f"The new ComfyUI couldn't be downloaded ({e}). The one you have hasn't changed.", "wrong") or 2
    same = old.tree["requirements.txt"].id == new.tree["requirements.txt"].id
    if not same:
        say("Updating the parts ComfyUI needs. This can take a few minutes")
        if not packages(repo, new):  # before switching, so stopping here leaves a working copy
            say("Putting things back")
            packages(repo, old)
            return say("Some parts the new ComfyUI needs couldn't be installed, so it wasn't updated.", "wrong") or 2
    say("Switching to the new ComfyUI and checking that it starts")
    good = False
    try:
        repo.checkout_tree(new)
        repo.set_head(new.id)
        good = starts(root)
    except pygit2.GitError as e:
        print(e, file=sys.stderr)
    if good:
        return 0
    say("The new version didn't start. Putting the old one back")
    repo.checkout_tree(old, strategy=pygit2.GIT_CHECKOUT_FORCE)
    repo.set_head(old.id)
    if not same:
        packages(repo, old)
    return say("The new ComfyUI didn't start on this PC, so the old version was put back.", "wrong") or 2


if __name__ == "__main__":
    sys.exit(main(sys.argv[1], sys.argv[2]))
