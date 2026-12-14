"""Publish dev.valheim-vn.* mods to the valheim-vn-mods GitHub repo.

Reads the GitHub token from the local Kilo config (never hard-code it here).
For each registered mod: SHA256 the locally built DLL, upload it as a
release asset (immutable per release), then merge the entry into
manifest.json on main. Clients pick the change up on next game launch.

Adjust DLL paths below to your local build outputs.
"""
import base64, hashlib, json, os, urllib.request, urllib.error
from datetime import datetime

CFG = os.path.expanduser(r"~\.config\kilo\kilo.json")
REPO = "shacalacza/valheim-vn-mods"
TAG = "core-" + datetime.now().strftime("%Y.%m.%d-%H%M")

BASE = r"C:\Users\luutr\AppData\Local\Temp\kilo\valheim-fix"
MODS = [
    {
        "guid": "dev.valheim-vn.personal-chest-ignore",
        "version": "1.1.0",
        "changelog": "Rương riêng tư được bảo vệ hoàn toàn khỏi terminal và tự động hoá.",
        "dll": BASE + r"\PCI-1.1.0\bin\Release\netstandard2.1\PersonalChestIgnore.dll",
        "target": "BepInEx/plugins/PersonalChestIgnore/PersonalChestIgnore.dll",
        "asset": "PersonalChestIgnore.dll",
    },
    {
        "guid": "dev.valheim-vn.updater",
        "version": "1.3.3",
        "changelog": "Bảng cập nhật tiếng Việt với ghi chú phiên bản ngắn gọn.",
        "dll": BASE + r"\ValheimVNUpdater\Updater\bin\Release\netstandard2.1\ValheimVN.Updater.dll",
        "target": "BepInEx/plugins/ValheimVNUpdater/ValheimVN.Updater.dll",
        "asset": "ValheimVN.Updater.dll",
    },
    {
        "guid": "dev.valheim-vn.updater.patcher",
        "version": "1.0.0",
        "changelog": "Áp dụng cập nhật an toàn khi khởi động game.",
        "dll": BASE + r"\ValheimVNUpdater\Swapper\bin\Release\netstandard2.1\ValheimVNUpdater.Patcher.dll",
        "target": "BepInEx/patchers/ValheimVNUpdater.Patcher.dll",
        "asset": "ValheimVNUpdater.Patcher.dll",
    },
]

cfg = json.load(open(CFG))
AUTH = cfg["mcp"]["github"]["headers"]["Authorization"]


def req(method, url, body=None, ctype="application/json", raw=False):
    data = body if raw else (json.dumps(body).encode() if body is not None else None)
    r = urllib.request.Request(url, data=data, method=method)
    r.add_header("Authorization", AUTH)
    r.add_header("Accept", "application/vnd.github+json")
    r.add_header("X-GitHub-Api-Version", "2022-11-28")
    r.add_header("User-Agent", "valheim-vn-publisher")
    r.add_header("Content-Type", ctype)
    try:
        with urllib.request.urlopen(r, timeout=120) as resp:
            payload = resp.read()
            return resp.status, (json.loads(payload) if payload and not raw else payload)
    except urllib.error.HTTPError as e:
        payload = e.read()
        try:
            return e.code, json.loads(payload)
        except Exception:
            return e.code, payload[:300]


owner, repo = REPO.split("/")
st, rel = req("GET", f"https://api.github.com/repos/{REPO}/releases/tags/{TAG}")
if st == 404:
    st, rel = req("POST", f"https://api.github.com/repos/{REPO}/releases",
                  {"tag_name": TAG, "name": f"Core update {TAG[5:]}",
                   "body": "Managed dev mod update (see manifest.json)."})
    print("release:", st)
rel_id = rel["id"]
have = {a.get("name") for a in rel.get("assets", [])}

entries = {}
for m in MODS:
    data = open(m["dll"], "rb").read()
    sha = hashlib.sha256(data).hexdigest()
    if m["asset"] not in have:
        url = f"https://uploads.github.com/repos/{REPO}/releases/{rel_id}/assets?name={m['asset']}"
        st, up = req("POST", url, body=data, ctype="application/octet-stream", raw=True)
        print(f"upload {m['asset']}:", st)
        assert st == 201, up
    entries[m["guid"]] = {
        "guid": m["guid"],
        "version": m["version"],
        "changelog": m.get("changelog", ""),
        "files": [{
            "path": m["target"],
            "sha256": sha,
            "size": len(data),
            "url": f"https://github.com/{REPO}/releases/download/{TAG}/{m['asset']}",
        }],
    }
    print(f"{m['guid']} v{m['version']} sha256={sha[:12]} size={len(data)}")

# merge manifest
st, cur = req("GET", f"https://api.github.com/repos/{REPO}/contents/manifest.json")
manifest = {"schema": 1, "kill_switch": False, "channel": "stable", "mods": []}
file_sha = None
if st == 200:
    manifest = json.loads(base64.b64decode(cur["content"]).decode())
    file_sha = cur.get("sha")
by_guid = {e.get("guid"): e for e in manifest.get("mods", [])}
by_guid.update(entries)
manifest["mods"] = [by_guid[k] for k in sorted(by_guid)]
body = {"message": f"Publish {TAG}",
        "content": base64.b64encode((json.dumps(manifest, indent=2) + "\n").encode()).decode()}
if file_sha:
    body["sha"] = file_sha
st, res = req("PUT", f"https://api.github.com/repos/{REPO}/contents/manifest.json", body)
print("manifest PUT:", st)
assert st in (200, 201), res
print("PUBLISH OK tag=" + TAG)
