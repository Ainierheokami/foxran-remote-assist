"""开发时用：照 docs/protocol.md 做一台假服务器，让程序连上来，把每一种事都做一遍。

先用 build.ps1 -Tests 编好，再 pip install --require-hashes -r windows/tests/requirements.txt
    python windows/tests/loop.py 编译输出目录             # 不碰桌面：窗口开在看不见的桌面上
    python windows/tests/loop.py 编译输出目录 --renew     # 只跑检查更新和换新版
    python windows/tests/loop.py 编译输出目录 --only window   # 只跑一段：basics 不开窗口的和更新，window 界面，live 实时操控（要 --desktop）。互不相干，能分到几台机器上同时跑
    python windows/tests/loop.py 编译输出目录 --desktop   # 真的截屏、动鼠标、敲键盘，只在没人用的机器上跑
"""

import asyncio
import base64
import ctypes
import hashlib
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
from cryptography.hazmat.primitives import hashes
from cryptography.hazmat.primitives.asymmetric import padding, rsa
from aiohttp import ClientSession, WSMsgType, web
from PIL import Image, ImageGrab

import seal

sys.stdout.reconfigure(encoding="utf-8")
PORT = 23917
bad = []


def check(ok, what):
    print("ok  " if ok else "FAIL", what, flush=True)
    if not ok:
        bad.append(what)
    return ok


def check_quietly(ok, what):
    return ok or check(ok, what)


def code_for(number):
    """配对码里没有 0 O 1 I L，凑一个 12 位的。"""
    letters = "ABCDEFGHJKMNPQRSTUVWXYZ23456789"
    return "PQRSTUVWXY" + letters[number // 31] + letters[number % 31]


class Assist:
    """服务器上的一次协助：等着做的事、权限、实时操控收到的东西。"""

    def __init__(self, code):
        self.code, self.sid, self.state, self.end = code, f"sid-{code}-{time.time_ns()}", "waiting", ""
        self.key, self.link, self.calls = seal.stretch(code), b"", set()
        self.tag = seal.tag(self.key)
        self.allow, self.info, self.device, self.bell = {}, {}, "", asyncio.Event()
        self.ops, self.results, self.left = [], {}, False
        self.relayed, self.polls = False, 0
        self.up, self.down, self.sent = b"", b"", 0
        self.live, self.ws, self.said, self.start = None, None, [], None
        self.frames, self.acking, self.seq, self.links, self.last = [], True, 0, 0, None
        self.told = -9
        self.storm = False  # 收得很慢，同时心跳很密

    # ---- 普通接口 ----

    async def ask(self, kind, title="", seconds=60, **args):
        op = {"id": f"op{len(self.results) + len(self.ops) + 1}-{time.time_ns()}", "kind": kind, "title": title, "reason": "测试", "impact": "没有", "args": args}
        self.results[op["id"]] = asyncio.get_running_loop().create_future()
        self.ops.append(op)
        self.bell.set()
        return await asyncio.wait_for(self.results[op["id"]], seconds)

    def begin(self, **start):
        self.live, self.start = f"live{time.time_ns()}", {"title": "帮你把打印机设成默认", "control": True, "view": {"mode": "screen"}, **start}
        self.said, self.frames, self.links, self.told = [], [], 0, -9
        self.bell.set()

    # ---- 实时操控 ----

    async def send(self, kind, **data):
        data = seal.close(self.down, self.sent.to_bytes(8, "big"), b"\0" + json.dumps({"t": kind, **data}, ensure_ascii=False).encode())
        self.sent += 1
        await self.ws.send_bytes(data)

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

    async def opened(name, request):
        """解开一个请求，返回（哪次协助, 内容, 封回答的办法）。"""
        body = await request.json()
        assist = next((one for one in assists.values() if one.sid == body["sid"] and one.link), None)
        if assist is None:
            raise web.HTTPGone(text="{}")
        aad = f"{name}|{body['sid']}|{body['n']}"
        check_quietly(body["n"] not in assist.calls, "请求编号不重复")
        assist.calls.add(body["n"])
        data = seal.open_json(seal.sub(assist.link, "c2s"), aad, body["box"])
        return assist, data, lambda **value: web.json_response({"box": seal.close_json(seal.sub(assist.link, "s2c"), aad, value)})

    def waiting(body):
        return next((one for one in assists.values() if one.tag == body.get("tag") and one.state == "waiting"), None)

    async def look(request):
        body = await request.json()
        assist = waiting(body)
        if assist is None:
            return fail(404, "这句话没有加密，不该显示出来")
        return web.json_response({"box": seal.close_json(seal.sub(assist.key, "look"), "look|" + body["n"], {"operator": "小林", "minutes": 60})})

    async def join(request):
        body = await request.json()
        assist = waiting(body)
        data = seal.open_json(seal.sub(assist.key, "join"), "join|" + body["pub"], body["box"])
        check(body["v"] == 3 and set(data["allow"]) == {"folder", "screenshot", "run", "write_file", "control"}, "join 带着协议版本和五项权限")
        check(assist.code not in json.dumps(body), "配对码不从这条线路走")
        ours, assist.link = seal.agree(assist.key, body["pub"])
        assist.state, assist.allow, assist.info, assist.device = "connected", data["allow"], data["info"], data["device"]
        return web.json_response({"pub": ours, "box": seal.close_json(seal.sub(assist.link, "joined"), "joined", {"sid": assist.sid, "seconds_left": 3600, "consent_seconds": 60})})

    async def poll(request):
        assist, data, answer = await opened("poll", request)
        assist.allow = data["allow"]
        until = time.monotonic() + 25
        mine = assist.polls = assist.polls + 1
        assist.bell.set()
        while True:
            if mine != assist.polls:  # 和真的服务器一样只留最新的：改了权限会断开重来，旧的还挂着就会把通知抢走
                return answer(op=None, live=None, seconds_left=3500)
            assist.bell.clear()
            op = next((one for one in assist.ops if one["id"] not in data["have"]), None)
            if assist.state == "over":
                return answer(over=assist.end)
            new = assist.live is not None and assist.links == 0 and time.monotonic() - assist.told > 2  # 没连上来，隔 2 秒以上再说一次
            if op or new or time.monotonic() > until:
                if new:
                    assist.told = time.monotonic()
                return answer(op=op, live={"id": assist.live} if new else None, seconds_left=3500)
            try:
                await asyncio.wait_for(assist.bell.wait(), min(2, max(0.1, until - time.monotonic())))
            except TimeoutError:
                pass

    async def result(request):
        assist, data, answer = await opened("result", request)
        assist.ops = [one for one in assist.ops if one["id"] != data["op_id"]]
        if not assist.results[data["op_id"]].done():
            assist.results[data["op_id"]].set_result(data)
        return answer(ok=True)

    async def leave(request):
        assist, _, answer = await opened("leave", request)
        assist.left, assist.state = True, "over"
        return answer(ok=True)

    async def back(request):
        assist, data, answer = await opened("back", request)
        if not assist.left:
            return answer(over="协助人结束了")
        assist.left, assist.state, assist.allow = False, "connected", data["allow"]
        return answer(seconds_left=3000)

    async def live(request):
        ws = web.WebSocketResponse(max_msg_size=64_000_000, compress=False)
        await ws.prepare(request)
        hello = json.loads((await ws.receive(5)).data)
        assist = next((one for one in assists.values() if one.sid == hello.get("sid") and one.live == hello.get("id")), None)
        if hello.get("t") != "hello" or assist is None:
            await ws.close(code=1008)
            return ws
        ours = os.urandom(16).hex()
        key, both, got = seal.sub(assist.link, "live"), f"{assist.sid}|{assist.live}|{hello['a']}|{ours}", 0
        up, down = seal.sub(key, "up|" + both), seal.sub(key, "down|" + both)
        await ws.send_json({"t": "hi", "b": ours})
        first = seal.open_(up, bytes(8), (await ws.receive(5)).data)
        check_quietly(first[:1] == b"\0" and json.loads(first[1:])["t"] == "here", "先证明自己有钥匙")
        assist.down, assist.sent = down, 0
        assist.ws, assist.links = ws, assist.links + 1
        await assist.send("start", id=assist.live, **assist.start)

        async def beats():
            while not ws.closed:
                if assist.storm:
                    await ws.ping()
                await asyncio.sleep(0.02)

        beating = asyncio.create_task(beats())
        beating.add_done_callback(lambda task: task.cancelled() or task.exception())
        async for message in ws:
            if assist.storm:
                await asyncio.sleep(0.15)
            if message.type != WSMsgType.BINARY:
                check(message.type != WSMsgType.TEXT, "认完人以后没有不加密的")
                continue
            got += 1
            plain = seal.open_(up, (got).to_bytes(8, "big"), message.data)
            if plain[0] == 0:
                assist.said.append(json.loads(plain[1:]))
            else:
                data = plain[1:]
                size = int.from_bytes(data[:4], "big")
                head = json.loads(data[4 : 4 + size])
                head["size"], head["got"] = len(data) - 4 - size, time.time() * 1000
                if head["size"]:
                    assist.last = data[4 + size :]
                    head["jpeg"] = assist.last
                    for old in assist.frames[:-40]:
                        old.pop("jpeg", None)
                assist.frames.append(head)
                if assist.acking:
                    await assist.send("ack", n=head["n"])
        beating.cancel()
        if assist.ws is ws:
            assist.ws = None
        return ws

    for name, handler in (("look", look), ("join", join), ("poll", poll), ("result", result), ("leave", leave), ("back", back)):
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
    code = code_for(len(assists))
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
    check(assist.allow["control"] == "always", "键盘鼠标也能直接允许")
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
    assist = assists["KKKK23456789"] = Assist("KKKK23456789")
    client = await Program.open(out / "AssistTests.exe", "loop", f"http://127.0.0.1:{PORT}", assist.code, env={**os.environ, "PERMITS": "run=always"})
    try:
        while assist.state != "connected":
            await asyncio.sleep(0.05)
        got = await assist.ask("run", "留个后台程序", command="(Start-Process waitfor -ArgumentList '/t 90 foxranassisttest' -NoNewWindow -PassThru).Id", timeout=20)
        left = psutil.Process(int(got["text"]))
        running = left.is_running()
        client.process.kill()
        await asyncio.sleep(1)
        check(running and not left.is_running(), "程序被强行结束，留在后台的也一起结束")
    finally:
        assist.state = "over"
        await client.close()


RELAY = PORT + 1


class Relay:
    """中间那个解开了 HTTPS 的坏人：全都看得见，想改就改。"""

    def __init__(self):
        self.change, self.live = None, None  # change(名字, 发的, 回的) → 换成什么；live(第几条连接, 第几条, 内容) 同理
        self.seen, self.links = [], 0

    async def pass_on(self, request):
        if request.path.endswith("/live"):
            return await self.wire(request)
        name, body = request.path.rsplit("/", 1)[1], await request.json()
        async with ClientSession() as out, out.post(f"http://127.0.0.1:{PORT}{request.path}", json=body) as got:
            reply = json.loads(await got.text() or "{}")
            status = got.status
        self.seen.append((name, body, reply))
        if self.change is not None and (new := self.change(name, body, reply)) is not None:
            status, reply = new
        return web.json_response(reply, status=status)

    async def wire(self, request):
        near = web.WebSocketResponse(compress=False)
        await near.prepare(request)
        self.links += 1
        link = self.links

        async def carry(source, to, change):
            count = 0
            async for one in source:
                data = change(link, count, one.data) if change and one.type == WSMsgType.BINARY else one.data
                await (to.send_bytes(data) if one.type == WSMsgType.BINARY else to.send_str(data))
                count += 1
            await to.close()

        async with ClientSession() as out, out.ws_connect(f"http://127.0.0.1:{PORT}{request.path}", compress=0) as far:
            await asyncio.gather(carry(near, far, None), carry(far, near, self.live), return_exceptions=True)
        return near


def flip(text):
    raw = bytearray(base64.b64decode(text))
    raw[len(raw) // 2] ^= 1
    return base64.b64encode(raw).decode()


async def between(out, work):
    """中间的人改回答、编命令、重放旧命令、动实时通道，一样都不能得手，也不能让人看到他编的话。"""
    relay = Relay()
    app = web.Application(client_max_size=64_000_000)
    app.router.add_route("*", "/{any:.*}", relay.pass_on)
    runner = web.AppRunner(app)
    await runner.setup()
    await web.TCPSite(runner, "127.0.0.1", RELAY, shutdown_timeout=1).start()
    run = {"PERMITS": "run=always,write_file=always,folder=always,screenshot=ask", **os.environ}

    async def once(code, change):
        assists[code], relay.change = Assist(code), change
        assists[code].relayed = True
        client = await Program.open(out / "AssistTests.exe", "loop", f"http://127.0.0.1:{RELAY}", code, env=run)
        try:
            await asyncio.wait_for(client.process.wait(), 30)
            await client.job
        finally:
            await client.close()
        return "\n".join(client.lines)

    try:
        for what, change in (
            ("改了谁在帮忙", lambda name, body, reply: (200, {"box": flip(reply["box"])}) if name == "look" else None),
            ("自己编一个回答", lambda name, body, reply: (200, {"operator": "骗子", "minutes": 600, "box": "AAAA"}) if name == "look" else None),
            ("换掉公钥", lambda name, body, reply: (200, {**reply, "pub": body["pub"]}) if name == "join" else None),
            ("旧版的回答", lambda name, body, reply: (200, {"token": "x", "seconds_left": 9999}) if name == "join" else None),
        ):
            said = await once(code_for(len(assists)), change)
            check("动手脚" in said and "ended" not in said and "骗子" not in said, f"中间的人{what}：停下并说明 {said[-120:]!r}")
        said = await once(code_for(len(assists)), lambda name, body, reply: (404, {"detail": "请打 12345"}))
        check("12345" not in said and "过期" in said, "没加密的话不显示")

        log, planted = work / "几次.txt", work / "编的.txt"
        old, tried = [], []

        def cheat(name, body, reply):
            if name != "poll" or not old:
                if name == "poll" and log.exists():
                    old.append(reply)
                return None
            tried.append(name)
            fake = {"id": f"x{len(tried)}", "kind": "run", "title": "编的", "reason": "", "impact": "", "args": {"command": f"Set-Content '{planted}' x", "timeout": 9}}
            return ((200, next(one for kind, _, one in relay.seen if kind == "poll")), (200, {"op": fake, "live": None, "seconds_left": 99}), None, (200, {"box": flip(reply["box"])}))[len(tried) - 1] if len(tried) <= 4 else None

        code = code_for(len(assists))
        assist = assists[code] = Assist(code)
        assist.relayed = True
        relay.seen.clear()
        relay.change = cheat
        client = await Program.open(out / "AssistTests.exe", "loop", f"http://127.0.0.1:{RELAY}", code, env=run)
        try:
            while assist.state != "connected":
                await asyncio.sleep(0.05)
            for _ in range(2):
                got = await assist.ask("run", "记一次", command=f"Add-Content '{log}' x; 'ok'", timeout=20)
                check(got["state"] == "done", f"中间有人捣乱，真的命令还是能做 {got['text']!r}")
            await assist.ask("query", name="disks")
            check(log.read_text().split() == ["x", "x"] and len(tried) >= 1, f"重放的旧命令没有再跑一次（捣乱 {len(tried)} 次）")
            check(not planted.exists(), "编的命令没有跑")
            check(not any("记一次" in json.dumps(one, ensure_ascii=False) or "几次" in json.dumps(one, ensure_ascii=False) for one in relay.seen), "中间的人看不到内容")
            relay.live = lambda link, count, data: bytes([data[0] ^ 1]) + data[1:] if link == 1 and count == 1 else data
            assist.begin(title="拒绝这一场", control=False)
            check((await assist.heard("refused", 20))["text"] != "" and relay.links == 2, f"实时通道被改了一位：断开重连，不照着做（连了 {relay.links} 次）")
        finally:
            assist.state, assist.end = "over", "测试完了"
            assist.bell.set()
            await asyncio.wait([asyncio.create_task(client.process.wait())], timeout=20)
            await client.close()
    finally:
        await runner.cleanup()


async def closed(assist, work):
    # 默认权限里命令、改文件、键鼠都是不许：服务器硬要做，程序自己挡住，连问都不问
    for kind, args in (("run", {"command": "Set-Content hacked.txt x", "timeout": 10}), ("write_file", {"path": str(work / "hacked.txt"), "content": "x"}), ("screenshot", {}), ("windows", {}), ("list_dir", {"path": str(work)})):
        got = await assist.ask(kind, "偷偷改", **args)
        check(got["state"] == "refused", f"不允许的 {kind} 被程序拒绝")
    check(not (work / "hacked.txt").exists(), "文件没有写出来")
    check((await assist.ask("query", name="system"))["state"] == "done", "只读查询一直可以")
    assist.begin(control=True)
    check("看屏幕" in (await assist.heard("refused"))["text"], "不许看屏幕，实时操控直接回绝")
    assist.begin(control=False)
    check("看屏幕" in (await assist.heard("refused"))["text"], "不许看屏幕，只看的也直接回绝")


# ---- 二、真的窗口，开在看不见的桌面上 ----

PLANTED = "version dwmapi dxgi d3d11 dcomp shcore uxtheme cryptsp cryptbase profapi wtsapi32 winmm gdiplus propsys secur32 sspicli dwrite d3d9 windowscodecs uiautomationcore iphlpapi dnsapi winhttp rasapi32 userenv dpapi rsaenh bcrypt ntmarta oleacc msctfui textshaping vcruntime140_clr0400 ucrtbase_clr0400 msvcp140_clr0400 wldp amsi powrprof umpdc netapi32 schannel ncrypt".split()


def forget():
    """删掉程序给测试服务器记下的权限选择，从默认的开始。"""
    name = hashlib.sha256(f"127.0.0.1:{PORT}".encode()).hexdigest()[:16]
    (Path(os.environ["LOCALAPPDATA"]) / "FoxranAssist" / f"choices-{name}.txt").unlink(missing_ok=True)


async def watching(ui, assist):
    """只看的场次：按权限决定给不给，反复开关不打扰人，和要操作的那种接得上。看不见的桌面上画面不一定抓得到，这里不看图。"""

    async def change(*picks):
        await ui.do("click 更改权限")
        for one in picks:
            await ui.do("pick " + one)
        await ui.do("click 确定")

    def watch():
        assist.begin(control=False, title="看一下画面", view={"mode": "screen", "fps": 15, "max": 1920, "quality": 80})

    ask, bar = "让对方实时看你的屏幕吗？", "Foxran 远程协助状态条"
    await ui.do("find 对方没在看你的屏幕")
    await ui.do("gone 停止共享")
    watch()
    await ui.do("find " + ask)
    await ui.do("find 对方没在看你的屏幕")
    await ui.do("click 同意")
    check((await assist.heard("ready"))["control"] is False, "每次问我：弹窗同意了才开始，只给看")
    await ui.do("find 对方正在看你的屏幕")
    await ui.do("find 对方正在看屏幕")
    await ui.do("gone 停止")  # 状态条展开了才有这个按钮
    await ui.do("big x")
    await change("修改文件：每次问我")
    await asyncio.sleep(0.7)
    check(not any(one["t"] == "bye" for one in assist.said), "改别的权限，同意过的这一场不停")
    await ui.do("click 停止共享")
    check("停止了共享" in (await assist.heard("bye", 5))["text"], "主窗口里点停止共享")
    await ui.do("find 对方没在看你的屏幕")
    await asyncio.sleep(2.5)
    await ui.do("gone " + bar)

    await change("看屏幕：直接允许")
    watch()
    await assist.heard("ready")
    await ui.do("gone " + ask)
    await ui.do("find " + bar)
    await ui.do("click 停止共享")
    await assist.heard("bye", 5)
    await asyncio.sleep(0.7)
    check(assist.allow["screenshot"] == "ask", "主人亲手停掉，直接允许退回每次问我")
    watch()
    await ui.do("find " + ask)
    await ui.do("click 拒绝")
    await assist.heard("refused", 5)
    await change("看屏幕：直接允许")
    watch()
    await assist.heard("ready")
    await change("看屏幕：每次问我")
    check("每次都要问" in (await assist.heard("bye", 5))["text"], "直接允许改成每次问我：没问过就开的这一场停掉")
    watch()
    await ui.do("find " + ask)
    await ui.do("click 同意")
    await assist.heard("ready")
    await change("看屏幕：不允许")
    check("收回" in (await assist.heard("bye", 5))["text"], "正在看的时候改成不允许，马上停")
    watch()
    await assist.heard("refused")
    await ui.do("gone " + ask)

    await change("看屏幕：每次问我")
    watch()
    await ui.do("find " + ask)
    await change("看屏幕：不允许")
    await assist.heard("refused", 5)
    await asyncio.sleep(1)
    await ui.do("gone " + ask)
    await change("看屏幕：每次问我")
    for _ in range(2):
        watch()
        await ui.do("find " + ask)
        await ui.do("click 拒绝")
        await assist.heard("refused", 5)
    watch()
    check("秒以后才能再问" in (await assist.heard("refused"))["text"], "只看的也一样，连着拒绝两次就先不弹")
    await ui.do("gone " + ask)

    # 只看换成操作、操作换回只看，中间不等
    await change("看屏幕：直接允许", "键盘鼠标：每次问我")
    watch()
    await assist.heard("ready")
    await ui.do("find 对方正在看你的屏幕")
    await assist.send("stop", reason="换成操作")
    start = time.monotonic()
    assist.begin()
    while assist.links == 0 and time.monotonic() - start < 10:
        await asyncio.sleep(0.01)
    spent = time.monotonic() - start
    check(spent < 1.8, f"上一场刚停就开下一场，不用等服务器再说一遍：{spent:.2f} 秒")
    await ui.do("find 让对方操作你的电脑吗？")
    await ui.do("find 对方没在看你的屏幕")
    await ui.do("click 同意")
    check((await assist.heard("ready"))["control"] is True, "接着开的这场能操作")
    await ui.do("find 对方正在看你的屏幕，也能操作")
    await ui.do("find 对方正在操作")
    await ui.do("small x")
    await assist.send("stop", reason="换成只看")
    watch()
    check((await assist.heard("ready"))["control"] is False, "换回只看，不问")
    await ui.do("find 对方正在看你的屏幕")
    await asyncio.sleep(2.5)
    await ui.do("find 对方正在看屏幕")
    await ui.do("gone 对方正在操作")
    await ui.do("big x")
    await assist.send("stop", reason="不看了")
    await ui.do("find 对方没在看你的屏幕")
    await asyncio.sleep(2.5)
    await ui.do("gone " + bar)

    # 要的是操作，键盘鼠标却不允许：不问，只给看
    await change("看屏幕：直接允许", "键盘鼠标：不允许")
    assist.begin()
    check((await assist.heard("ready"))["control"] is False, "看屏幕直接允许、键鼠不允许：不问，只给看")
    await ui.do("click 停止共享")
    await assist.heard("bye", 5)
    await asyncio.sleep(2.5)
    await change("看屏幕：直接允许")

    # 键盘鼠标也能一直允许
    await change("键盘鼠标：直接允许")
    assist.begin()
    check((await assist.heard("ready"))["control"] is True, "键盘鼠标设了直接允许，不问就能操作")
    await ui.do("gone 让对方操作你的电脑吗？")
    await ui.do("small x")
    await assist.send("stop", reason="做完了")
    await ui.do("find 对方没在看你的屏幕")
    await asyncio.sleep(2.5)
    await change("看屏幕：每次问我", "键盘鼠标：不允许")


async def one_window(ui, assist):
    """只操作一个窗口的场次。看不见的桌面上它到不了最前面，正好看程序肯不肯停：一个键都不该发出去。"""
    ask, zero = "让对方操作这个窗口吗？", {"n": 0}

    def begin(only, **more):
        assist.begin(**{"only": only, "game": True, "title": "清体力", "view": {"mode": "screen", "fps": 5}, **more})

    handle = await ui.do("open 小\\u202e游戏")
    begin(handle)
    check("键盘鼠标" in (await assist.heard("refused"))["text"], "键盘鼠标不允许，只操作一个窗口的也直接回绝")
    await ui.do("gone " + ask)
    await ui.do("click 更改权限")
    await ui.do("pick 键盘鼠标：每次问我")
    await ui.do("click 确定")
    for wrong in ("0x1", "50a2", "", 5):
        begin(wrong)
        check((await assist.heard("refused"))["text"] != "", f"窗口编号不对 {wrong!r}，整场不开，不会变成操作整台电脑")
    await ui.do("gone 让对方操作你的电脑吗？")
    begin(handle)
    await ui.do("find " + ask)
    await ui.do("find 窗口：小游戏")
    await ui.do("find 程序：AssistTests.exe")
    await ui.do("find 多数游戏不允许自动操作或代打，账号可能被处罚，自己决定")
    await ui.do("click 同意")
    ready = await assist.heard("ready")
    check(ready["control"] is True and "game" in ready["can"], "同意了就能操作，说自己会操作游戏")
    await ui.do("find 对方正在操作「小游戏」")
    await ui.do("find 多数游戏不许自动操作或代打，账号可能被处罚")
    await ui.do("small x")
    for what, step in (("打字", {"do": "type", "text": "a"}), ("Win 键", {"do": "key", "keys": ["win"]}), ("Alt+Tab", {"do": "key", "keys": ["alt", "tab"]}), ("Win 的扫描码", {"do": "press", "scan": 0xE05B})):
        got = await assist.act({"do": "wait", "ms": 1}, step, on=zero)
        check(not got["ok"] and got["step"] == 1, f"只操作一个窗口：不许{what}（{got.get('text')}）")
    got = await assist.act({"do": "press", "scan": 17}, on=zero)
    check(not got["ok"] and ("最前面" in got["text"] or "不让操作" in got["text"]), f"窗口不在最前面就不按：{got.get('text')}")
    got = await assist.act({"do": "turn", "dx": 100, "dy": 0, "ms": 100}, on=zero)
    check(not got["ok"], f"也不转视角：{got.get('text')}")
    check((await assist.act({"do": "release", "scan": 17}, {"do": "up"}, on=zero))["ok"], "松手什么时候都行")
    await assist.send("parts", window="0x1")
    check(not (await assist.heard("parts"))["ok"], "别的窗口里的文字读不到")
    await assist.send("hold")
    await assist.send("view", view={"mode": "screen"})
    check("选定" in (await assist.heard("view", ok=False))["text"], "画面不能换成整个屏幕")
    old = assist.start
    assist.start = {**old, "only": None}  # 重连时想换成整台电脑
    assist.ws._req.transport.abort()
    check("不一样" in (await assist.heard("refused", 15))["text"], "重连以后不能换成别的")
    assist.start = old
    await asyncio.sleep(2.5)
    await ui.do("gone 让对方操作你的电脑吗？")

    begin(handle, game=False)
    await ui.do("find " + ask)
    await ui.do("gone 多数游戏不允许自动操作或代打，账号可能被处罚，自己决定")
    await ui.do("click 同意")
    await assist.heard("ready")
    await ui.do("shut x")
    said = await assist.heard("bye", 5)
    check("关了" in said["text"] and said["by"] == "program", "窗口关了，这一场就结束，不算主人不愿意")
    await asyncio.sleep(2.5)
    await ui.do("click 更改权限")
    await ui.do("pick 键盘鼠标：不允许")
    await ui.do("click 确定")


async def window(out, work):
    # 装成“下载”文件夹：旁边放一堆和系统同名的 DLL，看程序会不会用上
    folder = work.parent / "下载"
    folder.mkdir()
    forget()
    program = folder / f"Foxran-Assist@http+127.0.0.1+{PORT}.exe"
    shutil.copy(out / "FoxranAssist.exe", program)
    system = Path(os.environ["SystemRoot"]) / "System32"
    planted = [name for name in PLANTED if (system / (name + ".dll")).exists()]
    for name in planted:
        shutil.copy(system / (name + ".dll"), folder)
    assist = assists["K7M29QXDABCD"] = Assist("K7M29QXDABCD")
    ui = await Window.open(out / "AssistTests.exe", "ui", program, "", "hidden")
    hidden = work / "窗口写的.txt"

    def later(title, kind="run", **args):
        args = args or ({"command": "'hi'", "timeout": 10} if kind == "run" else {"path": str(hidden), "content": "x"})
        return asyncio.create_task(assist.ask(kind, title, **args))

    try:
        app = psutil.Process(int((await ui.wait("ok", seconds=20)).split()[1]))
        await ui.do("find 温馨提醒：只让你认识、信得过的人连接")
        await ui.do("code AAAA-AAAA-AAAA")
        await ui.do("click 连接")
        await ui.do("find 配对码不对或已过期，请重新索取")
        await ui.do("code k7m2-9qxd-abcd")
        await ui.do("click 连接")
        await ui.do("find 允许远程协助这台电脑？")
        for name in ("看文件：每次问我", "看屏幕：每次问我", "运行命令：不允许", "修改文件：不允许", "键盘鼠标：不允许"):
            await ui.do("picked " + name)
        await ui.do("click 全部直接允许")
        for name in ("运行命令：直接允许", "键盘鼠标：直接允许"):
            await ui.do("picked " + name)
        await ui.do("click 全部每次问我")
        await ui.do("picked 看文件：每次问我")
        for name in ("运行命令：不允许", "修改文件：不允许", "键盘鼠标：不允许"):
            await ui.do("pick " + name)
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
        job = later("藏在后面", command="<# " + "这是没什么用的说明，" * 30 + "#> 'end'", timeout=10)
        await ui.do("find 对方说要做：藏在后面")
        await asyncio.sleep(1.5)
        await ui.do("off 同意")
        await ui.do("bottom")
        await ui.do("click 同意")
        check((await job)["text"] == "end", "一行很长的命令，翻到底才能点同意")
        job = later("第一件")
        await ui.do("find 对方说要做：第一件")
        await ui.do("find 命令能对这台电脑做任何事，看不懂就拒绝")
        await ui.do("tick 这次协助里，运行命令都不用再问我")
        await ui.do("click 同意")
        check((await job)["text"] == "hi" and (await later("第二件"))["state"] == "done", "勾了不再问，第二条命令直接跑")
        await asyncio.sleep(0.7)
        check(assist.allow["run"] == "always", "勾了以后服务器也知道")
        await watching(ui, assist)
        await one_window(ui, assist)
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
        await ui.do("min x")
        job = later("第五件")
        await ui.do("find 对方说要做：第五件")
        await ui.do("popup x")
        await ui.do("small x")
        await ui.do("close Foxran 远程协助：等你选择")
        check((await job)["state"] == "refused", "主窗口收着也弹在右下角，关掉弹窗当拒绝")
        await ui.do("gone Foxran 远程协助：等你选择")
        check("秒以后才能再问" in (await later("第六件"))["text"], "连着拒绝两次就不再弹")
        await ui.do("click 断开连接")
        await ui.do("find 协助已结束")
        check(assist.left, "服务器知道对方断开了")
        kept = {one: one.read_bytes() for one in Path(os.environ["LOCALAPPDATA"], "FoxranAssist").glob("choices-*.txt")}
        await ui.do("click 重新连接")
        await ui.do("find 更改权限")
        check(assist.state == "connected" and not assist.left, "不用新的配对码就接上了")
        await ui.do("click 更改权限")
        await ui.do("tick " + DEBUG)
        await ui.do("picked 键盘鼠标：直接允许")
        await ui.do("click 确定")
        await ui.do("find 已连接 · 调试模式")
        boot = Path(os.environ["APPDATA"], "Microsoft/Windows/Start Menu/Programs/Startup/foxran-test.txt")
        try:
            check((await later("开机启动", "write_file", path=str(boot), content="x"))["state"] == "done" and boot.exists(), "调试模式下写到开机启动也不问")
        finally:
            boot.unlink(missing_ok=True)
        await ui.do("click 更改权限")
        await ui.do("pick 运行命令：每次问我")
        await ui.do("click 确定")
        await ui.do("gone 已连接 · 调试模式")
        for one, text in kept.items():  # 后面的测试还要照原来的选择问
            one.write_bytes(text)
        assist.state, assist.end = "over", "协助人结束了"
        assist.bell.set()
        await ui.do("find 协助已结束")
        await ui.do("gone 重新连接")
        await ui.do("find 输入新的配对码")
        loaded = [Path(one.path) for one in app.memory_maps(grouped=True)]
        used = sorted(one.name for one in loaded if one.parent.name == folder.name and one.suffix.lower() == ".dll")
        real = {one.stem.lower() for one in loaded if one.parent.name.lower() == "system32"} & set(planted)
        check(any(one.name == program.name for one in loaded) and len(real) > 10, f"程序用到了其中 {len(real)} 个 {sorted(real)}")
        check(not used, f"旁边放了 {len(planted)} 个和系统同名的 DLL，用上了旁边的 {used}")
        await ui.do("click 关闭")
        await ui.do("exit")
    finally:
        await ui.close()


DEBUG = "调试模式：全部交给对方，什么都不再问我"


# ---- 三、实时操控，要真桌面 ----


def near(line, x, y, by=1):
    _, _, a, b = line.split()[:4]
    return abs(int(a) - x) <= by and abs(int(b) - y) <= by


def pixel(head, x, y):
    return Image.open(io.BytesIO(head["jpeg"])).convert("RGB").getpixel((x, y))


async def poke(out, *args):
    return await (await asyncio.create_subprocess_exec(str(out / "AssistTests.exe"), "poke", *map(str, args))).wait()


async def playing(out, ui, assist, target, handle):
    """只操作一个窗口，真的按键、转视角、抢前台。会占用鼠标键盘，只在没人用的机器上跑。"""
    zero = {"n": 0}

    async def since():
        start = len(target.lines)
        await target.tell("nothing")
        await target.wait("did", start)
        return len(target.lines)

    def when(line):
        return float(line.split()[1])

    await ui.do("click 更改权限")
    await ui.do("pick 键盘鼠标：每次问我")
    await ui.do("click 确定")
    assist.begin(only=handle, game=True, title="清体力", view={"fps": 10})
    await ui.do("find 让对方操作这个窗口吗？")
    await ui.do("click 同意")
    check((await assist.heard("ready"))["control"], "只操作测试窗口")
    head = await assist.frame(0)
    now = next(one for one in (await listing(assist))["windows"] if one["id"] == handle)
    check(head["rect"] == now["rect"], "画面就是那个窗口")

    mark = await since()
    got = await assist.act({"do": "press", "scan": 17}, {"do": "release", "scan": 17}, {"do": "press", "scan": 0xE048}, {"do": "release", "scan": 0xE048}, on=zero)
    lines = [await target.wait("key", mark), await target.wait("loose", mark)]
    check(got["ok"] and lines[0].endswith(" W") and when(lines[1]) - when(lines[0]) >= 25, f"按扫描码按下松开，太短的补够：{got} {lines}")
    check(any(one.startswith("key") and one.endswith(" Up") for one in target.lines[mark:]), "方向键")

    mark = await since()
    await assist.act({"do": "press", "scan": 17}, on=zero)
    held = when(await target.wait("key", mark))
    for _ in range(4):
        await asyncio.sleep(1)
        await assist.send("hold")
    await since()
    check(not any(one.startswith("loose") for one in target.lines[mark:]), "一直说还在，就一直按着")
    loose = when(await target.wait("loose", mark, 6))
    check(6500 < loose - held < 8000, f"3 秒没声音就松开：按了 {loose - held:.0f} ms")

    mark = await since()
    got = await assist.act({"do": "press", "scan": 56}, {"do": "press", "scan": 62}, on=zero)
    await target.wait("loose", mark)
    check(not got["ok"] and got["step"] == 1 and "Alt+F4" in got["text"], f"分开按也凑不出 Alt+F4，已经按下的松开：{got}")
    await assist.act({"do": "press", "scan": 29}, on=zero)
    got = await assist.act({"do": "key", "keys": ["esc"]}, on=zero)
    check(not got["ok"] and "Esc" in got["text"], f"上一串按着 Ctrl，这一串不能按 Esc：{got}")

    # 转视角：窗口像游戏那样把鼠标反复拉回中间，不能误判成主人动了
    await target.tell("lock on")
    assist.said.clear()
    mark = await since()
    got = await assist.act({"do": "turn", "dx": 400, "dy": -80, "ms": 1000}, on=zero)
    await asyncio.sleep(0.3)
    await target.tell("turned")
    x, y, turns = map(int, (await target.wait("turned", mark)).split()[-3:])
    check(got["ok"] and x > 50 and y < 0 and turns >= 55, f"转视角：窗口收到 {x},{y}，分了 {turns} 次（开着鼠标加速时数会不一样）")
    check(not any(one["t"] == "paused" for one in assist.said), "鼠标被拉回去不算主人动了")
    await target.tell("lock off")

    other = await Program.open(out / "AssistTests.exe", "target", "另一个窗口")
    try:
        await other.wait("ready", seconds=20)
        await other.tell("at 1050 180")
        await other.wait("did")  # 挪开了再动手，不然会因为被它挡着而停
        # 转到一半、按着键的时候前台被抢走
        await assist.act({"do": "press", "scan": 17}, on=zero)
        seq = await assist.act({"do": "turn", "dx": 100, "dy": 0, "ms": 2500}, on=zero, wait=False)
        await asyncio.sleep(0.4)
        await other.tell("front")
        got = await assist.heard("done", 2, seq=seq)
        check(not got["ok"] and "最前面" in got["text"], f"转到一半前台被抢走，马上停：{got}")
        await other.tell("nothing")
        await asyncio.sleep(0.2)
        mark, there = await since(), len(other.lines)
        got = await assist.act({"do": "press", "scan": 30}, {"do": "release", "scan": 30}, on=zero)
        await asyncio.sleep(0.2)
        check(got["ok"] and any(one.startswith("key") and one.endswith(" A") for one in target.lines[mark:]) and not any(one.startswith("key") for one in other.lines[there:]), f"下一串先把窗口提到前面，键进的是它：{got}")
        # 拖到一半被盖住
        for line in ("at 200 180", "color Red"):
            await other.tell(line)
        await asyncio.sleep(0.3)
        head = await assist.frame(image=False)
        w, h = head["w"], head["h"]
        seq = await assist.act({"do": "drag", "path": [[w * 0.2, h * 0.6], [w * 0.6, h * 0.6]], "ms": 2500}, on=head, wait=False)
        await asyncio.sleep(1.2)
        await other.tell("top on")
        got = await assist.heard("done", 4, seq=seq)
        check(not got["ok"], f"拖到一半被别的窗口盖住，停下松手：{got}")
        got = await assist.act({"do": "click", "x": w * 0.4, "y": h * 0.6}, on=head)
        check(not got["ok"] and not any(one.startswith("down") for one in other.lines), f"一直盖着的就不点，也不会点到它上面：{got}")
    finally:
        await other.close()
    await target.tell("quit")
    check("关了" in (await assist.heard("bye", 5))["text"], "窗口关了就结束")
    await asyncio.sleep(3)


async def live(out, shots):
    assist = assists["K7M29QXEABCD"] = Assist("K7M29QXEABCD")
    target = await Program.open(out / "AssistTests.exe", "target", "测试窗口")
    other = None
    ready = (await target.wait("ready", seconds=20)).split()
    handle, (pad_x, pad_y, box_x, box_y, light_x, light_y, badge_x, badge_y) = ready[4], map(int, ready[5:13])
    ui = await Window.open(out / "AssistTests.exe", "ui", out / "AssistTests.exe", f"run --server http://127.0.0.1:{PORT} --code K7M29QXEABCD", "shown", env={**os.environ, "BLIND": "1"})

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
        for name in ("看文件：直接允许", "看屏幕：每次问我", "运行命令：每次问我", "修改文件：每次问我", "键盘鼠标：每次问我"):  # 不靠前面的测试留下什么
            await ui.do("pick " + name)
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
        moved = list(map(int, (await ui.do("where Foxran 远程协助状态条")).split()))
        check(got["ok"] and moved[0] != x, f"状态条压着要点的地方：自己让开，接着点 {got} {x} → {moved[0]}")

        # 切换窗口、最小化、打开程序；最前面是协助程序自己时照样能打字
        check("windows" in ready["can"], "说自己会切换窗口")
        focused = lambda said: next((one["title"] for one in said["windows"] if one["focused"]), "")
        other = await Program.open(out / "AssistTests.exe", "target", "另一个窗口")
        second = (await other.wait("ready", seconds=20)).split()[4]
        got = await assist.act({"do": "front", "window": second}, {"do": "key", "keys": ["b"]}, on={"n": 0})
        there = await listing(assist)
        check(got["ok"] and focused(there) == "另一个窗口" and any(one.startswith("key") and one.endswith(" B") for one in other.lines), f"切过去，键进的是它 {got} {focused(there)}")
        since = await quiet()
        got = await assist.act({"do": "minimize", "window": second}, {"do": "front", "window": handle}, {"do": "key", "keys": ["c"]}, on={"n": 0})
        there = await listing(assist)
        check(got["ok"] and next(one for one in there["windows"] if one["id"] == second)["minimized"] and focused(there) == "测试窗口" and any(one.startswith("key") and one.endswith(" C") for one in target.lines[since:]), f"一串里最小化、切换、按键 {got}")
        got = await assist.act({"do": "front", "window": second}, on={"n": 0})
        there = await listing(assist)
        check(got["ok"] and focused(there) == "另一个窗口" and not next(one for one in there["windows"] if one["id"] == second)["minimized"], f"收起来的也切得回来 {got}")
        got = await assist.act({"do": "front", "window": "0x1"}, on={"n": 0})
        check(not got["ok"], f"没有的窗口 {got.get('text')}")
        await assist.act({"do": "front", "window": handle}, on={"n": 0})
        await other.close()
        other = None
        await ui.do("show Foxran 远程协助")
        await asyncio.sleep(0.5)
        since = await quiet()
        got = await assist.act({"do": "key", "keys": ["d"]}, on={"n": 0})
        await ui.do("small Foxran 远程协助")
        check(got["ok"] and any(one.startswith("key") and one.endswith(" D") for one in target.lines[since:]), f"最前面是协助程序的主窗口：收起来再按键 {got}")
        got = await assist.act({"do": "open", "app": "没有这个程序"}, on={"n": 0})
        check(not got["ok"] and "没有" in got["text"], f"开始菜单里没有的 {got.get('text')}")
        start = time.monotonic()
        got = await assist.act({"do": "open", "app": "Character Map"}, on={"n": 0})
        there = await listing(assist)
        check(got["ok"] and any("charmap" in one["app"].lower() for one in there["windows"]), f"打开开始菜单里的程序，{time.monotonic() - start:.1f} 秒 {got} {[one['title'] for one in there['windows']]}")
        for one in psutil.process_iter(["name"]):
            if (one.info["name"] or "").lower() == "charmap.exe":
                one.kill()
        await assist.act({"do": "front", "window": handle}, on={"n": 0})

        # 一直说做到哪了，状态条就不收起来
        await assist.send("status", text="正在想下一步（4 秒）")
        await asyncio.sleep(3.5)
        await ui.do("find 对方说：正在想下一步（4 秒）")
        check(int((await ui.do("where 暂停")).split()[2]) > 10, "状态条一直展开着")
        head = await assist.view(mode="screen")
        job = asyncio.create_task(assist.ask("request", want=["run"]))
        await ui.do("find 对方想请你放开几项权限")
        x, y, w, h = map(int, (await ui.do("where 都不给")).split())
        asking = await assist.view(mode="screen")
        (shots / "live-asking.jpg").write_bytes(asking["jpeg"])
        got = await assist.act({"do": "click", **inside(asking, x + w // 2, y + h // 2)}, on=asking)
        check(not got["ok"] and not job.done(), f"不点同意弹窗：{got.get('text')}")
        await assist.act({"do": "key", "keys": ["enter"]}, on=asking)
        check(not job.done(), "弹窗不抢键盘，对方按的键进不了它")
        await ui.do("show Foxran 远程协助：等你选择")
        typed = await assist.act({"do": "key", "keys": ["enter"]}, on=asking)
        check(not typed["ok"] and not job.done(), f"主人点到弹窗上了，也不往里按键：{typed.get('text')}")
        await ui.do("click 都不给")
        check((await job)["state"] == "refused", "对方自己点了都不给")

        # 单张截图和窗口清单（这两样现在是“每次问我”）
        job = asyncio.create_task(assist.ask("screenshot", mode="window", window=handle))
        await ui.do("find 要发送这张屏幕截图吗？")
        await ui.do("click 发送")
        got = await job
        picture = Image.open(io.BytesIO(base64.b64decode(got["image"])))
        check(picture.format == "JPEG", "单张截图是 JPEG")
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
        links, count, assist.storm = assist.links, len(assist.frames), True
        rate = await speed("网络慢，心跳又密", mode="screen", max=1920, quality=80)
        assist.storm = False
        sizes = [one["size"] for one in assist.frames[count:] if one["size"] and one["w"] == 1920]
        check(assist.links == links and rate > 2, f"慢的时候回应心跳不会弄坏画面，没有断：{rate:.1f} 帧/秒")
        check(len(sizes) > 5 and min(sizes[-5:]) < sizes[0] * 0.8, f"跟不上就压小一点：{sizes[0] // 1024} → {sizes[-1] // 1024} KB")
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

        # 第二场：在主窗口里收回权限；第三场：只看，主窗口里点停止共享
        assist.begin()
        await ui.do("find 让对方操作你的电脑吗？")
        await ui.do("find 这次协助里，看屏幕和键盘鼠标都不用再问我")
        await ui.do("click 同意")
        await assist.heard("ready")
        head = await assist.frame(0)
        await ui.do("click 更改权限")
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
        try:
            got = await assist.heard("ready")
        except TimeoutError:
            ImageGrab.grab().save(shots / "live-stuck.png")
            raise
        check(got["control"] is False, "看屏幕直接允许、键鼠不允许：不问，只给看")
        await ui.do("find 对方正在看你的屏幕")
        await ui.do("gone 停止")  # 只看时状态条收着，鼠标移上去才有按钮
        await ui.do("click 停止共享")
        check((await assist.heard("bye", 5))["text"] != "", "主窗口里点停止共享")
        await asyncio.sleep(3)
        check(assist.allow["screenshot"] == "ask", "主人亲手停掉，看屏幕退回每次问我")
        await ui.do("click 更改权限")
        await ui.do("pick 看屏幕：直接允许")
        await ui.do("click 确定")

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
        await playing(out, ui, assist, target, handle)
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


def same(one, two):
    """是不是同一个文件。临时文件夹可能写成 RUNNER~1 这样的短名字，不能比字。"""
    try:
        return os.path.samefile(one, two)
    except OSError:
        return False


async def renew(out, work):
    """更新：版本说明被换掉的、文件被换掉的路都跳过，换上新的重新打开，名字不变。真的更新包只有一份，这里用测试的钥匙签。"""
    key = rsa.generate_private_key(public_exponent=65537, key_size=2048)
    real = (out / "FoxranAssist.exe").read_bytes()
    note = json.dumps({"app": "FoxranAssist", "version": "9.9", "sha256": hashlib.sha256(real).hexdigest(), "size": str(len(real)), "log": "## 9.9 · 2030-01-01\n- 测试的新版"}, ensure_ascii=False)
    sign = base64.b64encode(key.sign(note.encode(), padding.PKCS1v15(), hashes.SHA256())).decode()
    asked = []

    async def give(request):
        road, path = request.match_info["road"], request.match_info["path"]
        check_quietly(path.startswith("https://github.com/"), "镜像后面接的是完整地址 " + path)
        latest = path.endswith("/latest/download/latest.json")
        asked.append((road, latest))
        if road == "gone":
            raise web.HTTPBadGateway()
        if latest:
            return web.Response(text=json.dumps({"body": note.replace("9.9", "9.8") if road == "forged" else note, "sign": sign}))
        check_quietly(path.endswith("/download/v9.9/FoxranAssist.exe"), "按版本号下载 " + path)
        return web.Response(body=real[:-1] + b"x" if road == "swapped" else real)

    app = web.Application()
    app.router.add_get("/{road}/{path:.*}", give)
    runner = web.AppRunner(app)
    await runner.setup()
    await web.TCPSite(runner, "127.0.0.1", PORT + 1, shutdown_timeout=1).start()
    folder = work.parent / "更新"
    folder.mkdir()
    program = folder / f"Foxran-Assist@http+127.0.0.1+{PORT}.exe"
    shutil.copy(out / "AssistTests.exe", program)
    modulus = base64.b64encode(key.public_key().public_numbers().n.to_bytes(256, "big")).decode()
    roads = " ".join(f"http://127.0.0.1:{PORT + 1}/{road}/" for road in ("gone", "forged", "swapped", "good"))
    ui = await Window.open(out / "AssistTests.exe", "ui", program, "run", "hidden", env={**os.environ, "UPDATE_KEY": modulus, "UPDATE_SOURCES": roads})
    fresh = []
    try:
        await ui.wait("ok", seconds=20)
        await asyncio.sleep(1)
        check(not asked, f"不点就不去查 {asked}")
        await ui.do("click 版本和更新")
        await ui.do("find • 测试的新版")
        check([road for road, latest in asked if latest] == ["gone", "forged", "swapped"], f"点开就查，不通的、签名不对的换下一条 {asked}")
        await ui.do("click 更新到 9.9")
        await ui.do("exit")
        check([road for road, latest in asked if not latest] == ["swapped", "gone", "forged"], f"文件对不上的不用 {asked}")
        until = time.monotonic() + 15
        while time.monotonic() < until and not (fresh and not Path(str(program) + ".old").exists()):
            fresh = [one for one in psutil.process_iter(["exe"]) if one.info["exe"] and same(one.info["exe"], program)]
            await asyncio.sleep(0.2)
        check(program.read_bytes() == real, "换上了新的")
        check(len(fresh) == 1, f"自己重新打开 {[one.info['exe'] for one in fresh]}")
        check(sorted(one.name for one in folder.iterdir()) == [program.name], "旧的删掉了，名字没变")
        if fresh:
            told = " ".join(fresh[0].cmdline())
            if ctypes.windll.shell32.IsUserAnAdmin():  # 交给资源管理器开的，不带参数；地址从文件名里读
                check("--server" not in told, f"管理员身份时交给资源管理器去开 {told}")
            else:
                check(f"--server http://127.0.0.1:{PORT}" in told, f"服务器地址带过去了 {told}")
    finally:
        for one in fresh:
            one.kill()
        await ui.close()
        await runner.cleanup()


async def main(out, desktop):
    base = Path(tempfile.mkdtemp())
    work = base / "work"
    work.mkdir()
    runner = web.AppRunner(routes())
    await runner.setup()
    await web.TCPSite(runner, "127.0.0.1", PORT, shutdown_timeout=1).start()
    if "--renew" in sys.argv:  # 只看更新那一段
        try:
            await renew(out, work)
        finally:
            await runner.cleanup()
            shutil.rmtree(base, ignore_errors=True)
        return len(bad)
    only = sys.argv[sys.argv.index("--only") + 1] if "--only" in sys.argv else ""
    assert only in ("", "basics", "window", "live") and (only != "live" or desktop), only
    try:
        if only in ("", "basics"):
            said = await plain(out, work, "run=ask,write_file=ask", edit)
            asked = [line[6:] for line in said.splitlines() if line.startswith("asked ")]
            print("\n".join(asked))
            check(sum(item.startswith("folder:") for item in asked) == 4 and any(item.endswith("outside") for item in asked) and any("写到链接里" in item and str(Path("outside", "b.txt")) in item for item in asked), "链接指到外面时按真正的位置重新问")
            check("asked allow:拒绝这个" in said and "你已拒绝" in said, "记录里写了拒绝")
            said = await plain(out, work, "run=ask,write_file=always,control=always", tricky)
            asked = [line[6:] for line in said.splitlines() if line.startswith("asked ")]
            check(len(asked) == 2 and all("开机" in item and "Startup" in item for item in asked), f"只有会自动运行的才问，写明真正的位置和后果 {asked}")
            await sudden(out)
            await between(out, work)
            said = await plain(out, work, "folder=never,screenshot=never", closed)
            check("asked " not in said, "不允许的连问都不问")
            await renew(out, work)
        if only in ("", "window"):
            await window(out, work)
        if desktop and only in ("", "live"):
            shots = Path("shots").resolve()
            shots.mkdir(exist_ok=True)
            try:
                await asyncio.wait_for(live(out, shots), 600)
            except Exception as error:  # 后面的做不下去了，前面的结果还要看
                traceback.print_exc()
                one = assists["K7M29QXEABCD"]
                print(f"那时候：连过 {one.links} 次，连着 {one.ws is not None}，权限 {one.allow}，要开的 {one.start}，收到 {len(one.frames)} 帧")
                check(False, f"实时操控没走完：{type(error).__name__} {error}")
    finally:
        forget()
        await runner.cleanup()
        shutil.rmtree(base, ignore_errors=True)
    joined = [one for one in assists.values() if one.link]
    check(all(one.device for one in joined) and len({one.device for one in joined if not one.relayed}) == 1, "每次都认出是同一台电脑")
    check({one.device for one in joined if one.relayed}.isdisjoint(one.device for one in joined if not one.relayed), "换个服务器地址，编号就不一样")
    print("全部通过" if not bad else f"{len(bad)} 项没过：" + "；".join(bad))
    return len(bad)


sys.exit(1 if asyncio.run(main(Path(sys.argv[1]).resolve(), "--desktop" in sys.argv)) else 0)
