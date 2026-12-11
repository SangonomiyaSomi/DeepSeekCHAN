# O&O Defrag 30.5 / 32.1 逆向分析

分析对象：pro\OO Defrag\30（30.5 Build 1213，.NET 8）与 pro\OO Defrag\32（32.1 Build 26138，.NET 10）。
方法：ILSpy 反编译托管程序集、提取 .resources、PE/原生字符串、报告模板。结论分为“观察”和“推断”；闭源原生引擎无法给出逐指令算法。

## 1. 两版架构

| 方面 | 30.5 | 32.1 |
|---|---|---|
| 托管组织 | UI/逻辑/配置集中在 OOSoftware.Defrag.Shared.dll；协议客户端 ood-dotnet-client.v23_0.dll | 拆分为 Client / Lib / Defrag / ReportReader / Tools / Shared.Lib.Defrag.Core；UI MUI 更大 |
| 通信 | oodjobs 协议 v23_0；oodjobd/oodjobdr 原生服务 | 同一套 JOB_* 协议（字段/枚举与 30 基本一致）；服务文件更小 |
| CLI | oodcmd.exe | OODCMD.dll + OODCMD.exe |
| 报告 | DefragReportReader.dll | OOSoftware.Defrag.ReportReader.dll |
| 运行时 | .NET 8.0 | .NET 10.0 |

关键观察：Job 协议仍是 v6（JobVolumeOptions.Version=6），JOB_ZONE_*、JOB_OPERATION、DefragStatus 在两版中取值完全一致；30→32 主要是工程重构、UI/报告/CLI 重组和原生服务精简，不是整理模式/协议重写。

## 2. 整理模式分类

从 DefragStatus / DefragAction / JOB_OPERATION 与资源键可还原以下模式：

| 模式 | 资源键 | 含义 |
|---|---|---|
| 分析 | ANALYSIS | 只读扫描簇/文件，生成碎片报告，不移动数据 |
| OPTIMIZE | DefragMethod_OPTIMIZE | 按卷类型优化，移动碎片文件（不强调全盘排序） |
| OPTIMIZE/Quick | DefragMethod_OPTIMIZE_Quick | 快速优化，只处理碎片 |
| OPTIMIZE/Complete | DefragMethod_OPTIMIZE_Complete | 完整优化 |
| SPACE | DefragMethod_SPACE | 碎片整理并把空闲空间合并成大块 |
| COMPLETE/Name | DefragMethod_COMPLETE_Name | 全盘整理并按文件名排序 |
| COMPLETE/Modified | DefragMethod_COMPLETE_Modified | 全盘整理并按修改时间排序 |
| COMPLETE/Access | DefragMethod_COMPLETE_Access | 全盘整理并按最后访问时间排序 |
| STEALTH | DefragMethod_STEALTH | 按使用频率/年龄重排文件区域，减少磁头寻道 |
| SOLID/Quick | DefragMethod_SOLID_Quick | 快速“实体化”，把文件压成连续块 |
| SOLID/Complete | DefragMethod_SOLID_Complete | 两阶段：SOLID Complete 1/2 + 2/2 |
| SSD TRIM | TOOLS_SSD_TRIM | 对 SSD 发送 TRIM |
| 擦除可用空间 | TOOLS_WIPE_FREE_SPACE | 覆写空闲簇，防恢复 |
| 精简置备优化 | TOOLS_THIN_PROVISIONING_OPTIMIZATION | 通知存储回收未用块 |
| 磁盘清理 | TOOLS_DISK_CLEANER | 清理后整理 |

资源字符串进一步确认：SOLID Complete 分成 `SolidComplete1of2` / `SolidComplete2of2`；自动整理为“每天快速一次、每周彻底一次”。

## 3. 三个整理区域（Zones）

JobVolumeOptions 默认值（30/32 相同）：
- PROGRAM_FILES → SORT_BY_NAME（程序文件按名称布局）
- USER_DATA → SORT_BY_LAST_ACCESS（用户数据按最后访问时间布局）
- RARELY_USED → FREE_SPACE（少用文件区域，优先合并空闲空间）

`EnableDefragmentationZones` 默认 false；启用后每个区域可选 FREE_SPACE / SORT_BY_NAME / SORT_BY_MODIFICATION / SORT_BY_LAST_ACCESS，并可设置大文件阈值（100MB、200MB、300MB、500MB、1GB、2GB、3GB、5GB）。

## 4. 调度与运行选项

- 自动优化默认：快速每天、彻底每周；可选 6h/12h/1d/2d/3d/5d/1w/2w。
- Job 可设一次、按间隔、屏保、开机事件；可限定电源/电池行为、时间段、重启/关机。
- 支持启动时整理被锁文件（BootFiles / boot-time reconcile）、排除/仅包含文件、排除大文件、排除影子副本、跳过 SSD。
- 会话选项：整理后擦除空闲空间、精简置备优化、关机/重启。

## 5. 算法观察

- 托管层只负责 JOB_* 协议、卷/区域/模式/调度和结果展示；真正的簇扫描与移动在原生 oodjobd/oodjobdr/oodag 中。
- 原生层通过 NTFS 簇位图与文件簇映射工作（ClusterSnapshot/ClusterFileList/MSG_BLOCK_INFO/ClusterView），支持在线与启动时（离线）整理；不是按文件整体复制的简单整理。
- SOLID Complete 是两阶段：先按使用/布局阶段（SOLID Phase1/STEALTH）整理，再执行空间整理（SOLID Phase2/SPACE）。
- 报告的统计字段包括 total clusters、free clusters、sectors-per-cluster、bytes-per-sector、移动文件数/字节、碎片文件数、碎片度、Before/After ClusterView。

## 6. 30.5 → 32.1 的实际差异

1. UI/业务程序集拆分（Client/ Lib/ Defrag.Core/ReportReader/Tools），便于共享与独立更新。
2. 32 的 `OOSoftware.Defrag.Client` 重新封装 oodjobs 协议；30 的 `ood-dotnet-client.v23_0.dll` 仍是同一协议。
3. 32 原生 `oodjobd.dll` 5.4MB→2.9MB、`oodjobdr.dll` 2.0MB→1.15MB；`OODefragMUI.dll` 1.5MB→2.1MB。体积变化是代码重组/资源迁移，不能推出整理算法删除。
4. 32 新增 `OOSoftware.Defrag.ReportReader`、`Tools`，CLI 改为 OODCMD.dll；30 用 oodcmd.exe/DefragReportReader.dll。
5. 模式集合、区域默认值、调度选项和 Job 版本号在 30/32 中一致；差异主要是实现载体和 UI 架构。

## 7. 对 DeepSeekCHAN 的实现建议

- UI 复刻 OO 的模式分类（分析、OPTIMIZE、SPACE、COMPLETE 三排序、STEALTH、SOLID 两阶段、工具），但底层不要嵌入 OO 闭源二进制。
- 使用 Windows 自带 `defrag.exe` 作为执行引擎：`/A` 分析、`/O` 介质优化、`/D` 完全整理、`/X` 空闲空间整理、`/K` 实体化（slab consolidation）、`/L` TRIM；Windows 不提供按名称/修改时间/访问时间排序，UI 必须明确标注为“布局排序不可用”，不能假装等价。
- 若要与 OO 完全一致，需要自行实现 NTFS 簇位图解析、文件簇映射、FSCTL_MOVE_FILE 移动、启动时整理和回滚；风险和工程量都远高于普通清理模块。

## 来源

- pro\OO Defrag\30\ood-dotnet-client.v23_0.dll
- pro\OO Defrag\32\OOSoftware.Defrag.Client.dll
- pro\OO Defrag\30\OOSoftware.Defrag.Shared.dll / 32\OOSoftware.Defrag.Lib.dll
- analysis\tmp\ood30、analysis\tmp\ood32、analysis\tmp\ood-res
## 8. DeepSeekCHAN 模块落地记录（2026-12-10）

`Services\Defrag\` 与 `Views\DefragPage` 已按上面的模式分类落地，执行层统一交给 Windows `defrag.exe`：

| UI 方法 | defrag.exe 参数 | 排序语义 |
|---|---|---|
| OPTIMIZE（优化） | `/O` | 由引擎按卷类型决定 |
| OPTIMIZE / Quick | `/O` | 只处理碎片文件 |
| OPTIMIZE / Complete | `/D` | 更彻底 |
| SPACE（整理空闲空间） | `/X` | 合并空闲空间 |
| COMPLETE / Name、Modified、Access | `/D` | Windows 不支持排序，UI 标注“布局排序不可用” |
| STEALTH（使用频率布局） | `/O` | 同上，不假装等价 |
| SOLID / Quick、Complete | `/K` | 实体化 |

簇图不是装饰：`Services\Defrag\NtfsClusterMap.cs` 只读解析 NTFS 卷（引导扇区、`$MFT` 记录、`FSCTL_GET_VOLUME_BITMAP`），把簇按 8 类语义（已分配/碎片/页面文件/空闲/压缩/META-Data/文件夹/MFT）着色到 180×110 网格；分析仍以 WMI `Win32_Volume.DefragAnalysis` 的数字为准（文件数、碎片文件数、碎片率），簇图负责空间分布。

已验证（管理员）：C: 1,211,882 文件、40,918 碎片文件、3.38%；簇图解析 2,193,152 条记录、1,707,095 文件、350,835 目录、40,029 个碎片文件、12,961,078 个碎片簇（占已用 18.0%）。D: 未分析时簇图与日志保持空态。

已知限制：不做启动时（离线）整理、不做 TRIM/擦除空闲空间/精简置备工具、不解析命名数据流（$UsnJrnl:$J、$Secure:$SDS 等约 6.4M 簇记入“已分配”残余）；COMPLETE 的三类排序只是 UI 语义，参数与完整整理相同。


## 9. 自研 NTFS 搬簇引擎（2026-12-11）

`defrag.exe` 只能“尽力整理”，无法按名称/修改时间/访问时间排序，也不提供实时簇图。按用户要求改为自研引擎，`Services\Defrag\Engine\` 三个文件承担全部执行：

| 文件 | 职责 |
|---|---|
| `NtfsVolumeAccess.cs` | 卷句柄（GENERIC_READ\|WRITE，共享全开）、引导扇区表项、`FSCTL_GET_VOLUME_BITMAP`（0x9006F，8 字节 STARTING_LCN 输入，位图数据在返回缓冲偏移 16）、`FSCTL_GET_RETRIEVAL_POINTERS`（0x90073，输入 8 字节 STARTING_VCN，输出 ExtentCount@0 + StartingVcn@8 + 每项 {NextVcn,Lcn}@16 起）、`FSCTL_MOVE_FILE`（0x90074，32 字节 MOVE_FILE_DATA） |
| `NtfsCatalog.cs` | 只读解析 `$MFT`：记录 0 的非驻留 `$DATA` 运行表 → 按物理偏移批次读 256 KB 记录，应用 fixup，取 `$STANDARD_INFORMATION` 时间戳、`$FILE_NAME` 名与父记录、非驻留 `$DATA` 运行表；跳过扩展记录、属性列表、常驻/稀疏/压缩/加密数据以及 `pagefile.sys` / `hiberfil.sys` / `swapfile.sys` / `dumpstack`（记录号 <16 一律跳过）；目录单独入表，缺失时退回文件名 |
| `DefragEngine.cs` | 规划 + 执行：空闲空间索引（按地址排序的段表，Take 时只在索引里摘除、MOVE_FILE 成功后才标记占用）、搬移、进度、暂停门（`DefragPauseGate`）、失败跳过与日志；`NtfsDefragRunner` 是 public 门面，负责开卷并回填整理前后统计 |

七种方法（对应手册第 35 页语义）：

| 方法 | 规划规则 |
|---|---|
| SOLID / Quick | 只处理段数 >1 且 ≤65536 簇的文件，按段数降序、体积升序，整文件搬到最近能装下的空洞 |
| SOLID / Complete | 同上，再加一次空闲空间合并（等价 /K 后 /X） |
| STEALTH | 同 SOLID，但按 4 MB/s 限速（单文件最多停 2 秒），模拟低负载 |
| SPACE | 按首簇升序扫描，游标跳过已分配簇，把文件搬到低地址连续空闲区，合并空闲空间 |
| COMPLETE / Name | 按目录路径 + 文件名（OrdinalIgnoreCase）排序后紧凑排列 |
| COMPLETE / Modified | 按修改时间降序（最新在前）紧凑排列 |
| COMPLETE / Access | 按访问时间降序紧凑排列 |

“紧凑排列”= 从卷首开始维护一个“下一个空闲簇”游标，逐个文件找满足连续长度的位置并搬移，搬完释放原区间并把相邻空闲段合并。

### VHD 端到端实测（%LOCALAPPDATA%\Temp\chanvhd\engine.vhd，3 GB 动态盘，786,159 簇）

- 造碎片：40×5 MB 写满后删奇数留 20 个空洞 → 20×12 MB（装不下必然分段）→ 8×6 MB，另加 `R:\Docs` 六个 txt。
- SOLID / Quick：合并 7 个文件、搬 8,960 簇、跳过 1、失败 0，碎片文件 8→1，最大空闲 4352→5379 簇，0.5 秒。
- SOLID / Complete：合并 11、搬 108,032 簇，碎片文件 6→0，最大空闲 523,951 簇，2.6 秒。
- SPACE：最大空闲 84,307→523,951 簇、空闲段 10→4（不合并单个文件内部碎片），7.2 秒。
- STEALTH：碎片文件 11→0，搬 14,080 簇用时 14.8 秒 ≈ 3.7 MB/s，符合 4 MB/s 限速。
- COMPLETE / Name：碎片 15→0，搬 99,328 簇；文件首簇地址为 1418、2698、3978…（步长 1280 = 5 MB），证明按名称顺序排布。
- COMPLETE / Modified、COMPLETE / Access：碎片均归零，搬 99,328 簇。

### 两个必须记住的坑

1. `FSCTL_GET_VOLUME_BITMAP` / `FSCTL_GET_RETRIEVAL_POINTERS` 都必须传 8 字节输入缓冲，传 `IntPtr.Zero` 会得到错误码 87；检索指针的 ExtentCount 在偏移 0、StartingVcn 在 8、数组从 16 开始（曾按 8 解析，导致把 $MFT 的 11 段运行表当成每个文件的映射，搬移冲突偏移恒为 4352）。
2. 空闲索引不能在 `Take` 时就写位图，否则 `MoveFile` 的目标校验会把自己刚预定的区间判成“目标被占用”，表现为所有文件被跳过。

### UI 接入

- `DefragService.RunAsync` 直接调用 `NtfsDefragRunner`；`DefragMethodInfo` 只剩 `Method/LabelKey/HintKey`，`defrag.exe` 与 `/K /X /D` 参数已全部退场，提示文案改为描述自研引擎的行为。
- 引擎在后台线程写日志，页面必须用 `DispatcherQueue.TryEnqueue` 回 UI 线程（否则 `0x8001010E` 跨线程访问）。
- 实时簇图：引擎维护位图，`SnapshotMap()` 克隆后交给 `NtfsClusterMapBuilder.BuildLiveBitmap` 只按位图画“已分配/空闲/混合”三类（不解析 `$MFT`，几十毫秒），页面每 1.5 秒重绘；整理结束后再用完整解析重建带八类语义的簇图。
- VHD 实测：SOLID / Quick、STEALTH、COMPLETE / Name、COMPLETE / Access 均能“分析 → 开始 → 整理完成 → 碎片簇归零”；结束后页面用 WMI 重算行数据（约 60 文件 / 0 碎片 / 0.00%）。

### 收尾修正（COMPLETE 复盘）

- 统计口径：引擎结果新增 `TotalFiles`（$MFT 目录里参与整理的文件数），页面行的“碎片率”改为“整理后碎片文件 ÷ 总文件”，旧算法用“后 ÷ 前”，当前后相等时会显示 100.00%。
- 跳过口径：`Compact` 里“文件已在游标之前且本身连续”不再计入“跳过”（它本来就不需要搬），只有打开失败、目标被占用、搬移失败才算跳过；此前在已压实的卷上会出现“跳过 51、搬移 0”而用户以为失败。
- COMPLETE / Access 实测（造碎片后 45 个文件、6 个碎片）：搬移 83,968 簇、合并 6、跳过 0、失败 0，碎片簇 16,640 → 0。
- 排序方法提示不再追加“当前 Windows 引擎不支持排序”的旧说明（`L.Defrag.OrderingUnsupported` 键已删除）。

### 已知限制

- 不做启动时整理、TRIM / 擦除空闲空间、精简置备（手册里的独立工具项）。
- 有属性列表（attribute list）的巨型文件、加密文件、分页文件不参与搬移；压缩文件当前也跳过。
- 名称为空（父目录不可解析）的文件在 COMPLETE 排序里退化为按记录号排列。
- 实时图只区分“已分配/空闲”，语义分类要等整理结束后的完整解析。
- 仍以管理员身份运行；非管理员只能分析不能整理。
## 10. O&O Defrag 30 接入（v30 许可 + ConPTY 桥）

### 10.1 为什么是 v30 而不是 v32
- v32 的 `OODCMD.exe` 只是 .NET 10 apphost，需要随附 `OODCMD.dll`、`OODCMD.deps.json`、10 个 `OO Software` 程序集、log4net、System.Management 10.0.0.12、ServiceModel 8.1.2、ObjectPool 8.0.10 与 WinRT 投影；本机只装了 System.Management 9.0.0.9，`license/list` 直接 exit 2。
- v30 是静态 MFC 的 PE32+ 控制台程序（2,712,880 字节，30.5.1213，requireAdministrator），只需同目录的 `oodcmdrs.dll`（42,288 字节，运行时 LoadLibrary）；缺它才报 `Resource DLL "oodcmdrs.dll" could not be loaded, error=2`。

### 10.2 关键坑：v30 CLI 只往控制台写
stdout/stderr 被重定向时 `OODCMD` 静默 exit 1 且无任何输出。要拿输出必须给它真实控制台——本项目用 ConPTY（`CreatePseudoConsole` + `PROC_THREAD_ATTRIBUTE_PSEUDOCONSOLE`(0x00020016)）起一个隐藏伪控制台，再读输出管道；读到退出后先 `ClosePseudoConsole` 让管道 EOF，否则会死等 `EndOfStream`。

### 10.3 语法与实测
`OODCMD {C:…|/{OPERATION}:{C[,]|…|ALL}} [/OUTPUTFILE:<file>] [/SILENT] [/NOHEADER] [/NOWAIT] [/WAITKEY] [/HELP]`，Operations 含 INFO / ANALYSIS / FRAGFILES / OPTIMIZE / QUICK / COMPLETE / STEALTH / SPACE / COMPNAME / COMPMOD / COMPACC / SOLCOMP / SOLQUICK / TRIM / THINPROV / DISKCLEANER / DISKSTAT / STOP。
- `/INFO:ALL`：输出 CLI/Agent 版本（30.5.1213.0 / Agent OS 10.0.26300）与各卷的序列号、簇大小、MFT 起点/大小、总容量/可用空间，exit=0。
- `/ANALYSIS:D`：逐行进度 `D: Running analysis... (n%)`、`Total files / Folders / Analyzed`、`Fragmented: n (x%)`，全部被桥按行捕获，百分比用于进度条。
- `/STOP:ALL` 可停止 agent 上正在跑的作业（本机 C: 上出现过一个非本项目启动的作业，已用该命令停止）。

### 10.4 打包与许可
`src/DeepSeekCHAN.App/Assets/OODefrag/` 随程序发布 `oodcmd.exe`、`oodcmdrs.dll`、`license.json`（User/Company/SerialNo）与 `registry.json`（`HKLM\SOFTWARE\O&O\O&O Defrag\30` 的递归导出）。启动 O&O 引擎前调用 `OodDefragBridge.EnsureRegistry`：目标机器缺少 `licenses` 或 `Pro\licenses` 时按 `registry.json` 写回；本机实测 `restored=False`（已存在），说明“缺失才写”的判断正确，但“全新电脑无感运行”尚未在干净机器上验证。

### 10.5 代码落点
- `Services/Defrag/OodDefragBridge.cs`：`IsAvailable`、`EnsureRegistry`、`RunAsync(arguments, log, progress, ct)`（ConPTY + 输出清洗 + 进度正则 `\((\d{1,3})\s*%\)`）。
- `Services/Defrag/DefragService.cs`：`MethodsFor(OoDefrag)` 复用七方法枚举；`RunOodAsync` 映射 `SOLQUICK / SOLCOMP / STEALTH / SPACE / COMPNAME / COMPMOD / COMPACC`，首次运行前 `EnsureRegistry`，取消时杀掉 CLI 进程树。
- 诊断入口：`DeepSeekCHAN.exe --ood-probe <输出文件> <参数>` 与 `--ood-registry <输出文件>`，跑完即退出，便于验证桥接而不开界面。
### 10.6 卸载残留清理与「干净机器」验证（2026-12-12）
O&O 的卸载程序并不彻底，实测残留分三类，已逐项清理：
- 目录：`C:\Program Files\OO Software\Defrag`（卸载后仍留 `oodag.exe`、`oodagrs.dll`）、开始菜单 `O&O Defrag.lnk`；
- 注册表：`HKLM\SOFTWARE\O&O`（含 `O&O Defrag\30\PRO\licenses`、`Professional`、`Settings`、`Uninstall`、`{372806CA-…}` 与 `O&O LiveUpdate`）与 `HKCU\SOFTWARE\O&O`（`Pro\Settings`、`Recent File List`、LiveUpdate）；
- 服务：`OODefragAgent`（LocalSystem，ImagePath 指向安装目录）；无内核驱动（`System32\drivers` 下没有 `oo*.sys`）。
备份：`analysis/shots/oo_leftover_hklm.reg`、`oo_leftover_hkcu.reg`、`O&O Defrag.lnk`。

清理后重做验证（同时验证“干净机器无感运行”）：先删除 `OODefragAgent` 服务与整棵 `HKLM\SOFTWARE\O&O`，再只运行本程序：
1. `--ood-registry` 返回 `restored=True`，把 `Assets/OODefrag/registry.json`（4,883 字节，整棵 `HKEY_LOCAL_MACHINE\SOFTWARE\O&O` 递归导出）写回；
2. `EnsureAgent` 用 `sc create OODefragAgent binPath=<程序目录>/Assets/OODEFrag/oodag.exe start= auto obj= LocalSystem` 注册并启动代理；
3. `/INFO:ALL` 输出 `Initiating connection to agent…` → `Agent version 30.5.1213.0` → 各卷信息，说明许可与代理都自洽。

结论（重要）：只带 `oodcmd.exe` 不够——没有 `oodag.exe` 代理时 CLI 报 `Error: Received error. (0x274d) 目标计算机积极拒绝`，且仍返回 exit=0；必须同时随包 `oodag.exe`+`oodagrs.dll` 并自动注册服务，代理无内核驱动依赖。