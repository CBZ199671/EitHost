# EitHost

[English](README.md) · [版本说明](RELEASE.zh-CN.md) · [安装与更新](packaging/public/README.md#简体中文) · [后端兼容性](docs/PyEIDORS-Compatibility.zh-CN.md)

EitHost 是面向电阻抗成像的 Windows 上位机，支持 USB2070 采集卡、DDS 控制器、HDF5 采集记录、SQLite 实验索引、实时成像、归档回放和导出。此次 2.0.25 配套版集成 PyEIDORS 1.5 后端选择功能。可通过 **帮助 → PyEIDORS 使用指南** 确认配套入口。

## 在 Windows 安装

1. 从 [EitHost 发布页](https://github.com/CBZ199671/EitHost/releases) 下载 **Windows x64 Setup**，以当前用户安装，从开始菜单启动。也可将完整便携 ZIP 解压到本地可写目录，双击 `EitHost.App.exe`。
2. 需要物理重构时，另行安装 [PyEIDORS 1.5.0 Windows CPU](https://github.com/CBZ199671/PyEIDORS/releases/tag/v1.5.0)。打开 **帮助 → PyEIDORS 使用指南 → 选择后端目录**，确认 `%LOCALAPPDATA%\Programs\PyEIDORS-1.5` 或选择含 `pyeidors.backend.json` 的可信目录。自检通过后保存选择。
3. 无硬件时，打开 **PyEIDORS.exe → 开始重构 → 查看结果**。第 549 轮保留上下两个实测平面，在两者之间计算三个稳定插值层。切换“原始单元”可查看单元值。勾选“复现旧插值”可比对历史五层。独立三维示例使用仿真测量。

二维实时成像与回放使用面积加权的共享节点和单元内连续插值。伪三维使用相同的网格拆分与边界判定。支持的后端会记录插值模式和邻域数，回放按归档中的计算结果显示。

GUI 自带 Windows 10/11 x64 所需的 .NET 运行时。本机 CPU 版无需另装 Python、WSL 或 Docker。可选 `docker-pyeidors-1.5` 需要带镜像的后端包和 Linux 容器模式的 Docker。使用旧 WSL 后端或扩展原生后端时请阅读[兼容性说明](docs/PyEIDORS-Compatibility.zh-CN.md)。神经网络功能另需相应环境和模型。

## 实验与硬件

可使用[公开归档](https://doi.org/10.17632/jpmshx9kkh.2)进行回放。请保留实验索引与采集文件原有的相对目录。更换实验数据前核对激励模式、帧顺序、网格及参考配置。查看归档结果无需采集硬件。实时采集需要厂商驱动、本机端口和标定。

切换运行环境或更新前先结束采集，备份 `Data`、外部实验目录及 `%LOCALAPPDATA%\EitHost`。便携版与安装版各放一个目录。移动求解器后重新选择路径。原路径属于其他电脑时，请检查用户设置和 `EITHOST_RECONSTRUCTION_CONFIG`。随包示例 JSON 仅用作 WSL 模板。恢复与便携版就地升级方法见[安装说明](packaging/public/README.md#简体中文)。

## 从源码包构建

在 Windows x64 的源码根目录打开终端，准备 `global.json` 指定的 .NET 10 SDK（10.0.301 或兼容的后续 .NET 10 功能带）。首次还原需要访问 NuGet 或已有匹配缓存。使用已发布的 GUI 无需安装 SDK。

```powershell
dotnet --version
dotnet build .\EitHost.slnx -c Release
dotnet test .\tests\EitHost.Tests\EitHost.Tests.csproj
```

测试覆盖后端选择、协议处理及 HDF5 中文路径读写。另有两项使用真实后端的可选测试。可将 `EITHOST_TEST_CPU_ROOT` 设为已安装的 CPU 版目录。测试 Docker 切换时，另将 `EITHOST_TEST_PYEIDORS15_ROOT` 设为已解压的带镜像版本，并启动 Docker。仅选择可信后端。

## 生成独立分发包

从源码根目录执行。每次使用新的输出目录。打包脚本生成自包含程序，验证 HDF5、内置字体和 ZIP，解压后再次自检。若要生成安装程序，请准备带英文和简体中文语言文件的 [Inno Setup 7.1.1](https://jrsoftware.org/inno-setup/downloads)。

```powershell
$artifacts = Join-Path $PWD 'dist\gui'
powershell.exe -NoProfile -ExecutionPolicy Bypass -File .\scripts\package-eithost.ps1 -OutputDirectory $artifacts -ZipOnly
if ($LASTEXITCODE) { throw 'GUI packaging failed' }
$zip = (Get-ChildItem -LiteralPath $artifacts -Filter '*.zip' -File).FullName
$iscc = (Get-Command ISCC.exe).Source
& .\packaging\setup\build-setup.ps1 -Archive $zip -OutputDirectory $artifacts -Iscc $iscc
```

如编译器不在 PATH，直接将 `$iscc` 设为实际路径。安装程序支持 `/PORTABLE=1`，可在新空目录中测试解包，无快捷方式或卸载注册。不传 `-OutputDirectory` 时，打包脚本将原位更新 `release\EitHost-Windows-x64`。不要将日常安装目录、本地验证日志或用户数据放进公开附件。

## 许可

项目代码见 [LICENSE.txt](LICENSE.txt)。厂商 DLL、内置字体和运行时组件见 [THIRD_PARTY_NOTICES.md](THIRD_PARTY_NOTICES.md)。USB2070 驱动需向厂商另行获取。本次程序未签名。
