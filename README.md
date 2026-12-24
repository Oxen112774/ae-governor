# memctl

[![CI](https://github.com/Oxen112774/ae-governor/actions/workflows/ci.yml/badge.svg)](https://github.com/Oxen112774/ae-governor/actions/workflows/ci.yml)

给 After Effects 用的全过程内存调度器 + 内存预算评估。Windows 平台，不注入 AE、不杀进程、不改系统缓存。

它回答两个问题：

1. **现在是什么阶段，该怎么调？**——AE 在启动、编辑、预览、渲染时的内存行为差一个数量级，一套阈值走不到底。
2. **这台机器的内存，能撑住什么规格的工程？**——先把边界算清楚，再谈效果。

---

## 为什么不能只做"一键释放内存"

`EmptyWorkingSet` 只是把页从物理内存挪到待机列表，**提交内存（commit）一个字节都不会减少**。任何宣称"一键释放 5GB"的工具，本质是让下一次读盘变慢。

所以 memctl 把两个指标严格分开：

| 指标 | 能不能靠工具改善 | 手段 |
|---|---|---|
| 物理可用内存 | 能 | 回收闲置进程工作集 |
| 提交内存上限 | **不能** | 只能靠页文件余量和关程序 |

---

## 下载

不打 tag 也能用，但**不想装 .NET 运行时的话，直接去 Releases 下载打包好的免安装版**：

```
https://github.com/Oxen112774/ae-governor/releases
```

每次推 `v*` 标签，CI 自动构建 win-x64 自包含 zip（exe + 便携快捷脚本 + 使用说明），
解压即用。给不太熟技术的人发软件时用这个。崩溃排查流程见 [docs/AE崩溃排查SOP.md](docs/AE崩溃排查SOP.md)。

---

## 快速开始

```bat
memctl status                     :: 现状 + 所处阶段 + 判定
memctl-tray                       :: 托盘常驻，自动接管
memctl budget                     :: 当前内存能撑住多大工程
memctl preflight                  :: 开渲之前跑一次，有阻断项返回非零
```

托盘（`memctl-tray.exe` 或 `tray.cmd`）会常驻通知区，图标颜色随阶段变化：
灰=空闲、橙=启动、绿=编辑、青=预览、红=渲染。
右键可以切换意图、立即回收、跑预检、开关自启、打开日志。

管理员权限能多做两件事：调整其它账户进程的优先级、写系统级设置。没提权也能跑，只是动作范围变小。

---

## 桌面面板

托盘常驻后，**左键点一下通知区图标**（或右键菜单第一项「打开面板」）就打开原生面板窗口：

```bat
memctl-tray --panel      :: 驻留托盘并立刻打开面板（可做快捷方式）
```

窗口内容按顺序是：内存 → 当前阶段 → After Effects → 崩溃与稳定性体检 → 内存预算 → 建议。

- 物理内存与提交内存各一条细进度条（提交过 90% 转红，那意味着系统随时可能杀进程）
- 当前处在五个阶段的哪一个，以及判定理由
- AE 的版本、进程、常驻与私有内存、并发路数、磁盘缓存位置
- `guard` 的全部体检项，致命项置顶，可自动修复的项会标出来
- 预算计算器：改分辨率 / 位深 / 图层数即时重算，公式就是 `Budget.Evaluate` 那一份，不另写一套
- 按收益排序的建议

行为：每秒刷新一次，采样、体检以及手动回收 / 预检 / 自启修改都在后台线程（体检 30 秒一次，要扫媒体缓存目录）；
关窗口只是收起来，托盘继续跑，再点一下就回来；同一时刻只有一个面板窗口。

界面全部用 WinForms 原生控件自绘（圆角卡片、6px 圆角进度条、等级小标签），
不起本地服务、不开浏览器，也不用任何前端依赖。

---

## 特殊版本：手动指定路径

绿色版、装在非默认目录、偏好被重定向的，先探测一次：

```bat
memctl detect                            :: 列出找到的安装与偏好目录候选
memctl config --ae-root "F:\AE2024"      :: 指定安装根目录
memctl config --prefs-dir "D:\cfg\26.0"  :: 指定偏好目录
memctl config                            :: 看当前生效的是哪个、来自探测还是指定
memctl config --clear                    :: 清除偏好目录覆盖
```

探测是定点启发式的（每块盘看常见父目录再下探两层），耗时不到一秒，代价是**非常规深路径会漏**——输出里会写明这点并给出手动指定示例。所有命令（`ae` / `guard` / `preflight` / `status` / `budget` / `plan`）统一走这套解析，不再各自探测。

---

## 诊断导出

```bat
memctl diag
```

生成 `diag-<时间戳>.txt`：系统与内存、页文件位置与所在磁盘、AE 版本与偏好文件真实文件名（用来判断是不是特殊版本）、插件数量、体检结果、预算结论、最近日志。只含路径与数值，不含文件内容——发给别人就能复现你的环境。

---

## 五个阶段

| 阶段 | 判据 | 调控目标 |
|---|---|---|
| `Idle` | AE 未运行 | 低频整理 |
| `Launching` | 进程启动 20 秒内 | 给插件加载让出连续物理页 |
| `Steady` | CPU 低、提交缓慢爬升 | 小步回收，压住提交 |
| `Caching` | 前台且 CPU 中等 | **绝不回收 AE**，它吃进去的是你要的 |
| `Rendering` | 多进程 / CPU 高 / 提交斜率大 | 提前限流，事后无用 |

不加 `导入` / `编辑` / `导出` 三个独立状态，是因为从进程外部拿不到能稳定区分它们的证据。
一个经常误判的六段状态机，不如一个判得准的五段。这条取舍是有意的。

判据是纯函数（`Phase.Classify`），可以直接单测，不依赖真机。

---

## 内存预算：规定内怎么出好效果

低配机器上做燃剪或 3D 合成，问题通常不是"AE 太吃内存"，而是**规格和内存没对上**。

```bat
memctl budget                                  :: 1080p / 8bpc / 40 层
memctl budget --w=3840 --h=2160 --depth=32 --layers=80
```

输出示例（16GB 机器）：

```
工程规格   3840×2160 @ 32bpc  30 fps  80 层
系统内存   15.9 GB   留给系统 4.0 GB   能给 AE 11.1 GB
单帧体积   126.6 MB   可缓存约 41 帧 / 1 秒预览
评估结果   严重超预算   建议预览 1/4 分辨率，并发 2 路
```

只有一项是精确计算：**单帧体积 = 宽 × 高 × 每像素字节数**。
可缓存秒数是量级估算，系数写在 `Budget.cs` 注释里，不要当精确值用。

按收益排序的结构性手段（工具只负责告诉你，改工程还是得你在 AE 里改）：

1. **预渲染重图层**——粒子、3D、模糊、发光先渲成中间素材再回贴。低内存机器上最有效。
2. **降位深**——32bpc 每像素是 8bpc 的 4 倍。燃剪绝大多数镜头 8bpc 就够。
3. **预览降分辨率**——Half / Quarter，只有最终输出才用 Full。
4. **素材转中间格式**——ProRes / DNxHR 比 H.264 更省解码开销。
5. **锁死并发路数**——`memctl ae --mfr=N`，别用自动。

---

## 预渲染清单：具体该先渲哪几个

预算告诉你"撑不住"，`plan` 告诉你"砍哪里"。

```bat
memctl plan --emit                 :: 生成 AE 脚本
:: 在 AE 里：文件 → 脚本 → 运行脚本文件 → memctl-report.jsx
memctl plan                        :: 输出按收益排序的清单
memctl plan --scan=工程.aep        :: 不打开 AE 的粗略体检
```

输出示例：

```
粒子BG_comp    权重 186.4  |  18 层 / 22 效果 / 重 9 / 引用 2
3D标志_comp    权重 141.2  |  12 层 / 9 效果 / 重 7 / 引用 1
光效叠加        权重  96.8  |   8 层 / 14 效果 / 重 6 / 引用 3
```

两条路精度不同，这点必须分清：

| 方式 | 精度 | 代价 |
|---|---|---|
| `--emit` + AE 脚本 | 逐合成的准确结构（AE 自己的对象模型读出来的） | 要打开 AE 跑一次 |
| `--scan=` | 只有特征命中次数，定位不到具体合成 | 秒出，不用开 AE |

`.aep` 是 gzip 压缩的 RIFX 二进制，不解析块结构就无法把效果归属到合成。所以 `--scan` 只报"检出多少处"，**不会假装能给出逐合成清单**。压缩输入与解压后的内容都限制在 512 MiB 以内；超限或 gzip 数据损坏会明确拒绝扫描，不把空结果当成"没有重效果"。

排序规则：**只有被其它合成引用的（`used >= 1`）才值得整体预渲染**——根合成预渲染等于把成片再压一遍。
权重 = 重效果权重之和 + 效果数 × 0.6 + 图层数 × 0.4，是相对排序值，不是内存预测。

### 特征串必须用 matchName

早期版本用 `glow`、`element`、`blur` 这类短词做二进制匹配，在真实工程上误报严重：

| 工程 | 短词匹配 | 改用 matchName 后 |
|---|---|---|
| `MIR_presets_CS4.aep` | Glow **126** 处、Element 3D 1 处 | Glow **29** 处、Element 3D **0** 处 |
| `Motion Mosh - Sample Project.aep` | Glow **76** 处、Element 3D 1 处 | 两项均 **0** 处 |

`element` 实际匹配到的是 `elements` 这类单词片段，`glow` 则把参数名和注释文本一起算进去了。
修正方式是改用 AE 内部存储的 matchName（`adbe glo2`、`adbe fractal noise`、`adbe gaussian blur 2`），
因为 AE 是把效果按 matchName 写进 RIFX 块的。**后续新增识别项时请沿用这条规则，不要再加短词。**

另外实测确认：`.aep` 并不总是 gzip 压缩（CS4 时代的工程就不是），所以扫描器两条路都要留着。

---

## 干预手段只有三类

1. **内存优先级**（`SetProcessInformation`）——告诉内存管理器"内存紧张时先淘汰它"。最持久的一层。
2. **工作集回收**（`EmptyWorkingSet`）——只回收 CPU 静止够久、且占用够大的进程。
3. **偏好设置限流**（改写 AE 的 prefs）——改前自动备份为 `.memctl.bak`，AE 运行中拒绝写入。

不做：杀进程、挂起进程、清空文件缓存、注入 AE、改注册表缓存开关。

---

## 崩溃与未响应防护

```bat
memctl guard          :: 只读体检，有致命项退出码 1
memctl guard --fix    :: 只改能安全回退的两项，改前备份
```

检查项与依据：

| 检查项 | 判据 | 依据 | 等级 | 能自动修 |
|---|---|---|---|---|
| 压缩磁盘缓存 | 版本 26.0 / 26.2，且偏好里 `Compressed = 01` | **Adobe 官方已知问题：这两个版本默认开启压缩磁盘缓存，与部分工程或硬件不兼容会意外崩溃** | 致命 | 能（AE 退出后执行） |
| 旧版 Intel OpenCL | `igdrcl64.dll` 版本为 20.19.15.4531 | **Adobe 官方已知问题：系统注册了这份旧组件时 AE 会在启动阶段崩溃** | 致命 | 不能（只能更新 / 重装显卡驱动） |
| 崩溃日志 | `logs` 目录：不存在 / 存在但为空 / 有文件 | AE 默认不写日志，要先在「帮助 → 启用日志记录」打开，所以"目录为空"本身就是一个可报告状态，不是错误 | 参考 / 警告 | 不能 |
| 媒体缓存 | `Cache` 总字节数 > 20 GB，或存在 0 字节的数据库 / 索引文件 | 0 字节缓存库是写坏了的典型痕迹，也是"导入即崩"最常见的来源；阈值取 20 GB 的理由写在做这个判断的常量注释里 | 警告 | 不能（关掉 AE 清空目录，AE 会重建） |
| 上次退出 | 常驻观测为每个 `AfterFX` 保留的原生进程句柄与退出码；冷启动只剩状态文件时没有退出码 | 0 判正常收尾，非 0 只判疑似异常（外部结束进程也会这样）；偏好时间戳可能是运行期间写入，只作线索 | 正常 / 参考 / 警告 | 不能 |
| 自动保存 | `[Auto Save]` 的开关键与间隔 | 间隔 > 20 分钟时，一次崩溃丢掉的工作量已经难以接受 | 警告 | 能 |
| GPU 硬件加速 | `Hardware Accelerated Viewers v2` 各档位 + 渲染器 GUID | 只作参考输出 | 参考 | 不提供：关掉会明显变慢，稳定与速度怎么换由用户权衡 |
| 页文件 | 注册表 `PagingFiles` / `TempPageFile`：自动管理 / 关闭 / 临时页文件 / 上限小于物理内存 25% 或小于 4 GB / 所在盘剩余空间不足以让它再长 / 落在机械盘 | 提交上限直接决定 OOM 何时发生；`ae-governor-plan.md` 要求的环境预检 | 警告 / 参考 | 不提供（`memctl apply --pagefile` 是单独命令） |
| TEMP/TMP 回退记录 | 是否分别保存了原值、原值是否存在、注册表类型 | 旧版记录可能缺 TMP 或值类型；靠猜恢复会改掉 `%变量%` 的展开语义 | 警告 | 新快照精确恢复；旧记录只补全迁移或提示人工核对 |
| 页文件回退记录 | 是否保存了自动管理开关、全部固定项及各自初始 / 最大值，`undo` 是否中断 | 旧版只有路径，无法据此还原；中途失败也必须留着快照继续提示 | 警告 | 新快照逐项恢复；旧快照拒绝自动撤销 |
| 磁盘缓存空间 | 偏好里的缓存目录所在盘剩余空间 < `MinDiskFreeGB`，或剩余 < 缓存上限 + 地板 | 缓存盘写满会让 AE 渲染中断 | 警告 | 不能 |
| AE 版本 | 偏好目录 / `AfterFX.exe` 文件版本；找不到时报「未找到 AE，跳过」 | 后续各项（字体阻断、插件）都以版本为前提 | 参考 | 不能 |
| AE 版本 · 字体阻断 | 25.x 上检测 `Get-ProcessMitigation -Name AfterFX.exe` 的字体阻断开关 | 25.x 的字体阻断已知会让 AE 启动即崩或闪退，需要按官方步骤关闭 | 警告 | 不能（只给命令） |
| 插件冲突 | 内置规则表（默认只有 `Element.aex` 一条，带 Adobe 官方出处）+ `Plug-ins` 目录下同名插件重复出现 | 重复安装 / 已知冲突插件是启动崩溃的常见来源；规则表可在 `memctl.json` 的 `PluginRules` 里增删 | 警告 / 参考 | 不能 |
| 显卡环境 | DXGI 枚举到的适配器与容量；Intel 核显 + NVIDIA 独显组合 | Adobe 官方已知问题：这种双显卡组合下合成面板可能不渲染 | 参考 | 不能 |

「压缩磁盘缓存导致崩溃」与「旧版 Intel OpenCL 导致启动崩溃」两条来自 Adobe 官方已知问题页：
<https://helpx.adobe.com/after-effects/kb/known-issues-after-effects.html>。
其余判据都是本机可观测事实（目录、文件、字节数、时间戳），没有一条是推测。

几个刻意的取舍：

- **键名不猜。** 压缩磁盘缓存的键在 26.0 中文版里不在主偏好，而在同目录的 `设置-indep-general.txt`；`MC Prefs` 又是另一份 XML，跟它无关。所以工具按"键名含 Compress"搜遍顶层 `*.txt` 与 MC Prefs，并把命中的原始节名 / 键名 / 值打印出来。搜不到就明确报告「未找到该配置项，请在 AE 内手动确认」，不假装它已经关闭。
- **写前一律备份并原子替换**，备份落在 `<原文件>.memctl.bak`；AE 运行中直接拒绝写入（显式 `--force` 除外）——它退出时会把偏好整份回写，改了也会被覆盖。多个 memctl 同时提交时用跨进程文件锁，锁内重读最新文件再重放各自改动，旧快照不会盖掉别人的写入。
- **单项读取失败只降级成"无法判定"**，不中断整份体检，也不会因此抛异常退出。

托盘（`memctl-tray`）另外常驻做两件事：

- **未响应**：用 `user32!IsHungAppWindow` 判断 AE 主窗口，连续 3 次采样（约 6 秒）都无响应才提示——单次卡顿多半只是一次重绘；同一次卡死只提示一次，恢复响应后可以再次触发。PID 或主窗口变化会重新计数，不会跨进程累计。
- **异常退出**：只按真实 `AfterFX` 进程集合判断，不会被剪映等其它编辑器冒充或掩盖。常驻观测会为每个已发现的 AfterFX PID 各保留一个原生进程句柄：退出码 0 记为正常退出；任一进程非 0 都会弹「AE 疑似异常退出」并异步打取证包，且不会被后续进程的正常退出覆盖；拿不到退出码时只记录「退出原因证据不足」，不再凭偏好时间戳误报或漏报。**只提示与取证，绝不结束或挂起 AE 进程。**
- **启动环境预检**：托盘启动后后台跑一次 `Guard.Run`，警告 / 致命项会列出具体标题。之后每 10 分钟后台复检；每个致命项按标题独立冷却 30 分钟，实测文本变化或另一项被修好都不会让还在的问题提前弹，普通警告不反复弹。
- **启动环境预检**：托盘启动后后台跑一次 `Guard.Run`，有警告 / 致命项时弹一次气泡并写进 `memctl.log`，不阻塞界面。

---

## 显存 / 提交双阈值监控

不只盯物理内存，而是四条轴各自算压力（`Protect.Read`）：

| 轴 | 警告线 | 危险线 | 说明 |
|---|---|---|---|
| 提交内存 | 82% | 90% | 提交上限 = 物理内存 + 页文件，决定 OOM 何时发生 |
| 物理内存 | 已用 90% | 可用 < 1 GB | 与预检的阻断线同源 |
| 显存 | 85% | 95% | **只算专用显存 ≥ 1 GB 的独立显卡**，核显 / 虚拟显卡不参与判定 |
| 缓存盘 | 剩余 < `MinDiskFreeGB`，或剩余 < 缓存上限 + 地板 | 剩余 < 2 GB | 对照 AE 偏好里的磁盘缓存目录与上限 |

数据来源与降级：

- **容量只来自 DXGI**（`CreateDXGIFactory1` + `IDXGIAdapter1::GetDesc1`）。WMI 的 `AdapterRAM` 是 uint32 封顶，8 GB 卡只会报 4 GB，不能用于容量判断。
- **用量来自 PDH 英文计数器**：`\GPU Adapter Memory(*)\Dedicated Usage`、`\Shared Usage`、`\GPU Process Memory(*)\Dedicated Usage`、`\Paging File(*)\% Usage`。适配器用量按 LUID 前缀（`luid_0xHIGH_0xLOW`）对齐到 DXGI 适配器，同一块卡的多个 `phys_N` 实例相加；进程实例名 `pid_<n>_luid_...` 用于汇总 AfterFX 的专用显存。
- 任意一层失败只降级、不抛异常，`Source` 如实写明「DXGI + 性能计数器 / 仅性能计数器 / 仅 DXGI / 不可用：<原因>」；读不到的轴在界面显示「无法判定（原因）」，**不会用 0 假装读到**。
- 32 位进程跳过 DXGI（结构体对齐与原生不一致），只用性能计数器。
- `status`、`watch`、桌面面板、托盘提示都展示显存条与「AE 显存」一行；`status` 另有「双阈值」段列出四轴读数。

---

## 环境预检

页文件、缓存盘、AE 版本、字体阻断、插件冲突、显卡环境这六项检查在 `EnvCheck.Run` 里只实现一次，四处生效：`memctl guard`、桌面面板体检、`memctl diag`、CI 冒烟。全部只读；找不到 AE 时如实输出「未找到 AE，跳过」，不报错、不卡住。预检项在 `Guard.Run` 里以**警告 / 参考**为主，不阻断渲染（渲染前预检的阻断项仍只看内存、提交、磁盘、AE 进程与偏好状态）。

---

## 黑匣子与异常退出取证

```bat
memctl blackbox                 :: 查看最近记录与取证包列表
memctl blackbox --tail=50       :: 看最后 50 条
memctl blackbox --pack          :: 立即按当前状态打一份取证包
memctl blackbox --open          :: 打开取证包目录
```

- **滚动状态行**：`watch` / `daemon` / 托盘运行时每 `IntervalSeconds`（默认 5 秒）写一行固定字段的 `S` 记录到 `<工具目录>\blackbox.log`：
  `S <UTC> phase= pid= procs= cpu= priv= ws= avail= phys= commit=used/limit pf= vram=used/total gpuAe= hung= lvl=`，拿不到的字段写 `-`。另有 `# session start` 与 `E` 事件行（阶段变化、取证包生成等）。
- **轮转**：单段上限 `MaxSegmentMB`（默认 1 MB，约 8000 行 ≈ 11 小时），超过后当前段改名为 `blackbox.prev.log`，始终只保留当前段 + 上一段。
- **取证包**：AE 异常退出（或 `blackbox --pack`）时异步生成 `<工具目录>\incidents\incident-YYYYMMDD-HHMMSS.zip`，内含 `manifest.txt`（触发原因、判定依据、条目说明）、`blackbox-tail.log`（最后 `TailEntries` 条，默认 60 条 ≈ 5 分钟，跨段取）、`environment.txt`（诊断报告快照）、`guard-state.json`、`memctl-log-tail.txt`，以及 `ae-log-tail.txt`（最后 64 KB，仅当 AE 日志存在且 `IncludeAeLog` 开启）。保留最近 `MaxIncidents` 个（默认 20）。
- **注意**：除 `ae-log-tail.txt` 外取证包只含路径与数值；`ae-log-tail.txt` 含 AE 日志内容，转发前请自行检查。`memctl blackbox --pack` 与异常退出时都会在 `memctl.log` 记一行。
- 黑匣子写入失败只写日志、不影响采样；`BlackBox.Enabled=false` 时完全不产生文件。
- 「暂停干预」只停止动作，不停止健康观测和黑匣子记录；取证包固定使用触发时捕获的 `guard-state`，不会混入 AE 快速重启后的新进程状态。

---

## 保护 / 建议模式

接近阈值时先给建议，而不是等 OOM 直接死（`Protect.Evaluate`）：

- 建议带**当次采样的真实数字**，例如「提交内存 91%（余 0.00 GB），AE 私有 9.8 GB，系统随时可能终止进程」，步骤按收益排序：先保存工程 → 并发渲染固定到 N 路（给出 `memctl ae --mfr=N`，需 AE 退出后执行）→ 清理所有内存 → 降低预览分辨率 → 关闭其它占内存的程序（列出实际进程名与占用）。
- 显存压力会提示把并发降到 N 路、预览降到 1/2 或 1/4、关闭其它占显存的程序（列出前 3 名）；缓存盘压力会提示调低磁盘缓存上限并用 `memctl cache` 查看。
- **AE 没在跑时没有保护对象**：除「提交内存 · 危险」作为整机风险仍提示外，其余轴不出建议。
- **边沿触发 + 冷却 + 回差**（`ProtectTracker`）：首次越线立即产出；同级每 `RepeatMinutes`（默认 10 分钟）最多重复一次；回落到「警告线 − `HysteresisPct`（默认 5）」以下才复位，避免在阈值附近反复弹气泡。
- 建议只出现在 `status`、`watch`、托盘气泡 / tooltip 与桌面面板里，**不写偏好、不下发任何动作、不结束进程**。

---

## 命令

```
memctl status                    现状 + 阶段 + 判定 + 建议
memctl watch [--verbose]         常驻盯守（有界面）
memctl daemon                    常驻盯守（无界面，供自启）
memctl trim [--with-editor]      立刻回收一轮
memctl preflight                 渲染前预检，阻断时退出码 1
memctl guard [--fix]             AE 崩溃风险体检 + 环境预检；--fix 只修可安全回退的项
memctl blackbox [--tail=N] [--pack] [--open]  黑匣子日志与异常退出取证包
memctl budget [--w= --h= --depth= --fps= --layers=]
memctl plan [--emit | --scan=工程.aep]  预渲染清单
memctl ae [--mfr=N] [--reserve=N]  AE 体检与限流
memctl intent smooth|render      切换意图
memctl cache [--clean --yes]     查看 / 清理缓存
memctl apply --temp|--pagefile|--priority|--autostart|--all
memctl undo  --temp|--pagefile|--priority|--autostart|--all
memctl selftest                  内置自检（156 项）
memctl version                   版本与运行时信息
```

托盘另有一个启动参数：

```bat
memctl-tray --panel              驻留托盘并直接打开桌面面板
```

`apply` 与 `undo` 一一对应。TEMP/TMP 在修改前分别保存原值、是否存在及注册表类型；页文件先保存自动管理开关和全部固定项，快照取不全就拒绝修改。撤销按快照逐项恢复，不再把 TMP 当成 TEMP，也不再一律删光页文件后切回自动管理。系统调整与普通配置保存共用一把跨进程锁，托盘这类长期持有配置的调用方会先合并磁盘上的最新回退状态，不会覆盖 CLI 刚写入的快照。旧版不完整的记录会在环境预检里点出来：旧 REG 类型未知时拒绝自动 undo，TEMP/TMP 只有当前值与旧记录完全一致时才补全迁移，旧页文件记录一律人工核对，不猜默认值。

---

## 两个意图，没有一堆开关

```bat
memctl intent smooth    :: 我要流畅地剪（默认）
memctl intent render    :: 我要尽快渲完
```

意图只影响两件事：渲染阶段给 AE 的 CPU 优先级档位、后台回收的激进程度。
其余阈值在 `memctl.json` 里。

---

## 目录结构

```
src/
  Memctl.Core/                库：无控制台依赖，可被 CLI / 托盘 / 未来的 GUI 复用
    Config.cs                 配置模型（对外只暴露意图）
    Native.cs                 Win32 调用
    ProcessRunner.cs          外部命令双管道读取、超时与子进程树终止
    AtomicFiles.cs            配置 / 偏好 / 状态文件原子替换
    SafeFileEnumerator.cs     不穿越目录联接的安全递归枚举
    AePaths.cs                安装与偏好路径探测（注册表 + 运行进程 + 配置根目录）
    AEPrefs.cs                AE 偏好读写（多语言文件名 + 备份 + 编码保持）
    Probes.cs                 采样：内存、进程、AE 信号（含主编辑器识别）
    Dxgi.cs                   显卡容量枚举（DXGI）
    Gpu.cs                    显存 / 页文件探针（PDH 用量 + LUID 对齐，单例）
    Protect.cs                保护 / 建议模式：四轴读数、建议生成、边沿触发跟踪
    EnvCheck.cs               环境预检：页文件、缓存盘、AE 版本、字体阻断、插件、显卡
    BlackBox.cs               黑匣子滚动日志与取证包打包
    AeHealth.cs               AE 未响应 / 异常退出判定（托盘与 watch 共用）
    Phase.cs                  阶段状态机（纯函数）
    Policy.cs                 阶段 × 意图 策略表
    Action.cs                 执行器与动作记录
    Preflight.cs              渲染前预检
    Guard.cs                  崩溃风险体检、自动修复、上次退出状态
    Plan.cs                   预渲染清单（JSX 生成 + aep 特征扫描）
    Budget.cs                 内存预算评估
    Diag.cs                   诊断报告导出（纯文本，可转发）
    UiModel.cs                面板数据拼装（纯数据，无网络、无控件）
    Governor.cs               调度主循环
    Log.cs                    日志

  Memctl.Cli/                 memctl.exe
    Program.cs                CLI 与系统级操作
    Report.cs                 终端界面
    SelfTest.cs               内置自检
    SelfTest_*.cs             分项自检：显存 / 环境预检 / 黑匣子 / 保护模式

  Memctl.Tray/                memctl-tray.exe
    TrayProgram.cs            通知区常驻，后台线程调度 + UI 线程刷新
    PanelForm.cs              原生桌面面板（自绘卡片 / 进度条 / 等级标签）
    app.manifest              PerMonitorV2 DPI 声明，避免高分屏中文折行
```

设计约束（改代码时请守住）：

- **采集与执行分离**：策略层不直接碰 `Process`，方便测试。
- **动作幂等 + 可撤销**：重复下发不等于重复伤害。
- **无理由不执行**：每个 `ActionRecord` 必须带 `Reason` 并写入日志。
- **权限最小化**：没提权就降级，不把异常抛给用户。
- **托盘不阻塞**：采样与决策永远不在 UI 线程。

### 构建

```bat
dotnet build src\Memctl.Core\Memctl.Core.csproj -c Release
dotnet publish src\Memctl.Cli\Memctl.Cli.csproj -c Release -o dist
dotnet publish src\Memctl.Tray\Memctl.Tray.csproj -c Release -o dist
```

需要 .NET 10 SDK。目标机器需要 .NET 10 运行时；想免运行时就把发布加上 `-r win-x64 --self-contained true`。

发免安装包给别人时，把 `portable\` 下的四个快捷脚本和使用说明一起放进 dist，
ZIP 后解压即用（CI 在打 `v*` 标签时会自动做这一步并上传 Release）。
工作根目录缺省 `E:\var`，不存在或不可写时自动回退到 `%LOCALAPPDATA%\memctl`，
可用环境变量 `MEMCTL_ROOT` 或配置文件 `Root` 固定。

---

## 配置

首次运行在工具目录生成 `memctl.json`。常用项：

| 键 | 默认 | 说明 |
|---|---|---|
| `Intent` | `Smooth` | 意图 |
| `MinTrimMB` | `180` | 小于该值的进程不收 |
| `IdleSeconds` | `20` | CPU 静止多久算空闲 |
| `CooldownSeconds` | `25` | 两次回收的间隔，防抖动 |
| `Phase.LaunchWindowSeconds` | `20` | 启动窗口 |
| `Phase.RenderCpuPercent` | `55` | 判为渲染的 CPU 占比 |
| `MinCommitHeadroomGB` | `2.0` | 预检的提交余量警戒线 |
| `MinDiskFreeGB` | `5.0` | 预检的磁盘警戒线 |
| `MaxConcurrentFrames` | `6` | 限流目标路数 |
| `ReserveFloorGB` | `4.0` | 预算评估给系统留的地板 |
| `ProtectCfg.CommitWarnPct` / `CommitCriticalPct` | `82` / `90` | 提交内存双阈值 |
| `ProtectCfg.VramWarnPct` / `VramCriticalPct` | `85` / `95` | 显存双阈值（仅独立显卡） |
| `ProtectCfg.PhysWarnPct` / `PhysCriticalAvailGB` | `90` / `1.0` | 物理内存双阈值 |
| `ProtectCfg.MinVramGB` | `1` | 低于此专用显存的适配器不参与压力判定 |
| `ProtectCfg.HysteresisPct` / `RepeatMinutes` | `5` / `10` | 回差与同级重复提醒间隔 |
| `BlackBox.Enabled` | `true` | 是否写黑匣子 |
| `BlackBox.IntervalSeconds` | `5` | 状态行间隔（作者要求 5~10 秒） |
| `BlackBox.MaxSegmentMB` | `1` | 单段上限，超出轮转到 `blackbox.prev.log` |
| `BlackBox.TailEntries` / `MaxIncidents` | `60` / `20` | 取证包带多少条记录 / 保留多少个包 |
| `BlackBox.IncludeAeLog` | `true` | 取证包是否附带 AE 日志尾部（含日志内容） |
| `PluginRules` | 仅 `Element.aex` 一条 | 插件冲突规则表，每条含 `File` / `Note` / `Source`；可在 `memctl.json` 里增删 |

---

## 已知边界

- 只支持 Windows。核心机制依赖 `SetProcessInformation(ProcessMemoryPriority)`，没有跨平台等价物。
- AE 运行中会整份回写偏好文件，`ae --mfr` 必须 AE 退出后执行。
- 渲染**开始之后**内存爆掉，本工具救不回来，只能在开始前拦。
- 阶段判定依赖 CPU 与提交斜率，几秒级别的短任务可能来不及收敛，会停在上一阶段。
- 插件内部缓冲、AE 的 RAM cache 上限都不可从外部观测，因此不做任何"预测具体数字"的承诺。
- 同一台机器同时开 AE 和剪映时，按私有提交最大的一组认定主编辑器；两者都很大时判据仍可能混淆。
- 二进制扫描只认已知的 matchName。冷门插件（或尚未收录的新版本）不会出现在结果里，宁可漏报也不放大误报。
- 偏好键名随版本与语言变化：压缩磁盘缓存、自动保存在 26.0 中文版里都落在 `-indep-general.txt`，不在主偏好。工具按关键字搜全部偏好文件；仍然找不到时会如实报告「未找到该配置项」，而不是猜一个键名去改。
- 缓存清理不跟随目录联接 / 符号链接，避免越出缓存根目录；只读日志与插件扫描可以显式跟随用户指定的根联接，但不会继续穿越其子目录联接。
- 「上次异常退出」需要有人在 AE 运行期间持有它的进程句柄：退出码只有进程还活着时才能打开句柄读到。没有常驻观测时显示「证据不足」，不会替你判成崩溃，偏好回写时间只列作线索，可对照 Windows 事件查看器。
- 托盘程序的界面刷新是 1 秒一次；采样在后台线程，界面卡顿不会影响决策。
- 显存容量只能来自 DXGI：在没有 DXGI 适配器的环境（远程桌面 / 虚拟机 / 纯软件渲染）里会退化为「仅性能计数器」，此时只能拿到用量、读不到容量，显存轴显示「无法判定（原因）」，不参与阈值判定。WMI `AdapterRAM` 是 uint32 封顶，不用它。
- 显存阈值默认 85% / 95% 是经验值，不是 Adobe 或 NVIDIA 的官方数字；不同工程与驱动的行为可能不同，以 `memctl.json` 里可调为准。
- 黑匣子只记录本工具能观测到的数值（阶段、进程、内存、提交、页文件、显存、未响应判定），拿不到的字段写 `-`；它不能替代 AE 自己的日志，因此取证包默认附带 AE 日志尾部——该文件含 AE 日志内容，转发前请自行检查。
- 非零退出码只表示「疑似异常退出」，外部结束进程也会产生非零码，工具不会把它当成已确认的崩溃根因；页文件恢复依赖 CIM，无法事务化，中途失败会保留快照与未完成标记，环境预检会持续提示，可安全重试。
- 环境预检的页文件 / 插件 / 显卡规则只覆盖已知来源（Adobe 官方已知问题页）；规则表之外的插件冲突不会报。

---

## 自检

```bat
memctl selftest
```

不依赖 xunit / NUnit，clone 下来直接能验证阶段判定与策略表不变量，以及显存 LUID 映射与主适配器选择、环境预检各项边界、黑匣子行往返 / 跨段 / 轮转、保护模式阈值与边沿触发、并行偏好提交、AEP 解压上限、多 PID 退出证据、配置合并与系统设置恢复计划、致命提醒冷却，共 156 项。

---

## 联系

问题反馈、崩溃样本与建议：[3775864508@qq.com](mailto:3775864508@qq.com)。

提崩溃问题时，附上 `memctl diag` 的输出和 `incidents` 里的取证包最有用；
取证包含 AE 日志尾部，转发前请先自行检查一遍。

---

## 许可证

MIT。可商用、可修改、可闭源再发布，保留版权声明即可。

