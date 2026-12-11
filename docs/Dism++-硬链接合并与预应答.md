# Dism++：硬链接合并与预应答（只读分析）

> 分析对象：Dism++ 10.1.1002.1B x64（D:\Somi\OneDrive\Program\Dism++ v10.1.1002.1B x64\Dism++x64.exe）
> 数据来源：Dism-Multi-language 仓库（Data.xml、Languages、帮助文档、UpdateHistory）、Config/default.ui.zip、Config/Data.zip、本机注册表实测、exe 静态反汇编。
> 注意：Dism-Multi-language 仓库不含 Dism++ 主程序源码，主程序闭源；以下二进制结论来自只读反汇编，未运行合并操作。

## 1. “空间回收 → 硬链接合并（较慢）”的作用范围

### 结论

只作用于**当前会话的根卷**，不是所有硬盘和分区。

- 在线运行 Dism++ 时，会话根就是 Windows 所在分区（通常 `C:\`），所以实际只处理 C 盘。
- 在 PE 下对离线系统操作时，会话根是目标 Windows 分区（盘符可能是 D:、E: 等，取决于 PE 分配），仍然只有那一个卷。
- 挂载 WIM/ESD 处理时，会话根是挂载目录，合并只发生在承载该挂载目录的卷内。
- 硬链接不能跨卷，因此“同卷内合并”是技术上的必然，程序也没有跨卷枚举。

### 证据

1. `Data.xml`（仓库与运行期 Data.zip 内容一致）第 1159–1168 行：
   `#硬链接合并（较慢）` 的 Activate 只有 `<Custom ProcName="DismHardLinkMerge"/>`，没有卷列表、没有 RootPath 参数。
2. 同文件第 757–771 行：`#硬链接备份` 用 `%SystemDrive%\$HardLinkBackup` 检测备份，说明备份固定放在系统盘根目录，设计上就假定只处理一个卷。
3. 导入表没有 `FindFirstVolumeW`、`GetLogicalDriveStringsW`、`GetLogicalDrives`（也就没有“枚举所有卷”的能力）；只有 `GetVolumePathNameW`、`GetDriveTypeW` 等单卷 API。
4. 导出函数 `DismHardLinkMerge`（RVA 0x21d00）实现：
   - 从会话对象偏移 +8 取根路径，`RtlDosPathNameToNtPathName_U` → `NtOpenFile` → `ZwQueryDirectoryFile` 递归；
   - 递归时跳过 `System Volume Information`、`Recovery`、`Users`、`Boot` 等目录名；
   - 没有任何卷枚举或盘符循环。
5. UpdateHistory：2017-03-17 记录“硬链接合并屏蔽 WindowsApps 目录”，2018 年记录修复打印机驱动问题，都是 C 盘系统目录场景；从未提到多盘。

### 实操提醒

- 合并前会把被替换的原文件备份到 `%SystemDrive%\$HardLinkBackup`（在线系统即 `C:\$HardLinkBackup`），回滚依赖它，不要删。
- 它仍会改写 C 盘上大量系统文件为硬链接（WinSxS、驱动仓库、Program Files 等），有破坏系统功能的风险；“较慢”是因为要全盘哈希比对。
- 跳过 Users/Recovery/Boot/System Volume Information（以及 WindowsApps），但**不排除** Program Files、Windows 等其他目录。
- 对“只清理 C 盘”的预期是安全的；对 D/E 盘上的重复文件不会被处理。

## 2. 部署功能 → 预应答

### 本质

不是编辑 `unattend.xml`，而是写 Windows Setup 的 **FirstBoot 命令表**：
`HKLM\SYSTEM\Setup\FirstBoot\<阶段>`。Windows Setup 的 SetupPlatform 在部署的对应阶段读取并执行这些命令（Dism++ 10.1.5.7 新增，等效 DISM 的 IBSProvider.dll）。

### 注册表结构（本机实测）

`reg query HKLM\SYSTEM\Setup\FirstBoot /s` 得到：

```
HKLM\SYSTEM\Setup\FirstBoot\Cleanup
HKLM\SYSTEM\Setup\FirstBoot\OnError
    0    REG_SZ    %SYSTEMDRIVE%\$WINDOWS.~BT\Sources\SetupPlatform.exe /onerror
HKLM\SYSTEM\Setup\FirstBoot\PostOOBE
HKLM\SYSTEM\Setup\FirstBoot\PostSysPrep
HKLM\SYSTEM\Setup\FirstBoot\PreOOBE
HKLM\SYSTEM\Setup\FirstBoot\PreSysPrep
```

- Dism++ 只暴露四个：`PreSysPrep`、`PostSysPrep`、`PreOOBE`、`PostOOBE`（UI 中写作 PreOobe/PostOobe，注册表不区分大小写）。
- 每条命令是子键下的一个 `REG_SZ`，值名从 `0` 开始递增（`0`、`1`、`2`…），执行顺序即值名顺序。
- `OnError` 里系统自带的 `0 = ...SetupPlatform.exe /onerror` 就是活例子。
- 四个键默认就是空的；安装完成的系统通常也没有待执行项。

### Dism++ 的写入方式

导出函数 `IbsSetFirstBootCommandLine`（RVA 0x2df74）：

- 参数：rcx=会话对象，edx=阶段 0..3（≥4 直接拒绝），r8=命令行（空则拒绝）；
- 拼出 `System\Setup\FirstBoot\` + 阶段名，再以 `HKEY_LOCAL_MACHINE`（0xFFFFFFFF80000002）、访问掩码 `0x20006`（KEY_QUERY_VALUE|KEY_SET_VALUE|KEY_WOW64_64KEY）打开键；
- 用 `%d` 生成值名，循环写入/读取 REG_SZ；
- 注册表访问经由会话对象的接口（rcx+0x70 的 vtable），因此在线系统写本机，离线映像写映像里的 SYSTEM hive。

### 界面结构（default.ui.zip → IBSProvider.xml）

- 左侧 TreeView 四项：PreSysPrep / PostSysPrep / PreOobe / PostOobe；
- 底部：输入框 `Cmd`（提示“请在此输入需要添加的命令”）+ 按钮 `添加`、`上移`、`删除`；
- 添加后命令按编号排列，上移/删除调整顺序或移除。

### 四个阶段对应的时间点

| 阶段 | 含义 |
|---|---|
| PreSysPrep | 第一次启动 SysPrep（generalize）之前 |
| PostSysPrep | SysPrep 运行之后、进入 specialize/OOBE 之前 |
| PreOOBE | OOBE 开始之前 |
| PostOOBE | OOBE 完成之后 |

### 用法（Dism++ 中的操作步骤）

1. 打开“部署功能 → 预应答”，左侧选择阶段（默认 PreSysPrep）。
2. 在输入框输入一条完整命令行，例如 `cmd /c D:\oem\setup.cmd >> C:\oem.log 2>&1`。
3. 点“添加”；重复添加多条，顺序就是执行顺序。
4. 选中某条，用“上移”调整顺序，用“删除”移除。
5. 确定后写入目标系统的 SYSTEM 注册表；系统按该阶段首次启动时由 SetupPlatform 执行。

### 注意事项

- 它**不是开机启动项**：已安装好的系统日常重启不会执行；只在 Setup/SysPrep/OOBE 部署流程中生效。
- 命令在部署环境执行，尽量用绝对路径、非交互方式，并自行重定向日志。
- 目标系统里必须已存在被调用的脚本/程序；可以先用 Dism++ 释放映像，再把文件放进去。
- 重写版若支持离线映像，需要 `RegLoadKey`/`RegUnLoadKey` 加载映像的 SYSTEM hive，并注意 32/64 位注册表视图。
- 命令为空时不要添加；Dism++ 会提示“请输入一条命令”。

## 3. 对 DeepSeekCHAN 重写的启示

- 硬链接合并：C# 可用 `CreateHardLink` + 按文件哈希分组实现，但属于高风险系统改写。建议第一版保留、默认藏在专家模式并加二次确认；或只允许用户选择目录。回滚备份目录要显式展示。
- 预应答：UI 很小，WinUI3 直接做“四阶段列表 + 添加/上移/删除”，底层读写 `HKLM\SYSTEM\Setup\FirstBoot`；离线模式加载 hive 即可。
- 额外发现：`default.ui.zip` 里还有 `RegClean.xml`，说明 Dism++ 本身已有“注册表清理”视图（全选/反选/默认/还原/扫描/清理），但 Data.xml 中没有对应规则，规则应内置在 exe。后续做“注册表清理及整理”时，可对照它的交互，再决定用 WRC 的规则还是自建。
