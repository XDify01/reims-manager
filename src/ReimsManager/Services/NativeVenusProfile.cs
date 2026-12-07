using System.IO;
using System.Text.Json.Nodes;

namespace ReimsManager.Services;

internal static class NativeVenusProfile
{
    private const string Graphics = "virtio-vga-gl,blob=on,hostmem=4G,venus=on";

    internal static bool IsVenus(JsonObject config) => config["guest_os"]?.GetValue<string>() is "linux" or "windows";

    internal static bool IsVenus(string vmDirectory)
    {
        string path = Path.Combine(vmDirectory, "state", "config.json");
        return File.Exists(path) && IsVenus(AtomicFileStore.ReadVmConfig(vmDirectory));
    }

    internal static string ValidateIso(string iso, string label)
    {
        if (!Path.IsPathFullyQualified(iso) ||
            !Path.GetExtension(iso).Equals(".iso", StringComparison.OrdinalIgnoreCase) ||
            !File.Exists(iso))
            throw new FileNotFoundException($"Select an existing {label} ISO.", iso);
        return Path.GetFullPath(iso);
    }

    internal static string ValidateDriverIso(string iso, string label) =>
        string.IsNullOrWhiteSpace(iso) ? "" : ValidateIso(iso, label);

    internal static async Task RequireVenusAsync(string engineRoot, string qemuExe, CancellationToken cancellation)
    {
        string manifestPath = Path.Combine(engineRoot, "reims-engine.json");
        if (!File.Exists(manifestPath))
            throw new InvalidOperationException("Windows and Linux VMs require the combined WINQ engine package. Install it through Engine Setup.");
        var manifest = AtomicFileStore.ReadJsonNode(manifestPath, 4 * 1024 * 1024).AsObject();
        var pin = NativeStatusService.ResolveMatchingEnginePin(manifest);
        if (pin["sources"]?["virglrenderer"] is null)
            throw new InvalidOperationException("This VM needs the combined WINQ engine, which includes your QEMU fork and virglrenderer.");

        string props = await NativeToolRunner.RunCheckedAsync(
            qemuExe, ["-device", "virtio-vga-gl,help"], Path.GetDirectoryName(qemuExe),
            cancellation: cancellation).ConfigureAwait(false);
        if (!props.Contains("venus=", StringComparison.Ordinal))
            throw new InvalidOperationException("Select a WINQ QEMU engine with Venus support for Windows and Linux VMs.");
    }

    internal static Task<string> SetupAsync(
        string engineRoot, string vmDirectory, string iso, int diskGiB, int cpus, int memoryMiB,
        CancellationToken cancellation, bool windows = false, string virtioIso = "", string venusIso = "") =>
        Task.Run(() => AtomicFileStore.WithNamedMutex(
            $"Local\\ReimsManager.VmMutation.{AtomicFileStore.VmMutexIdentity(vmDirectory)}", 5000,
            "Another VM operation is in progress. Wait for it to finish, then retry.",
            () => SetupCoreAsync(engineRoot, vmDirectory, iso, diskGiB, cpus, memoryMiB, cancellation, windows, virtioIso, venusIso)
                .GetAwaiter().GetResult()), cancellation);

    private static async Task<string> SetupCoreAsync(
        string engineRoot, string vmDirectory, string iso, int diskGiB, int cpus, int memoryMiB,
        CancellationToken cancellation, bool windows, string virtioIso, string venusIso)
    {
        AtomicFileStore.AssertVmStopped(vmDirectory);
        string configPath = Path.Combine(vmDirectory, "state", "config.json");
        if (File.Exists(configPath))
            throw new InvalidOperationException("This VM already has a configuration.");
        string guest = windows ? "Windows" : "Linux";
        iso = ValidateIso(iso, $"{guest} x86-64 installer");
        if (windows) {
            virtioIso = ValidateDriverIso(virtioIso, "VirtIO Windows driver");
            venusIso = ValidateDriverIso(venusIso, "Venus Windows driver");
        }
        if (diskGiB is < 64 or > 2048 || cpus < 1 || cpus > Math.Min(64, Environment.ProcessorCount) ||
            memoryMiB is < 4096 or > 131072 || memoryMiB % 4 != 0)
            throw new ArgumentException("The VM disk, CPU or memory allocation is out of range.");

        string qemu = NativeToolRunner.ResolveEngineTool(engineRoot, "qemu");
        await RequireVenusAsync(engineRoot, qemu, cancellation).ConfigureAwait(false);
        string firmware = NativeOpenCoreService.ResolveDefaultFirmwareDir(engineRoot, null);
        var (firmwareCode, varsTemplate, _) = NativeOpenCoreService.ResolveFirmwarePair(engineRoot, vmDirectory, null, firmware);
        firmwareCode = AtomicFileStore.AssertArtifactPath(firmwareCode, engineRoot, vmDirectory);
        varsTemplate = AtomicFileStore.AssertArtifactPath(varsTemplate, engineRoot, vmDirectory);

        string qemuImg = NativeToolRunner.ResolveEngineTool(engineRoot, "qemu_img");
        var (baseDisk, activeDisk) = await NativeStorageService.PrepareBlankDisksAsync(
            engineRoot, vmDirectory, qemuImg, diskGiB, cancellation).ConfigureAwait(false);
        string vars = AtomicFileStore.AssertArtifactPath(
            Path.Combine(vmDirectory, "firmware", "OVMF_VARS.fd"), engineRoot, vmDirectory);
        Directory.CreateDirectory(Path.GetDirectoryName(vars)!);
        if (!File.Exists(vars)) File.Copy(varsTemplate, vars, overwrite: false);
        if (new FileInfo(vars).Length != new FileInfo(varsTemplate).Length)
            throw new InvalidDataException("The VM's UEFI variable store has an unexpected size.");

        var (qmp, ssh) = NativeOpenCoreService.AllocateNewVmPorts(engineRoot, vmDirectory);
        var config = new JsonObject {
            ["schema"] = 1, ["guest_os"] = windows ? "windows" : "linux",
            ["engine_root"] = Path.GetFullPath(engineRoot), ["qemu_executable"] = Path.GetFullPath(qemu),
            ["cpus"] = cpus, ["memory_mib"] = memoryMiB, ["disk_gib"] = diskGiB,
            ["iso"] = iso, ["media_kind"] = "cdrom", ["connect_installer"] = true,
            ["base_disk"] = baseDisk, ["active_disk"] = activeDisk,
            ["firmware_code"] = firmwareCode, ["firmware_vars"] = vars,
            ["mac"] = NativeOpenCoreService.GenerateRandomMac(), ["qmp_port"] = qmp, ["ssh_port"] = ssh,
            ["network"] = new JsonObject { ["mode"] = "nat" }
        };
        if (windows) {
            config["virtio_iso"] = virtioIso;
            config["venus_iso"] = venusIso;
        }
        AtomicFileStore.WriteJsonAtomic(configPath, config, engineRoot, vmDirectory);
        return windows
            ? "Windows VM prepared. In Windows Setup, load the VirtIO storage driver to find the disk. Install the Venus driver inside Windows."
            : "Linux VM prepared. Install the distribution from its ISO, then use its package manager to set up Mesa Venus if needed.";
    }

    internal static List<string> BuildArguments(
        JsonObject config, string vmDirectory, bool paused, bool withoutInstaller, bool coldReboot)
    {
        static string QPath(string value) => value.Replace('\\', '/').Replace(",", ",,");
        bool windows = config["guest_os"]?.GetValue<string>() == "windows";
        string firmwareCode = config["firmware_code"]!.GetValue<string>();
        int cpus = config["cpus"]!.GetValue<int>();
        int memory = config["memory_mib"]!.GetValue<int>();
        int qmp = config["qmp_port"]!.GetValue<int>();
        int ssh = config["ssh_port"]!.GetValue<int>();
        string network = config["network"]?["mode"]?.GetValue<string>() switch {
            null or "nat" => $"user,id=net0,hostfwd=tcp:127.0.0.1:{ssh}-:22",
            "bridge" => "tap,id=net0,ifname=" + QPath(config["network"]!["adapter"]!.GetValue<string>()),
            _ => throw new InvalidDataException("Unknown network mode.")
        };
        var args = new List<string> {
            "-L", Path.GetDirectoryName(firmwareCode)!,
            "-name", windows ? "WINQ Windows" : "WINQ Linux", "-machine", "q35,hpet=off", "-accel", "whpx", "-cpu", "host",
            "-smp", $"{cpus},sockets=1,cores={cpus},threads=1", "-m", $"{memory}M",
            "-drive", $"if=pflash,format=raw,readonly=on,file={QPath(firmwareCode)}",
            "-drive", $"if=pflash,format=raw,file={QPath(config["firmware_vars"]!.GetValue<string>())}",
            "-drive", $"id=disk,if=none,format=qcow2,file={QPath(config["active_disk"]!.GetValue<string>())}",
            "-device", "virtio-blk-pci,drive=disk,bootindex=2",
            "-netdev", network, "-device", $"virtio-net-pci,netdev=net0,id=net0,mac={config["mac"]!.GetValue<string>()}",
            "-vga", "none", "-device", Graphics, "-display", "sdl,gl=on",
            "-device", "qemu-xhci,id=xhci", "-device", "usb-tablet,bus=xhci.0",
            "-monitor", "none", "-qmp", $"tcp:127.0.0.1:{qmp},server=on,wait=off"
        };
        if (!withoutInstaller) {
            string iso = QPath(config["iso"]!.GetValue<string>());
            args.AddRange(["-drive", $"id=installer,if=none,format=raw,media=cdrom,readonly=on,file={iso}",
                "-device", "ide-cd,bus=ide.0,drive=installer,bootindex=1"]);
        }
        if (windows) {
            AddDriverCd("virtio_iso", "virtio-drivers", 1);
            AddDriverCd("venus_iso", "venus-drivers", 2);
        }
        if (config["audio"]?.GetValue<string>() == "dsound") {
            args.AddRange(["-audiodev", "dsound,id=snd0", "-device", "virtio-sound-pci,audiodev=snd0"]);
        }
        if (coldReboot) {
            args.AddRange(["-no-reboot", "-no-shutdown",
                "-qmp", $"unix:{QPath(QmpClient.GetUnixSocketPath(vmDirectory))},server=on,wait=off"]);
        }
        if (paused) args.Add("-S");
        return args;

        void AddDriverCd(string key, string id, int port)
        {
            if (config[key]?.GetValue<string>() is { Length: > 0 } iso)
                args.AddRange(["-drive", $"id={id},if=none,format=raw,media=cdrom,readonly=on,file={QPath(iso)}",
                    "-device", $"ide-cd,bus=ide.{port},drive={id}"]);
        }
    }
}
