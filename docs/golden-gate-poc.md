# macOS 27 (Golden Gate) Route A Experimental PoC Guide

> [!WARNING]
> **Experimental**: Route A PoC support is intended only for local testing of an x86_64 XNU kernel paired with externally assembled Golden Gate ARM64 userland translation layers (such as `hao-patcher` and `hao-runtime`). Keep existing macOS 26 Tahoe VMs on the default strict OpenCore profile.

## Architecture Boundary

`reims-manager` does **not** bundle OS patch synthesis, Apple IPSW installers, or ARM64 binary translation runtimes. Build or assemble the hybrid disk image externally into a `.qcow2`, `.vmdk`, or `.raw` image, then import a copy into an isolated VM folder using **Import Disk** (`ImportDisk`).

## 1. Importing a Locally Built Hybrid Disk

`ImportDisk` creates an isolated VM directory containing a converted `disks/base.qcow2` copy and a writable `disks/current.qcow2` overlay while leaving the source disk untouched.

- **UI**: Select `+` -> import existing disk (`base`/`raw`/`qcow2`/`vmdk`) into a new VM directory, then open Settings -> **OpenCore / Compatibility Maintenance** -> **Apply Golden Gate PoC Profile** (`EnableGoldenGateProfile`).
- **Backend CLI**:
  ```powershell
  scripts/manager-backend.ps1 -Root <engine-dir> -VmDirectory <new-vm-dir> -ToolsRoot <runtimes-dir> -Action ImportDisk -DiskPath <hybrid-disk.qcow2> -GoldenGateProfile
  ```

## 2. OpenCore Relaxations Applied

Enabling `EnableGoldenGateProfile` saves an OpenCore backup first (`backups/opencore/config-*.plist`), validates the result with `ocvalidate.exe`, rebuilds `OpenCore.img`, and records `"boot_profile": "golden-gate-poc"` in `state/opencore.json`:

| Setting | Strict Default (Tahoe) | Golden Gate PoC Profile |
| --- | --- | --- |
| `Misc.Security.SecureBootModel` | `Disabled` | `Disabled` |
| `Misc.Security.DmgLoading` | `Signed` | `Any` |
| `Misc.Security.ScanPolicy` | `0x301` | `0x301` |
| `NVRAM.Add[APPLE].csr-active-config` | `00000000` | `03080000` (`0x803`) |
| `NVRAM.Add[APPLE].boot-args` | `-v keepsyms=1 serial=3 debug=0x108` | adds `-lilubetaall amfi_get_out_of_my_way=1 ipc_control_port_options=0 auxKCAtBoot=false` |
| `NVRAM.Delete[APPLE]` | `boot-args` | `boot-args`, `csr-active-config` |
| `ReimsMetalCompat.kext` | Qualified for Darwin 25 | Forced `Enabled = False` (Darwin 25 ABI guard active) |

While `"boot_profile": "golden-gate-poc"` is active, `EnableGuestBridge` refuses to apply the Darwin 25 `ReimsMetalCompat.kext` addon.

Use **Revert Golden Gate Profile** (`DisableGoldenGateProfile`) to restore Tahoe settings with signed DMG loading and `csr-active-config = 00000000`.

## 3. Diagnostic Log Collection

Boot the imported VM and check the three Route A PoC checkpoints:

1. **Kernel & Kext Load**: Inspect `logs/<run>/serial.log` for early XNU initialization and `AppleParavirt` (`reims-vgpu`) attach.
2. **WindowServer & Display Output**: Set `REIMS_VGPU_LOG=info` (or `debug`) when testing the engine directly to inspect `stderr.log` for display port creation, mode switches, and Metal initialization errors.
3. **Crash Reports**: If userland starts SSH or a shell, inspect `/Library/Logs/DiagnosticReports/WindowServer*` to distinguish Apple Paravirt driver limits from Metal/userland ABI mismatches before deciding on `reims-graphics-pci` integration.
