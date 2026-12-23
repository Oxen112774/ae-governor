# portable/ —— 免安装分发的附加文件

这个目录里的文件不参与编译，是给「把免安装 zip 发给不懂技术的人」用的：

| 文件 | 作用 |
|---|---|
| `1-打开自动管家.cmd` | 启动托盘（memctl-tray.exe），双击即用 |
| `2-开渲前体检.cmd` | 跑 `memctl preflight`，结果留窗 |
| `3-崩溃体检修复.cmd` | 跑 `memctl guard`，询问后 `--fix` |
| `4-查看当前状态.cmd` | 跑 `memctl status` |
| `使用说明-给朋友.txt` | 面向零基础用户的说明 |

每个 cmd 都会把 `MEMCTL_ROOT` 指到脚本所在目录的 `var\`，
所以整个 zip 解压到哪，配置和日志就跟到哪。

CI 在 `v*` 标签触发时会把它们连同 exe 一起打进 Release 的 zip。
