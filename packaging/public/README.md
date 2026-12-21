# EitHost 2.0.25 · Windows x64

**English** · [简体中文](#简体中文)

## First run

1. On 64-bit Windows 10 or 11, run the GUI setup or extract the complete portable ZIP into a short, writable local folder. Start **EitHost.App.exe**. Keep the DLLs and `scripts` beside it. A system .NET SDK, Python and Docker are unnecessary for the GUI.
2. For local imaging, install **PyEIDORS 1.5.0 Windows x64 CPU** separately. The default backend folder is `%LOCALAPPDATA%\Programs\PyEIDORS-1.5`. You can paste it into the address bar of a folder picker.
3. In EitHost, open **Help → PyEIDORS guide → Select backend folder**. Confirm the trusted folder that contains `pyeidors.backend.json` and `runtime\win64`. Select **Windows CPU** if prompted. The host saves the selection after the worker passes its self-test.
4. To check imaging without hardware, open **PyEIDORS.exe → Reconstruct → View result**. Use round 549, both planes and five layers. The two measured planes are reconstructed separately. Interpolation supplies the intermediate layers.

## Moving, updating and removing

- Keep both installations separate. Do not use an archive viewer, a network share, a cloud folder or a protected system folder as a working directory. If a path is too long, use a shorter local folder.
- Close acquisition and the application first. Back up the entire `Data` folder, any external experiment roots and `%LOCALAPPDATA%\EitHost`. Keep each database with its recordings. Never copy these locations into a public repository.
- For a fresh installation choose an empty folder. After moving the solver, repeat step 3. If a previous override is active, check `EITHOST_RECONSTRUCTION_CONFIG` and `eithost.reconstruction.json` before retrying. The `.example.json` file is only a WSL template.
- To update an existing compatible EitHost installation in place, use the new portable ZIP and its verified updater. Keep a separate backup. Replace the two example paths below with absolute paths and run from a PowerShell console.

```powershell
$package = 'C:\EIT\New\EitHost-Windows-x64'
$installed = Join-Path $env:LOCALAPPDATA 'Programs\EitHost'
& (Join-Path $package 'scripts\update-eithost-install.ps1') -PackageDirectory $package -InstallRoot $installed
```

- The updater rejects unexpected files. If it stops, keep the original folder and install separately. Never clear an old installation to get past a check.
- To remove a portable installation, move your data and exports to safety first. Only remove the program files and the corresponding shortcuts. Per-user settings can be retained for the next installation.

## Optional hardware and runtimes

Live acquisition requires the matching hardware, vendor driver and configuration for this computer. No port, device ID or calibration is supplied. The USB2070 driver is obtained separately. See `THIRD_PARTY_NOTICES.md` and `LICENSE`. The optional neural worker needs its own environment and model. For `docker-pyeidors-1.5` use the backend archive with the Linux image and start Docker in Linux containers mode. Existing WSL packages use their own distribution and Linux path.

Only run trusted builds. These research tools are unsigned. Verify the downloaded file against the release checksums.

---

# 简体中文

## 首次使用

1. 在 Windows 10 或 11 x64 运行 GUI 安装程序，或将便携 ZIP 完整解压到可写的本地短路径。启动 **EitHost.App.exe**。保留同目录的 DLL 和 `scripts`。GUI 已带所需的 .NET 运行时。
2. 需要本地成像时，另行安装 **PyEIDORS 1.5.0 Windows x64 CPU**。后端默认位于 `%LOCALAPPDATA%\Programs\PyEIDORS-1.5`，可以把这个路径粘贴到文件夹选择窗口的地址栏。
3. 在 EitHost 打开 **帮助 → PyEIDORS 使用指南 → 选择后端目录**。确认可信的目录中有 `pyeidors.backend.json` 和 `runtime\win64`。如需选择运行环境，选 **Windows CPU**。自检通过后才会保存选择。
4. 无硬件时，打开 **PyEIDORS.exe → 重构 → 查看结果**，保留第 549 轮、上下两层、五层显示。两层实测数据分别反演，层间由插值生成。

## 迁移、升级与移除

- 两个程序分别安装。请使用可写的本地目录，避开压缩包内部、网络共享、云同步目录和受保护的系统路径。路径过长时改用更短的目录。
- 先结束采集并关闭程序。完整备份 `Data`、外部实验目录和 `%LOCALAPPDATA%\EitHost`，数据库与对应的采集文件一起保存。以上内容不要上传到公开仓库。
- 新安装请选择空目录。移动求解器后重新选择后端。如果旧配置仍然生效，检查 `EITHOST_RECONSTRUCTION_CONFIG` 及 `eithost.reconstruction.json`。随包的 `.example.json` 仅供 WSL 用户参考。
- 对兼容的旧版就地更新时，使用新便携 ZIP 内的校验更新脚本。按上方 PowerShell 示例，将 `$package` 设为新解压目录，`$installed` 设为原程序目录。遇到未知文件导致更新中止时，保留原目录并分开安装。
- 移除前先将数据和导出文件保存到其他位置。仅移除程序文件与相应快捷方式，可保留用户设置供下次使用。

## 硬件和可选环境

实时采集需要匹配的设备、厂商驱动和本机标定。请自行选择端口和设备。USB2070 驱动需另行获取，第三方条款见 `THIRD_PARTY_NOTICES.md`。神经网络功能需要单独配置环境和模型。使用 `docker-pyeidors-1.5` 时请下载带镜像的后端并启动 Linux 容器模式的 Docker。旧 WSL 后端继续使用各自发行版和 Linux 路径。

本研究软件未签名。请从可信来源下载并核对发布页的校验值。
