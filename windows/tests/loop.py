"""开发时用：起一台临时服务器，让 AssistTests.exe 连上来，把每一种事都做一遍。

在 Windows 上、foxran-agent 的根目录里：先用 build.ps1 -Tests 编好，再
    set FOXRAN_DATA_DIR=某个空目录
    python 本仓库/windows/tests/loop.py 编译输出目录
"""

import asyncio
import os
import shutil
import sys
from pathlib import Path

sys.path.insert(0, os.getcwd())
sys.stdout.reconfigure(encoding="utf-8")
if not os.environ.get("FOXRAN_DATA_DIR"):
    sys.exit("先把 FOXRAN_DATA_DIR 设成一个空目录，别用正式数据")

import uvicorn  # noqa: E402
from fastapi import FastAPI  # noqa: E402

from app.api.endpoints import remote_assist as api  # noqa: E402
from app.remote_assist import broker, store  # noqa: E402

PORT = 23917
bad = []


def check(ok, what):
    print("ok  " if ok else "FAIL", what, flush=True)
    if not ok:
        bad.append(what)


async def session(out, work, scope, script):
    assist, code = await asyncio.to_thread(store.create, "测试", "小林", scope, 10, f"test-{scope}")
    client = await asyncio.create_subprocess_exec(str(out / "AssistTests.exe"), "loop", f"http://127.0.0.1:{PORT}", code, stdout=asyncio.subprocess.PIPE, stderr=asyncio.subprocess.STDOUT)
    for _ in range(100):
        assist = store.get(assist["id"])
        if broker.online(assist):
            break
        await asyncio.sleep(0.1)
    try:
        await script(lambda kind, title="", **args: broker.ask(assist, kind, args, title=title, reason="测试", impact="没有"), assist, work)
        await broker.end(assist["id"], "测试完了")
        said = (await asyncio.wait_for(client.communicate(), 20))[0].decode("utf-8", "replace")
    finally:
        if client.returncode is None:
            client.kill()
    check("ended 测试完了" in said, f"{scope}：服务器结束，程序跟着停")
    return said


async def edit(ask, assist, work):
    print(assist["info"])
    names = list(broker.QUERIES)
    results = await asyncio.gather(*(ask("query", name=name) for name in names))
    for name, got in zip(names, results):
        check(got["state"] == "done" and len(got["text"]) > 20, f"查 {name}（{len(got['text'])} 字）" + ("" if got["state"] == "done" else got["text"][:300]))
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
    got = await ask("list_dir", path=str(work / "secret"))
    check(got["state"] == "done", "同意过的文件夹，里面的不再问")
    await ask("read_file", path=str(work / "link" / "a.txt"))
    (work.parent / "secret").mkdir()
    got = await ask("read_file", path=str(work.parent / "secret" / "none.txt"))
    check(got["state"] == "failed", "没有的文件")
    got = await ask("list_dir", path=str(work.parent / "secret"))
    check(got["state"] == "refused", "没同意的文件夹看不了")
    got = await ask("list_dir", path="\\\\127.0.0.1\\c$")
    check(got["state"] == "failed", "网络路径不碰")
    got = await ask("screenshot")
    check(got["state"] == "done" and (store.folder(assist["id"]) / got["image"]).stat().st_size > 1000, "截图（假图）")


async def view(ask, assist, work):
    # 服务器自己会挡，这里绕过它，看程序挡不挡得住
    for kind, args in (("run", {"command": "Set-Content hacked.txt x", "timeout": 10}), ("write_file", {"path": str(work / "hacked.txt"), "content": "x"})):
        op_id = store.add_op(assist["id"], kind, args, "偷偷改", "测试", "")
        broker._bell(assist["id"]).set()
        for _ in range(100):
            await asyncio.sleep(0.1)
            if store.op(op_id)["state"] not in store.OPEN:
                break
        check(store.op(op_id)["state"] == "refused", f"只看的时候 {kind} 被程序拒绝")
    check(not (work / "hacked.txt").exists(), "文件没有写出来")
    slow = asyncio.create_task(ask("query", name="system"))
    check((await slow)["state"] == "done", "只看的时候能查")


async def window(out, how):
    """真的窗口，开在看不见的桌面上。step：输错码、输对码、逐件选；all：带着配对码打开，全部允许。"""
    program = out / f"Foxran-Assist@http+127.0.0.1+{PORT}.exe"
    shutil.copy(out / "FoxranAssist.exe", program)
    # all：协助人先勾好三项，第四项由对方自己勾
    suggested = ["folder", "screenshot", "run"] if how == "all" else []
    assist, code = await asyncio.to_thread(store.create, "测试", "小林", "edit", 10, f"test-window-{how}", suggested)
    client = await asyncio.create_subprocess_exec(str(out / "AssistTests.exe"), "ui", str(program), code, how, stdout=asyncio.subprocess.PIPE, stderr=asyncio.subprocess.STDOUT)
    reading = asyncio.create_task(client.communicate())
    while not reading.done() and not broker.online(store.get(assist["id"])):
        await asyncio.sleep(0.2)

    hidden = Path(os.environ["FOXRAN_DATA_DIR"]) / f"{how}.txt"

    async def ask(title, kind="run"):
        if reading.done():
            return {"state": "界面停了", "text": ""}
        args = {"command": "'hi'", "timeout": 10} if kind == "run" else {"path": str(hidden.resolve()), "content": "x"}
        doing = asyncio.create_task(broker.ask(store.get(assist["id"]), kind, args, title=title, reason="测试"))
        await asyncio.wait({doing, reading}, return_when=asyncio.FIRST_COMPLETED)
        if doing.done():
            return doing.result()
        doing.cancel()  # 界面那边已经停了，不会再有结果
        return {"state": "界面停了", "text": ""}

    if how == "all":
        check((await ask("命令"))["state"] == "done" and (await ask("写", "write_file"))["state"] == "done" and hidden.is_file(), "全部允许：命令和写文件都没问")
    else:
        first = await ask("第一件")
        check(first["state"] == "done" and first["text"] == "hi", "窗口里点了同意")
        check((await ask("第二件"))["state"] == "done", "勾了不再问，第二条命令直接跑")
        await asyncio.sleep(1)
        check(broker.auto(assist["id"]) == ["run"], "服务器知道哪些不用问")
        check((await ask("第三件", "write_file"))["state"] == "refused" and not hidden.exists(), "写文件照样要问")
        while broker.auto(assist["id"]) and not reading.done():
            await asyncio.sleep(0.3)
        check((await ask("第四件"))["state"] == "refused", "改回每次都问")
    said = (await reading)[0].decode("utf-8", "replace")
    print(said)
    check("界面走完了" in said, f"真的窗口走一遍（{how}）")
    check(store.get(assist["id"])["end_reason"] == "对方断开了", "服务器知道对方断开了")
    await broker.end(assist["id"], "测试完了")


async def main(out):
    work = Path(os.environ["FOXRAN_DATA_DIR"]).resolve() / "work"
    work.mkdir(parents=True)
    app = FastAPI()
    app.include_router(api.router)
    server = uvicorn.Server(uvicorn.Config(app, host="127.0.0.1", port=PORT, log_level="warning"))
    serving = asyncio.create_task(server.serve())
    try:
        said = await session(out, work, "edit", edit)
        asked = [line[6:] for line in said.splitlines() if line.startswith("asked ")]
        print("\n".join(asked))
        check(sum(item.startswith("folder:") for item in asked) == 3 and any(item.endswith("outside") for item in asked), "链接指到外面时按真正的位置重新问")
        check("asked allow:拒绝这个" in said and "你已拒绝" in said, "记录里写了拒绝")
        said = await session(out, work, "view", view)
        check("asked allow" not in said, "只看的时候连问都不问")
        await window(out, "step")
        await window(out, "all")
    finally:
        server.should_exit = True
        await serving
    devices = store.list_devices()
    check(len(devices) == 1 and devices[0]["assists"] == 4, "四次都认出是同一台电脑")
    print("全部通过" if not bad else f"{len(bad)} 项没过")


asyncio.run(main(Path(sys.argv[1]).resolve()))
