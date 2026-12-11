# DeepSeekCHAN v1.0.0

首个公开发布版本。

## 下载

- `DeepSeekCHAN-win-x64-20261212.zip`（约 105.5 MB，自包含，无需安装 .NET / Windows App SDK）
- SHA-256: `591275BDAD53C12670CE788235D1B6388E49DED4877A42C7DF10868A04B3D3F4`

解压后直接运行 `DeepSeekCHAN.exe`（默认要求管理员权限）。

## 本版内容

### 首页
- 新增加载页，默认起始，立绘 + 问候语。

### 硬件信息
- CPU：处理器 / 主板 / 内存 / SPD 四段，按 CPU-Z 的字段与顺序排列（读不到的项留 —）。
- 磁盘：多盘横向并列；NVMe 走 Identify + SMART Log，ATA/SATA 与 USB 桥接盘走 ATA PASS-THROUGH（含 SAT），SMART 属性名按语言本地化。
- GPU：显卡 / 传感器 / 高级三页；传感器按 1.5 秒刷新；高级页按 GPU-Z 分节（General / AMD·NVIDIA BIOS / Resizable BAR / DLSS / WDDM / DXVA / DirectX 9–12 / OpenCL / CUDA / Vulkan）。

### 碎片整理
- 三种引擎：Windows（defrag.exe）、O&O Defrag（可选，需自备文件）、DSH（自研 NTFS 搬簇引擎，7 种方法）。
- 实时簇图（NTFS 位图 + $MFT 分类着色）、暂停/继续/停止、日志与进度。

### 其他
- 磁盘清理（Dism++ 条目，专家模式、差异引擎、CompactOS）、注册表清理、驱动管理、应用管理、Windows 功能/更新/电源计划、部署管理、映像管理、高级运行。
- 简体中文 / English 双语，i18n 键集一致。

## 已知限制

- O&O 引擎的二进制与许可证不随发布包含（版权原因），需按 `app/Assets/OODefrag/README.md` 自行放入；缺失时该选项自动隐藏。
- 部分硬件字段依赖厂商库或 MSR/PCI 配置空间，用户态读不到时显示 —（如 TDP、内存时序、Resizable BAR 尺寸、ASIC 质量）。
- 多显卡/独立显卡路径只在单 A 卡机器上验证过。

## 开发

见 README 的“构建”一节：需要自行将 UniGetUI 与 DriverStore Explorer 克隆到 `pro/`。