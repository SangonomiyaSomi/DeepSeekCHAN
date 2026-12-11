# OODefrag（可选组件）

本目录用于放置 O&O Defrag 30 的命令行与代理文件，使“整理程序”里出现 **O&O Defrag** 选项：

```
oodcmd.exe      O&O Defrag 命令行（30.5.1213）
oodcmdrs.dll    命令行资源库
oodag.exe       O&O Defrag Agent（服务端）
oodagrs.dll     Agent 资源库
license.json    许可信息（可选，用于自动恢复注册表）
registry.json   注册表备份（可选）
```

这些文件是 O&O Software GmbH 的版权组件，**不随本仓库分发**。请在你已获得 O&O Defrag 授权的机器上，
从安装目录 `C:\Program Files\OO Software\Defrag\` 复制 `oodcmd.exe` / `oodcmdrs.dll` / `oodag.exe` / `oodagrs.dll` 到本目录。

缺少它们时程序仍可正常使用：整理程序列表里只会显示 **Windows** 与 **DSH** 两个引擎。

## 许可与注册表

程序首次以 O&O 引擎整理前会自动：

1. 若 `registry.json` 存在且检测不到许可，按其中的备份写回 `HKEY_LOCAL_MACHINE\SOFTWARE\O&O`；
2. 若 `OODefragAgent` 服务不存在，用本目录的 `oodag.exe` 注册并启动（`LocalSystem`，随程序目录定位）。

`license.json` 含授权序列号，请勿提交到公开仓库。