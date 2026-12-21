# DeepSeekCHAN — Windows 全能工具箱

[English](README.md) | **简体中文**

DeepSeekCHAN 是一个 **Windows All-in-One Toolkit（全能工具箱）**：磁盘清理、注册表清理、驱动管理、应用程序管理、Windows 功能/更新/电源计划、部署、映像、自研 NTFS 碎片整理引擎与详细硬件信息，全部集中在一个 Fluent（WinUI 3）界面里，配自绘 Mica 标题栏。

> 完全免费，禁止商用。

## 功能

| 模块 | 说明 |
|---|---|
| 首页 | 立绘 + 问候语的落地页 |
| 硬件信息 | CPU（处理器/主板/内存/SPD）、磁盘（NVMe 与 ATA SMART、USB 桥接盘）、GPU（显卡/传感器/高级，分节对齐 GPU-Z） |
| 碎片整理 | 三种引擎：Windows（defrag.exe）、O&O Defrag（可选，需自备文件）、DSH（自研 NTFS 搬簇引擎，7 种方法）+ 实时簇图 |
| 磁盘清理 | Dism++ 规则，支持专家条目、差异引擎、CompactOS |
| 注册表清理 | 扫描并清理无效注册表项 |
| 驱动程序管理 | 驱动枚举/安装/删除/导出（基于 DriverStore Explorer） |
| 应用程序管理 | 多包管理器（WinGet / Scoop / Chocolatey / Npm / Pip / Cargo …，基于 UniGetUI）；应用强制卸载与带来源证据的残留清理，覆盖文件、快捷方式、注册表及孤立的 Shell 扩展登记 |
| Windows 功能 / 更新 / 电源计划 | DISM 与系统接口封装 |
| 部署管理 / 映像管理 | 镜像部署与 ISO/ESD 相关操作 |
| 高级运行 | 以提权或指定用户身份启动程序 |

## 截图

| | |
|---|---|
| ![首页](docs/screenshots/home.png) | ![硬件信息](docs/screenshots/cpu.png) |
| ![GPU](docs/screenshots/gpu.png) | ![磁盘](docs/screenshots/disk.png) |

## 下载

从 [Releases](https://github.com/SangonomiyaSomi/DeepSeekCHAN/releases) 获取最新自包含版本，解压后直接运行 `DeepSeekCHAN.exe`（清单要求管理员）。

## 构建

要求：Windows 10 19041+ / Windows 11、.NET SDK 10、Windows App SDK。

第三方上游源码不随仓库分发（体积与许可证原因），先克隆到与本仓库同级的目录（工程引用是 ..\..\UniGetUI）：

```powershell
git clone https://github.com/marticliment/UniGetUI.git ..\UniGetUI
git clone https://github.com/lostindark/DriverStoreExplorer.git ..\DriverStoreExplorer

dotnet build app/DeepSeekCHAN.App.csproj -c Debug -p:Platform=x64
```

输出：`app/bin/win-x64/Debug/DeepSeekCHAN.exe`。

生成发布包：

```powershell
./scripts/build-release.ps1
```

### 可选：O&O Defrag 引擎

O&O 的二进制**不随仓库分发**。请从已授权的安装目录把 `oodcmd.exe`、`oodcmdrs.dll`、`oodag.exe`、`oodagrs.dll`（可选 `license.json` / `registry.json`）放到 `app/Assets/OODefrag/`，详见该目录的 README。缺失时 O&O 选项会自动隐藏。

## 目录结构

```
app/                  主程序（WinUI 3 工程）
  Assets/             图标、i18n、Data.xml、OODefrag（可选）
  Services/           碎片整理、硬件、规则、驱动等业务逻辑
  Views/              XAML 页面
docs/                 逆向分析文档与截图
img/                  图标与立绘
tools/data/Data.xml   Dism++ 清理条目数据源
scripts/              发布打包脚本
temp/                 本地临时脚本与截图（git 忽略）
```

## 致谢与许可

**项目团队**
- [SangonomiyaSomi](https://github.com/SangonomiyaSomi) —— 创意、方向与审核
- **DeepSeek Harness** —— 用于开发、测试与编写文档的编码智能体框架
- **DeepSeek-V4.1-Flash** —— 驱动该智能体的语言模型

> GitHub 的“贡献者”列表由 Git 提交作者生成，只能列出 GitHub 账号；未提交代码但参与协作的工具与模型在此致谢。

- 清理条目数据来自 [Dism++](https://github.com/Chuyu-Team/Dism-Multi-language)
- 包管理器逻辑来自 [UniGetUI](https://github.com/marticliment/UniGetUI)
- 驱动管理基于 [DriverStore Explorer](https://github.com/lostindark/DriverStoreExplorer)（GPL-2.0）
- 图标与立绘版权归原作者所有

本项目代码：个人使用免费，禁止商用，不提供担保。详见 [LICENSE](LICENSE)。
