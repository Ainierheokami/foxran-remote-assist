# Foxran 远程协助客户端（foxran-remote-assist）

[Foxran Agent](https://github.com/Ainierheokami/foxran-agent) 的「远程协助」给对方电脑用的小程序。对方打开它、输入配对码、点同意后，协助人和 AI 助手就能帮忙查电脑问题。单个 exe，免安装，在内网也能连。

一般不用自己来这里下载：协助人在网页「远程协助」里新建一次，把说明发给对方，里面有下载链接，文件名里带着服务器地址。

## 对方说了算

- 程序只在自己打开时运行，关掉窗口就断开，正在跑的命令一起停。
- 看文件夹、截取屏幕、运行命令、修改文件默认每次都弹窗问，60 秒（截图 120 秒）没理就当拒绝。可以勾选某几项不再问，随时能改回来。
- 只同意了「查看」时，服务器就算发来改动命令，程序也会拒绝。
- 截图先给自己看，能涂掉一部分再发。
- 默认不要管理员权限，需要时由自己点「用管理员身份重新打开」，Windows 会再问一次。
- 做过什么都有记录，结束后可以存成文本。服务器上的操作记录留 30 天，协助人能提前删。
- 为了让协助人下次认出是同一台电脑，会在 `C:\ProgramData\FoxranAssist\id.txt` 存一个随机编号，和硬件无关，每台服务器拿到的也不一样。删掉这个文件就当成新电脑。
- 协助中电脑不会自动睡眠，结束后恢复。

不加密的 http 只许连局域网和本机地址，其他服务器必须是 https。

## 编译

Windows 10 1803 以上或 Windows 11，用系统自带的编译器，不用装 SDK（语法到 C# 5）：

```powershell
powershell -ExecutionPolicy Bypass -File windows\build.ps1 -Out 输出目录 -Tests
输出目录\AssistTests.exe shots 图片目录      # 每一页画成图片，顺带跑小测试
```

`windows/tests/loop.py` 在 foxran-agent 的根目录里运行，起一台临时服务器真的连一遍；窗口开在看不见的桌面上，不抢焦点。

## 发布

改 `Session.cs` 的 `Version` 和 `Program.cs` 的两个版本号，推 `v版本号` 标签，GitHub 会编译、测试并放到 Releases。然后把 foxran-agent 里 `app/remote_assist/program.py` 的版本和 SHA256 改成新的：宿主只认这一个文件，对不上就不发给对方。

还没有代码签名，第一次打开时 Windows 可能弹蓝色提示，点「更多信息」再点「仍要运行」。
