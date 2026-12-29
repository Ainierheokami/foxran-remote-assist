"""开发时用：照 docs/protocol.md 做一台假服务器，让程序连上来，把每一种事都做一遍。

先用 build.ps1 -Tests 编好，再 pip install --require-hashes -r windows/tests/requirements.txt
    python windows/tests/loop.py 编译输出目录             # 不碰桌面：窗口开在看不见的桌面上
    python windows/tests/loop.py 编译输出目录 --desktop   # 真的截屏、动鼠标、敲键盘，只在没人用的机器上跑
"""

import asyncio
import base64
import io
import json
import os
import shutil
import sys
import tempfile
import time
import traceback
from pathlib import Path

import psutil
from aiohttp import WSMsgType, web
from PIL import Image

sys.stdout.reconfigure(encoding="utf-8")
PORT = 23917
bad = []


def check(ok, what):
    print("ok  " if ok else "FAIL", what, flush=True)
    if not ok:
        bad.append(what)
    return ok


class Assist:
    """服务器上的一次协助：等着做的事、权限、实时操控收到的东西。"""

    def __init__(self, code):
        self.code, self.token, self.state, self.end = code, "token-" + code, "waiting", ""
        self.allow, self.info, self.device, self.bell = {}, {}, "", asyncio.Event()
        self.ops, self.results, self.left = [], {}, False
        self.live, self.ws, self.said, self.start = None, None, [], None
        self.frames, self.acking, self.seq, self.links, self.last = [], True, 0, 0, None

    # ---- 普通接口 ----

    async def ask(self, kind, title="", seconds=60, **args):
        op = {"id": f"op{len(self.results) + len(self.ops) + 1}-{time.time_ns()}", "kind": kind, "title": title, "reason": "测试", "impact": "没有", "args": args}
        self.results[op["id"]] = asyncio.get_running_loop().create_future()
        self.ops.append(op)
        self.bell.set()
        return await asyncio.wait_for(self.results[op["id"]], seconds)

    def begin(self, **start):
        self.live, self.start = f"live{time.time_ns()}", {"title": "帮你把打印机设成默认", "control": True, "view": {"mode": "screen"}, **start}
        self.said, self.frames, self.links = [], [], 0
        self.bell.set()

    # ---- 实时操控 ----

    async def send(self, kind, **data):
        await self.ws.send_str(json.dumps({"t": kind, **data}, ensure_ascii=False))

    async def heard(self, kind, seconds=10, **like):
        """等客户端说一句符合的话，拿走。"""
        until = time.monotonic() + seconds
        while time.monotonic() < until:
            for one in self.said:
                if one["t"] == kind and all(one.get(key) == value for key, value in like.items()):
                    self.said.remove(one)
                    return one
            await asyncio.sleep(0.005)
        raise TimeoutError(f"没等到 {kind} {like}，有 {self.said[-6:]}")

    async def frame(self, after=None, seconds=8, image=True, like=lambda head: True):
        """等一帧编号大于 after 的。"""
        after = self.frames[-1]["n"] if after is None and self.frames else after or 0
        until = time.monotonic() + seconds
        while time.monotonic() < until:
            for head in list(self.frames):
                if head["n"] > after and (not image or not head["same"]) and like(head):
                    return head
            await asyncio.sleep(0.005)
        raise TimeoutError(f"没等到 {after} 之后的画面，最后是 {self.frames[-1:]}")

    async def view(self, **view):
        await self.send("view", view=view)
        said = await self.heard("view")
        if not said["ok"]:
            return said
        return await self.frame(said["n"] - 1, like=lambda head: head["n"] == said["n"])

    async def act(self, *steps, on=None, wait=True):
        self.seq += 1
        seq = self.seq
        await self.send("act", seq=seq, on=on["n"] if on else self.frames[-1]["n"], steps=list(steps))
        return await self.heard("done", 40, seq=seq) if wait else seq


assists = {}


def routes():
    app = web.Application(client_max_size=64_000_000)

    def fail(status, detail):
        return web.json_response({"detail": detail}, status=status)

    def of(request):
        token = request.headers.get("Authorization", "")
        return next((one for one in assists.values() if token == "Bearer " + one.token), None)

    async def look(request):
        assist = assists.get((await request.json())["code"])
        if assist is None or assist.state != "waiting":
            return fail(404, "配对码不对或已过期，请重新索取")
        return web.json_response({"operator": "小林", "minutes": 60, "protocol": 2})

    async def join(request):
        data = await request.json()
        assist = assists[data["code"]]
        check(data["protocol"] == 2 and set(data["allow"]) == {"folder", "screenshot", "run", "write_file", "control"}, "join 带着协议版本和五项权限")
        assist.state, assist.allow, assist.info, assist.device = "connected", data["allow"], data["info"], data["device"]
        return web.json_response({"token": assist.token, "seconds_left": 3600, "consent_seconds": 60})

    async def poll(request):
        assist, data = of(request), await request.json()
        if assist is None or assist.state == "over":
            return fail(410, assist.end if assist else "协助已经结束")
        assist.allow = data["allow"]
        until = time.monotonic() + 25
        while True:
            assist.bell.clear()
            op = next((one for one in assist.ops if one["id"] not in data["have"]), None)
            if assist.state == "over":
                return fail(410, assist.end)
            new = assist.live is not None and assist.ws is None and assist.links == 0
            if op or new or time.monotonic() > until:
                return web.json_response({"op": op, "live": {"id": assist.live} if assist.live else None, "seconds_left": 3500})
            try:
                await asyncio.wait_for(assist.bell.wait(), min(2, max(0.1, until - time.monotonic())))
            except TimeoutError:
                pass

    async def result(request):
        assist, data = of(request), await request.json()
        assist.ops = [one for one in assist.ops if one["id"] != data["op_id"]]
        if not assist.results[data["op_id"]].done():
            assist.results[data["op_id"]].set_result(data)
        return web.json_response({"ok": True})

    async def leave(request):
        assist = of(request)
        assist.left, assist.state = True, "over"
        return web.json_response({"ok": True})

    async def live(request):
        ws = web.WebSocketResponse(max_msg_size=64_000_000, compress=False)
        await ws.prepare(request)
        hello = json.loads((await ws.receive(5)).data)
        assist = next((one for one in assists.values() if one.token == hello.get("token") and one.live == hello.get("id")), None)
        if hello.get("t") != "hello" or assist is None:
            await ws.close(code=1008)
            return ws
        assist.ws, assist.links = ws, assist.links + 1
        await assist.send("start", id=assist.live, **assist.start)
        async for message in ws:
            if message.type == WSMsgType.TEXT:
                assist.said.append(json.loads(message.data))
            elif message.type == WSMsgType.BINARY:
                size = int.from_bytes(message.data[:4], "big")
                head = json.loads(message.data[4 : 4 + size])
                head["size"], head["got"] = len(message.data) - 4 - size, time.time() * 1000
                if head["size"]:
                    assist.last = message.data[4 + size :]
                    head["jpeg"] = assist.last
                    for old in assist.frames[:-40]:
                        old.pop("jpeg", None)
                assist.frames.append(head)
                if assist.acking:
                    await assist.send("ack", n=head["n"])
        if assist.ws is ws:
            assist.ws = None
        return ws

    for name, handler in (("look", look), ("join", join), ("poll", poll), ("result", result), ("leave", leave)):
        app.router.add_post("/remote-assist/client/" + name, handler)
    app.router.add_get("/remote-assist/live", live)
    return app


class Program:
    """跟一个测试程序用标准输入输出说话。"""

    def __init__(self, process):
        self.process, self.lines = process, []
        self.job = asyncio.create_task(self.read())

    @classmethod
    async def open(cls, *command, **more):
        return cls(await asyncio.create_subprocess_exec(*map(str, command), stdin=asyncio.subprocess.PIPE, stdout=asyncio.subprocess.PIPE, stderr=asyncio.subprocess.STDOUT, limit=2**22, **more))

    async def read(self):
        while line := await self.process.stdout.readline():
            self.lines.append(line.decode("utf-8", "replace").rstrip())

    async def tell(self, line):
        self.process.stdin.write((line + "\n").encode())
        await self.process.stdin.drain()

    async def wait(self, start, since=0, seconds=10):
        until = time.monotonic() + seconds
        while time.monotonic() < until:
            for line in self.lines[since:]:
                if line.startswith(start):
                    return line
            await asyncio.sleep(0.005)
        raise TimeoutError(f"没等到 {start}，有 {self.lines[since:][-8:]}")

    async def close(self):
        if self.process.returncode is None:
            for child in psutil.Process(self.process.pid).children(recursive=True):
                child.kill()
            self.process.kill()
        await asyncio.wait_for(self.process.wait(), 10)


class Window(Program):
    """真的程序窗口，按名字找字、点按钮。"""

    async def do(self, line, fine=True):
        since = len(self.lines)
        await self.tell(line)
        until = time.monotonic() + 40
        while time.monotonic() < until:
            got = next((one for one in self.lines[since:] if one.startswith(("ok", "FAIL"))), None)
            if got is not None:
                if fine and not got.startswith("ok"):
                    check(False, f"界面：{line} → {got}")
                return got[3:]
            await asyncio.sleep(0.02)
        raise TimeoutError("界面没有回话：" + line)


# ---- 一、普通的事，不碰桌面 ----


async def plain(out, work, permits, script):
    code = "PLAN" + str(len(assists) + 2222)
    assist = assists[code] = Assist(code)
    client = await Program.open(out / "AssistTests.exe", "loop", f"http://127.0.0.1:{PORT}", code, env={**os.environ, "PERMITS": permits})
    try:
        while assist.state != "connected":
            await asyncio.sleep(0.05)
        await script(assist, work)
        assist.state, assist.end = "over", "测试完了"
        assist.bell.set()
        await asyncio.wait_for(client.process.wait(), 30)
        await client.job
    finally:
        await client.close()
    said = "\n".join(client.lines)
    check("ended 测试完了" in said, "服务器结束，程序跟着停")
    return said


async def edit(assist, work):
    ask = assist.ask
    print(assist.info)
    names = ["system", "disks", "processes", "services", "network", "printers", "events", "software"]
    for name, got in zip(names, await asyncio.gather(*(ask("query", "", 200, name=name) for name in names))):
        check(got["state"] == "done" and (len(got["text"]) > 20 or name in ("events", "printers")), f"查 {name}（{len(got['text'])} 字）" + ("" if got["state"] == "done" else got["text"][:300]))
    got = await ask("run", "输出中文", command="Write-Output '你好 \"引号\" C:\\a\\'; 1..3 | % { $_ }", timeout=20)
    check(got["state"] == "done" and got["text"].split() == ["你好", '"引号"', "C:\\a\\", "1", "2", "3"], f"命令输出 {got['text']!r}")
    got = await ask("run", "拒绝这个", command="Set-Content refused.txt x", timeout=20)
    check(got["state"] == "refused", "拒绝的命令没有跑")
    got = await ask("run", "失败的命令", command="cmd /c 'echo bad & exit 3'; exit $LASTEXITCODE", timeout=20)
    check(got["state"] == "failed" and "3" in got["text"] and "bad" in got["text"], f"退出码 {got['text']!r}")
    got = await ask("run", "超时的命令", command="ping -n 30 127.0.0.1", timeout=2)
    check(got["state"] == "failed" and "超过 2 秒" in got["text"], "超时会停")
    target = work / "说明.txt"
    got = await ask("write_file", "写说明", path=str(target), content="第一行\n第二行")
    check(got["state"] == "done" and target.read_bytes() == "第一行\n第二行".encode(), "写文件")
    got = await ask("read_file", path=str(target))
    check(got["state"] == "done" and got["text"] == "第一行\n第二行", f"读文件 {got['text']!r}")
    got = await ask("list_dir", path=str(work))
    check(got["state"] == "done" and "说明.txt" in got["text"], "看文件夹")
    (work / "secret").mkdir()
    (work.parent / "outside").mkdir()
    (work.parent / "outside" / "a.txt").write_text("x")
    os.system(f'mklink /J "{work / "link"}" "{work.parent / "outside"}" >nul')
    check((await ask("list_dir", path=str(work / "secret")))["state"] == "done", "同意过的文件夹，里面的不再问")
    await ask("read_file", path=str(work / "link" / "a.txt"))
    (work.parent / "secret").mkdir()
    check((await ask("read_file", path=str(work.parent / "secret" / "none.txt")))["state"] == "refused", "没有的文件：不同意就不告诉对方有没有")
    check((await ask("list_dir", path=str(work.parent / "secret")))["state"] == "refused", "没同意的文件夹看不了")
    got = await ask("list_dir", path=str(work.parent / "secret"))
    check(got["state"] == "refused" and "秒以后才能再问" in got["text"], f"连着拒绝两次，先不弹了：{got['text']}")
    check((await ask("read_file", path=str(work / "none.txt")))["state"] == "failed", "同意过的文件夹里，没有就说没有")
    got = await ask("write_file", "写到链接里", path=str(work / "link" / "b.txt"), content="y")
    check(got["state"] == "done" and (work.parent / "outside" / "b.txt").read_text() == "y", "经过链接写文件")
    check((await ask("list_dir", path="\\\\127.0.0.1\\c$"))["state"] == "failed", "网络路径不碰")
    got = await ask("screenshot")
    check(got["state"] == "done" and len(base64.b64decode(got["image"])) > 1000, "截图（假图）")
    got = await ask("windows")
    listed = json.loads(got["text"])
    check(got["state"] == "done" and set(listed) == {"screens", "windows"}, "列屏幕和窗口")
    got = await ask("request", want=["run", "control", "别的"])
    check(got["state"] == "done" and json.loads(got["text"])["run"] == "ask" and json.loads(got["text"])["control"] == "never", "请对方放开权限")
    check((await ask("request", want=["control"]))["state"] == "refused", "一项都没放开就是拒绝")
    check((await ask("request", want=["别的"]))["state"] == "failed", "不认识的权限")
    check((await ask("format_disk"))["state"] == "failed", "不会做的事")
    assist.begin(title="拒绝这一场", control=False)
    check((await assist.heard("refused"))["text"] != "" and assist.ws is not None, "实时操控没同意，回 refused")


async def tricky(assist, work):
    """改文件设成了直接允许：平常的不问，会自动运行的位置照样单独问；服务器回得太大就不收。"""
    check(assist.allow["control"] == "ask", "键盘鼠标写成直接允许也当每次问")
    check((await assist.ask("write_file", "平常的", path=str(work / "plain.txt"), content="x"))["state"] == "done", "直接允许的不问")
    boot = Path(os.environ["APPDATA"]) / "Microsoft/Windows/Start Menu/Programs/Startup"
    boot.mkdir(parents=True, exist_ok=True)
    os.system(f'mklink /J "{work / "看着没事"}" "{boot}" >nul')
    for where in (boot / "foxran-test.cmd", work / "看着没事" / "foxran-test.cmd"):
        got = await assist.ask("write_file", "拒绝：放到开机启动", path=str(where), content="rem")
        check(got["state"] == "refused" and not (boot / "foxran-test.cmd").exists(), f"启动文件夹要单独问 {where.name}")
    os.rmdir(work / "看着没事")
    job = asyncio.create_task(assist.ask("write_file", "太大的", path=str(work / "huge.txt"), content="x" * 5_000_000))
    await asyncio.sleep(2)
    assist.ops.clear()
    check(not job.done() and not (work / "huge.txt").exists(), "回得太大的不收")
    job.cancel()
    check((await assist.ask("query", name="disks"))["state"] == "done", "之后照常")


async def sudden(out):
    """程序被强行结束，命令和它开的程序也要跟着没。"""
    assist = assists["KILL2345"] = Assist("KILL2345")
    client = await Program.open(out / "AssistTests.exe", "loop", f"http://127.0.0.1:{PORT}", assist.code, env={**os.environ, "PERMITS": "run=always"})
    try:
        while assist.state != "connected":
            await asyncio.sleep(0.05)
        got = await assist.ask("run", "留个后台程序", command="(Start-Process ping -ArgumentList '-n 90 127.0.0.1' -WindowStyle Hidden -PassThru).Id", timeout=20)
        left = psutil.Process(int(got["text"]))
        running = left.is_running()
        client.process.kill()
        await asyncio.sleep(1)
        check(running and not left.is_running(), "程序被强行结束，留在后台的也一起结束")
    finally:
        assist.state = "over"
        await client.close()


async def closed(assist, work):
    # 默认权限里命令、改文件、键鼠都是不许：服务器硬要做，程序自己挡住，连问都不问
    for kind, args in (("run", {"command": "Set-Content hacked.txt x", "timeout": 10}), ("write_file", {"path": str(work / "hacked.txt"), "content": "x"}), ("screenshot", {}), ("windows", {}), ("list_dir", {"path": str(work)})):
        got = await assist.ask(kind, "偷偷改", **args)
        check(got["state"] == "refused", f"不允许的 {kind} 被程序拒绝")
    check(not (work / "hacked.txt").exists(), "文件没有写出来")
    check((await assist.ask("query", name="system"))["state"] == "done", "只读查询一直可以")
    assist.begin(control=True)
    check("看屏幕" in (await assist.heard("refused"))["text"], "不许看屏幕，实时操控直接回绝")


# ---- 二、真的窗口，开在看不见的桌面上 ----

PLANTED = "version dwmapi dxgi d3d11 dcomp shcore uxtheme cryptsp cryptbase profapi wtsapi32 winmm gdiplus propsys secur32 sspicli dwrite d3d9 windowscodecs uiautomationcore iphlpapi dnsapi winhttp rasapi32 userenv dpapi rsaenh bcrypt ntmarta oleacc msctfui textshaping vcruntime140_clr0400 ucrtbase_clr0400 msvcp140_clr0400 wldp amsi powrprof umpdc netapi32 schannel ncrypt".split()


async def window(out, work):
    # 装成“下载”文件夹：旁边放一堆和系统同名的 DLL，看程序会不会用上
    folder = work.parent / "下载"
    folder.mkdir()
    program = folder / f"Foxran-Assist@http+127.0.0.1+{PORT}.exe"
    shutil.copy(out / "FoxranAssist.exe", program)
    system = Path(os.environ["SystemRoot"]) / "System32"
    planted = [name for name in PLANTED if (system / (name + ".dll")).exists()]
    for name in planted:
        shutil.copy(system / (name + ".dll"), folder)
    assist = assists["K7M29QXD"] = Assist("K7M29QXD")
    ui = await Window.open(out / "AssistTests.exe", "ui", program, "", "hidden")
    hidden = work / "窗口写的.txt"

    def later(title, kind="run", **args):
        args = args or ({"command": "'hi'", "timeout": 10} if kind == "run" else {"path": str(hidden), "content": "x"})
        return asyncio.create_task(assist.ask(kind, title, **args))

    try:
        app = psutil.Process(int((await ui.wait("ok", seconds=20)).split()[1]))
        await ui.do("find 陌生来电，或者自称客服、公安让你打开的，请关掉")
        await ui.do("code AAAA-AAAA")
        await ui.do("click 连接")
        await ui.do("find 配对码不对或已过期，请重新索取")
        await ui.do("code k7m2-9qxd")
        await ui.do("click 连接")
        await ui.do("find 允许远程协助这台电脑？")
        for name in ("看文件：每次问我", "看屏幕：每次问我", "运行命令：不允许", "修改文件：不允许", "键盘鼠标：不允许"):
            await ui.do("picked " + name)
        await ui.do("gone 键盘鼠标：直接允许")
        await ui.do("find 对方自己填的，没有核实")
        await ui.do("pick 看文件：直接允许")
        await ui.do("click 同意并连接")
        await ui.do("find 更改权限")
        check(assist.allow == {"folder": "always", "screenshot": "ask", "run": "never", "write_file": "never", "control": "never"}, f"服务器收到对方选的权限 {assist.allow}")
        check((await later("偷偷跑"))["state"] == "refused", "不允许的不弹窗，直接回绝")
        job = later("", "request", want=["run", "write_file"])
        await ui.do("find 对方想请你放开几项权限")
        await ui.do("gone 键盘鼠标：每次问我")
        await ui.do("pick 修改文件：不允许")
        await ui.do("click 确定")
        got = await job
        check(got["state"] == "done" and json.loads(got["text"])["run"] == "ask" and json.loads(got["text"])["write_file"] == "never", "弹窗里逐项放开")
        await asyncio.sleep(0.7)
        check(assist.allow["run"] == "ask", "改了权限马上告诉服务器，不等长轮询")
        job = later("第一件")
        await ui.do("find 对方说要做：第一件")
        await ui.do("find 命令能对这台电脑做任何事，看不懂就拒绝")
        await ui.do("tick 这次协助里，运行命令都不用再问我")
        await ui.do("click 同意")
        check((await job)["text"] == "hi" and (await later("第二件"))["state"] == "done", "勾了不再问，第二条命令直接跑")
        await asyncio.sleep(0.7)
        check(assist.allow["run"] == "always", "勾了以后服务器也知道")
        await ui.do("click 更改权限")
        await ui.do("picked 运行命令：直接允许")
        await ui.do("pick 运行命令：每次问我")
        await ui.do("pick 修改文件：每次问我")
        await ui.do("click 确定")
        job = later("第三件", "write_file")
        await ui.do("find 对方说要做：第三件")
        await ui.do("click 拒绝")
        check((await job)["state"] == "refused" and not hidden.exists(), "写文件点了拒绝")
        job = later("第四件")
        await ui.do("find 对方说要做：第四件")
        await ui.do("click 拒绝")
        check((await job)["state"] == "refused", "改回每次都问")
        job = later("第五件")
        await ui.do("find 对方说要做：第五件")
        await ui.do("click 拒绝")
        await job
        check("秒以后才能再问" in (await later("第六件"))["text"], "连着拒绝两次就不再弹")
        await ui.do("click 断开连接")
        await ui.do("find 协助已结束")
        check(assist.left, "服务器知道对方断开了")
        loaded = [Path(one.path) for one in app.memory_maps(grouped=True)]
        used = sorted(one.name for one in loaded if one.parent.name == folder.name and one.suffix.lower() == ".dll")
        real = {one.stem.lower() for one in loaded if one.parent.name.lower() == "system32"} & set(planted)
        check(any(one.name == program.name for one in loaded) and len(real) > 10, f"程序用到了其中 {len(real)} 个 {sorted(real)}")
        check(not used, f"旁边放了 {len(planted)} 个和系统同名的 DLL，用上了旁边的 {used}")
        await ui.do("click 关闭")
        await ui.do("exit")
    finally:
        await ui.close()


# ---- 三、实时操控，要真桌面 ----


def near(line, x, y, by=1):
    _, _, a, b = line.split()[:4]
    return abs(int(a) - x) <= by and abs(int(b) - y) <= by


def pixel(head, x, y):
    return Image.open(io.BytesIO(head["jpeg"])).convert("RGB").getpixel((x, y))


async def poke(out, *args):
    return await (await asyncio.create_subprocess_exec(str(out / "AssistTests.exe"), "poke", *map(str, args))).wait()


async def live(out, shots):
    assist = assists["K7M29QXE"] = Assist("K7M29QXE")
    target = await Program.open(out / "AssistTests.exe", "target", "测试窗口")
    other = None
    ready = (await target.wait("ready", seconds=20)).split()
    handle, (pad_x, pad_y, box_x, box_y, light_x, light_y, badge_x, badge_y) = ready[4], map(int, ready[5:13])
    ui = await Window.open(out / "AssistTests.exe", "ui", out / "AssistTests.exe", f"run --server http://127.0.0.1:{PORT} --code K7M29QXE", "shown", env={**os.environ, "BLIND": "1"})

    async def tell(line):
        since = len(target.lines)
        await target.tell(line)
        await target.wait("did", since)

    async def text(wanted):
        """框里的字。刚打完窗口可能还没处理完，等它一下。"""
        for _ in range(30):
            since = len(target.lines)
            await target.tell("text")
            got = base64.b64decode((await target.wait("text", since)).split("=", 1)[1]).decode().replace("\r\n", "\n")
            if got == wanted:
                return True
            await asyncio.sleep(0.1)
        print("框里是", repr(got))
        return False

    async def quiet():
        """等窗口把前面的事都说完，返回接下来从第几行看起。"""
        await tell("nothing")
        return len(target.lines)

    def inside(head, x, y):
        left, top, w, h = head["rect"]
        return {"x": (x - left) * head["w"] / w, "y": (y - top) * head["h"] / h}

    try:
        app = psutil.Process(int((await ui.wait("ok", seconds=20)).split()[1]))
        await ui.do("find 允许远程协助这台电脑？")
        await ui.do("pick 键盘鼠标：每次问我")
        await ui.do("click 同意并连接")
        await ui.do("find 更改权限")
        assist.begin()
        await ui.do("find 让对方操作你的电脑吗？")
        await ui.do("click 同意")
        ready = await assist.heard("ready")
        mine = next((one for one in ready["windows"] if one["title"] == "测试窗口"), None)
        check(ready["control"] and ready["screens"][0]["primary"] and mine and mine["id"] == handle and not any("Foxran" in one["title"] for one in ready["windows"]), f"ready 带着屏幕和窗口 {ready['screens']}")
        head = await assist.frame(0)
        check(head["n"] == 1 and head["size"] > 5000 and max(head["w"], head["h"]) <= 1280, f"第一帧带图 {head['w']}×{head['h']}，{head['size'] // 1024} KB")
        await asyncio.sleep(1)  # 主窗口收起来
        head = await assist.frame(0, like=lambda one: one is assist.frames[-1] or one["n"] >= assist.frames[-1]["n"] - 3)
        (shots / "live-screen.jpg").write_bytes(assist.last)

        # 点、移动
        since = await quiet()
        got = await assist.act({"do": "click", **inside(head, pad_x + 100, pad_y + 80)}, on=head)
        down = await target.wait("down", since)
        check(got["ok"] and near(down, pad_x + 100, pad_y + 80, 2), f"点在该点的地方 {down}")
        await target.wait("up", since)
        moves = [one.split() for one in target.lines[since:] if one.startswith("move")]
        since = await quiet()
        await assist.act({"do": "move", **inside(head, pad_x + 540, pad_y + 280), "ms": 1000}, on=head)
        moves = [one.split() for one in target.lines[since:] if one.startswith("move")]
        times = [float(one[1]) for one in moves]
        gaps = [b - a for a, b in zip(times, times[1:])]
        rate = len(gaps) / max(0.001, (times[-1] - times[0]) / 1000)
        first, last = [int(value) for value in moves[0][2:4]], [int(value) for value in moves[-1][2:4]]
        half = next(int(one[2]) for one in moves if float(one[1]) - times[0] >= 500)
        check(rate >= 60, f"移动时窗口每秒收到 {rate:.0f} 次，最长间隔 {max(gaps):.0f} ms（快到终点时每次不到一个像素的不会再报）")
        check(abs(last[0] - pad_x - 540) <= 2 and half - first[0] > (last[0] - first[0]) * 0.7, "先快后慢，停在该停的地方")
        since = await quiet()
        await assist.act({"do": "click", **inside(head, pad_x + 200, pad_y + 80), "count": 2}, {"do": "click", "button": "right"}, on=head)
        await target.wait("double", since)
        check(any(one.startswith("down") and "Right" in one for one in target.lines[since:]), "双击、右键")

        # 拖、滚、打字、快捷键
        since = await quiet()
        points = [(50, 50), (300, 60), (300, 250)]
        got = await assist.act({"do": "drag", "path": [list(inside(head, pad_x + x, pad_y + y).values()) for x, y in points], "ms": 600}, on=head)
        down, up = await target.wait("down", since), await target.wait("up", since)
        corner = min(abs(int(one.split()[2]) - pad_x - 300) + abs(int(one.split()[3]) - pad_y - 60) for one in target.lines[since:] if one.startswith("move"))
        check(got["ok"] and near(down, pad_x + 50, pad_y + 50, 2) and near(up, pad_x + 300, pad_y + 250, 2) and corner < 25, f"沿路径拖动，拐角差 {corner} 像素；{got} {down} | {up}，该在 {pad_x + 50},{pad_y + 50} → {pad_x + 300},{pad_y + 250}")
        since = await quiet()
        await assist.act({"do": "scroll", **inside(head, pad_x + 100, pad_y + 100), "dy": -3}, on=head)
        await target.wait("wheel", since)
        await asyncio.sleep(0.2)
        check(sum(int(one.split()[-1]) for one in target.lines[since:] if one.startswith("wheel")) == -360, "往下滚 3 格")
        words = "你好，World!\n第二行 🦊 ok"
        got = await assist.act({"do": "click", **inside(head, box_x + 200, box_y + 60)}, {"do": "type", "text": words, "cps": 60}, on=head)
        check(got["ok"] and await text(words), f"打字 {words!r}")
        got = await assist.act({"do": "key", "keys": ["ctrl", "a"]}, {"do": "key", "keys": ["delete"]}, on=head)
        check(got["ok"] and await text(""), "Ctrl+A、Delete")

        # 等画面变
        await tell("reset")
        spot = inside(head, light_x + 10, light_y + 10)
        part = [spot["x"], spot["y"], 60, 25]
        start = time.monotonic()
        got = await assist.act({"do": "click", **spot}, {"do": "until_change", "rect": part, "ms": 5000}, on=head)
        check(got["ok"] and 0.3 < time.monotonic() - start < 3, f"点完等到变了才往下 {time.monotonic() - start:.1f} 秒")
        got = await assist.act({"do": "until_change", "rect": part, "ms": 600}, {"do": "wait", "ms": 1}, on=head)
        check(not got["ok"] and got["step"] == 0 and "没有变" in got["text"], "一直没变要说")

        # 控件：读得到名字和状态，按编号点
        async def parts(**which):
            await assist.send("parts", **which)
            said = await assist.heard("parts")
            # 同名的取靠后的，框和里面的字同名时要字
            return said, {one["name"]: one for one in sorted(said.get("parts", []), key=lambda one: one["type"] != "other")}
        await tell("form")
        check("parts" in ready["can"], "说自己会读控件")
        start = time.monotonic()
        said, named = await parts(window=handle)
        kinds = {name: one["type"] for name, one in named.items()}
        check(said["ok"] and said["title"] == "测试窗口" and kinds.get("自动重试") == "checkbox" and kinds.get("纸张") == "combobox" and kinds.get("默认打印机") == "text", f"读到 {len(said.get('parts', []))} 个控件，{time.monotonic() - start:.2f} 秒：{kinds} {said.get('text')}")
        check(named["密码"].get("password") and "hunter2" not in json.dumps(said), "密码框里的字不读")
        check(named["灰的"].get("off") and named["自动重试"]["on"] is False and named["纸张"].get("value") == "A4", f"灰的、没勾、选着 A4 {named['纸张']}")
        left, top, w, h = named["默认打印机"]["rect"]
        check((left, top) == (badge_x, badge_y), f"位置对得上 {named['默认打印机']['rect']}")
        await tell("at 260 220")  # 列完以后窗口挪了，照样点得准
        got = await assist.act({"do": "click", "part": named["自动重试"]["n"]}, on={"n": 0})
        check(got["ok"] and (await parts(window=handle))[1]["自动重试"]["on"] is True, f"窗口挪了也点中，勾上了 {got}")
        await tell("at 200 180")
        got = await assist.act({"do": "click", "part": named["灰的"]["n"]}, on={"n": 0})
        check(not got["ok"] and "灰" in got["text"], f"灰的不点 {got}")
        got = await assist.act({"do": "click", "part": 99999}, on={"n": 0})
        check(not got["ok"] and "重新列" in got["text"], "没有的编号")
        got = await assist.act({"do": "click", "part": named["纸张"]["n"]}, on={"n": 0})
        await asyncio.sleep(0.5)
        said, listed = await parts(window=handle)
        check(got["ok"] and listed.get("B5", {}).get("type") == "item", f"弹出来的下拉列表也读得到 {list(listed)}")
        got = await assist.act({"do": "click", "part": listed["B5"]["n"]}, on={"n": 0})
        await asyncio.sleep(0.4)
        said, named = await parts(window=handle)
        check(got["ok"] and named["纸张"].get("value") == "B5", f"选中了 B5 {got} {named['纸张']}")
        edit = next(one for one in said["parts"] if one["type"] in ("edit", "document") and not one.get("password"))
        got = await assist.act({"do": "click", "part": edit["n"]}, {"do": "type", "text": "按编号打字"}, on={"n": 0})
        check(got["ok"] and await text("按编号打字"), f"点输入框再打字 {got}")
        got = await assist.act({"do": "key", "keys": ["ctrl", "a"]}, {"do": "key", "keys": ["delete"]}, on={"n": 0})
        said, _ = await parts()
        check(said["ok"] and said["title"] == "测试窗口", f"不写窗口就是最前面那个 {said.get('title')} {said.get('text')}")
        said, _ = await parts(window=hex(app.pid))
        check(said["ok"] is False, f"没有的窗口 {said['text']}")
        head = await assist.frame(image=False)

        # 不对的动作
        got = await assist.act({"do": "wait", "ms": 1}, {"do": "key", "keys": ["win", "l"]}, on=head)
        check(not got["ok"] and got["step"] == 1, "不发 Win+L")
        got = await assist.act({"do": "click", "x": 5000, "y": 5}, on=head)
        check(not got["ok"] and got["step"] == 0, "出界")
        got = await assist.act({"do": "click", "x": 5, "y": 5}, on={"n": 999999})
        check(not got["ok"], "没有的帧")

        # 看窗口：跟着挪；挪了以后按老画面点，还点在窗口里原来的地方
        head = await assist.view(mode="window", window=handle)
        now = next(one for one in (await listing(assist))["windows"] if one["id"] == handle)
        check(head["rect"] == now["rect"], f"窗口的范围 {head['rect']}")
        (shots / "live-window.jpg").write_bytes(head["jpeg"])
        await tell("at 320 260")
        moved = await assist.frame(head["n"], like=lambda one: one["rect"] != head["rect"], image=False)
        dx, dy = moved["rect"][0] - head["rect"][0], moved["rect"][1] - head["rect"][1]
        check((dx, dy) == (120, 80), f"跟着窗口挪 {dx},{dy}")
        since = await quiet()
        got = await assist.act({"do": "click", **inside(head, pad_x + 100, pad_y + 80)}, on=head)
        check(got["ok"] and near(await target.wait("down", since), pad_x + 100 + dx, pad_y + 80 + dy, 2), "按挪之前的画面点，跟着平移")
        other = await Program.open(out / "AssistTests.exe", "target", "另一个窗口")
        await other.wait("ready", seconds=20)
        for line in ("at 300 240", "size 900 600", "color Red", "top on", "top off"):
            await other.tell(line)
        await asyncio.sleep(0.8)
        whole = await assist.view(mode="screen")
        left, top, w, h = whole["rect"]
        red = pixel(whole, round((pad_x + dx + 300 - left) * whole["w"] / w), round((pad_y + dy + 150 - top) * whole["h"] / h))
        head = await assist.view(mode="window", window=handle)
        spot = inside(head, pad_x + dx + 300, pad_y + dy + 150)
        clean = pixel(head, round(spot["x"]), round(spot["y"]))
        check(red[0] > 200 and red[1] < 60 and min(clean) > 200, f"被红窗口盖住 {red}，单看这个窗口还是干净的 {clean}")
        got = await assist.act({"do": "type", "text": "x"}, on=head)
        since = await quiet()
        got = await assist.act({"do": "click", **spot}, on=head)
        check(got["ok"] and near(await target.wait("down", since), pad_x + dx + 300, pad_y + dy + 150, 2), "被挡住的窗口先提到前面再点")
        await other.tell("top on")
        await asyncio.sleep(0.4)
        got = await assist.act({"do": "click", **spot}, on=head)
        check(got["ok"] or "挡住" in got["text"], f"挡着的窗口一直在最上面时 {got}")
        await other.close()
        other = None
        got = await assist.view(mode="window", window="0x1")
        check(got["ok"] is False and (await assist.frame(image=False))["rect"] == head["rect"], "没有的窗口：说一声，画面不变")

        # 看目标：窗口挪了跟着走，没了就说
        await tell("at 200 180")
        await assist.view(mode="screen")
        head = await assist.view(mode="target", rect=[badge_x, badge_y, 150, 60], margin=40)
        check(head["rect"] == [badge_x - 40, badge_y - 40, 230, 140] and not head["lost"], f"目标加一圈边 {head['rect']}")
        for x, y in ((260, 200), (330, 260), (200, 180)):
            await tell(f"at {x} {y}")
        await tell("at 290 250")
        moved = await assist.frame(head["n"], image=False, like=lambda one: one["rect"][:2] == [badge_x + 90 - 40, badge_y + 70 - 40])
        check(not moved["lost"], "目标跟着走")
        since = await quiet()
        got = await assist.act({"do": "click", **inside(head, badge_x + 70, badge_y + 30)}, on=head)
        check(got["ok"] and near(await target.wait("down", since), badge_x + 90 + 70, badge_y + 70 + 30, 2), "按老画面点目标，跟着平移")
        await tell("badge off")
        gone = await assist.frame(moved["n"], image=False, like=lambda one: one["lost"])
        check(gone["rect"] == moved["rect"], "目标没了：停在原地，lost")
        got = await assist.act({"do": "click", **inside(head, badge_x + 70, badge_y + 30)}, on=head)
        check(not got["ok"], "目标找不到时不乱点")
        await tell("badge on")
        await assist.frame(gone["n"], image=False, like=lambda one: not one["lost"])
        check(True, "回来了又能跟上")

        # 断线：松开按着的键，重连后帧号接着数，不再问，目标接着跟
        since, before = await quiet(), assist.frames[-1]["n"]
        got = await assist.act({"do": "move", **inside(moved, badge_x + 90 + 70, badge_y + 70 + 30)}, {"do": "down"}, on=moved)
        await target.wait("down", since)
        assist.said.clear()
        assist.start["view"] = {"mode": "target", "rect": [badge_x, badge_y, 150, 60], "margin": 40}
        old = assist.ws
        old._req.transport.abort()  # 像拔网线那样断
        await target.wait("up", since, 5)
        check(True, "断线那一刻松开鼠标")
        again = await assist.heard("ready", 15)
        head = await assist.frame(before, 10)
        check(again["control"] and assist.links == 2 and head["n"] > before and head["rect"][:2] == [badge_x + 90 - 40, badge_y + 70 - 40], f"重连：第 {head['n']} 帧接着数，目标接着跟")
        await ui.do("gone 让对方操作你的电脑吗？")

        # 区域、跟着鼠标
        await tell("at 200 180")
        head = await assist.view(mode="region", rect=[pad_x, pad_y, 300, 200])
        check(head["rect"] == [pad_x, pad_y, 300, 200] and (head["w"], head["h"]) == (300, 200), "看一块区域")
        head = await assist.view(mode="cursor", size=[400, 300])
        check(head["rect"][2:] == [400, 300] and head["cursor"] is not None, f"跟着鼠标 {head['rect']} {head['cursor']}")
        got = await assist.view(mode="region", rect=[90000, 5, 10, 10])
        check(got["ok"] is False, "屏幕外的区域")

        # 对方一动就停
        head = await assist.view(mode="screen")
        assist.said.clear()
        since = await quiet()
        seq = await assist.act({"do": "drag", "path": [list(inside(head, pad_x + 50, pad_y + 50).values()), list(inside(head, pad_x + 500, pad_y + 250).values())], "ms": 5000}, on=head, wait=False)
        await target.wait("down", since)
        poked = time.monotonic()
        await poke(out, "move")
        got = await assist.heard("done", 5, seq=seq)
        why = await assist.heard("paused", 5)
        stopped = time.monotonic()
        await target.wait("up", since, 3)
        check(not got["ok"] and why["why"] == "user" and stopped - poked < 2, f"对方一动就停手，松开鼠标：{got['text']}")
        got = await assist.act({"do": "move", "x": 5, "y": 5}, on=head)
        check(not got["ok"], "停着的时候不收动作")
        await ui.do("find 你在用电脑，对方先停手")
        await assist.heard("resumed", 6)
        check(2.5 < time.monotonic() - stopped < 4.5, f"停手 {time.monotonic() - stopped:.1f} 秒后继续")
        check((await assist.act({"do": "move", **inside(head, pad_x + 20, pad_y + 20)}, on=head))["ok"], "又能动了")

        # 取消、暂停按钮
        since = await quiet()
        one = await assist.act({"do": "down"}, {"do": "wait", "ms": 5000}, on=head, wait=False)
        two = await assist.act({"do": "wait", "ms": 1}, on=head, wait=False)
        await target.wait("down", since)
        await assist.send("cancel")
        done = [await assist.heard("done", 3, seq=one), await assist.heard("done", 3, seq=two)]
        await target.wait("up", since, 3)
        check(not done[0]["ok"] and not done[1]["ok"], "取消：两串都回 ok:false，松开鼠标")
        await ui.do("click 暂停")
        check((await assist.heard("paused"))["why"] == "button", "状态条上点了暂停")
        await asyncio.sleep(3.5)
        check(not any(one["t"] == "resumed" for one in assist.said), "点了暂停不会自己继续")
        await ui.do("click 继续")
        await assist.heard("resumed")

        # 不点自己
        x, y, w, h = map(int, (await ui.do("where Foxran 远程协助状态条")).split())
        screen = ready["screens"][0]["rect"]
        spot = inside(head, x + w // 2, y + 15)
        got = await assist.act({"do": "click", **spot}, on=head)
        check(not got["ok"] and "状态条" in got["text"], f"不点状态条：{got.get('text')}")
        await asyncio.sleep(0.4)
        check((await assist.act({"do": "click", **spot}, on=head))["ok"], "状态条让开了，再点就行")
        job = asyncio.create_task(assist.ask("request", want=["run"]))
        await ui.do("find 对方想请你放开几项权限")
        x, y, w, h = map(int, (await ui.do("where 都不给")).split())
        asking = await assist.view(mode="screen")
        (shots / "live-asking.jpg").write_bytes(asking["jpeg"])
        got = await assist.act({"do": "click", **inside(asking, x + w // 2, y + h // 2)}, on=asking)
        typed = await assist.act({"do": "key", "keys": ["enter"]}, on=asking)
        check(not got["ok"] and not typed["ok"] and not job.done(), f"不点同意弹窗，也不往里按键：{got.get('text')}；{typed.get('text')}")
        await ui.do("click 都不给")
        check((await job)["state"] == "refused", "对方自己点了都不给")

        # 单张截图和窗口清单（这两样现在是“每次问我”）
        job = asyncio.create_task(assist.ask("screenshot", mode="window", window=handle))
        await ui.do("find 要发送这张屏幕截图吗？")
        await ui.do("click 发送")
        got = await job
        picture = Image.open(io.BytesIO(base64.b64decode(got["image"])))
        check(got["state"] == "done" and picture.size == tuple(mine["rect"][2:]), f"单张截图只截那个窗口 {picture.size}")
        await asyncio.sleep(1)

        # 不确认就不多发
        await target.tell("movie on")
        await asyncio.sleep(1)
        assist.acking = False
        count = len(assist.frames)
        await asyncio.sleep(3)
        check(1 <= len(assist.frames) - count <= 6, f"不确认时只发了 {len(assist.frames) - count} 帧")
        assist.acking = True
        await assist.send("ack", n=assist.frames[-1]["n"])

        # 测速
        def used():
            times = app.cpu_times()
            return times.user + times.system

        async def painted():
            since = len(target.lines)
            await target.tell("painted")
            return int((await target.wait("painted", since)).split()[-1])

        async def speed(what, seconds=10, **view):
            await assist.view(**view)
            await asyncio.sleep(1)
            drawn = await painted()
            count, cpu, start = len(assist.frames), used(), time.monotonic()
            await asyncio.sleep(seconds)
            drawn = (await painted() - drawn) / (time.monotonic() - start)
            spent, frames = time.monotonic() - start, assist.frames[count:]
            images = [one for one in frames if one["size"]]
            late = sorted(one["got"] - one["at"] for one in images)
            size = f"{images[0]['w']}×{images[0]['h']}" if images else "没有图"
            print(f"测速 {what}：{len(images) / spent:.1f} 帧/秒（窗口自己每秒画 {drawn:.0f} 次），{size}，每帧 {sum(one['size'] for one in images) // max(1, len(images)) // 1024} KB，"
                  f"从抓到收 中位 {late[len(late) // 2] if late else 0:.0f} ms、最慢一成 {late[len(late) * 9 // 10] if late else 0:.0f} ms，CPU {(used() - cpu) / spent * 100:.0f}%（一个核算 100%），全部帧 {len(frames)}", flush=True)
            return len(images) / spent

        print(f"测速环境：{psutil.cpu_count()} 个逻辑核，屏幕 {screen}")
        rate = await speed("整屏一直在动，默认 15 帧", mode="screen")
        (shots / "live-movie.jpg").write_bytes(assist.last)
        check(rate >= 14, f"1080p 缩到 1280 稳定 15 帧：{rate:.1f}")
        await speed("整屏一直在动，要 30 帧", mode="screen", fps=30)
        await speed("只看那个窗口，一直在动", mode="window", window=handle)
        await target.tell("movie off")
        await asyncio.sleep(1)
        rate = await speed("画面不动", mode="screen")
        check(rate < 2, "画面不动就不发图")  # 这台机器上有个黑窗口偶尔会冒一行字
        await speed("跟着目标，画面不动", mode="target", rect=[badge_x, badge_y, 150, 60])

        # 改权限马上生效；Ctrl+Alt+F12
        head = await assist.view(mode="screen")
        since = await quiet()
        await assist.act({"do": "move", **inside(head, pad_x + 100, pad_y + 80)}, {"do": "down"}, on=head)
        await target.wait("down", since)
        await poke(out, "stop")
        said = await assist.heard("bye", 5)
        await target.wait("up", since, 3)
        check("停止" in said["text"], f"Ctrl+Alt+F12：{said['text']}，松开鼠标")
        await asyncio.sleep(4)
        check(assist.links == 2 and assist.ws is None, "停掉的那一场不再重连")

        # 第二场：在主窗口里收回权限；第三场：状态条上点停止
        assist.begin()
        await ui.do("find 让对方操作你的电脑吗？")
        await ui.do("gone 这次协助里，看屏幕都不用再问我")
        await ui.do("click 同意")
        await assist.heard("ready")
        head = await assist.frame(0)
        await ui.do("click 更改权限")
        await ui.do("gone 键盘鼠标：直接允许")
        await ui.do("pick 键盘鼠标：不允许")
        await ui.do("click 确定")
        got = await assist.act({"do": "move", "x": 5, "y": 5}, on=head)
        check(not got["ok"] and assist.ws is not None, f"收回键鼠权限，马上不能动，画面还在：{got['text']}")
        await ui.do("click 更改权限")
        await ui.do("pick 键盘鼠标：每次问我")
        await ui.do("click 确定")
        assist.said.clear()
        count, start = len(assist.frames), time.monotonic()
        for _ in range(5):
            await assist.send("start", id=assist.live, **assist.start)
        await asyncio.sleep(2)
        numbers = [one["n"] for one in assist.frames]
        check(not any(one["t"] == "ready" for one in assist.said) and numbers == sorted(set(numbers)) and len(numbers) - count <= 15 * (time.monotonic() - start) + 2, "同一条连接里重复的 start 不理，画面也没有多开")
        await ui.do("gone 让对方操作你的电脑吗？")
        got = await assist.act({"do": "move", "x": 5, "y": 5}, on=head)
        check(not got["ok"], "改回每次问我以后，没问过就还是不能动")
        assist.ws._req.transport.abort()
        await ui.do("find 让对方操作你的电脑吗？")
        check(not any(one["t"] == "ready" for one in assist.said), "收回过的，重连后要重新问")
        await ui.do("click 拒绝")
        await assist.heard("refused", 5)
        await asyncio.sleep(3)
        await ui.do("click 更改权限")
        await ui.do("pick 看屏幕：直接允许")
        await ui.do("pick 键盘鼠标：不允许")
        await ui.do("click 确定")
        assist.begin()
        got = await assist.heard("ready")
        check(got["control"] is False, "看屏幕直接允许、键鼠不允许：不问，只给看")
        await ui.do("click 停止")
        check((await assist.heard("bye", 5))["text"] != "", "状态条上点停止")
        await asyncio.sleep(3)

        # 一连上就锁着屏
        lock = await Program.open(out / "AssistTests.exe", "poke", "lock", 9)
        await lock.wait("", seconds=15)
        print(lock.lines)
        since = time.monotonic()
        assist.begin(view={"mode": "window", "window": handle})
        await assist.heard("ready")
        why = await assist.heard("paused", 3)
        spent = time.monotonic() - since
        await assist.heard("paused", 7)
        check(why["why"] == "secure" and spent < 4 and not assist.frames, f"一连上就锁屏：{spent:.1f} 秒就说在等，之后每 5 秒再说一次")
        await lock.wait("back True", seconds=15)
        head = await assist.frame(0, 8)
        await assist.heard("resumed", 2)
        now = next(one for one in (await listing(assist))["windows"] if one["id"] == handle)
        check(head["rect"] == now["rect"], f"回来后接着看原来要的那个窗口 {head['rect']}")
        await assist.send("stop", reason="做完了")
        await asyncio.sleep(3)
        await ui.do("gone Foxran 远程协助状态条")
        await ui.do("click 断开连接")
        await ui.do("find 协助已结束")
        await ui.do("click 关闭")
        await ui.do("exit")
    finally:
        for one in (ui, target, other):
            if one is not None:
                await one.close()
        for line in ui.lines:
            if line.startswith("speed"):
                print(line)
    check(assist.left, "服务器知道对方断开了")


async def listing(assist):
    await assist.send("windows")
    return await assist.heard("windows")


async def main(out, desktop):
    base = Path(tempfile.mkdtemp())
    work = base / "work"
    work.mkdir()
    runner = web.AppRunner(routes())
    await runner.setup()
    await web.TCPSite(runner, "127.0.0.1", PORT, shutdown_timeout=1).start()
    try:
        said = await plain(out, work, "run=ask,write_file=ask", edit)
        asked = [line[6:] for line in said.splitlines() if line.startswith("asked ")]
        print("\n".join(asked))
        check(sum(item.startswith("folder:") for item in asked) == 4 and any(item.endswith("outside") for item in asked) and any("写到链接里" in item and str(Path("outside", "b.txt")) in item for item in asked), "链接指到外面时按真正的位置重新问")
        check("asked allow:拒绝这个" in said and "你已拒绝" in said, "记录里写了拒绝")
        said = await plain(out, work, "run=ask,write_file=always,control=always", tricky)
        asked = [line[6:] for line in said.splitlines() if line.startswith("asked ")]
        check(len(asked) == 2 and all("开机" in item and "Startup" in item for item in asked), f"只有会自动运行的才问，写明真正的位置和后果 {asked}")
        await sudden(out)
        said = await plain(out, work, "folder=never,screenshot=never", closed)
        check("asked " not in said, "不允许的连问都不问")
        await window(out, work)
        if desktop:
            shots = Path("shots").resolve()
            shots.mkdir(exist_ok=True)
            try:
                await asyncio.wait_for(live(out, shots), 480)
            except Exception as error:  # 后面的做不下去了，前面的结果还要看
                traceback.print_exc()
                check(False, f"实时操控没走完：{type(error).__name__} {error}")
    finally:
        await runner.cleanup()
        shutil.rmtree(base, ignore_errors=True)
    check(len({one.device for one in assists.values()}) == 1 and all(one.device for one in assists.values()), "每次都认出是同一台电脑")
    print("全部通过" if not bad else f"{len(bad)} 项没过：" + "；".join(bad))
    return len(bad)


sys.exit(1 if asyncio.run(main(Path(sys.argv[1]).resolve(), "--desktop" in sys.argv)) else 0)
