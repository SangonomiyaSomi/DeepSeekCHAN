# Geek Uninstaller 残留扫描与强制卸载逆向分析

> 对比基线：DeepSeekCHAN `HEAD f85422f` 的 `app/Services/Apps/AppsEngine.cs`、`ResidualScanner.cs`
> 分析对象：`D:\Somi\OneDrive\Program\geek.exe` 的只读副本 `analysis/geek-1.6.1/geek.exe`
> 分析日期：2026-12-21　　性质：**静态逆向**，未让样本执行扫描、结束进程或删除任何内容

## 0. 结论速览

Geek 的“卸载后扫残留”和“强制卸载”不是一套简单的“按软件名搜路径、再递归删键”脚本，而是对象化、分阶段、可取消的清理管线：

1. **文件残留**以卸载项自身携带的数据为起点：安装位置存在性检查、Documents 目录名称匹配、快捷方式/Shell 路径解析、AppData 目录有限层匹配。AppData 不是无限递归搜索：在四个 Shell 特殊目录的直接子项里做“精确或双向包含式”名称匹配，再对命中目录下钻一层，并排除 `Origin` 的误命中以及 `Microsoft\Windows`、`Microsoft\Office`、`Microsoft\VisualStudio` 等系统子树。
2. **注册表残留**从 `HKCU\Software`、`HKLM\Software` 递归枚举，命中判断在回调里完成；普通命名空间和 `KEY_WOW64_64KEY` 命名空间各走一轮。它有显式的树级排除表（含整个 `Software\Classes`、`SOFTWARE\Wow6432Node`、`SideBySide`、`Fusion`、`Installer`、`.NETFramework`、`Component Based Servicing` 等），命中后才继续下钻并创建待删对象。`App Paths` 被主树排除后另做专项处理。
3. **强制卸载不是事务，也没有“回滚”。** 它先结束快照中记录的 PID，再逐个对象删除：文件清属性、尝试 COM 反注册、失败重试；目录先递归清理子项再 `RemoveDirectoryW`；注册表键/值递归即时删除。只有文件系统对象在 `ERROR_ACCESS_DENIED` 或目录 `ERROR_SHARING_VIOLATION` 等路径下进入“下次重启删除”队列，最终用 `MoveFileExW(..., NULL, MOVEFILE_DELAY_UNTIL_REBOOT)` 注册。取消或失败会留下部分结果。
4. **DeepSeekCHAN 旧实现的主要不足**不是少一两条规则，而是：① 强制卸载根本没有使用残留扫描结果；② 残留扫描的匹配面过宽且删除粒度过大，存在删除共享注册表键、误伤其他软件的现实风险；③ 删除器只有直接 API 调用，没有分级错误处理、重试、COM 反注册、属性清理、重启延迟删除；④ 结果上报不诚实——文件夹/注册表删除异常被吞后仍返回 `Success`。详细对比见第 5、6 节。

---

## 1. 样本、架构与取证方法

| 项目 | 结果 |
|---|---|
| 文件 | `geek.exe`，文件/产品版本 `1.6.1.201`，12,017,688 字节 |
| SHA-256 | `9089869afd20f3257f7f63e78c6d92b96dae39107596727d5e23a64f61d55955` |
| 外层格式 | PE32+，x86-64，原生 GUI |
| 资源中的实现 | `RT_RCDATA/505`（4,149,160 B）和 `RT_RCDATA/506`（4,394,920 B）均为内嵌 PE；主分析对象为 505，IDA 识别为 x86-64，基址 `0x140000000`，约 12,654 个过程 |
| 其他资源 | 43 个 XML 共 277,675 B，为界面本地化键值；另有 PNG 图标、字符串表、版本/清单等。RT_STRING 的多数字符串属于 MFC 运行库，不应误当作业务逻辑 |
| 工具 | REA + IDA/Ghidra；Python `pefile`/`capstone` 做资源导出和字符串引用交叉核对 |

**证据保存位置**（均为分析产物，不属于应用运行代码）：

- `analysis/geek-1.6.1/rea-evidence.json`：导出的 REA 证据包。
- `analysis/geek-1.6.1/pcode/0x140*.txt`：从证据包抽取的 Hex-Rays 伪代码；下文 `sub_140xxxxxx` 均可在对应文件复核。
- `analysis/geek-1.6.1/resources2/`、`notes-x64/` 等：资源载荷与中间笔记。

**边界说明**：下文的“Geek 行为”是静态代码语义；未运行动态实验，因此不把“Win32 API 被调用”外推为“任何机器上都能删成功”。IDA/Hex-Rays 自动生成的 `CMFCPropertyGridCtrl`、`__crt_win32_buffer_debug_info` 等 `this` 类型是识别偏差，本文只用地址和实测字段。重点还原普通扫描器 `CScannerNormal`；其他专用扫描器、每条快捷方式分支、所有注册表业务候选字段未逐条穷举，会在相应位置单独标注。

---

## 2. 普通卸载项的扫描调度

入口为 `sub_140065ABC`（符号名 `CScannerNormal::ScanFiles`，有字符串引用实证）。它在一次扫描中依次执行下列阶段，用 `sub_14006833C(scanner)` 检查取消状态、`sub_14005ECDC(进度对象, 数字)` 上报百分比式节点、`sub_14002BC20` 写带 `CScannerNormal::ScanFiles` 前缀的日志：

| 顺序 | 函数 | 实际职责 | 进度/可见日志 |
|---|---|---|---|
| 前置条件 | `140065ABC` | 取卸载项自身字符串（`140052E60`），非空且 `item+0x18C == 0` 才进入文件阶段 | 否则跳过文件阶段但仍继续后续注册表调度 |
| 1 | `1400662A0` | 取 `item+0xD8` 的安装位置宽字符串，走统一“存在即入队”函数 `14005FD34` | 随后取消检查、进度 10 |
| 2 | `14006654C` | 以 `CSIDL_PERSONAL=5`（通常为文档）调用 `1400516A8`，非空命中后走 `14005FD34` | 随后取消检查、进度 12；日志 `- ScanIntallLocation done`（原拼写） |
| 3 | `140064614` | 快捷方式/Shell 路径查找编排 | 进度 15 入阶段、25 出阶段；日志 `- FindShortCuts done` |
| 4 | `14006425C` | 按对象虚方法槽 `+0xC8` 返回的候选路径列表逐项去重并检查存在性，存在则 `14005FD34` 入队 | 日志 `- FindAppDataFolders done`；最后 `[ScanFiles] end` |

各阶段返回 0 会中止当前扫描项；日志与进度不是装饰，而是实际穿插在每个昂贵阶段前后。

### 2.1 统一的“已存在对象入队”：`14005FD34` 与 `1400A4D90`

- `1400A4D90(path)` 先把路径规范化为带尾部分隔符，再视情况补 `\\?\` 长路径前缀，最后调用 `GetFileAttributesW`；返回值不等于 `INVALID_FILE_ATTRIBUTES` 即存在。
- `14005FD34(ctx, path)` 仅当路径存在时 `new` 一个大小 `0x50` 的文件系统对象（虚表指向文件夹类；`068A98` 等清理路径用 `_RTDynamicCast` 区分文件夹），再由 `140068714` 压入 `ctx+0x30` 的对象列表。不存在返回成功但什么也不加；对象构造/入队失败才返回 0。

因此普通扫描不是“见到候选字符串就删”，至少先经过存在性验证并转为带路径和虚表的对象。

---

## 3. 文件与 AppData 残留的实际判定

### 3.1 安装位置存在即记录

`1400662A0` 非常小：从卸载项取安装位置字符串，调用一次 `14005FD34`。没有版本判断、数字签名验证或“是否仍被进程占用”检查；此刻只做存在性检查。它把安装目录加入清理对象，即使旧的卸载器已经删了程序但目录仍在，也会命中。

### 3.2 AppData：四个 Shell 目录、有限下钻、名称相似匹配

调用链：`14006425C` → 卸载项虚方法槽 `+0xC8` →（实现之一）`140053758` → 对每个 CSIDL 调 `1400516A8(item, out, csidl)` → 命中则 `14005FD34` 入队。

#### (1) 四个特殊目录

`140053758` 对 `CSIDL = 5、26、28、35` 分别尝试；`1400A3D10` 调用 `SHGetSpecialFolderPathW(GetActiveWindow(), buffer, csidl, FALSE)`，随后 `1401AA960` 等转成宽字符串。对应关系：

| CSIDL | 典型目录 |
|---|---|
| 5 | `Documents`（当前用户文档） |
| 26 | `%APPDATA%`（Roaming） |
| 28 | `%LOCALAPPDATA%`（Local） |
| 35 | `%ProgramData%`（Common App Data） |

注意：这不等同于把 `Program Files`、`Program Files (x86)`、LocalLow、所有用户的 profile 全部当名称搜索根。旧实现做了后者，却没有 Geek 的有限层级与排除设计。

#### (2) 字段门控与名称来源

`1400516A8` 开头的取数逻辑：若对象某计数（`140052F20` 返回字段计数）非零，直接返回空；否则取特殊目录的宽字符串，补尾部分隔符，并用全局映射 `qword_140337E60` 缓存每个 CSIDL 的**直接子目录名列表**。首次访问调用 `1400133C4` → `1400A44F0(..., L"*.*", ...)` 枚举。

比较用字符串来自卸载项虚方法槽 `+0x40` 指向的 `140052DE4`，IDA 显示它返回对象 `+0x170` 的字符串。换言之，用来匹配 AppData 目录的名称是卸载项自身提供的数据，不是临时从任意文件属性猜出来的。

#### (3) 精确优先，然后双向包含式模糊匹配

- **精确层**：`sub_140013690(entry, itemString, len)` 按 UTF-16 码元做字典序比较，相等返回 0；命中直接返回该直接子目录并终止。IDA 显示的是原始码元比较，没有此处再转小写；因此应理解为名称精确相等，而不是无条件大小写不敏感。
- **模糊层**：`sub_1400134C4(itemString, entry)` 把两串复制后各追加一个空格，再用 `sub_14009B900`（宽字符串查找）双向查包含，并带长度门槛。语义是“一项可能是另一项的词缀/扩展名式名称”，不是任意公共子串都命中。
- **特殊保护**：若直接子目录名为 `Origin` 且卸载项字符串含 `Origins`，`1400516A8` 明确不当作命中，防止把 EA Origin 之类平台目录当作该应用目录。
- **只下钻一层**：精确未中但模糊命中直接子目录 `entry` 后，对 `base\entry` 再枚举一次直接子项 `child`，用同一个 `1400134C4(itemString, child)` 判定。命中后再排除：
  - `entry == Microsoft` 且 `child` 为 `Windows`、`Office`、`VisualStudio` 之一；
  - 其余命中才把 `base\entry\child` 追加到输出并继续找其他直接子项。
- 结果可能不止一个，最终由 `14006425C` 过滤重复（`140068F20`）并做存在性入队。

**结论**：旧实现“Publisher 首词全 AppData 直接拼目录”只是很粗的近似。Geek 能处理“注册名称与目录名略有不同”“程序位于厂商目录\产品目录第二层”的情况，同时用缓存、显式排除和字段门控控制搜索面；它仍不是全盘搜索，也不检查目录内容是否真属于该软件。

### 3.3 快捷方式阶段：`140064614`

此阶段比旧实现复杂得多。Hex-Rays 显示其在临界区 `stru_140337970` 下先按内部列表是否为空决定是否加载，再顺序执行多个辅助器：

- `140064F1C`：日志含 `Loading desktop shortcuts`，加载桌面相关快捷方式；
- `140065158`：另一组快捷方式位置加载，失败会重试一次；
- `140067974`：通过 `1400A3D10` 取多组 Shell 路径（伪代码中可见 CSIDL 23、2、24、7、11、22，并对其中一些路径与快捷方式解析出的 `wcsicmp` 比较），同时含 `OutlookExpress` 等特殊名称处理；
- `1400672CC`：遍历另一批快捷方式/路径，逐个调用 `1400646B4` 解析，命中即构造对象并压入 `scanner+40` 的列表；
- `1400673CC` 收尾检查。

`1400646B4` 是短路径/Shell 链接解析相关的大型辅助函数，内部使用宽字符串处理、映射表与多步解析；`140067638`、`1400676D8`、`140067778` 等为配套路径判定。

**已证实的差异**：Geek 的快捷方式处理不只是“递归三个目录找 `.lnk`”，而是加载多组桌面/开始菜单/启动等 Shell 特殊位置、解析链接并从多条路径找与卸载项关联的目标。**未完全证实部分**：每个辅助器内部到每条 CSIDL 的精确映射、所有快捷方式过滤条件和 `OutlookExpress` 断点的完整语义。这里不把函数名猜测写成确定事实；若后续要复刻该部分，应逐函数复查 `pcode/0x140067974.txt` 等原文。

---

## 4. 注册表残留与 `App Paths`

### 4.1 `ScanRegistry` 主调度：`1400665C4`

伪代码约 1.8 万字符，关键控制流如下：

1. 写注册表阶段开始日志。
2. 取扫描器 `+0x10` 的卸载项列表，按各项虚方法槽 `+0x48` 的返回值分为两组：`v65`（返回 0）和 `v67`（非零）。
3. 先对原列表逐项调用 `140064450` 做预备处理；任一失败即整个 Registry 阶段失败返回。
4. 对 `v65` 组构造两个上下文（句柄标识 `-2147483647`、`-2147483646`，对应 HKCU/HKLM），从命中项虚槽读取访问标志：常见为 `0x20019`（`KEY_READ`）或 `0x20219`（`KEY_READ | KEY_WOW64_64KEY`）。
5. 调通用递归枚举器 `1400C2EA0`：
   - `HKEY_CURRENT_USER`，起始路径 `Software` → 日志 `- RegEnumsKeys HKEY_CURRENT_USER done`，进度 35；
   - 检查返回状态与取消；
   - `HKEY_LOCAL_MACHINE`，起始路径 `Software` → 日志 `- RegEnumsKeys HKEY_LOCAL_MACHINE done`，进度 45；
   - 再调 `140065A5C` 做 App Paths 专项，进度 55。
6. 对 `v67` 组再走一轮枚举，访问标志追加 `0x200`（`KEY_WOW64_64KEY`），日志分别带 `... HKEY_CURRENT_USER wow64 done`、`... HKEY_LOCAL_MACHINE wow64 done`，进度 65、80。此轮不再调用普通 App Paths 专项。
7. 清理上下文并返回。

因此主入口实际是 **HKCU/HKLM 两个 hive × 两组规则（普通读与强制 64 位视图）**。它不是从 `HKCR` 全量遍历；后面也不会进入 `Software\Classes` 与 `Software\Wow6432Node`。

### 4.2 递归枚举器：`1400C2EA0`

已核对的语义：

- `RegOpenKeyExW(root/parent, path, options=0, samDesired | 视图标志)`；
- `RegQueryInfoKeyW` 取子键数量与最大子键名长度，分配缓冲；
- 循环 `RegEnumKeyExW` 取每个子键名和 `LastWriteTime`；
- 打开该子键，调用统一回调；回调返回 1 表示继续，否则停止；
- 关闭子键并释放缓冲，返回传播。

关键在于：递归的“剪枝/下钻”发生在回调里。普通枚举器本身并不是“遍历整棵 `Software` 后无差别删除”。

### 4.3 回调：`140066300`

参数包括原始根/已打开键、当前路径、当前子键名、视图标志、活动上下文等。主要步骤：

1. 复制/保存上下文并检查取消（`14005FDF4` 等）；已取消返回 1 停止。
2. 更新进度/状态（`1400600A0`），构造当前完整路径。
3. **显式排除表** `off_140329D90` 到 `off_140329DD0` 共 8 个宽字符串，用 `_wcsicmp` 与当前路径精确比较。命中即**跳过整棵子树，不递归也不建对象**：

   | # | 被排除的子树 |
   |---|---|
   | 1 | `SOFTWARE\Microsoft\Windows\CurrentVersion\SideBySide` |
   | 2 | `SOFTWARE\Microsoft\Fusion` |
   | 3 | `SOFTWARE\Microsoft\Windows\CurrentVersion\Installer` |
   | 4 | `Software\Microsoft\Windows\CurrentVersion\App Paths` |
   | 5 | `Software\Microsoft\.NETFramework` |
   | 6 | `SOFTWARE\Microsoft\Windows\CurrentVersion\Component Based Servicing` |
   | 7 | `SOFTWARE\Wow6432Node` |
   | 8 | `Software\Classes` |

   这解释了为什么主入口虽从 `Software` 深度遍历，却不会因为某条名称规则命中而把文件关联类整树扫掉；`App Paths` 是排除后另设专项，而不是普通回调里顺手删。
4. 未排除时，用当前子键名与上下文中的候选项比较：与候选项 `+0x38` 的字符串精确匹配，或与候选项虚方法返回的次级字符串 `_wcsicmp` 匹配。候选项来自卸载项内的应用属性/安装残留线索。
5. 命中时 `140060340` 负责构造对象：先把 HKCU/HKLM 等转成可读显示路径，经 `1400690C8` 在管理器对象列表中去重；未重复才 `new` 大小 `0x58` 的 `WizardFileSystem::CRegistryKey`，记录视图/来源标志并压入管理列表。命中项在删除阶段才有具体动作。
6. 对命中分支继续用 `1400C2EA0` 枚举更深子键，并调 `1400C30C0(openedKey, 值回调, ...)` 通过 `RegQueryInfoKeyW`/`RegEnumValueW` 枚举该键的所有值，命中规则可将具体值也转为对象。**所以不是只删“命中的当前键”一种粒度，存在键与值两级对象。** 每条业务规则对应哪些字段、哪些值名，本轮没有全部还原；报告只确认遍历与对象化机制。

### 4.4 `App Paths` 专项：`140065A5C` → `1400C2EA0(HKLM, ...)`

- 仅针对 `HKLM`，路径 `Software\Microsoft\Windows\CurrentVersion\App Paths`，读取权限 `0x20019`。
- 返回值转换后与取消状态结合判断是否中止。
- 伪代码 `1400657E4` 可见 `RegQueryValueExW` 读取默认值/路径值，并与当前扫描上下文比较。它不是旧实现的“只要子键名/默认值/Path 含应用名就删整个 App Paths 子键”。
- `065A5C` 在普通轮之后、wow64 轮之前执行一次；不能据此断言它永不删除 App Paths，但至少证明该敏感位置被单独处理，不能与“全量命中即删”混为一谈。

### 4.5 注册表扫描小结

Geek 的 Registry 阶段更准确的描述是：**规则驱动的、带显式敏感树剪枝的深度枚举 → 命中后建键/值对象 → 执行器后序删除**。它仍会递归删除命中键下的大量子键，并不是保守的“只删一个值”；但相比旧实现全表扫 `Classes`、遇引用就删整个 ProgID/整个 OpenWithProgids，风险控制意识明显更强。

---

## 5. 强制卸载：从 PID 到“失败就下次开机删”

扫描完成后，对象存在管理器的列表里。实际删除不是一条 PowerShell 命令，也不是导入 `.reg`，而是 `sub_140059F6C` 一类的执行循环：取任务对象，统计待处理数，先结束进程，再遍历文件系统对象逐项调用虚表 `+0x20` 的 Remove，项间有短节流（伪代码可见 `Sleep(100)` 的条件），每步检查取消，最后处理延迟队列并通知完成。若用户取消，日志区分 `Removal stopped by user`、`delayed removal was scheduled only in part` 等。

### 5.1 终止进程：清单化 PID，不是按路径现场全杀

执行前阶段 `140060480` 对任务对象中记录的进程项（大小 `0x38`，PID 在 `+8`）逐个：

1. 检查取消；
2. `OpenProcess(PROCESS_ALL_ACCESS=0x1FFFFF, FALSE, pid)`；
3. `TerminateProcess(handle, 0)`；
4. `WaitForSingleObject(handle, 1500ms)` 等退出；
5. `CloseHandle`。

失败分别写 `> OpenProcess failed with error %u`、`> TerminateProcess failed with error %u` 一类日志。这里杀的是事先收集的清单，不是无限枚举并杀进程树；是否在收集阶段包含子进程/服务宿主需另查那条支线，不能直接说“Geek 一定杀整棵进程树”。

### 5.2 删除文件：`14005CC2C`

顺序非常具体：

1. 取消检查，写 `Removing %s`。
2. `14005DE04(obj)`：对路径调用 `SetFileAttributesW(path, FILE_ATTRIBUTE_NORMAL=0x80)`，去掉只读/隐藏/系统等属性以便删除。伪代码未检查该调用是否失败。
3. `14005E47C(obj, log)`：按需做 COM 反注册（见 5.4）。
4. 再查取消。
5. 若对象要求重试（实例字段区间 `+0x28..+0x30` 或 `+0x38` 非零等条件），循环约 2 秒：最多 2000 ms、每轮减 100 ms，反复 `DeleteFileW`、`Sleep(100)`。
6. 最终结果分类：
   - 成功：计数并返回 1；
   - `ERROR_FILE_NOT_FOUND (2)`：目标已不存在，按成功处理；
   - `ERROR_ACCESS_DENIED (5)`（重试前后可达路径）：加入 `qword_140337F00` 的延迟删除队列，写 `> ERROR_ACCESS_DENIED, the file will be deleted on the next system restart`，本次返回 0；
   - 其他错误：写 `> DeleteFile failed with error %u`，返回 0。

它没有取得文件所有权、重置 ACL、卸载驱动或强制关闭占用句柄；Geek 的“强”来自删属性、重试、先做已知清理、失败交给重启，而非内核级强拆。

### 5.3 目录：先递归子项，再 `RemoveDirectoryW`：`14005CE3C`

1. 取消检查；`PathFileExistsW` 不存在直接成功。
2. 调 `14005CB64(obj, ctx)` 递归遍历对象的子对象列表（`+0x20..` 与 `+0x38..` 两组 vector），逐个检查取消并虚调用 Remove，使用逻辑与聚合成功状态。子删除阶段若取消返回 0。
3. 写 `Removing %s`。
4. 子项全成功后调用 `RemoveDirectoryW(path)`（无延迟标志）。
   - 成功返回 1；
   - `ERROR_SHARING_VIOLATION (32)`：加入待重启删除队列，日志 `> ERROR_SHARING_VIOLATION, the folder will be deleted on the next system restart`，返回 0；
   - 其他错误写 `> RemoveDirectory failed with error %u`。
5. 若子删除阶段未全成功：只写 `> Unable to remove a non-empty directory. Normally it will be deleted on the next system reboot.`，返回 0；此处不再对该目录强删或立即 MoveFileEx。目录能否最终随重启删除，取决于其子项是否已被单独加入延迟队列，不能把这条日志理解为“整个非空目录已自动排程”。

这与旧实现 `Directory.Delete(path, recursive:true)` 的最大区别是：Geek 把目录和子对象纳入同一取消/结果/延迟删除框架，共享冲突有明确退出路径，部分失败不会让上层误以为全部完成。

### 5.4 COM 自注册文件的反注册：`14005E47C`

删除目标文件前检查其导出（辅助函数 `140058C74/058F5C/058ED8` 等解析 PE 导出/CLSID 相关特征）。只有同时具备典型 COM 自注册导出特征（如 `DllCanUnloadNow`、`DllGetClassObject`、`DllRegisterServer`、`DllUnregisterServer` 等）才尝试，以动作日志 `> Unregister COM Object` 标记，并启动：

```text
CreateProcessW(NULL, "regsvr32.exe /s /u \"<dll路径>\"", ...)
```

等待该进程最多 3000 ms 后关闭句柄；超时不强制结束，伪代码也未验证退出码是否成功，之后仍继续删除文件。因此它比旧实现多一步“尽量先撤销 COM 注册”，但不是可靠的事务性反注册保证。

### 5.5 注册表键：`14005CFB0`

1. 取消检查；先用 `14005CB64` 递归删除对象树上的子对象；失败写 `> Unable to remove a non-empty registry key` 并返回 0。
2. 日志 `Removing %s`；`1401B09B0` 解析根 hive 与相对子键。
3. 若对象 `+0x50` 标志非零：动态取 `RegDeleteKeyExW`，以 `KEY_WOW64_64KEY (0x200)` 删除；否则 `RegDeleteKeyW` 假设当前视图删除。
4. `ERROR_FILE_NOT_FOUND (2)` 当成功；成功计数；其他写 `> RegDeleteKey with error %u` 返回 0。

它也是即时递归对象删除，**没有**内核注册表父键的“延迟到重启删除”开关，不调用 `RegDeleteTree` 或先改 ACL/所有权，失败就保留并记日志。

### 5.6 注册表值：`14005D1B4` 的 `[@]` 分支

对象显示路径含字面 `[@]` 时拆分出“键路径 + 值名”：

- `RegOpenKeyExW`，访问权限视对象为 `2`（`KEY_SET_VALUE`）或 `0x202`（再加 `KEY_WOW64_64KEY`）；
- 键不存在（`ERROR_FILE_NOT_FOUND`）或 `RegDeleteValueW` 报不存在 → 视为成功；
- 成功更新统计；其他错误写 `> RegDeleteValue failed with error %u`，返回 0。

这是已证实的一条具体值删除路径；其他显示格式/值类型是否走不同辅助器，不在本报告“全部值类型均已还原”的声明内。

### 5.7 唯一的重启延迟删除：文件系统对象

延迟队列提交由 `140068A98` → `14005855C` 完成，日志 `Starting delayed removal (mark items to be removed on the next system boot)`：

- `140068AB0` 从待处理存储收集标记为延迟的文件系统对象；`140058710` 递归处理文件夹。
- 枚举目录内容使用 `FindFirstFileW`/`FindNextFileW`（`140055A68`、`1401AA520` 等），对文件夹先递归子目录，再处理目录自身，属后序。
- 对每个存在的文件/目录调用：

  ```c
  MoveFileExW(existingPath, NULL, MOVEFILE_DELAY_UNTIL_REBOOT /* 0x4 */);
  ```

  失败写 `> MoveFileEx failed with error %u`，没有回滚。
- 取消会中止剩余项；已登记项无法撤回，因此有“只安排了一部分”的日志。

`MOVEFILE_DELAY_UNTIL_REBOOT` 由系统在下次启动早期处理，通常要求管理员权限；它不表示文件此刻已经消失。**注册表对象未见使用该延迟队列**，不能描述成“Geek 把文件和注册表都交给 PendingFileRenameOperations 式重启清理”。

---

## 6. 与 DeepSeekCHAN 旧实现的逐项对比

旧实现位置：`app/Services/Apps/AppsEngine.cs:387–446`（强制卸载）与 `app/Services/Apps/ResidualScanner.cs:93–271, 424–...`（残留发现与删除）。

| 维度 | Geek（静态还原） | DeepSeekCHAN 旧实现 | 旧实现的不足/风险 |
|---|---|---|---|
| 强制卸载与残留清理的关系 | 每次强卸/清理都经过对象管理与统一执行器；残留是同一批对象 | `ForceDeleteAsync` 只：杀进程→删 `InstallLocation`→`DeleteArpEntry` | **强卸根本没用 `ResidualScanner` 的 AppData/快捷方式/注册表残留结果**；清掉的至多安装目录与 ARP 自身 |
| 进程处理 | 对快照 PID `OpenProcess/TerminateProcess`，等待最多 1.5 s，记录失败 | 枚举进程，`MainModule.FileName.StartsWith(InstallLocation, OrdinalIgnoreCase)` 即 `Kill(entireProcessTree:true)`，不等待、不确认已退出 | `StartsWith` 没有目录边界：安装路径 `C:\Apps\Foo` 会误杀 `C:\Apps\FooBar\...` 或同前缀文件；读不到 MainModule 的进程、服务宿主、路径不在安装目录的相关进程漏掉；杀后立刻删目录有共享冲突竞态 |
| 安装目录 | 存在即生成文件夹对象；递归子项删除、清属性、COM 反注册、重试、错误分类、延迟删除 | `Directory.Delete(recursive:true)` 一条调用 | 只读/占用/权限/共享冲突直接抛异常；无重试、无重启清理、无后序对象状态；外层 catch 仅记日志 |
| AppData 候选 | 四个 CSIDL；卸载项字段门控；直接子项精确优先、词缀双向包含模糊；最多下钻一层；Origin 与 Microsoft 系统子目录排除；结果缓存 | 基于 install、Publisher/Name 拼 `\Name`、`\Publisher\Name`、`\FirstWord(Publisher)\Name`；扫全部用户 profile 的 Local/Roaming/LocalLow/Local/Programs 及 ProgramData/Program Files | 规则粗：依赖名称完全一致的目录布局；`FirstWord(Publisher)` 尤其容易命中厂商其他产品/共享目录；扫全部用户增加权限失败和误删面；命中后整个目录递归永久删无系统子树保护 |
| 快捷方式 | 多组桌面/开始菜单等 Shell 位置、Shell Link/路径解析与映射，多辅助器统一对象化 | 只递归 Roaming 的任务栏固定目录、Roaming/ProgramData 的开始菜单 `Programs`；COM `IShellLinkW.GetPath`；目标命中或 target 为空且 stem==Name 时删 lnk | 覆盖面窄且启发式不对称：无目标 `.lnk` 仅按文件名同名也删，可能误删其他程序/用户的快捷方式；漏掉桌面、公共桌面、启动项、Quick Launch 其他位置、特殊 Shell 路径及更复杂解析 |
| 普通注册表枚举 | HKCU/HKLM `Software` 递归；两轮访问（普通/`KEY_WOW64_64KEY`）；显式 8 大子树剪枝；只沿命中分支继续并建键/值对象；App Paths 独立处理 | `DiscoverServices`、`DiscoverAppPaths`、`DiscoverProgIds`、`DiscoverContextMenus`、`DiscoverNotifications` 等多路独立启发式；分 Registry64/Registry32 打开基键 | 枚举面广但规则鲁莽，且把“出现引用”直接等同“整键应删”；缺少 Geek 那样对敏感树的统一剪枝；有些路径在 32/64 注册表重定向下重复或错位 |
| App Paths | 主树排除后 HKLM 专项，读值与上下文比较，不把名字出现等同整键删除 | 枚举 HKLM/HKCU × 64/32 全部子键，只要子键名/默认值/Path 引用应用就删除整个 App Paths 子键 | App Paths 子键常承载其他组件/共享路径；整个键删除可能误伤其他应用的路径注册；范围与旧代码 `ReferencesApp` 的宽泛名称匹配叠加风险 |
| ProgID / 文件关联 | 普通树明确排除整个 `Software\Classes`，不进入 | 枚举 HKCU/HKLM `SOFTWARE\Classes` 非 `.` 开头的全部子键，命中命令即把整个 ProgID 列为待删；再删除所有默认值指向该 ProgID 的 `.ext` 键和 `OpenWithProgids` 整个键 | **最高风险之一**：多条 ProgID 可共享同一命令/DLL；整个 `.ext` 键与 `OpenWithProgids` 键可能含别的程序的值；以“引用应用”为由整树删会破坏文件关联和第三方程序，超出清理残留所需粒度 |
| 右键/COM 处理器 | 本报告未沿此支线；可见的是有显式类别排除，不能声称 Geek 完全不做 COM 清理（删除文件前确有 COM 反注册） | 静态 `shell\<verb>\command` 命中删整个动词键；ContextMenuHandlers 默认 CLSID 的 InprocServer32 引用命中则删 handler 键，并把 `HKCR\CLSID\{...}` 加入删除 | 若该 COM server 是共享组件，删整个 CLSID 会让其他应用/系统功能失效；只检查 InprocServer32 默认值，不处理其他服务器类型/引用计数；未验证是否仅为该软件独占 |
| 通知设置 | 未在普通树上看到专门路径；已证实的普通扫描不含 Notifications | 扫每用户 `Notifications\Settings\<AUMID>`，AUMID/Name/Publisher 包含就删整个 AUMID 键 | `Contains(Name)` 或通用 Publisher 子串（如 Microsoft/Inc/Corp）可把其他应用的设置一起删；用户通知偏好属于可重建但共享性/归属不明确的设置，应降级为“仅建议”而非自动整键 |
| 值级 vs 键级 | 有真实值枚举和 `CRegistryValue`，删除具体值 | 旧实现虽支持 `ResidueKind.RegistryValue`，但多数 discovery 都直接 `AddKey` 整键；典型只有兼容助手按值名列出并 `DeleteValue` | 对共享容器过度倾向整键删除；应学习 Geek 把值独立对象，而不是“命中容器就清空” |
| 服务 | 强制卸载阶段处理文件/键；没有“先 `sc stop` 忽略结果就删服务键”这样的成功保证 | `ResidualScanner.Delete` 对 Services 子键名先 `sc.exe stop`，`WaitForExit(5000)`，不管退出码/最终状态；再 `DeleteSubKeyTree` | 服务未确认停止就删注册表会失败或遗留；异常向上抛；不处理驱动/受保护进程；服务名解析对嵌套键只取服务名，可能对子键删除也重复 stop |
| 文件删除执行 | Normal 属性→按需 COM 反注册→约 2 秒重试→区分 missing/access denied/其他→延迟队列或失败日志 | `File.Delete`，异常直接抛 | 没有只读处理、COM 撤销、短时重试；被占用即失败；无逐项状态/日志/取消 |
| 注册表删除执行 | 递归子对象后序，`RegDeleteKeyW` 或 `RegDeleteKeyExW(KEY_WOW64_64KEY)`；缺键幂等；失败分类 | `DeleteSubKeyTree(subkey, throwOnMissingSubKey:false)` 或 `DeleteValue(...false)`；键树一次性整删 | 粒度大，失败只给最终异常；没有分层进度、延迟或恢复策略；与宽泛命中相叠加 |
| 错误、取消、结果 | 多处取消检查；逐项日志；部分失败保留并报告；延迟项仅部分入队时有说明；不是事务也无回滚 | `Task.Run` 中未见逐项取消检查；ForceDelete 对目录/ARP 删除异常 catch 后仅 `log.AppendLine`，**最终仍 `new AppOperationResult(true, 0, ..., "Success")`**（`AppsEngine.cs:410–439`） | 用户被报告“成功”，实际目录或 ARP 可能未删；无法驱动重试/重启队列/后续诊断。这是可信度缺陷，而不只是功能少 |
| 安全边界 | 显式排除系统敏感树、限制 AppData 层级、精确匹配优先；但仍会强制杀进程并永久删除命中键/目录 | `IsSafeFolder` 只要求：规范化路径长度≥8，且位于 SharedRoots/全用户 AppData 根的严格子路径下（`ResidualScanner.cs:766–779`） | 几乎只是“在这些大目录里面”的边界，没有禁止删除整个 `Microsoft` 等系统子树；没有重解析点/符号链接防线；永久删除不进回收站、无备份、无回滚。对共享 COM/文件关联/通知键的启发式删除可造成跨应用破坏 |

---

## 7. 旧实现最需要修正的地方（按优先级）

### P0：先解决真实性与最危险的误删，而不是照抄 Geek

1. **修结果语义**：`ForceDeleteAsync` 不应在目录/ARP 删除异常被 catch 后仍返回 `Success`。结果至少应有每项状态（已删除/本就不存在/失败原因/待重启/已跳过），整体成功只在所有必做项确实成功时为真。当前行为会直接误导用户和上层自动化。
2. **修进程匹配边界**：若要按安装目录筛选，必须规范化全路径并要求位于目录分隔边界内（或比较完整路径前缀 `install.TrimEnd('\\') + '\\'`），同时处理 32/64 文件系统重定向与环境变量；不要把裸字符串 `StartsWith` 当边界。
3. **禁止无归属的整键/整树删除**：`OpenWithProgids` 应只删本应用注册的值而不是整个键；不要删整段 `.ext` 关联键；ProgID/CLSID/ContextMenuHandler 若可能共享，删除前要有多来源证据或降为人工建议；`Notifications` 不能凭通用 Publisher 子串或宽松 `Contains` 自动清空整个 AUMID 键。这些是当前代码相对 Geek 更激进、更容易造成真实损害的部分。

### P1：把“残留推断”改成“有证据的有限对象清单”

4. 为每个候选保留来源与置信度。安装目录、由卸载项明确给出的名称/路径是高置信；`Publisher` 首词拼接、只凭无目标 `.lnk` 文件名、注册表值里偶然出现短名称应低置信或仅展示不自动删。
5. 学 Geek 的结构化思维而非抄死规则：按应用自身的安装位置/发布者/卸载项字段匹配；AppData 采用有限目录与层级、明确系统排除；注册表主树设禁止进入列表，把 Classes/共享 COM/App Paths 等敏感区域拆分出来单独处理。尤其不应一边声称“安全”，一边全表枚举 `Classes` 并把命中 ProgID 整树删除。
6. 对成功匹配到共享容器的结果做引用/所有权复核。例如 COM server 路径虽属于该应用，仍可能有其他 ProgID 引用；删除会连带破坏其他程序。Geek 自身仍会强删，不代表 DeepSeekCHAN 应复制这种攻击面。

### P2：执行器能力补齐

7. 引入统一执行计划与后序处理：先终止/释放占用，再文件、目录、键后序删除；把子项结果汇总到父项。旧 `Directory.Delete(recursive:true)` 是黑盒，出错时无法知道哪些子项已删、哪些可重试。
8. 文件删除前尝试清除只读属性；对被占用的可执行文件/DLL，可参照 Geek 的短时重试与明确错误分类。对可识别为 COM 自注册服务器的文件，谨慎尝试注销（需有超时、退出码/结果记录、仅针对已确认属于目标的组件），不要对任何导出相似函数的第三方 DLL 盲跑 `regsvr32`。
9. 仅在必要对象上使用重启延迟删除（文件/目录共享冲突或拒绝访问），记录排程失败、部分成功和“尚未删除，只是已排程”的区别；在 UI/报告里明确重启要求。Geek 对注册表没有重启删除保证，旧实现更不应声称强卸立即全部清完。
10. 增加每步取消检查、有限重试/退避、进度与逐项日志。若要支持回滚，需自行设计导出注册表/备份/回收站等超出 Geek 的机制；至少不要虚假报告成功。

### P3：测试与回归

11. 用隔离 Windows 测试机/快照建立样本：只读文件、被占用 DLL、共享 COM server、多 ProgID、两个应用共用 OpenWithProgids、无目标快捷方式、带 Origin 目录、`Microsoft\Windows` 同名子目录等。每个样本都验证“该删的删、不该删的不动、失败不报成功”。
12. 把“发现候选”“用户确认”“执行删除”分层：扫描应尽量只读、可取消、可导出报告；自动强卸只执行已确认归属的项。不要为了接近商业卸载器而取消已有的安全确认。

---

## 8. 对 Geek 的客观评价与未决问题

- Geek 的强项是**工程完成度**：对象模型、分阶段状态、丰富匹配规则、只读属性处理、COM 反注册、重试、错误分类、重启延迟、取消与日志。这些设计值得借鉴。
- Geek 并不“绝对安全”或“神奇彻底”：它仍强制结束快照 PID、永久删除而不是回收站、会对命中键树递归、会调用 `regsvr32 /u` 但不验证退出码、延迟删除只覆盖文件系统且依赖管理员权限与下次启动；取消后不会回滚已做操作。扫描规则是启发式，不是数字签名/文件归属证明。旧实现不应把“像 Geek”当作正确性本身。
- 本轮高置信度覆盖：外层资源与嵌入 x64 关系；`CScannerNormal::ScanFiles` 调度；安装位置和四类 AppData 名称匹配路径；普通注册表主树枚举、排除表、双轮视图、App Paths 专项；强制卸载的进程/文件/目录/键/值执行器与延迟队列。
- 尚未逐支路完全还原：非 `CScannerNormal` 其他扫描器/自定义规则；快捷方式阶段每个子辅助器的完整 CSIDL/断点组合（但已确认远比旧实现复杂）；注册表每条业务规则与字段的全部具体字符串；内嵌 506 与 505 的功能差异；服务/安装监视等卸载前准备阶段。相关伪代码已保留，可按地址继续。

---

## 附录：核心地址速查

| x64 地址 | 作用 |
|---|---|
| `0x140065ABC` | `CScannerNormal::ScanFiles` 普通文件阶段调度 |
| `0x1400A4D90` / `0x14005FD34` | 路径规范化+存在性检查 / 存在则 new 文件夹对象入队 |
| `0x1400662A0` | 安装位置检查 |
| `0x14006654C`、`0x140053758` | Documents 及 CSIDL 5/26/28/35 候选 |
| `0x1400516A8`、`0x1400134C4`、`0x140013690` | AppData 有限层精确/模糊匹配、排除表 |
| `0x14006425C` | AppData 候选列表去重并入队 |
| `0x140064614` 等 `140064F1C/140065158/140067974/1400672CC/1400673CC` | 快捷方式多阶段加载/解析 |
| `0x1400665C4` | `ScanRegistry` 主调度，双轮视图 |
| `0x1400C2EA0`、`0x1400C30C0` | 递归枚举子键 / 枚举键值 |
| `0x140066300`、`0x140060340` | 注册表命中回调 / 创建待删键对象 |
| `0x140065A5C`、`0x1400657E4` | App Paths 专项 |
| `0x140060480` | 逐 PID 终止进程并等待 |
| `0x14005CC2C`、`0x14005E47C`、`0x14005DE04` | 删除文件 / COM 反注册 / 清文件属性 |
| `0x14005CE3C`、`0x14005CB64` | 删除目录 / 递归删除子对象 |
| `0x14005CFB0`、`0x14005D1B4` | 删除注册表键 / 删除 `[@]` 路径注册表值 |
| `0x14005855C`、`0x140058710`、`0x14005868C` | 重启延迟删除提交、目录遍历、`MoveFileExW` 标记 |
| `0x140068A98`、`0x140068AB0`、`0x140068CE4` | 延迟队列提取/对象筛选配套 |

---

## 9. 修复落地记录（DeepSeekCHAN）

以下为按本报告实施后的实际状态。第 6–7 节保留的是修复前基线与建议，不代表当前代码仍然如此。

### 9.1 扫描：从“名字像就列出来”改为带来源的对象清单

- `ResidualScanner.Capture` 只读采集候选；`ResidualScanner.Scan(snapshot)` 统一复检存在性与安全边界。兼容旧的 `Folders/Files/RegistryKeys/RegistryValues` 快照，但新流程使用 `Candidates: ResidueItem`，每项包含类型、精确位置、`Source`、`Confidence`、`Reason`、所属应用和 `IsRequired`。界面逐项显示判定依据，不再把启发式命中写成确定事实。
- **安装位置**：只在卸载登记项的 `InstallLocation` 真实存在、且通过删除策略时登记为必需对象。它是磁盘对象，不因安装目录仍存在就认定卸载必然失败；旧逻辑把“目录尚在”当卸载失败证据并立即强删，已去除。
- **AppData 等数据目录**：只在 Documents、Roaming、Local、ProgramData 四个根做有限层名称匹配；先精确层，命中后该根不再模糊扩散；支持“发布商目录/产品目录”的有界下钻和 Microsoft 保留子树剪枝；结果必须可删除才入队。没有采用全盘搜索、只读打开安装目录或删除整个厂商根。
- **快捷方式**：只读解析桌面（用户/公共）、开始菜单 Programs（用户/公共）、旧式 Quick Launch 的 `.lnk`；目标位于安装目录，或目标 exe 已不存在且文件名与登记主程序强一致时才建议清理；目标解析失败只允许文件名强匹配并标为中等证据；不执行快捷方式目标。
- **注册表**：HKCU/HKLM 的 64/32 位视图分开；`Software\Microsoft`、`Classes`、`Wow6432Node`、`Policies` 等执行剪枝；产品/厂商子键按精确优先与有限模糊匹配。另实现 App Paths（只处理与登记 exe 对应的键，按命令路径归属判断）、服务（ImagePath 归属，删除前仅尝试停止该服务）、文件关联（区分自有 ProgID 与共享 ProgID；共享的只移除指向本应用的 command 值/映射，不删除整个键）、静态右键处理器的 command 证据、AUMID 精确段匹配的通知设置、兼容性助手 Store 的单值删除。没有把直接 `Software\<产品名>` 等同于独占产品根，但这一层仍是名称证据，界面标为明确/建议核对而非数字签名证明。
- **真实来源**：主逻辑来自内嵌 x64 `geek64.exe`（BIN 505，映像基址 `0x140000000`），不是外层 x86 启动壳或 RT_STRING/XML 模板。原报告的地址可用于对照 IDA/Ghidra 证据。

### 9.2 清理与强制卸载：统一执行器，只有真实结果才计数

- 新增 `ResidueRemovalEngine`：先生成去重、后序排列的计划（注册表值→深层键→父键；文件→深层目录→父目录），再执行并逐项返回 `Removed / AlreadyAbsent / NeedsReboot / Failed / SkippedUnsafe / Cancelled`。支持取消令牌；进入取消状态后后续项不再执行。摘要分别统计实际删除、原本不存在、待重启、失败、安全拒绝，不再把 `Process.Start` 或“尝试删除”计为成功。
- 文件与目录：删除前再次做路径策略检查；清理只读/隐藏/系统属性，短暂重试；对目录联接/符号链接拒绝递归跟随，遍历时也不会穿过联接。父目录删除仅针对安装位置/已证实残留，不删除盘符、Windows、Program Files、ProgramData、AppData 根等受保护位置；这些边界测试通过。
- 注册表：只删指定值或已复检的键；删除后回读是否还存在。`DeleteSubKeyTree` 只作用于扫描器给出的具体产品子键/服务键等，不作用于整个注册表根。当前没有实现事务回滚或删除前导出备份，因此 UI 中“用户确认”和“逐项显示高/中证据”是必要安全闸门。
- 重启后删除仅用于文件系统对象：多次重试仍失败时用 `MoveFileExW(..., MOVEFILE_DELAY_UNTIL_REBOOT | MOVEFILE_WRITE_THROUGH)` 登记，并把真实登记成功的项单列为待重启；不会对注册表伪称有同样能力。本轮没有实际重启机器验证延迟删除，只审查调用并用隔离删除自测覆盖正常路径。
- `AppsEngine.ForceDeleteWithReportAsync` 现在做的是：在安装位置安全且存在时检查当前进程主模块路径是否位于该安装目录，命中才结束该进程树；随后复用同一扫描/清理引擎，返回包含真实 `Removal` 报告的结果。它不再是一句删除 ARP 的占位实现，也不声称能终止所有子进程或已脱离路径的进程。旧 `ForceDeleteAsync` 返回值保留兼容，外层可读取报告。
- `AppsWorkspace` 的残留对话框只把用户勾选项交给执行器一次；强制卸载的安装目录和卸载登记项标记为必需，过滤选择后仍必须进入计划；每个应用完成后重新加载列表。注意：当前实现会在用户取消勾选必需项时仍处理必需项，界面提示已明确这一点；尚无“回滚已删除项”的撤销栈。

### 9.3 验证与边界

- `dotnet build app/DeepSeekCHAN.App.csproj --no-restore -v minimal`：本项目编译通过，0 个错误；大量警告来自本地 UniGetUI/Rapr 等既有依赖或原有代码。新增的 i18n 键与中文/英文界面文案已补齐并随最后一次编译通过。
- 新增隔离自测 `analysis/ResidueSelfTest`（仅操作 `%LOCALAPPDATA%\Temp\DSHResidueSelfTest_*` 和临时 HKCU 测试键，不触碰真实应用）：**18/18 通过**。覆盖受保护路径拒绝、路径前后缀边界、计划去重与后序、只读隐藏系统文件删除、只读目录树删除、联接/符号链接不穿越、注册表单值删除保留同键其他值、注册表子树递归删除、取消后不执行、失败分类入口及系统目录拒绝删除。运行命令：`dotnet run --project analysis/ResidueSelfTest/ResidueSelfTest.csproj -v minimal`。
- **未覆盖/仍在范围内但未完成到 Geek 同等深度**：事务回滚、GUI 手工点击、更多第三方软件安装/卸载矩阵、多用户配置、MSIX/Store 特殊模型、完整 COM 自注册反注册、所有服务的重启策略，以及 Geek 其他扫描器/每项业务规则的全部字符串。当前实现是“带证据的保守修复版”，不是对 Geek 所有启发式或私有规则的逐指令克隆；其扩展点与已知边界应继续保留在文档和界面中，而不是用“已完全对齐”掩盖。迅雷实测覆盖见第 10 节。

---

## 10. 真机实测：迅雷的四轮清理与发现的两个缺陷

测试对象是本机实际安装的“迅雷”卸载登记项（ARP `HKLM32\...\Uninstall\迅雷`），不是测试夹具。真实清理不可逆；执行前已把命中注册表键原文导出到 `analysis/validation-xunlei/baseline-registry-backup/`，并拍摄修改前磁盘/注册表/服务/快捷方式基线。验证入口为 `analysis/XunleiValidation`，提权运行，调用产品代码自身的扫描与强制卸载引擎。

### 10.1 实测对照

| 轮次 | 证据 | 实际结果 |
|---|---|---|
| 修复前 | `baseline.json`、`force-delete-report.json` | 强卸后磁盘仍有约 1.60 GB 的迅雷程序文件、ProgramData 数据、Common Files 服务 DLL；残留扫描几乎看不到这些对象，保留了服务 DLL、服务键、COM/ProgID 与 HKCU 登记。随后用修复版才把它们识别出来。 |
| 修复后首轮扫描 | `round2-recheck-scan-initial.json` | 34 个命中：4 个目录、30 个注册表对象；包括 32 位视图中的卸载登记、`Windows\CurrentVersion\App Paths`、服务、文件关联以及 HKCU/HKLM 的 COM 登记。 |
| 修复后首轮执行 | `round2-force-delete-report-initial.json` | 删除 26 项、确认早已缺失 7 项、待重启 1 项、失败 0 项；只剩 `Program Files (x86)\Common Files\Thunder Network` 被仍运行的服务占用而进入延迟队列。 |
| 修复服务停止缺陷后 | `round3-force-delete-report-empty-shared-dir.json`、`round2-force-delete-report-initial.json` | 真实调用修复后的 `TryStopService` 后 `sc query XLServicePlatform` 为 `STOPPED`；重新扫描后直接删除该目录（含 `ServicePlatform\ *.dll`、`Plugins\*.dll`），待重启 0、失败 0。 |
| 修复空容器遗漏后 | `round4-force-delete-report-empty-shortcut.json`、`recheck-scan.json` | 快捷方式文件删除后，开始菜单残留 `迅雷软件\迅雷` 空目录树；修复发现规则后将其删除，随后冷扫描捕获 0、命中 0。 |

### 10.2 实测才暴露的问题与修正

1. **只删服务注册表键不等于停止服务。** `ResidueRemovalEngine` 把 `SERVICE_STOP=0x0020` 写成了 `SERVICE_START=0x0010`，`OpenService` 失败又被静默忽略；结果注册表中的服务项先消失，但 `XLServicePlatform` 进程仍在运行并锁住服务目录 DLL。现已使用正确权限，失败会在报告 `Warnings` 中明确记录。此问题单靠自测和静态审查未发现，由真实 DLL 占用复现。
2. **移除快捷方式文件后仍需处理空厂商目录。** 原修复版只报告快捷方式/文件，不报告只剩空目录的 `开始菜单\Programs\迅雷软件`。现新增 `DiscoverEmptyShortcutVendorContainers`：仅限用户/公共开始菜单 Programs 直属目录、名称必须通过严格的产品/厂商名判定、整棵子树必须只含普通目录且不含任何文件或重解析点；发现为中等证据并以目录对象后序删除，父目录及其空子目录一并清掉。
3. **结论**：修复版在真实迅雷上能完成第一轮大清理，但首版仍有“服务停止权限位错误”和“快捷方式空容器遗漏”两个实质缺陷；两者都由真机复核发现并修复。不能用 18 项隔离自测通过代替真实占用与服务生命周期测试。

### 10.3 实际重启后的只读核验

2026-12-21 22:33 对本机执行重启。重启完成后只读检查，证据见 `analysis/validation-xunlei/post-reboot-recheck-scan.json`：

- `Win32_OperatingSystem.LastBootUpTime = 2026-12-21 22:33:34`，核验时运行时间约 79 秒，确认是新启动的会话，不是仅重新查询旧状态。
- 迅雷安装目录、ProgramData 数据目录、Program Files / Program Files (x86) 的 Common Files 厂商目录、开始菜单 `迅雷软件` 空目录、原报占用的 `libcurl.dll` 路径全部不存在。
- `sc query XLServicePlatform` 返回 **1060：指定的服务未安装**；按名称/可执行路径搜索迅雷及 XLService 相关进程为 0。
- `PendingFileRenameOperations` 值已不存在；此前包含 13 条 Thunder Network 路径的延迟删除队列已被系统处理，目标目录不再有占用文件。
- 冷启动后再次提权调用修复版扫描器 `recheck-scan`，退出码 0，`captured=0, scanned=0`。至此，真机迅雷案例从扫描、停止服务、删除、延迟重命名到重启后复核闭环通过。
- 边界：这是一次真实的第三方应用案例，不是对所有软件的完备性证明；未做 GUI 手工点击、回滚、多用户矩阵；未识别的其他厂商私有藏匿位置仍只能依靠后续规则补充。

---

## 11. 重启后的反例：扫描器“零命中”不等于 Shell 命名空间已干净

### 11.1 用户复核与根因

第 10 节的重启、文件系统与服务闭环均属实，但“冷扫描 0 命中”只证明**扫描器当时认识的规则**没有命中，不能证明所有壳集成都已消失。2026-12-21 22:38，用户在“此电脑”中再次看到一个无图标的系统文件夹；只读检查确认还有四个迅雷留下的孤立注册项：

| 物理位置 | 作用 | 为什么此前漏掉 |
|---|---|---|
| `HKCU\Software\Microsoft\Windows\CurrentVersion\Explorer\MyComputer\NameSpace\{67486EAA-ED7F-4F84-82EB-26F23F57D690}` | “此电脑”命名空间扩展的挂载点，CLSID 实现已随卸载消失，Explorer 留下无图标/空白名称的项 | 旧 `DiscoverRegistry` 只沿产品/厂商/已识别类别名称查找，`MyComputer\NameSpace` 不在扫描面内 |
| `HKLM\SOFTWARE\Microsoft\Windows\CurrentVersion\Explorer\Browser Helper Objects\{004B0726-A010-4ABF-8556-FCDB7F1FCA1E}` | IE/WebBrowser 的 BHO 加载点 | 只识别文件关联和部分 COM，未检查 BHO 根容器下的 GUID 子键 |
| `HKLM\SOFTWARE\Classes\*\shellex\ContextMenuHandlers\ThunderPlayShell` | 所有文件的右键菜单处理器挂载点，指向的 CLSID 已不存在 | 旧 `DiscoverContextMenus` 先解析活 CLSID 服务器并检查安装目录；CLSID 已删时找不到归属，直接漏报 |
| `HKLM\SOFTWARE\Classes\Directory\shellex\ContextMenuHandlers\ThunderExt` | 文件夹右键菜单处理器挂载点，指向的 CLSID 已不存在 | 同上 |

这说明旧修复仍有两处结构性不足：**扫描范围只覆盖“还 resolver 得动的活扩展”**，以及**没有把卸载登记公开的厂商/产品身份用于识别孤立的壳挂载点**。Geek 的注册表递归可覆盖这些物理位置；给它“Geek 对齐”的标签也不能代替按真实残留类别逐项复核。

### 11.2 修复后的归属与安全边界

- `ArpAppInfo` 保留卸载项的 `URLInfoAbout`；`ResidualScanner.ScanPlan.OwnershipAliases` 从该公开网址提取域名标签（例如 `xunlei.com → xunlei`），与产品/发布商别名合并，并有停用词和长度限制。它不是把用户数据当规则，也不从任意网页正文学习名称。
- 新增 `DiscoverShellExtensionRegistrations`，覆盖“此电脑/网络/桌面命名空间、浏览器帮助对象、图标叠加处理器”；键名或默认值给出 GUID/标签。只有标签从词首匹配已确认的应用身份才纳入，例如 `XunleiBHO`、`ThunderPlayShell`、`ThunderExt`，不会用 `Thunderbird` 误命中 `Thunder`。
- `DiscoverContextMenus` 新增“孤立挂载点”分支：仅处理无子键的叶处理器、非 WOW6432Node 反射别名、标签通过身份匹配且其 CLSID 在所有用户/机器视图中确实缺失。若服务器还存在但属于外部/未知组件则保留；若仍有指向安装目录的可用命令证据，则按自有扩展高风险处理。不会为清挂载点而递归删除 `Classes`、整个 `shellex` 父键或共享 CLSID。
- 扫描与删除仍是两阶段：扫描只读地列出目标和证据；删除复用 `ResidueRemovalEngine`，注册表项只作用于指定叶键，逐项报告 `Removed` 并回读。

### 11.3 第二轮实机验证

- 隔离自测扩展到 **22/22 通过**，新增覆盖：孤儿迅雷命名空间命中、陌生 Contoso 命名空间不命中、活服务器位于安装目录且标签无关的高风险证据、外部 `shell32.dll` 活服务器即使标签相似也保留、BHO 需有可信应用身份才命中。
- 二次提权 `recheck-scan` 在真机恰好捕获 **4** 项，全部为中等证据的 `ShellExtension`，无其他误报。`recheck-execute` 报告 `真实删除 4 / 失败 0 / 跳过 0 / 待重启 0`，四项均为 `Removed`，消息为“注册表键及子键已删除”。
- 清理后再次提权扫描：`Captured=0, Scanned=0`；独立 `reg query` 查四个叶键均返回“找不到指定的注册表项或值”，BHO 根仍保留三个其他软件的 GUID。随后以只读 `Shell.Application.Namespace(17)` 枚举“此电脑”，返回恰为五个可见项：手机、系统 (C:)、存储 (D:)、系统 (X:)、存储 (Y:)，无空白名称项。
- 取证限制：清理后 CUA 对资源管理器访问审批超时，未能重新截取该窗口的屏幕图；结论依据独立注册表查询、产品扫描器复扫和 Shell 对象模型枚举，不伪称已做第二次截图。Explorer 若仍显示缓存图标，刷新窗口即可。
- 发布版本：**v1.0.3**。这是补上“孤立壳挂载点”之后的发布，不把第 10 节误写成终态；第 10.3 的“零命中”应连同本节一起阅读。

---

## 12. v1.0.4：磁盘清理中的“其他日志”和传递优化

本节与 Geek 的卸载残留管线分开记录：它修复的是磁盘清理页两个原有自定义动作，不改变第 1–11 节的逆向结论或卸载删除边界。

### 12.1 旧实现为什么不可用

- `NCOtherLogsCleanup` 旧实现虽然能被规则引用，但没有完成“真实枚举 → 可验证删除 → 实际释放量记账”的闭环；用户实机反馈该条目完全不工作。旧代码还保留了整卷目录遍历器，而 UI 执行状态在开始后仍显示“正在扫描”，结束后又被选择汇总覆盖，无法从状态判断是否真的执行。
- `NCDOCacheOnlineCleanup` 是占位名，未调用 Windows 官方传递优化接口；仅按几个候选目录是否存在判断适用性，既不能报告系统缓存的实际文件数/字节数，也不能保证清到服务管理的真实缓存。
- `CleanExecutor` 对自定义动作只认返回码，成功后直接把扫描估算 `CustomBytes/CustomItems` 加到报告；即使只是空占位或部分失败，也可能显示为已释放。

### 12.2 新实现

1. **其他日志：MFT 枚举，不再依赖桌面搜索索引。** `app/Rules/NtfsLogScanner.cs` 以管理员只读打开系统卷，使用 `FSCTL_ENUM_USN_DATA` 分批读取 USN 记录（缓冲 1 MiB、支持 USN v2/v3 布局），缓存文件引用号并用父引用低 48 位回溯到根记录 5，从 Unicode 记录名重建完整路径；限制 1024 层、拒绝断链或经过重解析点的路径。它是文件系统元数据查询，不是 Everything/Windows Search 索引，也没有引入任何第三方依赖。
2. **与旧清理范围对齐。** 文件按不区分大小写的 `.log` 后缀命中；目录只认名称恰为 `log` 或 `logs`（不区分大小写），命中目录后整棵统计文件数与逻辑长度，不再把其中的 `.log` 或嵌套 `LOG/LOGS` 重复列为独立目标。名为 `folder.log` 的目录不是日志目录，里面的普通 `.log` 仍单独命中。保留旧排除表：Windows 的 WinSxS、Installer、SoftwareDistribution、CBS/DISM 临时区、事件日志、WDI、DriverStore 等；ProgramData 的 USO、WER、Defender、ClickToRun 等；Program Files 的 WindowsApps；回收站、系统卷信息，以及每用户 WER、VisualStudio SettingsLogs、DBG、MigWiz。
3. **删除与记账。** `CleanOtherLogs` 对每个目标使用 Win32 扩展路径，文件调用 `File.Delete`、目录调用 `Directory.Delete(recursive)`；每个成功后才按该目标的实测字节/文件数累加，异常计入错误并继续其余目标。目录内部若有文件被占用可先删部分，但整个目录未删成功时不报为已释放。`CleanExecutor` 新增 `CustomCleanMetrics`：自定义清理只要报告了实测进度，就只累计成功的字节/条目；未提供实测的旧动作才沿用估算。UI 现在真实显示“正在清理…”以及最终删除数量、实际释放量或错误。
4. **传递优化：官方模块。** 新动作 `NCDeliveryOptimizationCacheCleanup` 用系统自带 `DeliveryOptimization` 模块：`Get-DeliveryOptimizationPerfSnap` 的 `Files`、`CacheSizeBytes` 累加作为探针和清理前后基线；有数据时调用 `Delete-DeliveryOptimizationCache -IncludePinnedFiles -Force`，释放量取清理前后非负差值。`Data.xml` 已移除旧占位和重复的静态目录项。

### 12.3 验证证据与边界

- 管理员权限运行隔离自检，最终结果为 `RESULT passed=18 failed=0`（`analysis/cleanup-selftest-final.log`）。新增检查包括：直接 `ordinary.log` 按真实长度 1234 统计；零字节大写 `zero.LOG` 保留条目；`.txt` 不纳入；嵌套 `alpha\LOG` 整目录包含其下所有普通文件（3456+4567=8023 B、2 文件）；外层目录内嵌套 `LOGS` 不重复；目录 `folder.log` 不当作日志目标但其内部文件命中；空 `logs` 为 0 字节/0 文件目标；382 字符超长 `Logs\long-name.log` 可测可删；测试目录恰好 6 个目标。生产清理器真实删除了这些临时目录/文件，报告为 5 个文件、16046 B，普通 `.txt` 保留。随后清理了调试中断留下的两份自检专属目录，最终再次确认 `ProgramData\DeepSeekCHAN.CleanupSelfTest_*` 为 0。
- 只读全卷审计（`analysis/cleanup-selftest-final.log`、早期明细 `analysis/nfts-targets-audit.tsv`）：最终管理员运行中 MFT 得到 203 个目标，其中 6 个为本次夹具体、197 个为真实系统目标；197 个中 58 个整目录、139 个独立文件，目录递归文件加独立文件合计 254 个；按扫描时逻辑长度约 201,930,469 B（约 192.6 MiB）。真实候选随程序写日志动态变化，且本版 **没有对真实日志执行删除**。审计确认清掉调试夹具后，这些都是旧口径会选中的真实路径，例如 `C:\Users\sango\AppData\Local\Temp\Diagnostics\ONENOTE\...\*.log`、OneDrive/PowerToys 日志、AMD 安装日志，以及 `C:\Windows\System32\wbem\Logs` 等空目录；它们不是新规则臆造的路径，但其中包含正在使用的应用/系统日志，清理前应核对，不能把“全部可清”理解为全部可安全删除。
- 管理员下真实传递优化探针：`Supported=True, Applicable=False, RequiresAdmin=True, Bytes=0, Items=0, Reason=`，即官方模块被成功调用，本机当前无缓存。自检用空缓存验证执行器不会把扫描估算冒充实际释放；由于本机缓存为空，**非空缓存的实际删除及前后差值路径未实测**，仅按系统 cmdlet 的契约实现。
- 调试期间管理员自检因脚本包装超时/中断曾留下两份 `ProgramData\DeepSeekCHAN.CleanupSelfTest_<guid>` 目录，均已按专属前缀严格匹配后清除并复核；它们只属于本次分析夹具，不是产品残留。常规执行和最终管理员回归均自动清理自身夹具。
- 发布版本：**v1.0.4**；归档与校验值见 `docs/RELEASE_NOTES.md`。

---

## 13. 同一 v1.0.4 更新：临时目录清理与默认勾选

本节与第 12 节属于同一次 v1.0.4 更新，合并发布，不单独递增版本号；它不改变 Geek 卸载残留逆向结论或删除边界。

### 13.1 规则与默认值的旧问题

- 旧 `CleanupItem.DefaultChecked` 直接等于 `Level == 1`，导致所有基础级条目自动选中，包括“系统还原点”“Nvidia 驱动安装包”；而“Windows 报告 / 日志 / 事件”实际是三个独立的 `Level=3` 条目，即使它们的界面分组是 Windows 系统相关。
- 旧规则没有独立的临时目录条目；`TMP`、`TEMP` 通常指向同一目录，若机械追加两条规则或动作会产生重复目标、重复字节甚至第二条删除报错。

### 13.2 新实现

- `CleanupItem.DefaultChecked` 改为解析 `Default="true"` 的只读属性，`DataRuleParser` 显式赋值。`tools/data/Data.xml` 只给六个所需条目加 `Default="true"`：Windows 报告、Windows 日志、Windows 事件、系统/程序崩溃 dump 文件、tmp/temp目录、不包含以上日志的所有日志。系统还原点和 Nvidia 驱动安装包保留原等级但不再默认选中。
- `Data.xml` 在“以前的 Windows 系统”之后、“缩略图缓存”之前加入 `tmp/temp目录`，Group 为 Windows 系统相关。唯一扫描规则含两个通用动作，分别以 `%TMP%`、`%TEMP%` 为根、查询 `*`；只枚举这两个根的直接子项，目录子项递归统计并整目录删除。根目录自身不在目标中。说明和警告明确内容会删除、正在使用的文件可能失败；`cleanup.en.json` 提供对应英文文案。
- `ScanEngine.AddGeneralTargets` 对命中的现有路径求规范化路径并去重：若已有目标等于它或是它的目录祖先，则跳过；若它是目录则先移除已被它覆盖的后代目标，再按整个目录统计。该去重覆盖同一根的两动作以及父子目录交叉，不依赖变量出现顺序。现有生产 `CleanExecutor` 对该规则删除文件与整目录，根目录保留。

### 13.3 验证与边界

- 规则隔离自测 `analysis/CleanupRulesSelfTest` 最终 **15/15 通过**（`analysis/cleanup-rules-selftest.log`）。覆盖规则总数40、相邻位置、六项默认与英文键；不同根、同根及两种父子顺序的计数与生产清理实测。真实删除只发生在测试自建的临时夹里，最后由测试与独立检查均确认无该夹具残留。
- 在真实环境只读扫描 `TMP`/`TEMP`（同为 `C:\Users\sango\AppData\Local\Temp`）得到约473个顶层目标、115,970个文件、5,776,120,393 B逻辑长度，未删除任何真实临时项；实时数字会随其他程序使用临时目录浮动。逻辑长度并非承诺可立即释放的物理空间，占用文件也可能失败。
- 与第 12 节一同作为 **v1.0.4** 发布；归档与校验值见 `docs/RELEASE_NOTES.md`。
