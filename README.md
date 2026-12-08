<div align="center">

<img src="docs/images/banner.png" alt="Reims Manager" width="900">

# Reims Manager

**Windows 11 desktop manager for running macOS virtual machines on Reims QEMU**

**English** · [日本語](README.ja.md) · [한국어](README.ko.md) · [简体中文](README.zh-CN.md)

[![Platform](https://img.shields.io/badge/Platform-Windows%2011%20x64-0078D4?style=flat-square&logo=windows11)](https://github.com/tqmane/reims-manager/actions/workflows/windows.yml)
[![.NET](https://img.shields.io/badge/.NET-10%20WPF-512BD4?style=flat-square&logo=dotnet)](src/ReimsManager/ReimsManager.csproj)
[![License](https://img.shields.io/badge/License-PolyForm%20Noncommercial%201.0.0-orange?style=flat-square)](LICENSE)

<picture>
  <source media="(prefers-color-scheme: dark)" srcset="docs/images/dashboard-dark.png">
  <source media="(prefers-color-scheme: light)" srcset="docs/images/dashboard-light.png">
  <img src="docs/images/dashboard-dark.png" alt="Reims Manager Dashboard" width="900">
</picture>

</div>

Reims Manager is a native Windows 11 (.NET 10 WPF / Fluent Design) desktop app for creating, configuring, and running macOS VMs powered by a Reims-enabled QEMU engine (`WHPX` + Vulkan `reims-vgpu`).

## Features

- **Native Windows 11 Fluent UI** — Follows system Light/Dark mode and supports **English, 日本語, 한국어, and 简体中文** with live switching (no restart required).
- **Guided Engine Setup** — Downloads and verifies Reims QEMU, OpenCore, OVMF, GPU ROM, and ISO tools automatically, or lets you point to an existing `qemu-system-x86_64.exe`.
- **VM Library & Disk Import** — Create new VMs (including macOS 27 Golden Gate presets), open `.reimsvm` descriptors, or import existing `VMDK` / `QCOW2` / `RAW` disks without touching the original file.
- **Embedded & Detachable Console** — Compact icon-only titlebar controls, detachable window mode, and an auto-hiding full-screen toolbar (`F11` toggles full screen; `Ctrl + Alt + Win` releases input).
- **Hardware, Network & Clipboard** — Configure CPU, RAM, storage, display resolution, audio, NAT / wired bridge / Wi-Fi compatibility, and SSH-based text clipboard sharing.
- **USB & iPhone/iPad Passthrough** — Inspect host USB devices, register per-VM auto-reconnect, and switch between `WinUSB` and `UsbDk` backends.
- **OpenCore & Guest Addon** — Manage SMBIOS identity and optionally install the [Metal/WebGL guest bridge](docs/guest-bridge.md).

## Screenshots

| Settings (Light / Dark) | Console View |
| :---: | :---: |
| <picture><source media="(prefers-color-scheme: dark)" srcset="docs/images/settings-dark.png"><source media="(prefers-color-scheme: light)" srcset="docs/images/settings-light.png"><img src="docs/images/settings-dark.png" alt="VM Settings"></picture> | ![Console View](docs/images/console-dark.png) |

| App Settings & Language Switcher |
| :---: |
| <img src="docs/images/app-settings-dark.png" alt="App Settings" width="520"> |

## Requirements

- **Windows 11 x64** with **Windows Hypervisor Platform (WHPX)** enabled
- A **Reims-enabled QEMU engine** (generic QEMU builds do not include Reims graphics)
- Portable builds bundle `.NET`, `PowerShell`, and `Python` — no extra runtimes needed

## Getting Started

1. Download the latest portable ZIP from [Actions → Windows build](https://github.com/tqmane/reims-manager/actions/workflows/windows.yml), extract it, and run `ReimsManager.exe`.
2. Open **Set up engine** to download and verify a matching Reims engine, or select an existing `qemu-system-x86_64.exe`.
3. Click **+** to create a new macOS VM, import an existing virtual disk, or open a `.reimsvm` file.

### Command-Line Options

```powershell
ReimsManager.exe --root <engine-root> --qemu <qemu-executable>
ReimsManager.exe --open <machine.reimsvm>
ReimsManager.exe <machine.reimsvm>
```

Set `REIMS_MANAGER_HOME` if you want an isolated preferences/library directory.

## Building from Source

Requires **Windows**, **.NET 10 SDK**, and **PowerShell 7**:

```powershell
./tools/fetch-runtimes.ps1
./tools/build.ps1
```

The build produces `artifacts/ReimsManager-win-x64.zip` along with its `.sha256` file.

## Documentation

- [Engine setup & pinned sources](docs/engine-setup.md)
- [Console & settings](docs/console-and-settings.md)
- [Metal/WebGL guest bridge](docs/guest-bridge.md)
- [iPhone / iPad USB passthrough](docs/iphone-usb.md)
- [Wi-Fi compatibility & networking](docs/wifi-macnat-contract.md)

## Notes

- Portable builds are currently **not code-signed**.
- Apple software, macOS installers, VM disk images, SMBIOS identities, and credentials are **not** included.
- USB driver installation (`WinUSB` / `UsbDk`) and network bridging require administrator privileges (UAC) and may require a Windows reboot.

## License

Reims Manager is licensed under the **[PolyForm Noncommercial License 1.0.0](LICENSE)** (`PolyForm-Noncommercial-1.0.0`).

- **Permitted:** Personal, educational, research, and other noncommercial use, modification, and redistribution under the license terms.
- **Not permitted:** Commercial use without separate written permission from the copyright holder.

See [NOTICE.md](NOTICE.md) and [`LICENSES/`](LICENSES) for bundled runtimes and third-party notices.

### Linux VMs

Select the combined WINQ engine in Engine Setup, then choose **+ → New VM →
Linux**. Select an x86-64 installer ISO, set CPU, memory and disk capacity, and
start the VM. The profile uses Q35, WHPX, UEFI and virtio-gpu Venus. Install
the distro normally and use its package manager to install or update Mesa
Vulkan support as needed.

The first launch boots the ISO. On reboot, keep the manager open so it can
relaunch QEMU from the installed disk. Subsequent starts omit the installer
unless you select it again. When the VM is fully stopped, use **Eject ISO** in
Hardware settings and save the change to remove the saved ISO path. **Power
off** uses the guest's ACPI power button, and **Restart** requests a VM reset
after confirmation.

### Windows VMs

In Engine Setup, select the combined WINQ engine. Choose **+ → New VM →
Windows** and select your Windows x86-64 installer ISO. You can also select the
VirtIO Windows driver ISO and the Windows Venus driver ISO from their releases.
The manager mounts them as separate read-only CD drives.

In Windows Setup, use **Load driver** and select the VirtIO block storage
driver (`viostor`) for your Windows version and architecture if the disk is
missing. Install the VirtIO network and Venus graphics drivers inside Windows.
Use guest test signing for the self-signed Venus drivers. The VM uses UEFI
without Secure Boot or a virtual TPM. Use Windows installation media and a
setup configuration that support that hardware.

Keep the manager open through the first reboot. It relaunches the VM from the
installed disk and keeps the driver CDs attached. To replace or eject a driver
CD, fully stop the VM, edit or clear its path under **Hardware → Installer ISO
media**, and apply the changes.
