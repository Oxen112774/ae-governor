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

行为：每秒刷新一次，采样与体检都在后台线程（体检 30 秒一次，要扫媒体缓存目录）；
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

`.aep` 是 gzip 压缩的 RIFX 二进制，不解析块结构就无法把效果归属到合成。所以 `--scan` 只报"检出多少处"，**不会假装能给出逐合成清单**。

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
| 上次退出 | 状态文件记录的最后 PID / 阶段 / 私有提交，加上主偏好是否在其后被回写 | AE 正常退出会把整份偏好回写，这是从进程外部唯一可靠的收尾痕迹 | 参考 / 警告 | 不能 |
| 自动保存 | `[Auto Save]` 的开关键与间隔 | 间隔 > 20 分钟时，一次崩溃丢掉的工作量已经难以接受 | 警告 | 能 |
| GPU 硬件加速 | `Hardware Accelerated Viewers v2` 各档位 + 渲染器 GUID | 只作参考输出 | 参考 | 不提供：关掉会明显变慢，稳定与速度怎么换由用户权衡 |

「压缩磁盘缓存导致崩溃」与「旧版 Intel OpenCL 导致启动崩溃」两条来自 Adobe 官方已知问题页：
<https://helpx.adobe.com/after-effects/kb/known-issues-after-effects.html>。
其余判据都是本机可观测事实（目录、文件、字节数、时间戳），没有一条是推测。

几个刻意的取舍：

- **键名不猜。** 压缩磁盘缓存的键在 26.0 中文版里不在主偏好，而在同目录的 `设置-indep-general.txt`；`MC Prefs` 又是另一份 XML，跟它无关。所以工具按"键名含 Compress"搜遍顶层 `*.txt` 与 MC Prefs，并把命中的原始节名 / 键名 / 值打印出来。搜不到就明确报告「未找到该配置项，请在 AE 内手动确认」，不假装它已经关闭。
- **写前一律备份**，备份落在 `<原文件>.memctl.bak`；AE 运行中直接拒绝写入——它退出时会把偏好整份回写，改了也会被覆盖。
- **单项读取失败只降级成"无法判定"**，不中断整份体检，也不会因此抛异常退出。

托盘（`memctl-tray`）另外常驻做两件事：

- **未响应**：用 `user32!IsHungAppWindow` 判断 AE 主窗口，连续 3 次采样（约 6 秒）都无响应才提示——单次卡顿多半只是一次重绘；同一次卡死只提示一次，恢复响应后可以再次触发。
- **异常退出**：AE 进程从有到无、且主偏好没有在其后被回写过时弹「AE 异常退出，崩溃前的状态已记录」，附带崩溃前记录的阶段与私有提交。

---

## 命令

```
memctl status                    现状 + 阶段 + 判定 + 建议
memctl watch [--verbose]         常驻盯守（有界面）
memctl daemon                    常驻盯守（无界面，供自启）
memctl trim [--with-editor]      立刻回收一轮
memctl preflight                 渲染前预检，阻断时退出码 1
memctl guard [--fix]             AE 崩溃风险体检；--fix 只修可安全回退的项
memctl budget [--w= --h= --depth= --fps= --layers=]
memctl plan [--emit | --scan=工程.aep]  预渲染清单
memctl ae [--mfr=N] [--reserve=N]  AE 体检与限流
memctl intent smooth|render      切换意图
memctl cache [--clean --yes]     查看 / 清理缓存
memctl apply --temp|--pagefile|--priority|--autostart|--all
memctl undo  --temp|--pagefile|--priority|--autostart|--all
memctl selftest                  内置自检（67 项）
```

托盘另有一个启动参数：

```bat
memctl-tray --panel              驻留托盘并直接打开桌面面板
```

`apply` 与 `undo` 一一对应，所有系统级改动都可回退。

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
    AePaths.cs                安装与偏好路径探测（注册表 + 运行进程 + 配置根目录）
    AEPrefs.cs                AE 偏好读写（多语言文件名 + 备份 + 编码保持）
    Probes.cs                 采样：内存、进程、AE 信号（含主编辑器识别）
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
- 「上次异常退出」靠主偏好回写时间推断：如果 AE 退出时没有回写偏好（例如启动后没改过任何设置就退出），可能被误判成异常退出。
- 托盘程序的界面刷新是 1 秒一次；采样在后台线程，界面卡顿不会影响决策。

---

## 自检

```bat
memctl selftest
```

不依赖 xunit / NUnit，clone 下来直接能验证阶段判定与策略表不变量。

---

## 许可证

MIT。可商用、可修改、可闭源再发布，保留版权声明即可。

