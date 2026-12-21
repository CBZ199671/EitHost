# EitHost 2.0.25 · PyEIDORS 1.5 integration

[简体中文](https://github.com/CBZ199671/EitHost/blob/v2.0.25-pyeidors.1.5.0/RELEASE.zh-CN.md)

This **2.0.25** build connects directly to the PyEIDORS 1.5 Windows CPU backend and includes an English and Chinese setup guide.

## Imaging and replay

- Stable three-site Kriging preserves both measured 2D fields and estimates the intermediate planes in the backend.
- Live, replay and layered views use continuous nodal shading, the same quad split and shared-edge tests to prevent gaps.
- Replay shows the recorded interpolation mode and neighborhood size where available. Stored fields remain unchanged.

## Download

| Windows 10/11 x64 | File |
| --- | --- |
| GUI setup for the current user | `EitHost-2.0.25-PyEIDORS-1.5.0-Windows-x64-Setup.exe` |
| Complete portable GUI | `EitHost-2.0.25-PyEIDORS-1.5.0-Windows-x64.zip` |
| Source, tests and build scripts | `EitHost-2.0.25-PyEIDORS-1.5.0-Source.zip` |

Choose setup or the portable ZIP. The GUI includes its .NET runtime. Keep the DLLs and scripts next to `EitHost.App.exe`. Driver installation is separate and only needed for hardware acquisition. The vendor USB2070 library and other third-party components retain their respective terms.

## Connect a solver

1. Install [PyEIDORS 1.5.0 Windows CPU](https://github.com/CBZ199671/PyEIDORS/releases/tag/v1.5.0) separately. This route needs no separate Python, Docker, WSL or GPU installation.
2. Start EitHost. Choose **Help → PyEIDORS guide → Select backend folder**. Confirm the suggested directory, usually `%LOCALAPPDATA%\Programs\PyEIDORS-1.5`, or locate the folder containing `pyeidors.backend.json` and `runtime\win64`. The selection is saved after self-test.
3. Without hardware, launch **PyEIDORS.exe → Reconstruct → View result** to check two measured planes and the five-layer interpolated display at round 549. The separate 3D API example uses simulated data.

## Compatibility

- This build uses UTF-8 for HDF5 filenames. The packaging check writes, reopens and reads a sample under a Unicode path. Keep deeply nested paths short and writable.
- Existing compatible WSL workers retain their own distribution, command and mesh. `docker-pyeidors-1.5` needs Docker in Linux containers mode and the backend ZIP with the optional image. Future native workers must implement a compatible protocol and pass validation.
- Before updating, stop acquisition, close the application and back up `Data`, external recordings and `%LOCALAPPDATA%\EitHost`. Keep old portable copies separate. Use Windows Installed apps for setup installations. For an in-place portable update, follow [the packaged instructions](https://github.com/CBZ199671/EitHost/blob/v2.0.25-pyeidors.1.5.0/packaging/public/README.md).
- These are unsigned research binaries. Download from a trusted source and compare the checksum with `SHA256SUMS.txt`. A live device needs its own port selection, driver and calibration.
