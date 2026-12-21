# EitHost 2.0.25 · PyEIDORS 1.5 配套版

[English](https://github.com/CBZ199671/EitHost/blob/v2.0.25-pyeidors.1.5.0/RELEASE.md)

本版可直连 PyEIDORS 1.5 Windows CPU 后端，内置中英文使用指南。程序版本为 **2.0.25**。

## 成像与回放

- 默认使用稳定三邻域克里金插值。实测二维场保留原值，伪三维中间层由后端估计。
- 二维实时、回放与伪三维共用连续着色规则，统一四边形拆分和三角形共边判定，避免漏绘。
- 回放在归档提供元数据时显示插值模式与邻域数。历史归档保持原样。

## 下载

| Windows 10/11 x64 | 文件 |
| --- | --- |
| 当前用户的 GUI 安装包 | `EitHost-2.0.25-PyEIDORS-1.5.0-Windows-x64-Setup.exe` |
| 完整 GUI 便携包 | `EitHost-2.0.25-PyEIDORS-1.5.0-Windows-x64.zip` |
| 源码、测试和构建脚本 | `EitHost-2.0.25-PyEIDORS-1.5.0-Source.zip` |

安装包和便携包二选一。GUI 自带 .NET 运行时。请保留 `EitHost.App.exe` 同目录的 DLL 和脚本。连接采集硬件时需要另外安装驱动。USB2070 厂商动态库及其他第三方组件沿用各自许可。

## 接入求解器

1. 另行安装 [PyEIDORS 1.5.0 Windows CPU](https://github.com/CBZ199671/PyEIDORS/releases/tag/v1.5.0)。此路线无需另装 Python、Docker、WSL 或 GPU 环境。
2. 打开 EitHost，选择 **帮助 → PyEIDORS 使用指南 → 选择后端目录**。默认安装可确认 `%LOCALAPPDATA%\Programs\PyEIDORS-1.5`，自定义安装则选择含 `pyeidors.backend.json` 和 `runtime\win64` 的目录。自检通过后才会保存。
3. 无硬件时，可打开 **PyEIDORS.exe → 开始重构 → 查看结果**，检查第 549 轮的两个实测平面和五层伪三维插值显示。独立三维 API 示例采用仿真数据。

## 兼容性

- HDF5 文件名按 UTF-8 传入底层库。打包自检会在含中文等字符的路径写入、重新打开并回读数据。建议使用层级较浅的本地可写目录。
- 兼容的旧 WSL 后端保留各自的发行版、启动命令和网格。选择 `docker-pyeidors-1.5` 时需要 Linux 容器模式的 Docker 及带镜像的后端 ZIP。后续原生后端需符合兼容协议并单独验证。
- 更新前先结束采集，关闭程序，备份 `Data`、外部实验目录和 `%LOCALAPPDATA%\EitHost`。保留旧便携目录。安装版可在 Windows 的“已安装的应用”中管理。便携版就地升级方法见[随包说明](https://github.com/CBZ199671/EitHost/blob/v2.0.25-pyeidors.1.5.0/packaging/public/README.md#简体中文)。
- 本研究软件未签名。请从可信来源下载并核对 `SHA256SUMS.txt`。连接实际设备时需要在本机配置端口、驱动和标定。
