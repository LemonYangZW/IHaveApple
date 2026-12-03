# 坑点与经验

这份文件记录**踩过的坑、验证过的结论、以及绕路的原因**。目标只有一个：下次遇到同一形状的问题，别再从零试一遍。

> 2026-12-02 那次「全站播不了」的过程复盘（时间线、判断依据、各种取证手段的性价比）另见 [lessons-2026-12-02.md](lessons-2026-12-02.md)。

写法约定：`症状` → `根因` → `对策/判据`。凡是「实测」的结论都标了日期和测法，方便以后判断是否已失效。

---

## 一、取流协议（红果 / 番茄）

### 1. 服务端回 `HTTP 200` + 空体 = 签名或参数不一致

- **症状**：`/novel/player/multi_video_model/player/v1` 返回 200，body 长度 0，没有任何错误码。
- **根因**：`x-medusa` 的消息体与服务端重新计算的摘要不一致。POST 请求的摘要必须同时覆盖**查询串**和**body 的 MD5**，只签查询串一定空体。
- **对策**：签名时把实际发出的 query 与 gzip 后的 body 一起算进 `f13` 摘要，并带上 `x-ss-stub = upper(md5(body))`。改 `_rticket` 拿到"支持的摘要变体"再封包（见 `sdk/openhongguo/internal/protocol/sign/videotab.go` 的 `signSealed`）。
- **判据**：空体不要去查网络/证书/DNS，先自查签名输出。

### 2. 官方客户端真正调用的端点是「播放器端点」，不是 `video_tab`

- **症状**：v0.1.14 只能靠 `GET /reading/bookapi/video_tab/multi_video_model/v1/` 取流，被当成"预览码阶"。
- **根因**：`video_tab` 是信息流预览接口（参考第三方客户端反推的），官方播放页走的是 `POST /novel/player/multi_video_model/player/v1`（另有 `preload/v1`）。两条路**码阶完全相同**（2026-11-26 实测同集对比），差别只在报文形状。
- **对策**：首选播放器端点，`video_tab` 降为回退；host 用 `reading.snssdk.com` 或 `api5-normal-sinfonlinea.fqnovel.com` 都可以（两端都实测通）。

### 3. `device_level` 不影响码阶；`bytevc2` 只跟片源有关

- **症状**：历史注释称「`device_level=3` 会把 1080p 以下换成 bytevc2，mpv 解不了」，因此固定用 1。
- **实测（2026-11-26）**：用播放器端点把 `device_level` 1/2/3/4 全跑一遍，**下发的码流完全一致**；`bytevc2` 出现与否取决于这一集有没有 H.266 转码产物。
- **对策**：维持 `device_level=1`，但别再把 bytevc2 归咎于它；解码能力问题去查 mpv/ffmpeg 支不支持 vvc。

### 4. 「1080p」不一定是 1080p

- **症状**：以为取到了 1080p。
- **实测**：某些剧的 `1080p` 档实际是 `1280×720`，只是码率更高（如 543/664 kbps vs 720p 档 451/525 kbps）。
- **对策**：判断质量看 `bitrate` + 实际 `vwidth/vheight`，别只看 `definition` 标签。

### 5. 各剧码阶差异极大，别拿一部剧的数值当基准

- 竖屏短剧：`1080p` ≈ 665 kbps / 8.66 MB per 103 s（这就是内容上限，不是取低了）。
- 横屏内容：`1080p` ≈ 1.27 Mbps / 33.6 MB，且 720p 及以下可能是 bytevc2。
- **对策**：怀疑"画质差"时先量同一集的完整码阶，再和官方对比，别先改代码。

### 6. 上游会拒「用过的设备」

- **症状**：某些集忽然空体，换新设备档案就好。
- **对策**：缓存优先（已落盘的集不依赖上游）；`withFreshDevice` 在客户端侧换身份重试。

---

## 二、真机取证

### 7. MITM 抓不到 TTNet 的 API 域（不要在这上面硬磨）

- **症状**：`api5-*.fqnovel.com`、`mon11-misc.fqnovel.com` 握手阶段被拒（`certificate unknown`）。
- **根因**：`apk-mitm` 之类只能改 Java 层（`AndroidNetworkLibrary.verifyServerCertificates` 打成恒成功）；真正拦人的是 `libsscronet.so` / `libttboringssl.so` 里 BoringSSL 的 custom verify 回调，网络配置里加信任证书没用。
- **曾试过且失败的**：替换 `SSL_CTX_set_custom_verify` 回调、`X509_verify_cert`/`SSL_get_verify_result` 置成功 —— 钩子能挂上，但 TTNet 的 `SSL_CTX` 在 App 初始化时已建好；改用 gadget `on_load=wait` 抢在建立之前，App 又因反 Hook 自检直接退出。
- **对策**：真机请求走 **logcat**（见下条）。

### 8. App 自己会把真机报文打全，logcat 是最省的一手证据

实测有用的 tag：

| tag | 内容 |
|---|---|
| `Net-ResponseHandleInterceptor` / `CAPURL` | 完整请求 URL（含全部 query、`_rticket`、`klink_egdi`） |
| `ShortPlayer_*` / `ResolutionManager` | 播放决策（`getResolution resolution:720p`、`getPreloadResolution`） |
| `ttmn ... av_formater_android` | 解复用实测码率（`bitrate is:423641`） |
| `TrafficMonitor(V3)` | 每个请求的字节数 |

**判据**：想确认"官方到底拿什么质量"，`getResolution` + `bitrate is:` 两行就够，不需要解密任何流量。

### 9. 改包取证与"官方版可更新"是冲突的，用 Android 多用户绕开

- **症状**：改签后的同包名 App 装上后，应用商店再想装官方版会 `INSTALL_FAILED_UPDATE_INCOMPATIBLE`。
- **对策**：官方版留在 `user 0`；抓包/改签包装进另一个 Android 用户（`pm create-user cap` + `adb install --user 10`）。同包名可以并存，签名互不干扰。
- **收尾**：结束取证后 `adb uninstall --user 10` 把改签包清掉，平板上只剩原厂签名。

### 10. MIUI 会挡 `adb install`

- **症状**：`INSTALL_FAILED_USER_RESTRICTED: Install canceled by user`。
- **根因**：开发者选项里的「USB 安装」未开启（部分机型要求登录小米账号 + 插 SIM），不是你点错了。
- **对策**：`adb push` 到 `/sdcard/Download/`，让用户在文件管理器里点安装；或用应用商店。验证签名用 `adb pull` 回来的 `base.apk` 跑 `apksigner verify --print-certs`（`dumpsys` 里那个短哈希对不上证书 SHA-1，别用它比对）。

### 11. git-bash 会把 `/sdcard/...` 当成本地路径改写

- **症状**：`adb push x.apk /sdcard/Download/x.apk` 报 `remote secure_mkdirs() failed`，路径变成了 `D:/ScoopApps/.../sdcard/...`。
- **对策**：命令前加 `MSYS_NO_PATHCONV=1`。

### 12. apktool 重打包签名用 debug keystore，不用猜自建库密码

- 历史 `cap.keystore` 密码未知（`keystore password was incorrect`），直接用 `~/.android/debug.keystore`（别名 `androiddebugkey`，口令 `android`）即可。

---

## 三、播放与缓存

### 13. 缓存按清晰度分档，不能"有哪档发哪档"

- **症状**：同一集永远只有 720p；或某些集点开就报错。
- **根因**：`cachedDefinition` 会在请求档未落盘时**回退到任意已缓存档**（含更低档）→ 既降质又再也不去取高码率，且下游可能拿到早已失效的地址。
- **对策**：只认请求的那一档（`exactCached`），未落盘就向上游解析；**只有上游失败时**才退回已缓存档做离线兜底。
- **实测**：只落 720p 时请求 1080p，修复后返回 `definition=1080p, cached=false`。

### 14. 播放地址有生命期，必须按 `expires_at` 过期重解

- **症状**：长会话里点开某一集直接报错（CDN 403）。
- **根因**：播放器把解析到的 `stream_url` 永久存在内存里。
- **对策**：记录 `expires_at`，留 90 s 余量，过期即丢弃重解（`hgservice._url_expired`）。

### 15. 缓存落盘的原子性靠 `.part` + `rename`

- `fillCache` 写 `xxx.mp4.part`，成功后 `os.Rename` 到正式名；被中断只会剩 `.part`，不会出现"半截 mp4 被当成已缓存"。
- **注意**：`cacheReady` 只判 `> 32 KB`，很弱。若要更稳，可加 ffprobe 校验或完成标记。

### 16. `ohgd` 只转封装、不转码

- `ffmpeg -c copy -decryption_key ... -movflags +faststart`，画质不损失；解码在 mpv 侧进行，所以 **bytevc2 能不能播取决于 libmpv 的 ffmpeg 是否带 vvc 解码器**（本机系统 ffmpeg 8.1.1 有 `vvc`，不代表 libmpv 也有）。

### 17. 打包版把 `ohgd` 的 stdout 丢掉，必须落文件日志

- `hgservice` 用 `stdout=DEVNULL` 拉起 `ohgd`，出问题只剩一个弹窗。
- **对策**：`ohgd -log`（默认 `<cache>/ohgd.log`，超过 2 MB 轮转一次），取流失败写 `集号 / 清晰度 / 错误原文`。

### 18. Qt Quick 渲染线程里不要跑 Python

- **症状**：播放时拖动窗口一顿一顿、画面掉帧；暂停时不卡。
- **根因**：自定义 `QQuickItem.updatePaintNode` 在**渲染线程的 sync 阶段**执行，需要 GIL；GUI 线程在 sync 期间整段阻塞，任何 Python 线程占着 GIL 都会把这段拉长（实测只多一个忙线程，sync 从 ~0 ms 涨到 16 ms）。
- **对策**：改成 `QQuickImageProvider` + `Image`（`qml/VideoFrame.qml`），取帧在 GUI 线程、纹理上传交给 C++，渲染线程上不执行任何 Python。

---

## 四、排查方法与习惯

### 19. 先量，再改

本次有三条"看起来对"的假设都被实测推翻：`device_level` 影响码阶、「走 video_tab 所以画质差」、「官方有更高档位」。**每条都先写脚本量出来，再决定改什么**。

### 20. 批量采样能快速把问题分到"取流侧"还是"播放侧"

- 采样器（临时放在 `.repro/scan*`，不入库）：拉推荐流/搜索结果 → 逐集 `ResolvePlayback` + `ContentKey` → 归类 `ok / drm-key / login-required / hls-or-dash-only / empty-model / timeout`。
- 结论示例：某剧 103 集 + 第二季 129 集 + 超长剧 1000 集**全部取流成功**，说明故障在播放侧，别再去调签名。

### 21. 取证留痕，但别入库

`.repro/` 放抓包、临时 APK、探针程序（已进 `.gitignore`）。结论写进本文件与 `CHANGELOG.md`，代码里只留必要注释。

### 22. 结论要写"为什么"和日期

`CHANGELOG.md` 记对外行为变化，本文件记内部机理与判据。凡是写着"实测"的，都注明日期，方便下次服务端行为变化时快速定位哪些结论过期了。

---

## 五、2026-12-02：播放接口再挂一次

### 23. 查询串里不能出现两个 `_rticket`

- **症状**：全站所有剧都播不了。`/v1/play` 一律 `openhongguo: anonymous response was empty`；`POST player/v1`、`GET video_tab`、老 `POST video_model/v1` 三条路**全部**回 `HTTP 200` + `Content-Length: 0`。目录 / 搜索 / 详情照常。
- **根因**：`PlaybackV5Pairs` 按真机顺序在中间留了一个空的 `_rticket` 占位（真机这一位就是票），签名器 `signRequest` 又在末尾追加了 `ts` + 真正的 `_rticket`。于是发出去的查询串里出现 `...&_rticket=&...&_rticket=1796...`，服务端按整串重算摘要后判不通过，静默回空体。
- **对策**：签名器发现查询串里已有空 `_rticket` 占位时**就地填值**，不再追加第二个（`sign/request.go`）。同一次修复里把 `x-khronos` 也改正了：`signSealed` 之前用 `url.ParseQuery` 取 `_rticket`，`Get` 返回的是那个空占位，于是 ts=0、`x-khronos: 0`、`x-medusa` 时间戳跟着归零，现在直接读 `SignPOST` 已算好的 `x-khronos`。
- **实测（2026-12-02）**：修前按「path（`player/v1`、`multi_video_model/v1/`、带/不带尾斜杠）× body（gzip 明文）× `device_level` 1/4 × `dr_scene` 有无 × medusa 312/369」扫了 8 组，全空；修后同一集成 1080p（1080×1920，hevc+aac，146 s）落地 10.3 MB。
- **判据**：先 `OHG_TRACE=<文件>` 把实际请求打出来数一遍参数个数，重复键、空值键比"算法不对"常见得多。签名算法本身一个月没变。

---

## 六、一次"全站播不了"的排查复盘（2026-12-02）

这次从头到尾没改一行签名算法，问题出在**报文卫生**上。把过程记下来，下次照着走。

### 24. 先分层，再动手

1. **哪一侧**：`/v1/feed`、`/v1/episodes` 正常 → 设备、注册、GET 签名都没问题；只有播放端点空 → 故障被夹到"播放端点特有的那部分校验"里，范围瞬间从"整条链路"缩到"一份报文"。
2. **哪一类**：`POST player/v1`、`GET video_tab`、老 `POST video_model/v1` 三条路**同时**空 → 不是某条路走错了，是它们共用的东西（查询串 / 签名头）有问题。
3. 到这一步才值得去碰报文，前面别碰。

### 25. 打 trace 数参数，比猜算法便宜一个数量级

`OHG_TRACE=<文件>` 把请求原样落盘（一行 URL + 头 + body）。这次的结论就是**数出来的**：查询串里 `_rticket` 出现了两次，一次空、一次有值。肉眼看一眼就够，不需要任何逆向工具。

判据：空体先数参数（重复键、空值键、缺键），再怀疑算法。算法是二进制里的常量，一个月也不会变一次；报文形状天天可能变。

### 26. 排除法要写成矩阵，一轮跑完

修前一口气扫了 8 组：path（`player/v1`、`multi_video_model/v1/`、带/不带尾斜杠）× body（gzip / 明文）× `device_level` 1/4 × `dr_scene` 有无 × medusa 312/369 ——**全空**。这个"全空"本身是结论：说明不是形状问题，省下了继续试第 9 组的时间。

### 27. 真机取证的现实边界

| 手段 | 这次的结果 |
|---|---|
| MITM / 装 CA | 不行，BoringSSL 自校验（老结论，§7） |
| logcat | 这个版本不打 URL，`CAPURL` 之类的 tag 已经没有了 |
| Frida Java 钩子 | 能 attach，但 ART 钩子几秒内被安全 SDK 废掉：连 `View.onTouchEvent` 都不触发，`System.currentTimeMillis` 只来得及打一行 |
| `libsscronet.so` 的 `SSL_write` | 钩子挂上了，播放请求一次都没经过它（自研传输 / QUIC / 隐藏符号） |
| 静态看 APK | 只能拿到路径模板（`POST /novel/player/multi_video_model/:dr_scene/v1/`）和 SDK 档位（`v04.10.03`），拿不到查询串 |
| **拿到手的有效事实** | 装机版本 7.4.5.32、`libmetasec_ml.so` 仍是 v04.10.03 —— 足够**否掉**"档位升级"这条假设，省掉一轮白改 |

结论：真机证据的性价比在**粗粒度事实**（版本号、常量档位、有没有登录态）上；细粒度报文还是本地 trace 最快。

### 28. 修复要有可复现的验收，不是"看起来好了"

固定三件套：`/v1/play` 返回 5 档清晰度 → `/v1/stream` 落地文件 → `ffprobe` 对得上模型里的时长和分辨率（这次 1080×1920 hevc+aac / 146.4 s）。换一部没播过的剧再验一次，避免"其实命中的是缓存"。

### 29. 一次事故要留三份东西

- 代码里：一处修复 + 一行注释写清"为什么"和日期；
- `CHANGELOG.md`：对外行为变化（用户看得懂）；
- 本文件：内部机理和判据（下次能快速定位哪些结论过期了）。

---

## 七、2026-12-02 晚：档位翻转 + 摘要变体覆盖率（v0.1.16 之后仍播不了）

### 30. 服务端会在两档播放签名之间翻转，客户端要两档都带

- **症状**：v0.1.16 发出去半小时后，同一台机器上又开始 `HTTP 200` 空体；换全新设备档案也一样空，但目录 / 搜索正常。
- **实测（2026-12-02）**：
  - 22:53 A 档（`v04.10.03`，`POST /novel/player/multi_video_model/player/v1`，gzip 报文）能播；
  - 23:12 起 A 档全空，**B 档**（`v04.06.04`，`POST /novel/player/multi_video_model/v1/`，明文报文、`device_level=4`、body 里没有 `dr_scene`）立刻能播。
- **判据**：空体时先换档再怀疑别的。两档的差别只有四处：常量（license/magic/signKey）、SDK 版本串（`v04.10.03-ml-android` ↔ `v04.06.04-ml-android`，code `0x040a0300` ↔ `0x04060400`）、x-medusa 消息字段 21（312 ↔ 377）、路径与报文形状。
- **对策**：`sign.PlaybackProfile` 两档都在包里，`ResolvePlayback` 按 A → B 顺序试，空体就换下一档。

### 31. x-medusa 的摘要变体：只实现了 16 种里的 2 种，得会「重投」

- **症状**：日志里 `no supported digest variant`，请求根本没发出去；有时换台新设备就好了，有时怎么换都不行。
- **根因**：x-medusa 的字段 13 是 16 种摘要里的哪一种，由「查询串的 SM3 + body 的 MD5 + ts」一起决定（`f13V5Variant`）。本包只实现了第 5 和第 12 种，其余 14 种落在 SDK 的字节码 VM 里，没还原。命中不了时签名只能失败——而落点由设备 id、body 字节共同决定，所以表现成「看运气」。
- **实测（2026-12-02）**：同一台设备，把 ts 按秒扫 64 次、`_rticket` 按毫秒扫 2000 次，变体只在 2 个值之间来回；换 `iid`、换 body 字节才会跳到别的变体组。
- **对策**：换一份**内容相同、字节不同**的 body 重签，最多 24 次：
  - gzip body：改 gzip 头的 mtime（解压结果不变）；
  - 明文 body：末尾补空白（JSON 允许尾随空白）。
  两档都受益，代价是每次重投多一次本地哈希计算，实测单集 0.1–0.5 s。
- **判据**：看到 `no supported digest variant` 别去查网络、也别急着换设备，先确认 body 有没有换字节的通道。

### 32. 一次「播不了」可能叠着两层原因

这次先修了重复 `_rticket`（§23），半小时后又空体，是档位翻转；档位换对了，某些设备仍会卡在摘要变体上。**每次修完都重新跑一遍验收三件套**（§28），别假设「上一个原因修掉就好了」。

---

## 八、2026-12-03：播放器端点整条被拒，video_tab 要换档

### 33. 空体先按「端点 × 档位」扫一遍，别一次只试一条路

- **症状**：v0.1.17 装着的机器又播不了，`/v1/play` 一律 `openhongguo: anonymous response was empty`；目录 / 搜索 / 集列表照常。
- **实测（2026-12-03）**：用同一份已注册档案，把「端点 × 档位 × 版本号 × 报文体」扫了一遍（`player/v1`、`multi_video_model/v1/`、`video_tab` × A/B 档 × 7.4.3.32/7.4.5.32 × gzip-L1-dr / gzip-L4-nodr / plain-L4-nodr，共 24 组 POST + 2 组 GET）：
  - **24 组 POST 播放请求全部 `HTTP 200` + 0 字节**（两档、两版本、三种报文体都空）→ 播放器端点现在是整条被拒，不是某一档的问题；
  - **`GET video_tab` 只有 B 档（v04.06.04）返回完整模型**（21519 字节，`code:0`），A 档空体。
- **根因（这一层已经确定的部分）**：服务端当前只接受 B 档签名，而 `SignVideoTab` 之前把档位写死成 A（v0.1.14 起一直如此），于是三条回退路全是 A 档，全空。
- **对策**：
  - `SignVideoTab` 增加档位参数，`resolveVideoTab` 按「上次成功的档位 → 另一档」各试一次；
  - `ResolvePlayback` 把 video_tab 提到最前面（GET、一次请求、码阶与播放器端点相同，§2），播放器端点降为回退；
  - 档位顺序用进程内记忆（`playbackProfilePreference`）自校准：第一次多花一个空请求，之后直接命中。
- **实测（2026-12-03 修后）**：同一集成 1080×1920 hevc+aac / 166.3 s 落地 5.98 MB，`ffmpeg -frames:v 3` 解码零报错；换一部没播过的剧（`7703766003129256984`）同样成功，10.14 MB / 1080p。
- **判据**：`HTTP 200` 空体时，「换端点」和「换档位」是两个独立维度，一次扫完再动手；只扫一个维度会得出「全都坏了」的错结论。

### 34. `OHG_TRACE` 现在真的存在了

之前复盘里写的 `OHG_TRACE=<文件>` 是临时补丁，v0.1.17 的代码里没有。现在补上了：设置后 `httptransport` 把每个请求的方法、完整 URL、全部签名字头、body 字节数和响应字节数（≤4 KB 时连响应体）追加写到该文件；不设置时零开销。

```bash
OHG_TRACE=./trace.log ./ohgd.exe -addr 127.0.0.1:18899
grep '^==>' trace.log | head          # 只看请求行，数一遍查询串里的参数
```

判据仍然是 §25 那句：**空体先数参数**。这次数出来查询串是干净的（单个 `_rticket`、`ts` 正常），才把范围推到「档位」。

### 35. 播放器端点（POST）已无法用本包的报文通过：38 组盲扫全空

- **背景**：§33 之后 video_tab 已经能取流，但 POST 播放器端点为什么恒空体没查清。为了不在下次重复劳动，一次性把「客户端可控的所有维度」扫完。
- **实测（2026-12-03，同一份全新注册的匿名档案）**：

| 维度 | 扫过的值 | 结果 |
| :-- | :-- | :-- |
| 档位 | A（v04.10.03）/ B（v04.06.04） | 全 0 字节 |
| App 版本 | 7.4.3.32 / 7.4.5.32 | 全 0 字节 |
| 路径 | `player/v1`、`player/v1/`、`multi_video_model/v1/`、`preload/v1` | 全 0 字节 |
| 报文体 | gzip L1+`dr_scene=player`、gzip L4、明文 L4、`dr_scene=feed`、无 `dr_scene`、`mixed_video_id_map` 键 1004/9002/1002 | 全 0 字节 |
| x-medusa 字段 21 | 312 / 369 / 377 | 全 0 字节 |
| SDK 版本串与 code | `v04.10.03`/`0x040a0300`、`v04.06.04`/`0x04060400`、环境串混搭 | 全 0 字节 |
| `x-tt-dt` | 带空值 / 整个不发送 | 全 0 字节 |
| host | `api5-normal-sinfonlinea.fqnovel.com` / `reading.snssdk.com` | 全 0 字节 |
| **摘要输入组合** | 查询串原样 / 去 `_rticket` / 去 `ts`+`_rticket`；body 用 gzip 字节 / 解压后 JSON / `x-ss-stub` 十六进制串 | 全 0 字节 |
| 方法对照 | 用 POST 打 `video_tab` 路径 | **404 page not found**（方法路由） |
| 阴性对照 | GET `video_tab` B 档 | **21521 字节，code:0** |

- **一个关键机制发现**：固定设备 + 固定 body 时，x-medusa 的摘要变体（`f13V5Variant`）只在 **{1, 8}** 之间来回，把 ts 按秒推 60 次也不动；换 body 字节（gzip 头 mtime / 明文尾随空白）才跳组。所以 §31 里「换 body 重投」是唯一有效手段，靠换设备/换时间「碰运气」本质上是换到了另一组 body 哈希。
- **结论**：POST 这条路按本包的签名实现已经到边界——不是我们算错了某一项，而是服务端对这一整套（非真机产生的）报文一律判空。要继续只剩两条：① 用 APK 里那份 `libmetasec_ml.so`（arm64，`v04.10.03`）在 unidbg 里跑出真值 x-medusa 再逐字段 diff；② 真机抓包（需 root + 绕过 pinning，成本高，§27 已证明不好走）。
- **决策**：video_tab 给的是同一份播放模型（5 档清晰度、1080×1920、时长一致，§28 验收通过），所以 **POST 先不修**，把它记成「需要真 so 才能推进的待办」。
- **探针**：`sdk/openhongguo/internal/protocol/sign/probe_test.go`，默认 skip，显式开才发请求：

```bash
OHG_PROBE=1 OHG_PROBE_PROFILE=<档案.json> OHG_PROBE_EP=<集id> \
  go test ./internal/protocol/sign -run TestProbePlaybackKnobs -v
```

（`OHG_PROBE_DIGEST=1 -run TestProbeDigestInputs` 跑摘要输入那一维。）

### 36. unidbg 跑 libmetasec_ml.so：能装进去，但 signer 调不出来

§35 的结论是「要真值只能跑真 so」，这里记录一次实测到哪一步、卡在哪，免得下次重跑一遍。

**已经拿到的（可复用的事实）**

| 项 | 内容 |
| :-- | :-- |
| native 入口 | `ms.bd.c.k3.a(int cmd, int arg2, long arg3, String str, Object obj) → Object`（`k3.b` 只是转发到 `d3.a`） |
| 库 | `lib/arm64-v8a/libmetasec_ml.so`，4.5 MB，AArch64，只导出 `JNI_OnLoad`，SDK 串 `v04.10.03` |
| 依赖 | 只需要 `liblog/libdl/libandroid/libm/libc`（unidbg 里 `libandroid.so` 缺，只告警不致命） |
| native → Java 回调 | 只有一条：`com.bytedance.mobsec.metasec.ml.MS.b(IIJLjava/lang/String;Ljava/lang/Object;)Ljava/lang/Object;` |
| 命令分发 | Java 侧 `ms.bd.c.d3.a` 按 `cmd` 分支，已解出的例子：`0x10000001` 屏幕尺寸、`0x1000000c` 设备信息 JSON、**`0x1000000e` = `MSC.GetABSwitch()`**、`0x1000000f` = `GetDelayTime()` |
| 字符串解密 | `cmd = 0x01000001` + `"<6位hex>"` + 字节数组 → 明文（Java 层满地都是这条） |

**跑到哪一步（2026-12-03 实测）**

用 unidbg 0.9.10-SNAPSHOT + Unicorn2（0.9.8 的 `GetSuperClass` 有 bug，必须用新版）：

1. `emulator.createDalvikVM(red-74532.apk)`，`loadLibrary(libmetasec_ml.so, true)` —— **成功**，模块落在 `0x12000000`，`JNI_OnLoad` 走完；
2. 期间它回调一次 `MS.b(0x1000000e, 0, 0, null, null)`（问 AB 开关），用自定义 `AbstractJni` 返回 `DvmLong(0)` 即可让它继续；
3. **然后就没有 `RegisterNatives` 了** —— 也就是说 `k3.a` 这个 native 从来没被绑上，`callStaticJniMethodObject("a(IIJLjava/lang/String;Ljava/lang/Object;)…")` 一律 `find method failed`。

**卡点（结论）**

metasec 是 **native + Java 混合体**：native 注册/初始化依赖 Java 侧的 `d3.a` 分发器（20+ 个命令、每个都要真实的设备信息），而 unidbg **不解释 dex**，所以要么把 `d3.a` 那套（含 575 处字符串解密调用）在宿主机重写一遍，要么换个能跑真 Java 的环境。工作量 1–3 天且结果不确定。

**留档**：`.repro/metasec-unidbg/`（gitignore）里有能跑的骨架 —— `MetasecProbe.java` + `PermissiveJni.java`（回调拦截与日志）+ `pom.xml`。要接着做就从 `PermissiveJni.callStaticObjectMethodV` 里按命令逐个补返回值。

**如果要继续，比 unidbg 更靠谱的一条路**：把这套 SDK 放进一个自建 APK（同 dex 类 + 同 so），在 ARM 翻译的模拟器上跑，由我们自己的代码调 `k3.a` —— 不 hook、不改原包，天然绕过 ART 钩子检测。代价是要能重建那批混淆类（或者直接抽 `ms/bd/c/*` 的 dex 段塞进新 APK）。

---

## 九、待办与技术债

### 37. 【挂起】POST 播放端点：等有 root 真机再做

- **现状（2026-12-03）**：
  - 客户端可控维度已扫到边界（§35）：38 组组合全部 `HTTP 200` + 0 字节，POST 打 `video_tab` 路径回 404（方法路由），GET `video_tab` B 档正常返回；
  - unidbg 路线撞墙（§36）：so 能装、`JNI_OnLoad` 能走完、`MS.b` 回调能拦截，但 `k3.a` 始终没有 `RegisterNatives` —— metasec 是 native+Java 混合体，unidbg 不解释 dex；
  - **业务上不缺**：`video_tab` 返回的是同一份播放模型（5 档、1080×1920、时长一致，§28 验收全过），v0.1.18 起取流就走它。
- **挂起理由**：继续推进的唯一硬前置是**一台能 root 的 arm64 真机**（MuMu 是 x86 + ARM 翻译，红果在里面自己都播不了，抓不到有效 POST 报文）。
- **前置条件（满足任一条即可开工）**：
  1. 一台能刷 **KernelSU / Magisk** 的 arm64 真机，装 7.4.5.32，能正常播放；
  2. 或者能接受「自建 APK」路线：把 `ms/bd/c/*` 的 dex 段 + `libmetasec_ml.so` 打进一个新 APK，由我们自己的代码调 `k3.a` —— 不 hook、不改原包，天然绕过 ART 钩子检测。
- **开工步骤**（按性价比排）：
  1. 真机先确认**粗粒度事实**：装机版本号、`libmetasec_ml.so` 的 SDK 串、是否有登录态（这三项曾直接否掉「客户端升级了档位」的错误假设，§27）；
  2. 抓包：root + 把 CA 塞进系统 store + 处理 pinning（LSPosed 模块或改包）；Frida 那条线在 12-02 已被安全 SDK 封死（§27），别当第一条路；
  3. 拿到真实 POST 报文后，与本地 `probe_test.go` 的输出逐字段 diff（查询串参数集合与顺序、`x-medusa` 字段 13/21、`x-ss-stub`、`x-tt-dt`、UA、body 字节）。
- **验收判据**：`POST player/v1`（或 `multi_video_model/v1/`）返回非空模型；且与 `video_tab` 的模型**逐字段一致**（码阶、`vwidth/vheight`、时长、`spade_a`/`kid`）。不一致就以 video_tab 为准。
- **停止条件**：如果真机上 POST 也不通、而 video_tab 正常，说明服务端已按账号/设备白名单收口 —— 停止投入，把这条结案成「POST 仅真机可见」。

### 38. MuMu 15 开 root 的正确姿势（本次实测）

- **背景**：要在模拟器里读 `红果` 的 `shared_prefs`（设备身份）必须 root。
- **步骤**：
  1. 关掉模拟器（`MuMuManager.exe control -v 0 shutdown`）；
  2. `MuMuManager.exe setting -v 0 -k root_permission -val true`（这是写进 `vm_config.json` 的 `vm.root`）；
  3. `MuMuManager.exe control -v 0 launch`，等 20 秒；
  4. `adb connect 127.0.0.1:16384` → `adb root` → `adb shell id` 得到 **`uid=0(root) … context=u:r:su:s0`**（MuMu 的 root 是让 adbd 以 root 跑，不是装 su；`which su` 查不到是正常的）。
- **注意**：模拟器每次重启后要重新 `adb root`；MuMu 15.0 自带 KernelSU 管理器（`me.weishu.kernelsu`），装模块走它。
- **能拿到什么**：`/data/data/com.phoenix.read/shared_prefs/ug_install_settings_pref.xml` 里的 `device_id / install_id / klink_egdi / cdid / openudid / clientudid / device_token`，`cookieStore.xml` 里的 `ttreq`。这些都是凭据，只落本地文件，不进版本库、不进报告。

### 39. 其它技术债（不急）

1. **x-medusa 摘要变体只覆盖 2/16**（§31）：现在靠换 body 字节重投，`video_tab` 一次命中是因为它是 GET（无 body，变体只受查询串影响）。要彻底解决还是得还原那台字节码 VM —— 与 §37 是同一件事，等真机一并处理。
2. **SO 的 ARM64 静态分析工具链**：本机没有 IDA / radare2（`scoop install radare2` 可装）。§36 的结论是用 Python（`capstone` / `pyelftools`，都已可用）+ unidbg 得出的，够用；要深入反 VM 再装。
