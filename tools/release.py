"""发布一版：给测过的那个 exe 写好带签名的版本说明，再放到 Releases。

    python3 tools/release.py 测过的FoxranAssist.exe            # 只在本地做好、核对，放在 dist/
    python3 tools/release.py 测过的FoxranAssist.exe --publish  # 另外打标签、发布

签名用的私钥放在仓库外面：~/.config/foxran-remote-assist/update-key.pem，或者用 UPDATE_KEY_FILE 指到别处。
私钥丢了，已经发出去的程序就认不出新版，只能让人自己去发布页下载；漏出去了，别人就能做假的更新。
"""

import base64
import hashlib
import json
import os
import re
import subprocess
import sys
from pathlib import Path

ROOT = Path(__file__).resolve().parents[1]
KEY = Path(os.environ.get("UPDATE_KEY_FILE") or Path.home() / ".config/foxran-remote-assist/update-key.pem")
REPO = "Ainierheokami/foxran-remote-assist"


def run(*command, data=None):
    return subprocess.run(command, input=data, check=True, capture_output=True).stdout


def found(path, pattern):
    return re.search(pattern, (ROOT / path).read_text(encoding="utf-8")).group(1)


def main(program, publish):
    exe = Path(program).read_bytes()
    version = found("windows/Session.cs", r'Version = "([\d.]+)"')
    log = (ROOT / "CHANGELOG.md").read_text(encoding="utf-8").split("\n", 1)[1].strip()
    top = re.match(r"## ([\d.]+) · \d{4}-\d\d-\d\d\n(.*?)(?=\n## |\Z)", log, re.S)
    assert top and top.group(1) == version, "CHANGELOG.md 第一条不是这一版"
    # 文件属性里的版本号也要对，免得拿错文件
    assert ("FileVersion\0" + version + ".0.0").encode("utf-16-le").replace(b"\0\0\0\0", b"\0\0") in exe.replace(b"\0\0\0\0", b"\0\0"), f"这个 exe 不是 {version}"
    # exe 里的公钥要和手上的私钥是一对
    modulus = run("openssl", "rsa", "-in", str(KEY), "-noout", "-modulus").decode().strip().split("=")[1]
    public = base64.b64encode(bytes.fromhex(modulus)).decode()
    assert public == found("windows/Update.cs", r'Modulus = "([^"]+)"') and public.encode("utf-16-le") in exe, "公钥和私钥不是一对"
    digest = hashlib.sha256(exe).hexdigest()
    body = json.dumps({"app": "FoxranAssist", "version": version, "sha256": digest, "size": str(len(exe)), "log": log}, ensure_ascii=False)
    sign = base64.b64encode(run("openssl", "dgst", "-sha256", "-sign", str(KEY), data=body.encode())).decode()
    out = ROOT / "dist"
    out.mkdir(exist_ok=True)
    (out / "FoxranAssist.exe").write_bytes(exe)
    (out / "FoxranAssist.exe.sha256").write_text(f"{digest}  FoxranAssist.exe\n")
    (out / "latest.json").write_text(json.dumps({"body": body, "sign": sign}), encoding="utf-8")
    title, _, rest = top.group(2).strip().partition("\n")
    (out / "notes.md").write_text(f"{title}\n\n{rest}\n\nSHA256：`{digest}`\n", encoding="utf-8")
    print(version, digest, len(exe))
    if publish:
        assert not run("git", "-C", str(ROOT), "status", "--porcelain"), "还有没提交的改动"
        # 三个文件一起放好才公开：先公开的话，程序会看到新版却下载不到
        print(run("gh", "release", "create", f"v{version}", *(str(out / name) for name in ("FoxranAssist.exe", "FoxranAssist.exe.sha256", "latest.json")), "-R", REPO,
                  "--target", run("git", "-C", str(ROOT), "rev-parse", "HEAD").decode().strip(), "--title", f"{version}：{title.rstrip('。')}", "--notes-file", str(out / "notes.md")).decode())


main(sys.argv[1], "--publish" in sys.argv)
