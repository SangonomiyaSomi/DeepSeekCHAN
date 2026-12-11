# O&O Defrag 原生逐簇移动引擎逆向记录

日期：2026-12-10。目标：O&O Defrag 30.5 Build 1213（.NET 8）与 32.1 Build 26138（.NET 10）。
本记录只基于工作区内的二进制、导入表和静态反汇编，不是完整动态调试结论。

## 1. 文件与职责

| 版本 | 文件 | 观察 |
|---|---|---|
| 30 | `30\oodag.exe` | 主程序/服务侧，导入 `NtCreateFile`、`NtOpenFile`、`NtReadFile`、`NtWriteFile`、`NtFsControlFile`、`NtDeviceIoControlFile`、`DeviceIoControl` |
| 30 | `30\oodjobd.dll` | Job/卷选项代理，导入主要是 Win32 文件 API；没有直接 DeviceIoControl |
| 30 | `30\oodjobdr.dll` | 资源/驱动侧组件，体积 2.0 MB |
| 32 | `32\oodag.exe` | 同样的 NT 系统调用集合；整体代码重构 |
| 32 | `32\oodjobd.dll` | 体积从 5.4 MB 降到 2.9 MB |
| 32 | `32\oodjobdr.dll` | 从 2.0 MB 降到 1.15 MB |

两版托管层都通过 `oodjobs` 协议提交作业；`JobVolumeOptions.Version=6`，JOB_* 枚举一致。
托管层不直接移动簇，只发送 `JOB_ZONE_DEFRAGMENTATION_METHOD` 等选项并接收状态/位图。

## 2. 静态反汇编证据

`dumpbin /disasm` 在 30/32 的 `oodag.exe` 中都找到：

- `mov dword ptr [rsp+28h],90064h`：NTFS 卷数据控制码（FSCTL_GET_NTFS_VOLUME_DATA）。
- `mov dword ptr [rsp+28h],9006Fh`：卷位图控制码（FSCTL_GET_VOLUME_BITMAP）。
- `mov edx,90064h`：另一处卷数据请求。
- 字符串：`\\?\Volume{`、`\Device\HarddiskVolume%u`、`\Device\HarddiskVolumeShadowCopy`、`$Bitmap`、`$MFTMirr`、`$Extend\$UsnJrnl`。
- 类名：`CVolumeBitmapStl`、`VVolumeBitmap`、`CBlockBitmap`、`CBlockHistogram8/16/32/64`、`CFullClusterView`、`CSmallClusterView`、`RUN_PHYSICAL_CLUSTER_MAP`、`run@compressed@runlist`。

未在静态反汇编中直接找到 `0x90080`（`FSCTL_MOVE_FILE`）立即数。可能通过 `NtFsControlFile` 的运行时计算/间接常量发出，或使用原始 NTFS 读写/其他控制路径；没有动态跟踪不能断言。

## 3. 可推断的处理流程

1. 打开卷设备（`\??\Volume{GUID}` 或 `\Device\HarddiskVolumeN`）。
2. 读取 NTFS 卷数据、`$Bitmap`、`$MFT`/`$MFTMirr`、USN 日志；构建卷级簇位图。
3. 通过文件记录/检索指针（VCN→LCN）建立“文件→物理簇”映射，区分已分配、空闲、混合/碎片、分页文件、MFT、元数据、文件夹等类别。
4. 按 Job 的 zone 策略（PROGRAM_FILES=按名称、USER_DATA=按最后访问、RARELY_USED=空闲空间）选择目标 LCN 区间和文件顺序；把碎片文件的簇搬到连续空闲区，同时尽量不碰锁定/元数据/MFT 区域。
5. 移动本身是卷级操作，而不是简单 `MoveFile`；可能调用 `FSCTL_MOVE_FILE` 或通过 NTFS 控制/读写完成。移动前后更新簇图和统计（文件数、碎片数、碎片率、Before/After ClusterView）。
6. 结果通过 `MSG_BLOCK_INFO`、`ClusterSnapshot`、`ClusterFileList`、`DEFRAG_FILELIST` 等协议消息回传 UI。

## 4. 30 → 32 的差异

- 托管架构拆分：30 的单一大 `OOSoftware.Defrag.Shared.dll` → 32 的 Client/Lib/Core/ReportReader/Tools。
- .NET 8 → .NET 10；oidjobd/oodjobdr 体积明显缩小。
- Job 协议枚举从 `V29` 变为 `V2025_1`；方法集合、zone 默认值、JobVolumeOptions.Version=6 未变。
- 静态证据没有显示逐簇算法改变；无法从体积断言“算法重写”。

## 5. 结论与限制

- 已确认原生层确实读取 NTFS 卷位图/MFT 类信息，并在卷级执行簇移动，不是整文件复制。
- 未拿到完整的 FSCTL 调用序列、簇选择排序伪代码或回滚细节；闭源、无符号、控制码间接，需要动态跟踪（API Monitor/ETW/Procmon on VHD）才能继续。
- 因此 DeepSeekCHAN 当前不伪造 O&O 原生算法，而用 Windows `defrag.exe` 做安全近似；UI 层保留 O&O 的方法名/zone 语义。

## 6. 后续可执行验证

1. 在 VHD 上运行 O&O，用 API Monitor 过滤 `NtFsControlFile`/`DeviceIoControl`，抓取实际控制码和输入结构。
2. 对比移动前后 `$Bitmap` 与文件 LCN 列表，验证目标区间选择策略。
3. 若需要自行实现，使用 `FSCTL_GET_VOLUME_BITMAP`、`FSCTL_GET_RETRIEVAL_POINTERS`、`FSCTL_MOVE_FILE`，并只在测试 VHD 上验证。
## 7. 2026-12-10 补充：IDA 9.5 静态复核与全量常量扫描

使用 IDA Professional 9.5 的 `idat.exe -A -S<script.py>` 无头批处理，对 `pro\OO Defrag\32\oodag.exe`（4,017,256 字节，SHA-256 `E531AE4D38ED7EEAE9F55C1C113A75B6FC55454BC0DC588DE5A0D7CCC699B1AA`）扫描控制码立即数，并对命中函数做 Hex-Rays 反编译。

| 观察对象 | 结果 |
|---|---|
| `oodag.exe` 中 `NtFsControlFile` 调用点立即数 | `0x90074`、`0x90068`（6 处）、`0x900FC`（输入长度 `0x18`）、`0x98208` |
| `0x90080`（`FSCTL_MOVE_FILE`） | `oodag.exe` 内 0 次 |
| `pro\OO Defrag\32` 顶层全部 exe/dll | 0 次 |
| 本机安装目录 `C:\Program Files\OO Software\Defrag`（含 oodcmd/oodcnt/oodguirs/oodpeo.ocx/oorwiz4/oosu 等） | 仅 `Microsoft.Windows.SDK.NET.dll` 命中 2 次（Win32 元数据常量），其余 0 次 |
| `oodjobd.dll` / `oodjobdr.dll` 中 `NtFsControlFile`、`DeviceIoControl`、`FSCTL`、`OODefrag`、`\Device\` 字符串 | 计数均为 0 |
| 已安装服务 `OODefragAgent`（LocalSystem） | 指向 `C:\Program Files\OO Software\Defrag\oodag.exe`（3,929,392 字节，与 pro\32 副本不是同一构建） |
| 驱动文件 | 安装目录与 `C:\Windows\System32\drivers` 下均无 `oo*.sys` |

`oodjobd.dll`（2,915,944 字节）与 `oodjobdr.dll`（1,150,568 字节）的 CLR 头非零，是托管/混合程序集，本身不做卷级控制调用；`0x90080` 四字节在这些二进制中同样为 0 次。

结论修正：用户态 O&O 二进制里没有 `FSCTL_MOVE_FILE` 字面量。移动要么通过运行时拼装的控制码（例如经 `NtFsControlFile` 包装函数按参数计算）发出，要么走其它 NTFS 路径。静态证据无法继续定位，需要动态跟踪（API Monitor / ETW / Procmon，最好在 VHD 上）才能拿到实际的 FSCTL 序列、输入结构和回滚逻辑。

## 8. 对本项目实现的启示（DeepSeekCHAN 碎片整理）

`src\DeepSeekCHAN.App\Services\Defrag\NtfsClusterMap.cs` 采取与 O&O 同源但更保守的只读方案：

1. `CreateFileW("\\\\.\\C:")` 打开卷，`ReadFile` + `OVERLAPPED` 绝对偏移读取引导扇区与 `$MFT`。
2. 解析 `$MFT` 的运行表（11 段、548,289 簇）逐条读取 FILE 记录，按 `$FILE_NAME` / `$DATA` 区分文件、目录、分页文件、压缩、碎片（数据运行段 > 1）、MFT/Meta。
3. `FSCTL_GET_VOLUME_BITMAP` 取卷位图（缓冲区偏移 8 是 `BitmapSize`，偏移 16 起是位图数据，bit 1 = 已分配），把 98,536,642 个簇压成 180×110 块。
4. C: 实测：2,193,152 条记录、1,707,095 个文件、350,835 个目录、40,029 个碎片文件、12,960,376 个碎片簇（占已用 18.0%），与 WMI `Win32_Volume.DefragAnalysis` 的 1,211,882 文件 / 40,918 碎片文件 / 3.38% 互相印证。
5. 真正执行仍交给 Windows `defrag.exe`（`/O`、`/D`、`/X`、`/K`），不伪造 O&O 的原生簇移动。
