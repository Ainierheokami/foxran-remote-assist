# 客户端和服务器的约定（第 3 版）

客户端 3.0 起用这一版，和第 2 版不通：双方都不接受不加密的说法，免得被人从中间降级。两边都照这份写；要改先改这里。

原则：**权限只由电脑的主人在客户端定**。服务器和网页只能请求，不能替对方勾选；客户端每次执行前自己判断，不信服务器的说法。

## 零、中间的人不可信

客户端和 Foxran 之间可能隔着反向代理、CDN、内网中继、别人的路由器。HTTPS 只保到解开它的那一层，所以在它里面再加一层：**只有两头有钥匙，中间的人看不到内容，也改不了、造不了、重放不了**。他们能做的只剩让两边连不上。

钥匙从配对码来。配对码由协助人直接给电脑主人（聊天、电话），不从这条线路走；客户端发出去的只有从它算出来的编号。

### 算法

- `K = PBKDF2-HMAC-SHA256(配对码 12 位大写不带横线, 盐 "foxran-assist/3", 200000 次, 32 字节)`。配对码 31^12 种，录下来离线猜也猜不完。
- `sub(key, 说明) = HMAC-SHA256(key, UTF-8 说明)`。
- `box(key, aad, 内容) = iv(16 随机) + AES-256-CBC-PKCS7(sub(key,"enc"), iv, 内容) + HMAC-SHA256(sub(key,"mac"), aad 长度(4 字节大端) + aad + iv + 密文)`。先核对 mac（常数时间）再解密，对不上就当没收到。JSON 里用 base64。
- JSON 封之前在后面补空格，凑成 256 字节的整数倍，不让人从长短猜打了什么。
- 临时钥匙是 P-256，公钥写成 65 字节未压缩点的 base64；`Z = SHA256(ECDH 的 x)`。

### 连上

1. look 发 `{v: 3, tag, n}`：`tag = hex(sub(K,"tag") 前 16 字节)`，`n` 是 32 位十六进制随机数。回 `{box}`，钥匙 `sub(K,"look")`，aad `look|n`，内容 `{operator, minutes}`。
2. join 发 `{v: 3, tag, pub, box}`，钥匙 `sub(K,"join")`，aad `join|pub`，内容 `{info, device, allow}`。
3. 服务器回 `{pub, box}`。两边算 `S = HMAC-SHA256(K, "session|" + 客户端 pub + "|" + 服务器 pub + "|" + hex(Z))`。box 的钥匙 `sub(S,"joined")`，aad `joined`，内容 `{sid, seconds_left, consent_seconds}`。

解不开就停下，告诉对方中间可能有人动手脚。配对码用一次作废。临时私钥用完就丢：以后就算配对码漏了，录下来的 join 之后的内容也解不开。

### 之后的每个请求

发 `{sid, n, box}`，钥匙 `sub(S,"c2s")`，aad `名字|sid|n`；回 `{box}`，钥匙 `sub(S,"s2c")`，aad 相同，所以回答只能配它那一问。`n` 从 1 起每个请求加一，重试也换新的；服务器收过的、太旧的（比最大的小 64 以上）不认，回 503。`allow` 只听 `n` 最大的那个请求的，晚到的旧请求盖不掉新权限。最大的 `n` 存盘，重启后不大于它的都不认。

没加密的出错回应谁都能编，客户端只看状态码，显示自己写的话，不显示带来的文字。

### 实时通道

1. 客户端发文本帧 `{"t":"hello","sid","id","a"}`，服务器回文本帧 `{"t":"hi","b"}`；a、b 是 32 位十六进制随机数。
2. 上行钥匙 `sub(sub(S,"live"), "up|sid|id|a|b")`，下行 `"down|…"`。
3. 之后全是二进制帧，内容是 box，aad 是这个方向上第几条（8 字节大端，从 0 起）。明文第一个字节 0 表示后面是 JSON，1 表示是画面帧。
4. 客户端先发 `{"t":"here"}`（断线后连回来的带 `text`，写上次是怎么断的，只有错误种类），服务器解开了才算它连上、才顶掉旧连接。

少一条、多一条、换了顺序、改了一位都解不开，马上断开重连；每条连接的钥匙不一样，录下来的放不进别的连接。

### 保不住的

- 对方下载到的程序本身。中间解开 HTTPS 的那一层可以换掉它，配对也救不回来；不放心就从发布页下载、核对 SHA256。
- 配对码被别人拿到。所以只私聊给，十分钟失效，只能用一次。**协助人打开 Foxran 网页的线路也要可信**：网页上会显示配对码，要是也经过会解开 HTTPS 的那一层，它就能看到；不放心就在内网打开网页，或者让她在聊天里私聊发码。
- 把新的配对码输进 2.x 的旧程序：旧程序会把前 8 位明着发出去。输过的那个码作废，重新要一个。
- Foxran 服务器或对方电脑本身被控制。
- 什么时候在传、画面大概多大，看得出来；内容看不出来。

## 一、普通接口

都是 `POST /remote-assist/client/<名字>`，JSON，按上一节包好；下表是里面的内容。

| 名字 | 发 | 回 |
| --- | --- | --- |
| look | 见上 | `{operator, minutes}` |
| join | `{info, device, allow}` | `{sid, seconds_left, consent_seconds}` |
| poll | `{have: [op_id], allow}` | `{op, live, seconds_left}`，没事最多挂 25 秒 |
| result | `{op_id, state: done/failed/refused, text, image}` | `{ok}` |
| leave | `{}` | `{ok}` |
| back | `{info, allow}` | `{seconds_left}` |

协助结束后，后四个回 `{over: "原因"}`；过了十分钟钥匙也删了，只回 410。

`back` 是对方自己断开（leave）以后又连回来：用原来的 `sid` 和钥匙，`n` 接着往上数，到原来说好的时间为止。这种结束的钥匙留到那个时间。协助人结束的不能连回来。还连着的时候发也可以，用在换成管理员身份重新打开的程序接手时：`n` 先往前跳一段，旧的程序不发 leave 就停下。

`allow` 是现在的权限，每次 poll 都带最新的：

```json
{"folder": "ask", "screenshot": "ask", "run": "never", "write_file": "never", "control": "never"}
```

- `always` 不用再问，`ask` 每次问，`never` 不许（服务器不必再交过来；真交来了客户端直接回 refused）。
- `control` 和别的一样三种都有（3.0 及以前的程序不会给 `always`）。允许了键鼠就等于把整台电脑交出去，选的时候写明。
- `folder` 看文件夹和文件，`screenshot` 单张截图和实时画面，`run` 命令，`write_file` 改文件，`control` 键盘鼠标。
- `query` 类只读查询始终可以。
- 同意页默认：folder、screenshot 是 ask，其余 never。

`op` 是 `{id, kind, title, reason, impact, args}`，kind 有 query、list_dir、read_file、screenshot、run、write_file，参数同第 1 版。screenshot 的 args 是一个「画面选择」（见下），空的就是整个主屏。另加：

- `request`，args `{want: ["run", "control"]}`：请对方放开几项权限。客户端弹窗让对方逐项选 ask / always / 不给；done 时 text 是 JSON 编码的新 allow。
- `windows`，args `{}`：列出能看的屏幕和窗口。要 screenshot 权限。done 时 text 是 JSON：`{"screens": [{"id", "rect", "primary", "scale"}], "windows": [{"id", "title", "app", "rect", "minimized", "focused"}]}`。

`live` 平时是 null；服务器要开实时操控时是 `{"id": "..."}`，客户端收到就去连下面的 WebSocket。客户端断开后，同一个 id 只自动重连 3 次。客户端还没连上时，服务器可能隔 2 秒以上再说一次同一个 id，按 id 去重。上一场还在收尾就收到新的 id，客户端记下来，收完马上连新的，不用服务器再说。

不是 `v: 3` 的 look、join 回 400，请对方重新下载。

## 二、实时操控

`WS(S) /remote-assist/live`。连上后先按零里的办法认人，5 秒内没认完或者不对就关（1008）。下面写的都是解开后的内容。

### 服务器发

```json
{"t": "start", "id": "...", "title": "帮你把打印机设成默认", "control": true, "view": {…}}
{"t": "view", "view": {…}}
{"t": "act", "seq": 12, "on": 340, "steps": [ … ]}
{"t": "cancel"}
{"t": "hold"}
{"t": "windows"}
{"t": "parts", "window": "0x50a2"}
{"t": "status", "text": "正在找打印机设置"}
{"t": "ack", "n": 340}
{"t": "stop", "reason": "做完了"}
```

- `start`：客户端按权限决定。画面要 screenshot，`control: true` 还要 control；是 ask 就弹一次窗，同意后这一场有效；连着拒绝几次以后先不弹，直接回 `refused`，`text` 里写还要等多少秒。`control: false` 是只看的一场，同样只按 screenshot 决定：never 直接回绝，ask 弹窗，always 不问。
- `start` 还可以带 `"only": "0x50a2"`（只操作这一个窗口）和 `"game": true`（是游戏，提醒对方账号可能被处罚），见下面「只操作一个窗口」。
- `hold`：按着键的时候每秒说一次，表示还在，别松手。
- `view` 换画面选择，随时可以。换成了客户端回 `ok: true` 和新范围的第一帧帧号 `n`，这个回复在那一帧之前发；没换成就保持原来的范围。
- `windows` 重新列一遍屏幕和窗口，这一场里不再问对方。
- `act` 一串动作，按顺序做。新的 act 排在后面；`cancel` 放弃没做的，并松开所有按着的键；被放弃的每个 act 都回 `ok: false`，服务器可以不等它。
- `status` 是显示在状态条上的一句话，不超过 40 字，随时能换。服务器在想的时候隔两秒说一次想了多久，让电脑主人看得出没卡住；说过 `status` 的能操作的场次，状态条不收成小条（3.2 起）。

### 客户端发

```json
{"t": "here"}
{"t": "ready", "control": true, "can": ["parts", "game", "windows"], "screens": […], "windows": […]}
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
{"t": "bye", "text": "那个窗口关了", "by": "program"}
```

`paused.why`：`user` 对方动了键鼠，`button` 点了暂停，`secure` 系统切到了管理员确认或锁屏。暂停时正在做的动作立刻停、松开所有按键，没做完的 act 回 `ok: false`；暂停期间收到的 act 也直接回 `ok: false`，画面照常发。`user` 在对方停手 3 秒后自动恢复；`button` 要对方点继续；`secure` 等回到普通桌面。

### 画面帧

内容：4 字节大端无符号整数 = 头的长度，接着 UTF-8 JSON 头，再接 JPEG。

```json
{"n": 340, "at": 1766999999123, "w": 960, "h": 540, "rect": [0, 0, 1920, 1080], "cursor": [411, 300], "same": false, "lost": false}
```

- `n` 从 1 递增，同一个 id 重连后接着数，不从头来；`rect` 是这一帧在桌面上的位置（物理像素，多屏可为负）；`cursor` 是鼠标在图里的位置，不在图里为 null。
- 画面没变就不发图，只每秒发一个没有 JPEG 的头，`same: true`。连上、重连、换画面之后的第一帧一定带图。
- 服务器收到一帧回一个 ack。没回的帧到 6 个就先不发，跳过中间的只发最新的，不攒延迟。除此以外没有流量上限：`max` 1920、`quality` 80、15 帧时，画面一直大动每秒可能好几 MB，要省就降 `fps`、`max`、`quality`。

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
| `{"do": "press", "scan": 17}` / `{"do": "release", "scan": 17}` | 按扫描码按下、松开，扩展键带 0xE000（上方向键 0xE048 写成 57416）。可以跨 act |
| `{"do": "turn", "dx": 300, "dy": -20, "ms": 120}` | 从现在的位置相对移动鼠标，转视角用。dx、dy 各 ±10000，ms 0–5000，匀速 |
| `{"do": "wait", "ms": 300}` | 最多 5000 |
| `{"do": "until_change", "rect": [x, y, w, h], "ms": 3000}` | 等那块画面变了再往下 |
| `{"do": "front", "window": "0x50a2"}` / `{"do": "minimize", "window": "0x50a2"}` | 把窗口切到最前面、最小化。`ready.can` 里有 `windows` 才能用 |
| `{"do": "open", "app": "计算器"}` | 打开开始菜单里的程序，等它的窗口出来。同上 |

`click`、`move`、`scroll` 可以用 `"part": 12` 代替 x、y：点 `parts` 里的 12 号控件。客户端做的那一刻再问一次它在哪，窗口挪了、挡住了都不会点歪；控件没了、滚出去了、是灰的就回 `ok: false`。整条 act 都不用坐标时 `on` 写 0。

一个 act 最多 200 步、总共最多 30 秒。客户端以不低于 60 次每秒的节奏插值移动。

### 细则

- `done` 里的 `step` 从 0 数起。整条 act 格式不对时一步都不做，回出错那一步的下标。
- `until_change` 到时间还没变算 `ok: false`，后面的不做。拿来比的是它前一步动作开始之前的画面，免得点完马上变了反而等不到。
- `ack` 表示这一帧和之前的都收到了。
- 画面允许、`control` 是 never 时，`control: true` 的 start 不整场拒绝，回 `ready` 且 `control: false`，只给看。
- 画面进行中对方改了 screenshot：改成 never 马上停；screenshot 或 control 从 always 改成 ask，没弹窗问过就开了的那一场也停，再开会弹窗；问过的接着用。停的时候都回 `bye`。
- `refused`、`bye` 带 `"by": "program"` 的不是主人的意思：权限没开、窗口关了、游戏是用管理员身份开的这些，原因没了马上能再要。没带的当成主人不愿意。
- 对方自己停掉一场（`bye`）以后，服务器不要自动再开。客户端也拦着：主人亲手停的，screenshot（能操作的那种还有 control）从 always 退回 ask，马上告诉服务器，再开会弹窗。
- 坐标要落在那一帧图里，出界回 `ok: false`。
- 画面是 window 时，要打字、按键但最前面的不是那个程序，回 `ok: false`，提示先点一下；点击时窗口被挡住会先提到前面。
- `dx` 正数往右。取消、暂停、出错都会松开 down 按住的；act 正常做完不松，down 可以跨 act。
- 窗口标题也可能有隐私：`windows` 这个 op 在 screenshot 是 ask 时照样问。`request` 里全选不允许就回 refused。
- 状态条压着要点的地方时自己让开，再接着点；让不开才回 `ok: false`。
- 画面没变但鼠标动了，也可以发 `same: true` 的头，不超过 fps。

### 窗口和程序（3.2 起，`ready.can` 里有 `windows` 才能用）

- 按「键盘鼠标」这项权限来：都是点任务栏、点开始菜单也做得到的事。不看画面，整条 act 只有它们和按键、打字时 `on` 写 0。
- `front` 会把收起来的窗口还原，键盘也交给它，后面的打字、按键都要进这个程序，不然回 `ok: false`。`window` 是 `windows` 列出来的编号；协助程序自己的窗口、用管理员身份开的（客户端不是时）不行。
- `open` 只认开始菜单里的名字，先找一模一样的，再找唯一一个包含它的；对上好几个就回 `ok: false` 并列出来。**不收路径、参数和命令**，那些要「运行命令」的权限。最多等 5 秒，窗口没出来也算做完，看画面再定。
- 只操作一个窗口的场次都不许。

### 按住和转视角（`ready.can` 里有 `game` 才能用）

- press、release、turn、wait 不看画面，整条 act 只有它们时 `on` 写 0。
- press 只收普通键（1–127）和这些扩展键：右 Ctrl、右 Alt、方向键、Insert、Delete、Home、End、PageUp、PageDown、小键盘的回车和除号、菜单键。Win、截图、睡眠、关机、打开计算器之类不收。
- 不许的组合连先后按住凑出来的也算，不管是 press 还是 key 按的，也算上对方自己按着的 Ctrl、Alt、Shift、Win。
- 按下到松开至少 30 毫秒，太短的客户端补够。没按着的 release、up 不做事，算 ok。
- 3 秒没有新的 act 或 `hold`，按着的全松开，正在做的、排着的都回 `ok: false`。从最后一次有动静和按下的时刻里晚的那个算起。只操作一个窗口的场次管所有按着的东西，包括 drag 和 key；操作整台电脑的场次只管 press 按的，down 按住的鼠标照旧。所以一次要按 3 秒以上的，做着的时候也要每秒说 `hold`。

### 只操作一个窗口（`start` 带 `only`）

都由对方的程序自己查、自己拦，服务器说了不算：

- 按「看屏幕」和「键盘鼠标」两项权限来，有一项要问就弹窗，写明窗口标题和程序名；`control: true` 而键盘鼠标是 never 时整场回 `refused`。
- `only` 写得不对、没有这个窗口、是桌面或任务栏，回 `refused`，不会变成操作整台电脑。重连后 `only`、`game` 和第一次不一样，也回 `refused`。
- 画面固定是这个窗口，start 里的 view 只取 fps、max、quality；之后的 `view` 写了别的范围回 `ok: false`。`windows` 照常；`parts` 只能读这个窗口，不写也当是它。
- 每发一下之前都核对：最前面的是这个窗口，或者它弹出来的菜单、对话框；用到鼠标的，落点也要在上面。拖动、转视角每一小段都核对。开始做之前不对，就先把窗口提到最前面，一串动作里只提一次；还不行，或者正按着东西，就停下，全松开，回 `ok: false`。按着不动的时候前台换了也松开。
- 不许 type；不许 Win、Alt+Tab、Alt+Esc、Alt+F4、Ctrl+Esc、Ctrl+Shift+Esc、Ctrl+Alt+Del。
- 窗口关了，这一场就结束，回 `bye`。
- 窗口是用管理员身份开的、客户端不是，操作不了：不弹窗问，直接回 `refused` 写明原因，同时告诉对方怎么办。

### 控件（2.1 起，`ready.can` 里有 `parts` 才能用）

`parts` 读一个窗口里的按钮、输入框、文字，和读屏软件看到的一样；`window` 不写就是最前面的窗口。连它弹出来的菜单、下拉列表一起列，最多 250 个，没列完时 `more: true`。权限和看屏幕是同一项。

- `type`：button、checkbox、radio、combobox、edit、document、link、item、treeitem、menuitem、tab、slider、spinner、header、text、other。
- 有才带的：`value` 里面的内容（最多 200 字）、`on` 勾着或选着、`open` 展开着、`off` 灰的、`focus` 光标在里面、`password` 密码框（内容不读）。
- `n` 每次列都重新编，不重复；最近 1000 个都还能用。
- 程序不回话最多等 5 秒。自己画界面的程序（游戏、部分老软件）可能一个都读不到，那就看图。

### 断线

断开的那一刻客户端就松开所有按键、放弃没做的动作。重连后重新认人再 ready，服务器会重新发 start；对方在这一场里已经同意过的不再问。重发的 start 里 view 和断线前一样时，客户端接着用现在的范围：target 继续跟原来的目标，不按旧 rect 重新取样。

### 不做的

- 要打字、按键，最前面却是协助程序的主窗口时，客户端自己把它收起来，换到后面那个窗口再做；同意弹窗开着时不让，回 `ok: false`。
- 不发 Win+L、Ctrl+Alt+Del；不碰管理员确认框和锁屏；不点自己程序的窗口、状态条和同意弹窗（落点在上面就回 `ok: false`）。
- 不发 Ctrl+Alt+F12。
- 对方任何时候按 Ctrl+Alt+F12、点状态条的停止、关窗口，都立刻停下并松开所有按键。
- 画面、动作、结果都不写进对方电脑的磁盘。
