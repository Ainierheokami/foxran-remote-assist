# 客户端和服务器的约定（第 2 版）

客户端 2.0 起用这一版。两边都照这份写；要改先改这里。

原则：**权限只由电脑的主人在客户端定**。服务器和网页只能请求，不能替对方勾选；客户端每次执行前自己判断，不信服务器的说法。

## 一、普通接口

都是 `POST /remote-assist/client/<名字>`，JSON。除 look、join 外带 `Authorization: Bearer <token>`。出错回 `{"detail": "能直接给对方看的话"}`；410 表示协助已结束。

| 名字 | 发 | 回 |
| --- | --- | --- |
| look | `{code}` | `{operator, minutes, protocol: 2}` |
| join | `{code, info, device, allow, protocol: 2}` | `{token, seconds_left, consent_seconds}` |
| poll | `{have: [op_id], allow}` | `{op, live, seconds_left}`，没事最多挂 25 秒 |
| result | `{op_id, state: done/failed/refused, text, image}` | `{ok}` |
| leave | `{}` | `{ok}` |

`allow` 是现在的权限，每次 poll 都带最新的：

```json
{"folder": "ask", "screenshot": "ask", "run": "never", "write_file": "never", "control": "never"}
```

- `always` 不用再问，`ask` 每次问，`never` 不许（服务器不必再交过来；真交来了客户端直接回 refused）。
- `control` 只有 `ask` 和 `never`：允许了键鼠就等于把整台电脑交出去，每场实时操控都要重新问。服务器收到 `always` 按 `ask` 看。
- `folder` 看文件夹和文件，`screenshot` 单张截图和实时画面，`run` 命令，`write_file` 改文件，`control` 键盘鼠标。
- `query` 类只读查询始终可以。
- 同意页默认：folder、screenshot 是 ask，其余 never。

`op` 是 `{id, kind, title, reason, impact, args}`，kind 有 query、list_dir、read_file、screenshot、run、write_file，参数同第 1 版。screenshot 的 args 是一个「画面选择」（见下），空的就是整个主屏。另加：

- `request`，args `{want: ["run", "control"]}`：请对方放开几项权限。客户端弹窗让对方逐项选 ask / always / 不给；done 时 text 是 JSON 编码的新 allow。
- `windows`，args `{}`：列出能看的屏幕和窗口。要 screenshot 权限。done 时 text 是 JSON：`{"screens": [{"id", "rect", "primary", "scale"}], "windows": [{"id", "title", "app", "rect", "minimized", "focused"}]}`。

`live` 平时是 null；服务器要开实时操控时是 `{"id": "..."}`，客户端收到就去连下面的 WebSocket。客户端断开后，同一个 id 只自动重连 3 次。客户端还没连上时，服务器可能隔 2 秒以上再说一次同一个 id，按 id 去重。

`join` 没带 `protocol: 2` 的（旧客户端）回 400，请对方重新下载。

## 二、实时操控

`WS(S) /remote-assist/live`。连上后客户端先发 hello，5 秒内没发或 token 不对就关（1008）。JSON 用文本帧，画面用二进制帧。

### 服务器发

```json
{"t": "start", "id": "...", "title": "帮你把打印机设成默认", "control": true, "view": {…}}
{"t": "view", "view": {…}}
{"t": "act", "seq": 12, "on": 340, "steps": [ … ]}
{"t": "cancel"}
{"t": "windows"}
{"t": "parts", "window": "0x50a2"}
{"t": "status", "text": "正在找打印机设置"}
{"t": "ack", "n": 340}
{"t": "stop", "reason": "做完了"}
```

- `start`：客户端按权限决定。画面要 screenshot，`control: true` 还要 control；是 ask 就弹一次窗，同意后这一场有效。
- `view` 换画面选择，随时可以。换成了客户端回 `ok: true` 和新范围的第一帧帧号 `n`，这个回复在那一帧之前发；没换成就保持原来的范围。
- `windows` 重新列一遍屏幕和窗口，这一场里不再问对方。
- `act` 一串动作，按顺序做。新的 act 排在后面；`cancel` 放弃没做的，并松开所有按着的键；被放弃的每个 act 都回 `ok: false`，服务器可以不等它。
- `status` 是显示在状态条上的一句话，不超过 40 字。

### 客户端发

```json
{"t": "hello", "token": "...", "id": "..."}
{"t": "ready", "control": true, "can": ["parts"], "screens": […], "windows": […]}
{"t": "refused", "text": "对方没有同意"}
{"t": "done", "seq": 12, "ok": true, "at": 1766999999123}
{"t": "done", "seq": 12, "ok": false, "step": 2, "text": "窗口已经关了"}
{"t": "paused", "why": "user"}
{"t": "resumed"}
{"t": "view", "ok": true, "n": 341}
{"t": "view", "ok": false, "text": "没有这个窗口"}
{"t": "windows", "screens": […], "windows": […]}
{"t": "parts", "ok": true, "window": "0x50a2", "title": "打印机", "more": false, "parts": [{"n": 12, "type": "button", "name": "确定", "rect": [x, y, w, h]}]}
{"t": "parts", "ok": false, "text": "那个程序现在没有响应"}
{"t": "bye", "text": "对方停止了操控"}
```

`paused.why`：`user` 对方动了键鼠，`button` 点了暂停，`secure` 系统切到了管理员确认或锁屏。暂停时正在做的动作立刻停、松开所有按键，没做完的 act 回 `ok: false`；暂停期间收到的 act 也直接回 `ok: false`，画面照常发。`user` 在对方停手 3 秒后自动恢复；`button` 要对方点继续；`secure` 等回到普通桌面。

### 画面帧

二进制：4 字节大端无符号整数 = 头的长度，接着 UTF-8 JSON 头，再接 JPEG。

```json
{"n": 340, "at": 1766999999123, "w": 960, "h": 540, "rect": [0, 0, 1920, 1080], "cursor": [411, 300], "same": false, "lost": false}
```

- `n` 从 1 递增，同一个 id 重连后接着数，不从头来；`rect` 是这一帧在桌面上的位置（物理像素，多屏可为负）；`cursor` 是鼠标在图里的位置，不在图里为 null。
- 画面没变就不发图，只每秒发一个没有 JPEG 的头，`same: true`。连上、重连、换画面之后的第一帧一定带图。
- 服务器收到一帧回一个 ack。没回的帧到 6 个就先不发，跳过中间的只发最新的，不攒延迟。

### 画面选择 view

```json
{"mode": "screen", "screen": "1", "fps": 15, "max": 1280, "quality": 60}
{"mode": "region", "rect": [x, y, w, h]}
{"mode": "window", "window": "0x50a2"}
{"mode": "target", "rect": [x, y, w, h], "margin": 40}
{"mode": "cursor", "size": [640, 360]}
```

- `fps` 1–30，默认 15；`max` 长边像素上限，320–2560，默认 1280；`quality` 30–90，默认 60。每种 mode 都能带。
- `window` 跟着窗口移动和缩放。只截那个窗口自己的内容，被挡住也不把别的窗口拍进来。
- `target` 记下那块的样子，之后每帧在附近找它，画面跟着它走；找不到就停在原地并把头里的 `lost` 设为 true。
- 状态条不进画面。

### 动作 steps

坐标都是第 `on` 帧图里的像素，客户端按那一帧的 rect 换回桌面位置；窗口或目标在这之后移动了，跟着平移。客户端至少记住最近 120 帧、并且至少 60 秒内每一帧的位置（模型想一次可能要几十秒），更早的回 `ok: false`。

| 动作 | 说明 |
| --- | --- |
| `{"do": "move", "x", "y", "ms": 200}` | 沿平滑曲线过去，先快后慢；ms 省略时按距离算，0 是直接到 |
| `{"do": "click", "x", "y", "button": "left", "count": 1}` | x、y 省略就在原地 |
| `{"do": "down" / "up", "button": "left"}` | 按住、松开 |
| `{"do": "drag", "path": [[x, y], …], "ms": 500, "button": "left"}` | 沿路径拖 |
| `{"do": "scroll", "x", "y", "dx": 0, "dy": -3}` | 单位是格，负数往下 |
| `{"do": "type", "text": "...", "cps": 25}` | 按 Unicode 输入，和输入法无关 |
| `{"do": "key", "keys": ["ctrl", "s"], "ms": 40}` | 一起按下再松开 |
| `{"do": "wait", "ms": 300}` | 最多 5000 |
| `{"do": "until_change", "rect": [x, y, w, h], "ms": 3000}` | 等那块画面变了再往下 |

`click`、`move`、`scroll` 可以用 `"part": 12` 代替 x、y：点 `parts` 里的 12 号控件。客户端做的那一刻再问一次它在哪，窗口挪了、挡住了都不会点歪；控件没了、滚出去了、是灰的就回 `ok: false`。整条 act 都不用坐标时 `on` 写 0。

一个 act 最多 200 步、总共最多 30 秒。客户端以不低于 60 次每秒的节奏插值移动。

### 细则

- `done` 里的 `step` 从 0 数起。整条 act 格式不对时一步都不做，回出错那一步的下标。
- `until_change` 到时间还没变算 `ok: false`，后面的不做。拿来比的是它前一步动作开始之前的画面，免得点完马上变了反而等不到。
- `ack` 表示这一帧和之前的都收到了。
- 画面允许、`control` 是 never 时，`control: true` 的 start 不整场拒绝，回 `ready` 且 `control: false`，只给看。
- 坐标要落在那一帧图里，出界回 `ok: false`。
- 画面是 window 时，要打字、按键但最前面的不是那个程序，回 `ok: false`，提示先点一下；点击时窗口被挡住会先提到前面。
- `dx` 正数往右。取消、暂停、出错都会松开 down 按住的；act 正常做完不松，down 可以跨 act。
- 窗口标题也可能有隐私：`windows` 这个 op 在 screenshot 是 ask 时照样问。`request` 里全选不允许就回 refused。
- 状态条压着要点的地方时回 `ok: false` 并自己让开，再点一次就行。
- 画面没变但鼠标动了，也可以发 `same: true` 的头，不超过 fps。

### 控件（2.1 起，`ready.can` 里有 `parts` 才能用）

`parts` 读一个窗口里的按钮、输入框、文字，和读屏软件看到的一样；`window` 不写就是最前面的窗口。连它弹出来的菜单、下拉列表一起列，最多 250 个，没列完时 `more: true`。权限和看屏幕是同一项。

- `type`：button、checkbox、radio、combobox、edit、document、link、item、treeitem、menuitem、tab、slider、spinner、header、text、other。
- 有才带的：`value` 里面的内容（最多 200 字）、`on` 勾着或选着、`open` 展开着、`off` 灰的、`focus` 光标在里面、`password` 密码框（内容不读）。
- `n` 每次列都重新编，不重复；最近 1000 个都还能用。
- 程序不回话最多等 5 秒。自己画界面的程序（游戏、部分老软件）可能一个都读不到，那就看图。

### 断线

断开的那一刻客户端就松开所有按键、放弃没做的动作。重连后先 hello 再 ready，服务器会重新发 start；对方在这一场里已经同意过的不再问。重发的 start 里 view 和断线前一样时，客户端接着用现在的范围：target 继续跟原来的目标，不按旧 rect 重新取样。

### 不做的

- 不发 Win+L、Ctrl+Alt+Del；不碰管理员确认框和锁屏；不点自己程序的窗口、状态条和同意弹窗（落点在上面就回 `ok: false`）。
- 对方任何时候按 Ctrl+Alt+F12、点状态条的停止、关窗口，都立刻停下并松开所有按键。
- 画面、动作、结果都不写进对方电脑的磁盘。
