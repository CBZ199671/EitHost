# EitHost

[简体中文](README.zh-CN.md) · [Release notes](RELEASE.md) · [Install and update](packaging/public/README.md) · [Backend compatibility](docs/PyEIDORS-Compatibility.md)

EitHost is a Windows desktop application for electrical impedance tomography. It connects USB2070 acquisition cards and DDS controllers, stores recordings in HDF5 with an SQLite catalog, and supports real-time imaging, archive replay and export. This 2.0.25 build integrates a selectable PyEIDORS 1.5 backend. Look for **Help → PyEIDORS guide** to identify the paired build.

## Install on Windows

1. Download the **Windows x64 Setup** from [EitHost Releases](https://github.com/CBZ199671/EitHost/releases). Run it as the current user. The Start menu entry opens the GUI. Alternatively, extract the complete portable ZIP and open `EitHost.App.exe`. Use a writable local folder.
2. For physical reconstruction, install [PyEIDORS 1.5.0 Windows CPU](https://github.com/CBZ199671/PyEIDORS/releases/tag/v1.5.0) in a separate directory. Open **Help → PyEIDORS guide → Select backend folder**. Confirm `%LOCALAPPDATA%\Programs\PyEIDORS-1.5` or select the trusted folder with `pyeidors.backend.json`. The selection is saved after a successful self-test.
3. For a hardware-free example, open **PyEIDORS.exe → Reconstruct → View result**. Round 549 preserves both measured planes and interpolates three interior planes. Choose **Raw cells** to inspect the numerical field or **Legacy Kriging** to compare the historical five planes. The independent 3D demo uses simulated data.

Live and replay images interpolate area-weighted node values continuously. The 2D and pseudo-3D views share triangulation and edge rules. Where the backend records the interpolation mode and neighborhood size, replay identifies them and preserves the archived field.

The GUI is self-contained for Windows 10/11 x64. Users of the native CPU package need no system Python, WSL or Docker. The optional profile `docker-pyeidors-1.5` uses the image bundle and Docker in Linux containers mode. See the [compatibility table](docs/PyEIDORS-Compatibility.md) before using an older WSL worker or developing another native worker. The optional neural worker uses a separately configured environment and model.

## Recordings and hardware

Use the [published recordings](https://doi.org/10.17632/jpmshx9kkh.2) for archive work. Keep the experiment catalog with the corresponding recordings and preserve their relative layout. For a different dataset, check the stimulation pattern, frame order, mesh and reference settings before comparing outputs. No hardware is needed to view saved results. Live acquisition requires your vendor driver, port selection and calibration.

Close acquisition before changing runtime or updating. Back up `Data`, any external experiment directory and `%LOCALAPPDATA%\EitHost`. A portable installation and a setup installation should use separate folders. If the solver moves, select it again. If a saved path points to another computer, check the per-user settings and `EITHOST_RECONSTRUCTION_CONFIG`. The shipped example JSON is a WSL template only. The [installation guide](packaging/public/README.md) covers recovery and the portable updater.

## Build from an extracted source ZIP

Open a terminal in the repository root on Windows x64 with the .NET 10 SDK selected by `global.json` (10.0.301 or a compatible later .NET 10 feature band). The first restore requires NuGet access or the corresponding cache. Source compilation requires the SDK. The published GUI already contains the runtime.

```powershell
dotnet --version
dotnet build .\EitHost.slnx -c Release
dotnet test .\tests\EitHost.Tests\EitHost.Tests.csproj
```

The tests cover backend selection, protocol handling and Unicode HDF5 I/O. Two optional integration checks use real backend installations. Set `EITHOST_TEST_CPU_ROOT` to an installed CPU folder, or `EITHOST_TEST_PYEIDORS15_ROOT` to the separate Windows ZIP with the Docker image and start Docker. Use only trusted workers.

## Package an independent distribution

Start in the source root. Each run needs a fresh output folder. The packaging script stages the self-contained GUI, verifies HDF5 and bundled font rendering, checks the ZIP and retests it after extraction. The optional installer compiler is [Inno Setup 7.1.1](https://jrsoftware.org/inno-setup/downloads) with English and Simplified Chinese messages.

```powershell
$artifacts = Join-Path $PWD 'dist\gui'
powershell.exe -NoProfile -ExecutionPolicy Bypass -File .\scripts\package-eithost.ps1 -OutputDirectory $artifacts -ZipOnly
if ($LASTEXITCODE) { throw 'GUI packaging failed' }
$zip = (Get-ChildItem -LiteralPath $artifacts -Filter '*.zip' -File).FullName
$iscc = (Get-Command ISCC.exe).Source
& .\packaging\setup\build-setup.ps1 -Archive $zip -OutputDirectory $artifacts -Iscc $iscc
```

Set `$iscc` to the compiler path if it is outside PATH. Setup accepts `/PORTABLE=1` for isolated extraction into a fresh directory without shortcut or uninstall registration. Without `-OutputDirectory` the GUI packager maintains `release\EitHost-Windows-x64` in place. Keep that working installation, local verification logs and all user data out of public assets.

## License

See [LICENSE.txt](LICENSE.txt) for project code and [THIRD_PARTY_NOTICES.md](THIRD_PARTY_NOTICES.md) for the vendor DLL, bundled font and runtime components. The USB2070 driver is obtained separately from the vendor. These builds are unsigned.
