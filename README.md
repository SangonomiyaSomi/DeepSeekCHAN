# DeepSeekCHAN

DeepSeekCHAN 是一个 Windows 系统清理与硬件信息工具，界面为 WinUI 3（Fluent / Mica）自绘标题栏，参考 Dism++、WiseCare365、DriverStore Explorer、UniGetUI、O&O Defrag 等项目的功能与交互。

> 完全免费，禁止商用。

## 功能

| 模块 | 说明 |
|---|---|
| 首页 | 默认起始页，立绘 + 问候语 |
| 硬件信息 | CPU / 磁盘 / GPU 三页；CPU 分处理器、主板、内存、SPD 插槽；磁盘含 NVMe/ATA SMART 与 USB 桥接盘；GPU 按 GPU-Z 的显卡/传感器/高级页分节（AdvGeneral … AdvVulkan） |
| 碎片整理 | 三种后端：Windows（defrag.exe）、O&O Defrag（可选，需自备 O&O 文件）、DSH（自研 NTFS 搬簇引擎，7 种方法）+ 实时簇图 |
| 磁盘清理 | 基于 Dism++ 的 Data.xml，支持专家条目、差异引擎、CompactOS |
| 注册表清理 | 扫描并清理无效注册表项 |
| 驱动程序管理 | 基于 DriverStore Explorer 的驱动枚举/安装/删除/导出 |
| 应用程序管理 | 基于 UniGetUI 的多包管理器（WinGet / Scoop / Chocolatey / Npm / Pip / Cargo / …） |
| Windows 功能 / 更新 / 电源计划 | DISM 与系统接口封装 |
| 部署管理 / 映像管理 | 镜像部署与 ISO/ESD 相关操作 |
| 高级运行 | 以提权/指定用户身份启动程序 |

## 截图

| | |
|---|---|
| ![首页](docs/screenshots/home.png) | ![硬件信息](docs/screenshots/cpu.png) |
| ![GPU](docs/screenshots/gpu.png) | ![磁盘](docs/screenshots/disk.png) |

## 构建

要求：Windows 10 19041+ / Windows 11、.NET SDK 10（10.0.1xx 以上）、Windows App SDK。

本仓库不包含第三方上游源码（体积大且各有许可证）。构建前把两个上游仓库放到 `pro/` 下：

```powershell
git clone https://github.com/marticliment/UniGetUI.git pro/UniGetUI
git clone https://github.com/lostindark/DriverStoreExplorer.git pro/DriverStoreExplorer

dotnet build app/DeepSeekCHAN.App.csproj -c Debug -p:Platform=x64
```

输出：`app/bin/x64/Debug/net10.0-windows10.0.26100.0/DeepSeekCHAN.exe`（默认清单要求管理员）。

### 可选：O&O Defrag 引擎

`app/Assets/OODefrag/` 里的 O&O 二进制不随仓库分发（版权原因），详见该目录的 `README.md`。放好文件后，“整理程序”会出现 O&O Defrag 选项；否则只有 Windows 与 DSH。

## 目录结构

```
app/                   主程序（WinUI 3 工程）
  Assets/              图标、i18n、Data.xml、OODefrag(可选)
  Services/            业务逻辑（Defrag、Hardware、Rules、Drivers …）
  Views/               XAML 页面
  Rules/               清理规则解析
docs/                  逆向分析文档与截图
tools/data/Data.xml    Dism++ 清理条目数据源
icon/                  应用图标源文件
pro/                   第三方上游源码（git 忽略，需自行 clone）
```

## 致谢与许可

- 清理条目数据来自 [Dism++](https://github.com/Chuyu-Team/Dism-Multi-language)
- 包管理器逻辑来自 [UniGetUI](https://github.com/marticliment/UniGetUI)
- 驱动管理基于 [DriverStore Explorer](https://github.com/lostindark/DriverStoreExplorer)（GPL-2.0）
- 图标与立绘版权归原作者所有
- 本项目代码：个人使用免费，禁止商用；不提供任何担保。

详见 [LICENSE](LICENSE)。
