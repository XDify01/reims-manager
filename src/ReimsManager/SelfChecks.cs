using System.Diagnostics;
using System.IO;
using System.Net;
using System.Net.Sockets;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using ReimsManager.Services;

namespace ReimsManager;

internal static class SelfChecks
{
    internal static async Task Run(string folder)
    {
        await SshConfigChecks.Run(folder);
        CheckPolicy();
        OnboardingChecks.Run(Path.Combine(folder, "onboarding-checks"));
        await CheckBackend();
        await BackendPipeChecks.Run(Path.Combine(folder, "backend-pipe-checks"));
        await BackendEncodingChecks.Run(Path.Combine(folder, "backend-encoding-checks"));
        await ManagerControlChecks.Run(Path.Combine(folder, "control-target-checks"));
        CheckSafeCreation(folder);
        CheckUsbDriverResult(folder);
        CheckOpenCoreGptAndGoldenGateArgs(folder);
        await CheckQmp(false);
        await CheckQmp(true);
        string runtimeDirectory=Path.Combine(folder,"identity-check","state");
        Directory.CreateDirectory(runtimeDirectory);
        File.WriteAllText(Path.Combine(runtimeDirectory,"config.json"),"{}");
        using var self=Process.GetCurrentProcess();
        File.WriteAllText(Path.Combine(runtimeDirectory,"runtime.json"),JsonSerializer.Serialize(new {
            pid=self.Id,start_ticks=self.StartTime.ToUniversalTime().Ticks+1,executable=Environment.ProcessPath,qmp_port=4444
        }));
        var stale = await LiveVmStatus.Read(Path.GetDirectoryName(runtimeDirectory)!);
        if (stale.State != "stopped" || stale.Runtime is not null)
            throw new Exception("A reused PID did not recover to a stopped VM");
        File.WriteAllText(Path.Combine(runtimeDirectory,"runtime.json"),JsonSerializer.Serialize(new {
            pid=self.Id,start_ticks=self.StartTime.ToUniversalTime().Ticks,executable="unrelated.exe",qmp_port=4444
        }));
        stale = await LiveVmStatus.Read(Path.GetDirectoryName(runtimeDirectory)!);
        if (stale.State != "stopped" || stale.Runtime is not null || self.HasExited)
            throw new Exception("An unrelated process was contacted or affected by stale VM metadata");

        string? previous=Environment.GetEnvironmentVariable("REIMS_MANAGER_HOME");
        Environment.SetEnvironmentVariable("REIMS_MANAGER_HOME",Path.Combine(folder,"settings-check"));
        try {
            var settings=new ManagerSettings { EngineRoot=Path.Combine(folder,"日本語 engine"),VirtualMachines=["example.reimsvm"] };
            settings.Save();
            var saved=ManagerSettings.Load(out var warning);
            if (warning is not null || saved.EngineRoot!=settings.EngineRoot || saved.VirtualMachines.Single()!="example.reimsvm")
                throw new Exception("Settings roundtrip failed");
            string corrupt = "{original-unreadable-preferences";
            File.WriteAllText(Path.Combine(ManagerSettings.DataDirectory, "settings.json"), corrupt);
            var recovered = ManagerSettings.Load(out warning);
            if (warning is null) throw new Exception("Corrupt preferences were silently ignored");
            recovered.Save();
            string backup = Directory.GetFiles(ManagerSettings.DataDirectory, "*.unreadable-*.json").Single();
            if (File.ReadAllText(backup) != corrupt) throw new Exception("Original corrupt preferences were lost");
        } finally { Environment.SetEnvironmentVariable("REIMS_MANAGER_HOME",previous); }

        string escaped=Path.Combine(folder,"escaped.reimsvm");
        File.WriteAllText(escaped,"{\"schema\":1,\"name\":\"Escaped\",\"directory\":\"../outside\"}");
        try { VmLibrary.Open(escaped); throw new Exception("A VM path outside its package was accepted"); }
        catch (InvalidDataException) { }

        await CheckNativeServicesAsync(folder);
        await CheckIssue39ServicesAsync(folder);
    }

    private static async Task CheckNativeServicesAsync(string folder)
    {
        string rawPsError = "\x1B[31;1mException: D:\\Reims\\Manager\\scripts\\iphone-usb.ps1:176\r\nLine |\r\n 176 |     if($failures.Count){throw ($failures -join \"`n\")}\r\n     |     ~~~~~~~~~~~~~~~~~~~~~~~~~~~~~~~~~~~~~~~~~~~~~~~~~\r\n     | 前回の iPhone の復元が未完了です。\x1B[0m";
        if (Services.BackendErrorFormatter.CleanMessage(rawPsError) != "前回の iPhone の復元が未完了です。")
            throw new Exception("BackendErrorFormatter failed to strip PowerShell error frame.");
        if (!Services.BackendErrorFormatter.CleanMessage("Current driver is foreign to this receipt; refusing to overwrite it.").Contains("リセット", StringComparison.Ordinal))
            throw new Exception("BackendErrorFormatter did not translate foreign driver receipt diagnostic.");

        string nativeVm = Path.Combine(folder, "native-service-vm");
        string stateDir = Path.Combine(nativeVm, "state");
        Directory.CreateDirectory(stateDir);
        string plistPath = Path.Combine(nativeVm, "config.plist");
        byte[] romRaw = [0x11, 0x22, 0x33, 0x44, 0x55, 0x66];
        File.WriteAllText(plistPath, $"""
            <?xml version="1.0" encoding="UTF-8"?>
            <plist version="1.0">
            <dict>
              <key>PlatformInfo</key>
              <dict>
                <key>Generic</key>
                <dict>
                  <key>SystemProductName</key><string>MacPro7,1</string>
                  <key>SystemSerialNumber</key><string>F5K123456789</string>
                  <key>MLB</key><string>F5K12345678901234</string>
                  <key>SystemUUID</key><string>11111111-2222-3333-4444-555555555555</string>
                  <key>ROM</key><data>{Convert.ToBase64String(romRaw)}</data>
                </dict>
              </dict>
            </dict>
            </plist>
            """, Encoding.UTF8);
        File.WriteAllText(Path.Combine(stateDir, "opencore.json"), JsonSerializer.Serialize(new { config = plistPath }));
        var identity = Services.NativeOpenCore.ReadIdentity(folder, nativeVm);
        if (identity.Model != "MacPro7,1" || identity.Serial != "F5K123456789" || identity.Mlb != "F5K12345678901234" ||
            identity.Uuid != "11111111-2222-3333-4444-555555555555" || identity.Rom != "112233445566")
            throw new Exception("NativeOpenCore XML identity parsing mismatch.");

        string escapedOc = Path.Combine(folder, "native-outside.plist");
        File.WriteAllText(escapedOc, "<plist/>");
        File.WriteAllText(Path.Combine(stateDir, "opencore.json"), JsonSerializer.Serialize(new { config = escapedOc }));
        try { Services.NativeOpenCore.ReadIdentity(Path.Combine(folder, "isolated-root"), nativeVm); throw new Exception("NativeOpenCore accepted an escaping plist path."); }
        catch (InvalidDataException) { }

        File.WriteAllText(Path.Combine(stateDir, "config.json"), JsonSerializer.Serialize(new {
            schema = 1, cpus = 4, memory_mib = 8192, disk_gib = 128, active_disk = "disk.qcow2", resolution = "1920x1080",
            network = new { mode = "nat", adapter = "", guest_host = "" }, audio = "none", microphone = false, usb_backend = "winusb"
        }));
        File.WriteAllText(Path.Combine(stateDir, "host-cursor.json"), "{\"schema\":1,\"host_cursor_hidden\":true}");
        using var cur = Process.GetCurrentProcess();
        File.WriteAllText(Path.Combine(stateDir, "runtime.json"), JsonSerializer.Serialize(new {
            pid = cur.Id, start_ticks = cur.StartTime.ToUniversalTime().Ticks + 100, executable = Environment.ProcessPath, qmp_port = 4445
        }));
        string statusJson = await Services.NativeStatusService.GetStatusJsonAsync(folder, nativeVm);
        using (var doc = JsonDocument.Parse(statusJson)) {
            var root = doc.RootElement;
            if (root.GetProperty("state").GetString() != "stopped" ||
                !root.GetProperty("host_cursor_hidden").GetBoolean() ||
                root.GetProperty("cpus").GetInt32() != 4)
                throw new Exception("NativeStatusService returned unexpected fixture status.");
        }

        string prereqJson = await Services.NativeStatusService.GetPrerequisitesJsonAsync(folder, folder, 4, 8192, CancellationToken.None);
        using (var prereqDoc = JsonDocument.Parse(prereqJson)) {
            var checkIds = prereqDoc.RootElement.GetProperty("checks").EnumerateArray()
                .Select(c => c.GetProperty("id").GetString())
                .ToArray();
            if (!checkIds.Contains("whpx") || !checkIds.Contains("vulkan"))
                throw new Exception($"GetPrerequisitesJsonAsync omitted expected checks: {string.Join(", ", checkIds)}");
        }

        var netInv = NetworkInventory.Parse(Services.NativeHostNetwork.GetNetworkInventoryJson());
        if (netInv is null) throw new Exception("NativeHostNetwork returned null inventory.");

        if (!Services.NativePnpUsb.IsAppleCandidateInstance(@"USB\VID_05AC&PID_12A8\0000811000123456") ||
            Services.NativePnpUsb.IsAppleCandidateInstance(@"USB\VID_05AC&PID_9999\1234") ||
            Services.NativePnpUsb.IsAppleCandidateInstance(@"USB\VID_05AC&PID_12A8\..\bad"))
            throw new Exception("NativePnpUsb Apple candidate validation failed.");

        var names = Services.NativePnpUsb.BuildProductNames([
            new(@"USB\VID_0781&PID_55A9\12345", "USB", "USB Composite Device", "SanDisk 3.2Gen1 _SN:ABC"),
            new(@"USB\VID_0781&PID_55A9&MI_00\12345", "WPD", "MTP USB Device", "Ignored"),
            new(@"USB\VID_04E8&PID_6860\R5GL254V74T", "USB", "SAMSUNG Mobile USB Composite Device", "SAMSUNG Mobile USB Composite Device"),
            new(@"USB\VID_04E8&PID_6860&ADB\7&1CCB6F3C&0&0003", "AndroidUsbDeviceClass", "SAMSUNG Android ADB Interface", ""),
            new(@"USB\VID_04E8&PID_6860&MS_COMP_MTP&SAMSUNG_ANDROID\7&1CCB6F3C&0&0000", "WPD", "Galaxy S26 Ultra", "")
        ]);
        if (!names.TryGetValue("0781:55a9", out string? prodName) || prodName != "SanDisk 3.2Gen1")
            throw new Exception("NativePnpUsb product name normalization failed.");
        if (!names.TryGetValue("04e8:6860", out string? galaxyName) || galaxyName != "Galaxy S26 Ultra")
            throw new Exception("NativePnpUsb non-MI interface product name resolution failed.");

        // Test FAT16 label patcher on synthetic MBR + FAT16 sector image
        string fatImg = Path.Combine(folder, "tools-fat.img");
        byte[] rawImg = new byte[4096];
        System.Buffers.Binary.BinaryPrimitives.WriteUInt32LittleEndian(rawImg.AsSpan(454, 4), 1); // LBA 1
        Encoding.ASCII.GetBytes("FAT16   ").CopyTo(rawImg, 512 + 54);
        System.Buffers.Binary.BinaryPrimitives.WriteUInt16LittleEndian(rawImg.AsSpan(512 + 14, 2), 1); // reserved = 1
        rawImg[512 + 16] = 1; // 1 FAT
        System.Buffers.Binary.BinaryPrimitives.WriteUInt16LittleEndian(rawImg.AsSpan(512 + 17, 2), 16); // root entries
        System.Buffers.Binary.BinaryPrimitives.WriteUInt16LittleEndian(rawImg.AsSpan(512 + 22, 2), 1); // fat sectors = 1 -> root at LBA 3 = 1536
        Encoding.ASCII.GetBytes("QEMU VVFAT ").CopyTo(rawImg, 512 + 43);
        Encoding.ASCII.GetBytes("QEMU VVFAT ").CopyTo(rawImg, 1536);
        rawImg[1536 + 11] = 0x08; // volume label attribute
        File.WriteAllBytes(fatImg, rawImg);
        Services.NativeOpenCoreService.PatchFat16VolumeLabel(fatImg, "REIMSTOOLS "u8);
        byte[] patched = File.ReadAllBytes(fatImg);
        if (Encoding.ASCII.GetString(patched, 512 + 43, 11) != "REIMSTOOLS " ||
            Encoding.ASCII.GetString(patched, 1536, 11) != "REIMSTOOLS ")
            throw new Exception("PatchFat16VolumeLabel did not update both VBR and root label.");

        // Test safe zip extraction against zip-slip and symlinks
        string slipZip = Path.Combine(folder, "slip.zip");
        using (var zs = System.IO.Compression.ZipFile.Open(slipZip, System.IO.Compression.ZipArchiveMode.Create)) {
            var e = zs.CreateEntry("../escape.txt");
            using var w = new StreamWriter(e.Open()); w.Write("bad");
        }
        try { Services.NativeToolRunner.ExpandZipSafely(slipZip, Path.Combine(folder, "slip-out")); throw new Exception("Zip-slip entry accepted."); }
        catch (InvalidDataException) { }

        if (!Services.NativeVmControlService.CheckHostHardwareCapacity(1, 4096) ||
            Services.NativeVmControlService.CheckHostHardwareCapacity(1, 999_999_999))
            throw new Exception("CheckHostHardwareCapacity failed hardware bounds check.");

        string diagResult = await Services.NativeStorageService.CollectLogsAsync(folder, "", screenshot: true);
        if (!diagResult.Contains("Local diagnostics:", StringComparison.Ordinal))
            throw new Exception("Native CollectLogsAsync failed without VM.");

        for (int i = 0; i < 8; i++) {
            string mac = Services.NativeOpenCoreService.GenerateRandomMac();
            if (mac.StartsWith("52:54:00:", StringComparison.OrdinalIgnoreCase))
                throw new Exception("GenerateRandomMac emitted QEMU OUI 52:54:00: " + mac);
            byte firstByte = Convert.ToByte(mac[..2], 16);
            if ((firstByte & 1) != 0)
                throw new Exception("GenerateRandomMac emitted non-unicast MAC: " + mac);
        }
        string tmplVars = Path.Combine(nativeVm, "firmware", "OVMF_VARS.template.fd");
        string activeVars = Path.Combine(nativeVm, "firmware", "OVMF_VARS.fd");
        Directory.CreateDirectory(Path.GetDirectoryName(tmplVars)!);
        File.WriteAllBytes(tmplVars, [0x41, 0x42, 0x43]);
        File.WriteAllBytes(activeVars, [0x99, 0x99, 0x99]);
        Services.NativeOpenCoreService.SyncIdentitySideEffects(folder, nativeVm, "3c:22:fb:01:02:03", tmplVars);
        if (Services.AtomicFileStore.ReadVmConfig(nativeVm)["mac"]?.GetValue<string>() != "3c:22:fb:01:02:03")
            throw new Exception("SyncIdentitySideEffects did not update config mac.");
        if (!File.ReadAllBytes(activeVars).SequenceEqual(new byte[] { 0x41, 0x42, 0x43 }))
            throw new Exception("SyncIdentitySideEffects did not reset OVMF_VARS.fd from template.");
    }

    private static void CheckUsbDriverResult(string folder)
    {
        string receipt = Path.Combine(folder, "usb-install-result.json");
        void Reject(string json)
        {
            File.WriteAllText(receipt, json);
            try { UsbDriverInstallResult.Read(receipt); throw new Exception("An unconfirmed USB driver result was accepted."); }
            catch (InvalidDataException) { }
        }
        try {
            foreach (bool restart in new[] { false, true }) {
                string json = restart
                    ? "{\"schema\":1,\"installed\":true,\"restart_required\":true,\"exit_code\":3010}"
                    : "{\"schema\":1,\"installed\":true,\"restart_required\":false,\"exit_code\":0}";
                File.WriteAllText(receipt, json);
                if (UsbDriverInstallResult.Read(receipt).RestartRequired != restart || UsbDriverInstallResult.Parse(json).RestartRequired != restart)
                    throw new Exception("The elevated USB installer reboot requirement was lost.");
            }
            foreach (string json in new[] {
                "", "{}", "not JSON", "[]", new string('x', 4097),
                "{\"schema\":1,\"installed\":true,\"restart_required\":false,\"exit_code\":3010}",
                "{\"schema\":1,\"installed\":true,\"restart_required\":true,\"exit_code\":0}",
                "{\"schema\":1,\"installed\":false,\"restart_required\":false,\"exit_code\":0}",
                "{\"schema\":1,\"installed\":true,\"restart_required\":false,\"exit_code\":1603}",
                "{\"schema\":2,\"installed\":true,\"restart_required\":false,\"exit_code\":0}",
                "{\"schema\":1,\"installed\":true,\"restart_required\":\"false\",\"exit_code\":0}"
            }) Reject(json);
            File.Delete(receipt);
            try { UsbDriverInstallResult.Read(receipt); throw new Exception("A missing USB driver result was accepted."); }
            catch (InvalidDataException) { }
        } finally { File.Delete(receipt); }
    }

    private static void CheckPolicy()
    {
        foreach (string state in new[] { "unknown", "future-state", "paused", "prelaunch", "suspended", "shutdown", "running", "stopped", "unprepared" }) {
            foreach (string action in new[] { "Start", "ForceExit", "SetHardware", "SnapshotRestore", "Setup", "ListUsb", "DetachUsb", "AttachUsb", "Clipboard", "EnableCursorAid", "DisableCursorAid", "MoveCursorToMainDisplay", "MoveCursorToExtendedDisplay", "HideHostCursor", "ShowHostCursor", "LightenExtendedDisplay", "RestoreExtendedDisplay" }) {
                if (VmActionPolicy.CanRun(action, state, true, false) || VmActionPolicy.CanRun(action, state, false, true))
                    throw new Exception("An operation bypassed its engine/VM prerequisite");
            }
            if (VmActionPolicy.CanRun("Clipboard", state, true, true) != (state is "running" or "unknown"))
                throw new Exception("Independent clipboard SSH eligibility failed for " + state);
            foreach (string action in new[] { "ListUsb", "DetachUsb", "ResetIphoneUsb", "AttachUsb" }) {
                bool expected = action switch {
                    "ListUsb" => state is "running" or "stopped" or "shutdown" or "paused" or "prelaunch" or "suspended",
                    "DetachUsb" or "ResetIphoneUsb" => state is "running" or "stopped",
                    _ => state == "running"
                };
                if (VmActionPolicy.CanRun(action, state, true, true) != expected)
                    throw new Exception("USB listing/removal/attachment policy failed: " + action + " in " + state);
            }
            if (VmActionPolicy.CanRun("InstallUsbDk", state, true, true) != (state is "stopped" or "unprepared") ||
                !VmActionPolicy.CanRun("InstallUsbDk", state, false, true) || VmActionPolicy.CanRun("InstallUsbDk", state, true, false))
                throw new Exception("USB driver installation bypassed the stopped VM policy or required a VM.");
            foreach (string action in new[] { "SetHardware", "SnapshotRestore", "SetIdentity", "ExpandDisk", "ApplyBootProfile", "EnableGoldenGateProfile", "DisableGoldenGateProfile", "EnableGuestBridge", "DisableGuestBridge", "RemoveBridge", "InstallTap", "PrepareWifi", "DisableWifi" })
                if (VmActionPolicy.CanRun(action, state, true, true) != (state == "stopped")) throw new Exception("An offline operation is enabled for " + state);
            foreach (string action in new[] { "EnableCursorAid", "DisableCursorAid", "MoveCursorToMainDisplay", "MoveCursorToExtendedDisplay", "HideHostCursor", "LightenExtendedDisplay", "RestoreExtendedDisplay" })
                if (VmActionPolicy.CanRun(action, state, true, true) != (state == "running")) throw new Exception("Cursor compatibility bypassed its running VM policy.");
            if (VmActionPolicy.CanRun("ShowHostCursor",state,true,true) != (state is "running" or "paused" or "stopped" or "shutdown" or "prelaunch" or "suspended"))
                throw new Exception("Host cursor recovery is unavailable or bypasses the known-state policy.");
            foreach (string action in new[] { "EnableAppleAccount", "DisableAppleAccount" })
                if (VmActionPolicy.CanRun(action, state, true, true)) throw new Exception("A retired version-specific account patch remains a UI action.");
            if (VmActionPolicy.CanRun("SetCpuPinning", state, true, true) != (state is "stopped" or "shutdown" or "running" or "paused" or "prelaunch" or "suspended") ||
                VmActionPolicy.CanRun("SetSharing", state, true, true) != (state is "stopped" or "shutdown" or "running" or "paused" or "prelaunch" or "suspended") ||
                VmActionPolicy.CanRun("DeployGuestTools", state, true, true) != (state == "running"))
                throw new Exception("Guest Tools / CPU pinning policy failed for " + state);
        }
        if (VmActionPolicy.CanRun("PowerOff", "paused", true, true) || VmActionPolicy.CanRun("Restart", "paused", true, true) ||
            VmActionPolicy.CanRun("ForceExit", "unknown", true, true) || !VmActionPolicy.CanRun("Resume", "paused", true, true))
            throw new Exception("Pause and unknown-state policy failed");
        if (GuestClipboard.ShouldPush("unknown", "old local", null) || GuestClipboard.ShouldPush("unknown", null, null) ||
            !GuestClipboard.ShouldPush("running", "old local", null) || GuestClipboard.ShouldPush("unknown", "shared", "shared") ||
            !GuestClipboard.ShouldPush("unknown", "new local", "guest baseline") ||
            !GuestClipboard.ShouldPush("running", "new local", "guest baseline") || GuestClipboard.ShouldPush("paused", "new local", "guest baseline"))
            throw new Exception("Cold unknown clipboard must pull first and preserve a newer local copy against the guest baseline.");
        if (!VmActionPolicy.StartArguments(true).SequenceEqual(new[] { "-WithInstaller" }) || VmActionPolicy.StartArguments(false).Length != 0)
            throw new Exception("Installer preference is not applied consistently");
        if (!ManagerValidation.Integer(" 8196 ", 4096, 131072, 4, out _) ||
            ManagerValidation.Integer("8193", 4096, 131072, 4, out _) || ManagerValidation.Integer("1e4", 4096, 131072, 4, out _) ||
            ManagerValidation.Integer("-1", 1, 64, 1, out _) || ManagerValidation.Integer("999999999999", 1, 64, 1, out _))
            throw new Exception("Numeric validation failed");
        if (!ManagerValidation.SnapshotName("before-update_1.0") || ManagerValidation.SnapshotName("../escape") ||
            ManagerValidation.SnapshotName("a\n") || ManagerValidation.SnapshotName(new string('a', 65))) throw new Exception("Snapshot name validation failed");
    }

    private static void CheckSafeCreation(string folder)
    {
        string package = Path.Combine(folder, "create-fixtures"); Directory.CreateDirectory(package);
        string descriptor = Path.Combine(package, "occupied.reimsvm"), data = Path.Combine(package, "occupied.data");
        Directory.CreateDirectory(data); string sentinel = Path.Combine(data, "keep.txt"); File.WriteAllText(sentinel, "keep");
        try { VmLibrary.Create(descriptor, data); throw new Exception("Occupied VM data was accepted"); } catch (IOException) { }
        if (File.Exists(descriptor) || File.ReadAllText(sentinel) != "keep") throw new Exception("Rejected creation modified VM data");
        string escape = Path.Combine(package, "escape.reimsvm");
        try { VmLibrary.Create(escape, Path.Combine(folder, "outside-data")); throw new Exception("Escaping data path accepted"); } catch (InvalidDataException) { }
        if (File.Exists(escape)) throw new Exception("Invalid descriptor was written before validation");
        string valid = Path.Combine(package, "valid.reimsvm");
        var entry = VmLibrary.Create(valid, Path.Combine(package, "valid.data"));
        string original = File.ReadAllText(valid);
        try { VmLibrary.Create(valid, Path.Combine(package, "other.data")); throw new Exception("An existing descriptor was overwritten"); } catch (IOException) { }
        if (VmLibrary.Open(valid) != entry || File.ReadAllText(valid) != original || Directory.GetFiles(package, "*.tmp").Length != 0)
            throw new Exception("Atomic VM creation failed");
    }

    internal static async Task CheckBackend()
    {
        string pwsh = Path.Combine(AppContext.BaseDirectory, "runtimes/pwsh/pwsh.exe");
        ProcessStartInfo Command(string script) {
            var info = new ProcessStartInfo(pwsh) { UseShellExecute = false, CreateNoWindow = true, RedirectStandardOutput = true, RedirectStandardError = true };
            foreach (string arg in new[] { "-NoProfile", "-NonInteractive", "-Command", script }) info.ArgumentList.Add(arg);
            return info;
        }
        string output = await BackendCommand.Run(Command("[Console]::Out.Write('ok'); [Console]::Error.Write('diagnostic')"), null, true);
        if (output != "ok") throw new Exception("Backend pipe capture failed");
        try { await BackendCommand.Run(Command("[Console]::Error.Write('expected failure'); exit 7"), null, true); throw new Exception("Backend failure was swallowed"); }
        catch (IOException error) when (error.Message.Contains("expected failure")) { }
        try { await BackendCommand.Run(Command("[Console]::Out.Write(('x' * 1100000))"), null, true); throw new Exception("Unbounded backend output accepted"); }
        catch (InvalidDataException) { }
        using var cancellation = new CancellationTokenSource(TimeSpan.FromMilliseconds(300));
        try { await BackendCommand.Run(Command("Start-Sleep -Seconds 30"), null, true, cancellation.Token); throw new Exception("Read-only helper cancellation was ignored"); }
        catch (OperationCanceledException) { }
    }

    private static void CheckOpenCoreGptAndGoldenGateArgs(string folder)
    {
        string work = Path.Combine(folder, "opencore-gpt-check");
        string efiRoot = Path.Combine(work, "root");
        Directory.CreateDirectory(Path.Combine(efiRoot, "EFI", "BOOT"));
        Directory.CreateDirectory(Path.Combine(efiRoot, "EFI", "OC", "Drivers"));
        Directory.CreateDirectory(Path.Combine(efiRoot, "EFI", "OC", "Kexts", "Lilu.kext", "Contents", "MacOS"));

        byte[] largePayload = new byte[128 * 1024 + 37];
        RandomNumberGenerator.Fill(largePayload);
        File.WriteAllBytes(Path.Combine(efiRoot, "EFI", "BOOT", "BOOTX64.efi"), largePayload);
        byte[] midPayload = new byte[64 * 1024 + 13];
        RandomNumberGenerator.Fill(midPayload);
        File.WriteAllBytes(Path.Combine(efiRoot, "EFI", "OC", "OpenCore.efi"), midPayload);
        File.WriteAllText(Path.Combine(efiRoot, "EFI", "OC", "config.plist"), "<plist><dict><key>Test</key><true/></dict></plist>", Encoding.UTF8);
        File.WriteAllBytes(Path.Combine(efiRoot, "EFI", "OC", "Empty.txt"), []);
        File.WriteAllBytes(Path.Combine(efiRoot, "EFI", "OC", "Kexts", "Lilu.kext", "Contents", "MacOS", "Lilu"), RandomNumberGenerator.GetBytes(8192));
        for (int i = 1; i <= 36; i++) {
            File.WriteAllBytes(
                Path.Combine(efiRoot, "EFI", "OC", "Drivers", $"Driver_LongName_{i:00}.efi"),
                RandomNumberGenerator.GetBytes(512 + i * 7));
        }

        string imgPath = Path.Combine(work, "OpenCore.img");
        NativeOpenCoreImage.BuildAndVerifyGptFat32(efiRoot, imgPath, "OPENCORE");
        NativeOpenCoreImage.VerifyGptFat32(imgPath, efiRoot);

        string corruptImg = Path.Combine(work, "Corrupt.img");
        File.Copy(imgPath, corruptImg, overwrite: true);
        using (var fs = new FileStream(corruptImg, FileMode.Open, FileAccess.ReadWrite, FileShare.None)) {
            fs.Seek(512 + 24, SeekOrigin.Begin);
            int b = fs.ReadByte();
            fs.Seek(512 + 24, SeekOrigin.Begin);
            fs.WriteByte((byte)(b ^ 0x5A));
        }
        bool rejectedCorrupt = false;
        try {
            NativeOpenCoreImage.VerifyGptFat32(corruptImg, efiRoot);
        } catch (InvalidDataException) {
            rejectedCorrupt = true;
        }
        if (!rejectedCorrupt) throw new Exception("VerifyGptFat32 failed to reject a corrupted GPT header");

        string engineDir = Path.Combine(work, "engine");
        string vmDir = Path.Combine(work, "vm");
        string runDir = Path.Combine(vmDir, "logs", "run");
        Directory.CreateDirectory(engineDir);
        Directory.CreateDirectory(runDir);
        var cfg = new JsonObject {
            ["cpus"] = 8,
            ["memory_mib"] = 8192,
            ["resolution"] = "1920x1080",
            ["cpu"] = "Haswell-noTSX",
            ["mac"] = "52:54:00:12:34:56",
            ["qmp_port"] = 4444,
            ["ssh_port"] = 2222,
            ["audio"] = "dsound",
            ["microphone"] = false,
            ["rom"] = Path.Combine(engineDir, "share", "reims", "ReimsVgpu.rom"),
            ["opencore"] = imgPath,
            ["firmware_code"] = Path.Combine(vmDir, "OVMF_CODE.fd"),
            ["firmware_vars"] = Path.Combine(vmDir, "OVMF_VARS.fd"),
            ["active_disk"] = Path.Combine(vmDir, "current.qcow2"),
            ["network"] = new JsonObject { ["mode"] = "nat" }
        };

        string[] tahoeArgs = [.. NativeGuestAndLaunchService.BuildQemuArguments(engineDir, vmDir, cfg, runDir, paused: false, withoutInstaller: true, hideHostCursor: true, goldenGate: false)];
        var explicitMacOs = cfg.DeepClone().AsObject();
        explicitMacOs["guest_os"] = "macos";
        if (!tahoeArgs.SequenceEqual(NativeGuestAndLaunchService.BuildQemuArguments(
                engineDir, vmDir, explicitMacOs, runDir, paused: false, withoutInstaller: true, hideHostCursor: true)))
            throw new Exception("An explicit macOS profile changed legacy launch arguments.");
        var linuxConfig = cfg.DeepClone().AsObject();
        linuxConfig["guest_os"] = "linux";
        linuxConfig.Remove("opencore");
        linuxConfig.Remove("rom");
        linuxConfig["iso"] = Path.Combine(vmDir, "installer,64.iso");
        string[] linuxInstall = [.. NativeGuestAndLaunchService.BuildQemuArguments(
            engineDir, vmDir, linuxConfig, runDir, paused: false, withoutInstaller: false,
            hideHostCursor: false, forceNoReboot: true)];
        if (!linuxInstall.Contains("virtio-vga-gl,blob=on,hostmem=4G,venus=on") ||
            !linuxInstall.Contains("q35,hpet=off") || !linuxInstall.Contains("whpx"))
            throw new Exception("Linux installer arguments omitted Venus or WHPX.");
        if (!linuxInstall.Contains("virtio-blk-pci,drive=disk,bootindex=2") ||
            !linuxInstall.Contains("ide-cd,bus=ide.0,drive=installer,bootindex=1") || !linuxInstall.Contains("-no-reboot"))
            throw new Exception("Linux installer arguments lost firmware boot order or cold reboot handling.");
        if (!linuxInstall.Any(arg => arg.StartsWith("id=installer,", StringComparison.Ordinal) &&
                                     arg.EndsWith("installer,,64.iso", StringComparison.Ordinal)))
            throw new Exception("Linux installer arguments did not escape the ISO path.");
        if (linuxInstall.Any(arg => arg.StartsWith("apple-gfx-pci,", StringComparison.Ordinal) ||
                                    arg.StartsWith("id=opencore,", StringComparison.Ordinal) ||
                                    arg.StartsWith("ide-hd,drive=opencore,", StringComparison.Ordinal)))
            throw new Exception("Linux installer arguments included a macOS boot device.");

        linuxConfig.Remove("iso");
        string[] linuxDisk = [.. NativeGuestAndLaunchService.BuildQemuArguments(
            engineDir, vmDir, linuxConfig, runDir, paused: true, withoutInstaller: true,
            hideHostCursor: false, forceNoReboot: false)];
        if (linuxDisk.Any(arg => arg.StartsWith("id=installer,", StringComparison.Ordinal) ||
                                 arg.StartsWith("ide-cd,bus=ide.0,drive=installer,", StringComparison.Ordinal)) ||
            linuxDisk.Contains("-no-reboot") || !linuxDisk.Contains("-S"))
            throw new Exception("Linux disk-only boot carried installer or cold reboot flags.");

        var windowsConfig = linuxConfig.DeepClone().AsObject();
        windowsConfig["guest_os"] = "windows";
        windowsConfig["iso"] = Path.Combine(vmDir, "Windows, x64.iso");
        windowsConfig["virtio_iso"] = Path.Combine(vmDir, "VirtIO, drivers.iso");
        windowsConfig["venus_iso"] = Path.Combine(vmDir, "Venus drivers.iso");
        foreach (bool withoutInstaller in new[] { false, true }) {
            var windowsArgs = NativeGuestAndLaunchService.BuildQemuArguments(
                engineDir, vmDir, windowsConfig, runDir, paused: false, withoutInstaller,
                hideHostCursor: false, forceNoReboot: !withoutInstaller);
            if (!windowsArgs.Contains("WINQ Windows") ||
                !windowsArgs.Contains("virtio-vga-gl,blob=on,hostmem=4G,venus=on") ||
                !windowsArgs.Contains("virtio-blk-pci,drive=disk,bootindex=2") ||
                !windowsArgs.Contains("ide-cd,bus=ide.1,drive=virtio-drivers") ||
                !windowsArgs.Contains("ide-cd,bus=ide.2,drive=venus-drivers") ||
                !windowsArgs.Any(arg => arg.StartsWith("id=virtio-drivers,", StringComparison.Ordinal) &&
                                        arg.Contains("readonly=on", StringComparison.Ordinal) &&
                                        arg.EndsWith("VirtIO,, drivers.iso", StringComparison.Ordinal)) ||
                windowsArgs.Contains("ide-cd,bus=ide.0,drive=installer,bootindex=1") == withoutInstaller ||
                windowsArgs.Contains("-no-reboot") == withoutInstaller)
                throw new Exception("Windows launch lost Venus, disk boot order, reboot handling, or driver media.");
        }

        string tahoeLine = string.Join(" ", tahoeArgs);
        if (!tahoeLine.Contains("apple-gfx-pci") || !tahoeLine.Contains("display-modes") ||
            !tahoeLine.Contains("hide-host-cursor") || !tahoeLine.Contains("x-speed=16,x-width=32") ||
            !tahoeLine.Contains("usb-audio,id=audio,audiodev=snd0,bus=xhci.0"))
            throw new Exception("Standard Tahoe QEMU arguments lost expected apple-gfx-pci or usb-audio properties");
        if (tahoeLine.Contains("memory-backend-ram") || tahoeLine.Contains("reims-graphics-pci") ||
            tahoeLine.Contains("virtio-sound-pci"))
            throw new Exception("Standard Tahoe QEMU arguments unexpectedly included Golden Gate options");
        string tahoeStripped = string.Join(" ", NativeGuestAndLaunchService.StripVariableLaunchFlags(tahoeArgs));
        if (tahoeStripped.Contains("hide-host-cursor"))
            throw new Exception("StripVariableLaunchFlags failed to strip hide-host-cursor from apple-gfx-pci");

        string ggRomPath = Path.Combine(engineDir, "share", "ReimsGraphics.rom");
        string[] ggArgs = [.. NativeGuestAndLaunchService.BuildQemuArguments(engineDir, vmDir, cfg, runDir, paused: false, withoutInstaller: true, hideHostCursor: false, goldenGate: true, romOverride: ggRomPath)];
        string ggLine = string.Join(" ", ggArgs);
        if (!ggLine.Contains("reims-graphics-pci") || !ggLine.Contains("ReimsGraphics.rom") ||
            !ggLine.Contains("q35,memory-backend=ram,max-ram-below-4g=1G") ||
            !ggLine.Contains("memory-backend-ram,id=ram,size=8192M,share=on") ||
            !ggLine.Contains("speed=16,width=32") ||
            !ggLine.Contains("virtio-sound-pci,id=audio,audiodev=snd0,addr=0x7,streams=1,x-ascending-capabilities=on"))
            throw new Exception("Golden Gate QEMU arguments missed required reims-graphics-pci, shared RAM, or virtio-sound-pci flags");
        if (ggLine.Contains("apple-gfx-pci") || ggLine.Contains("display-modes") ||
            ggLine.Contains("hide-host-cursor") || ggLine.Contains("x-speed=16") ||
            ggLine.Contains("usb-audio"))
            throw new Exception("Golden Gate QEMU arguments included unsupported apple-gfx-pci or usb-audio properties");
        var ggMicCfg = (JsonObject)cfg.DeepClone();
        ggMicCfg["audio"] = "dsound";
        ggMicCfg["microphone"] = true;
        string ggMicLine = string.Join(" ", NativeGuestAndLaunchService.BuildQemuArguments(engineDir, vmDir, ggMicCfg, runDir, paused: false, withoutInstaller: true, hideHostCursor: false, goldenGate: true, romOverride: ggRomPath));
        if (!ggMicLine.Contains("virtio-sound-pci,id=audioin,audiodev=mic0,addr=0x8,streams=1,input-streams=1,x-ascending-capabilities=on"))
            throw new Exception("Golden Gate QEMU arguments missed expected virtio-sound-pci microphone input device");
        string[] ggStripped = NativeGuestAndLaunchService.StripVariableLaunchFlags(ggArgs);
        if (ggStripped.Length != ggArgs.Length)
            throw new Exception("StripVariableLaunchFlags unexpectedly altered Golden Gate arguments");

        string customEngine = Path.Combine(work, "custom-gg-engine");
        string customBin = Path.Combine(customEngine, "bin");
        Directory.CreateDirectory(customBin);
        string customQemu = Path.Combine(customBin, "qemu-system-x86_64.exe");
        File.WriteAllBytes(customQemu, []);
        string defaultQemu = Path.Combine(engineDir, "bin", "qemu-system-x86_64.exe");
        string stateDir = Path.Combine(vmDir, "state");
        Directory.CreateDirectory(stateDir);
        string cfgFile = Path.Combine(stateDir, "config.json");
        File.WriteAllText(cfgFile, JsonSerializer.Serialize(new { schema = 1, engine_root = customEngine, qemu_executable = customQemu }), Encoding.UTF8);

        var resolvedStart = ActionRouter.ResolveVmExecutionTarget("Start", engineDir, vmDir, hasVm: true, defaultQemu);
        if (!string.Equals(resolvedStart.EngineRoot, Path.GetFullPath(customEngine), StringComparison.OrdinalIgnoreCase) ||
            !string.Equals(resolvedStart.QemuExecutable, Path.GetFullPath(customQemu), StringComparison.OrdinalIgnoreCase))
            throw new Exception("ResolveVmExecutionTarget did not select per-VM engine_root/qemu_executable override");

        var resolvedSetup = ActionRouter.ResolveVmExecutionTarget("Setup", engineDir, vmDir, hasVm: true, defaultQemu);
        if (!string.Equals(resolvedSetup.EngineRoot, engineDir, StringComparison.OrdinalIgnoreCase) ||
            !string.Equals(resolvedSetup.QemuExecutable, defaultQemu, StringComparison.OrdinalIgnoreCase))
            throw new Exception("ResolveVmExecutionTarget unexpectedly overrode Setup target");

        string ggRomFile = Path.Combine(customEngine, "share", "reims", "ReimsGraphics.rom");
        Directory.CreateDirectory(Path.GetDirectoryName(ggRomFile)!);
        File.WriteAllBytes(ggRomFile, [0x55, 0xaa]);
        if (!NativeStatusService.IsGoldenGateEngine(customEngine))
            throw new Exception("IsGoldenGateEngine failed to detect ReimsGraphics.rom");
        var ggLock = AtomicFileStore.ReadJsonNode(NativeStatusService.ResolveScriptAssetPath("golden-gate-engine-lock.json")).AsObject();
        var ggPinDoc = new JsonObject { ["schema"] = 1, ["id"] = ggLock["id"]?.GetValue<string>() ?? "gg-engine-37ac03a0-0b4dff0c-1" };
        if (NativeStatusService.ResolveMatchingEnginePin(ggPinDoc)["asset"]?.GetValue<string>() != "GoldenGateEngine-win-x64.zip")
            throw new Exception("ResolveMatchingEnginePin failed to match Golden Gate engine lock");
    }

    private static async Task CheckQmp(bool error)
    {
        var listener=new TcpListener(IPAddress.Loopback,0); listener.Start();
        int port=((IPEndPoint)listener.LocalEndpoint).Port;
        Task server=Task.Run(async ()=> {
            for(int attempt=0;attempt<2;attempt++) {
            using var socket=await listener.AcceptTcpClientAsync();
            using var lease=new Mutex(false,$"Local\\ReimsManager.Qmp.{port}");
            if(lease.WaitOne(0)) { lease.ReleaseMutex();throw new Exception("QMP query did not acquire the shared connection lease"); }
            using var stream=socket.GetStream();
            using var reader=new StreamReader(stream,Encoding.UTF8,false,1024,true);
            using var writer=new StreamWriter(stream,new UTF8Encoding(false),1024,true) {AutoFlush=true};
            await writer.WriteLineAsync("{\"QMP\":{}}");
            foreach (string command in new[]{"qmp_capabilities","query-status"}) {
                using var request=JsonDocument.Parse(await reader.ReadLineAsync() ?? throw new Exception("Missing QMP request"));
                if(request.RootElement.GetProperty("execute").GetString()!=command) throw new Exception("QMP handshake order changed");
                string id=request.RootElement.GetProperty("id").GetString()!;
                await writer.WriteLineAsync("{\"event\":\"RESUME\"}");
                object response=error && command=="query-status"
                    ? new {error=new {desc="Expected rejection"},id}
                    : (object)new {@return=new {status="running"},id};
                await writer.WriteLineAsync(JsonSerializer.Serialize(response));
            }
            }
        });
        try {
            try {
                string[] results=await Task.WhenAll(LiveVmStatus.Query(port),LiveVmStatus.Query(port));
                if(error || results.Any(result=>result!="running")) throw new Exception("QMP response validation failed");
            } catch (IOException) when(error) { }
            await server.WaitAsync(TimeSpan.FromSeconds(5));
        } finally { listener.Stop(); }
    }

    private sealed class MockClipboardBridge : GuestToolsServer.IClipboardBridge
    {
        public string? Text;
        public byte[]? Png;
        public string? GetText() => Text;
        public void SetText(string text) => Text = text;
        public byte[]? GetPngImage() => Png;
        public void SetPngImage(byte[] pngBytes) => Png = [.. pngBytes];
    }

    private static async Task CheckIssue39ServicesAsync(string folder)
    {
        // 1. Hybrid CPU topology (P + E + LP-E), auto/p_only/p_and_e/manual/off masks, recommended memory
        var hybridCores = new (byte EfficiencyClass, ulong Group0Mask, bool HasSmt)[] {
            (2, 0b0000_0011UL, true),
            (2, 0b0000_1100UL, true),
            (1, 0b0001_0000UL, false),
            (1, 0b0010_0000UL, false),
            (0, 0b1100_0000UL, false)
        };
        var topo = HostTopologyService.BuildTopology(hybridCores, 0b1111_1111UL);
        if (!topo.IsHybrid || topo.PhysicalCount != 5 || topo.PLogicalCount != 4 || topo.ELogicalCount != 2 || topo.LpELogicalCount != 2 ||
            topo.AllPMask != 0b0000_1111UL || topo.AllPEMask != 0b0011_1111UL)
            throw new Exception("Hybrid CPU topology classification failed");
        if (HostTopologyService.ComputeAffinityMask(topo, 4, "auto") != 0b0000_1111UL ||
            HostTopologyService.ComputeAffinityMask(topo, 6, "auto") != 0b0011_1111UL ||
            HostTopologyService.ComputeAffinityMask(topo, 8, "auto") != 0b1111_1111UL ||
            HostTopologyService.ComputeAffinityMask(topo, 2, "p_only") != 0b0000_1111UL ||
            HostTopologyService.ComputeAffinityMask(topo, 2, "p_and_e") != 0b0011_1111UL ||
            HostTopologyService.ComputeAffinityMask(topo, 2, "manual", "0x5") != 0x5UL ||
            HostTopologyService.ComputeAffinityMask(topo, 2, "off") != 0)
            throw new Exception("Hybrid CPU affinity mask calculation failed");
        try { HostTopologyService.ComputeAffinityMask(topo, 2, "manual", "0x0"); throw new Exception("Zero manual CPU mask was accepted"); }
        catch (InvalidDataException) { }
        var uniform = HostTopologyService.BuildTopology([(0, 0b0001UL, false), (0, 0b0010UL, false)], 0b0011UL);
        if (uniform.IsHybrid || HostTopologyService.ComputeAffinityMask(uniform, 2, "auto") != 0)
            throw new Exception("Uniform CPU auto pinning should defer to OS");

        if (HostTopologyService.ComputeRecommendedMemoryMiB(8192) != 4096 ||
            HostTopologyService.ComputeRecommendedMemoryMiB(16384) != 8192 ||
            HostTopologyService.ComputeRecommendedMemoryMiB(65536) != 32768 ||
            HostTopologyService.ComputeRecommendedMemoryMiB(131072) != 32768)
            throw new Exception("Recommended host memory heuristic mismatch");
        _ = HostTopologyService.HasWhvResetPartition;
        var memSnap = HostTopologyService.QueryHostMemory();
        if (memSnap.TotalPhysMiB <= 0 || memSnap.AvailCommitMiB < 0)
            throw new Exception("Host memory query returned invalid metrics");

        // 2. -no-reboot + AF_UNIX QMP args & real UnixDomainSocketEndPoint roundtrip
        string qmpCheckVm = Path.Combine(folder, "日本語 VM");
        string unixSockPath = QmpClient.GetUnixSocketPath(qmpCheckVm);
        if (unixSockPath.Any(c => c > 0x7F) || Encoding.UTF8.GetByteCount(unixSockPath) > 95)
            throw new Exception($"QmpClient.GetUnixSocketPath exceeded Windows AF_UNIX ASCII/length limits: {unixSockPath}");

        string engineDir = Path.Combine(folder, "unix-qmp-engine");
        string stateDir = Path.Combine(qmpCheckVm, "state");
        Directory.CreateDirectory(engineDir);
        Directory.CreateDirectory(stateDir);
        var qmpCfg = new JsonObject {
            ["schema"] = 1,
            ["cpus"] = 4,
            ["memory_mib"] = 4096,
            ["cpu"] = "host",
            ["mac"] = "52:54:00:12:34:56",
            ["qmp_port"] = 4445,
            ["ssh_port"] = 2222,
            ["audio"] = "none",
            ["resolution"] = "1920x1080",
            ["rom"] = Path.Combine(engineDir, "efi-virtio.rom"),
            ["firmware_code"] = Path.Combine(engineDir, "OVMF_CODE.fd"),
            ["firmware_vars"] = Path.Combine(qmpCheckVm, "OVMF_VARS.fd"),
            ["opencore"] = Path.Combine(qmpCheckVm, "OpenCore.img"),
            ["active_disk"] = Path.Combine(qmpCheckVm, "macOS.qcow2"),
            ["network"] = new JsonObject { ["mode"] = "nat" }
        };
        string runDir = Path.Combine(folder, "unix-qmp-run");
        Directory.CreateDirectory(runDir);
        string noRebootArgs = string.Join(" ", NativeGuestAndLaunchService.BuildQemuArguments(engineDir, qmpCheckVm, qmpCfg, runDir, paused: false, withoutInstaller: true, hideHostCursor: false, goldenGate: true, forceNoReboot: true));
        if (!noRebootArgs.Contains("-no-reboot") || !noRebootArgs.Contains("-qmp unix:"))
            throw new Exception("BuildQemuArguments(forceNoReboot: true) omitted -no-reboot or unix QMP");
        string normalArgs = string.Join(" ", NativeGuestAndLaunchService.BuildQemuArguments(engineDir, qmpCheckVm, qmpCfg, runDir, paused: false, withoutInstaller: true, hideHostCursor: false, goldenGate: true, forceNoReboot: false));
        if (normalArgs.Contains("-no-reboot") || normalArgs.Contains("-qmp unix:"))
            throw new Exception("BuildQemuArguments(forceNoReboot: false) unexpectedly included -no-reboot");

        string testSock = Path.Combine(Path.GetTempPath(), $"rm-qt-{Guid.NewGuid():N}"[..16] + ".sock");
        if (File.Exists(testSock)) File.Delete(testSock);
        using (var unixListener = new Socket(AddressFamily.Unix, SocketType.Stream, ProtocolType.Unspecified)) {
            unixListener.Bind(new UnixDomainSocketEndPoint(testSock));
            unixListener.Listen(2);
            Task unixSrv = Task.Run(async () => {
                for (int round = 0; round < 3; round++) {
                    using Socket acc = await unixListener.AcceptAsync();
                    using var stream = new NetworkStream(acc, ownsSocket: false);
                    using var reader = new StreamReader(stream, Encoding.UTF8, false, 1024, true);
                    using var writer = new StreamWriter(stream, new UTF8Encoding(false), 1024, true) { AutoFlush = true, NewLine = "\n" };
                    await writer.WriteLineAsync("{\"QMP\":{}}");
                    using var capReq = JsonDocument.Parse(await reader.ReadLineAsync() ?? "");
                    string capId = capReq.RootElement.GetProperty("id").GetString()!;
                    await writer.WriteLineAsync(JsonSerializer.Serialize(new { @return = new { }, id = capId }));
                    if (round == 0) {
                        using var cmdReq = JsonDocument.Parse(await reader.ReadLineAsync() ?? "");
                        string cmdId = cmdReq.RootElement.GetProperty("id").GetString()!;
                        await writer.WriteLineAsync(JsonSerializer.Serialize(new { @return = new { ok = true }, id = cmdId }));
                    } else {
                        bool guest = round == 1;
                        await writer.WriteLineAsync(JsonSerializer.Serialize(new {
                            @event = "SHUTDOWN",
                            data = new { guest, reason = guest ? "guest-reset" : "host-qmp-system-reset" }
                        }));
                    }
                }
            });
            try {
                using var cmdRes = await QmpClient.ExecuteUnixAsync(testSock, "quit");
                if (!cmdRes.RootElement.TryGetProperty("ok", out var okP) || !okP.GetBoolean())
                    throw new Exception("ExecuteUnixAsync failed");
                string? ev = await QmpClient.WaitForResetOrShutdownEventUnixAsync(testSock, CancellationToken.None);
                if (ev != "reset")
                    throw new Exception($"WaitForResetOrShutdownEventUnixAsync expected reset, got {ev}");
                string? hostReset = await QmpClient.WaitForResetOrShutdownEventUnixAsync(testSock, CancellationToken.None);
                if (hostReset != "reset")
                    throw new Exception($"Cold reboot monitor did not recognize a QMP reset: {hostReset}");
                await unixSrv.WaitAsync(TimeSpan.FromSeconds(5));
            } finally {
                if (File.Exists(testSock)) File.Delete(testSock);
            }
        }

        // 3. GuestToolsServer 127.0.0.1 HTTP + RFC 4918 WebDAV + Volume GUID + Junction security check
        string shareBase = Path.Combine(folder, "guest-tools-shares");
        string rwDir = Path.Combine(shareBase, "rw-work");
        string roDir = Path.Combine(shareBase, "ro-ref");
        string secretDir = Path.Combine(folder, "outside-secret");
        Directory.CreateDirectory(rwDir);
        Directory.CreateDirectory(roDir);
        Directory.CreateDirectory(secretDir);
        File.WriteAllText(Path.Combine(roDir, "readme.txt"), "hello readonly", Encoding.UTF8);
        File.WriteAllText(Path.Combine(secretDir, "secret.txt"), "top-secret", Encoding.UTF8);

        string junctionPath = Path.Combine(rwDir, "escape-junction");
        using (var mkj = Process.Start(new ProcessStartInfo("cmd.exe", $"/c mklink /J \"{junctionPath}\" \"{secretDir}\"") {
            UseShellExecute = false, CreateNoWindow = true, RedirectStandardOutput = true, RedirectStandardError = true
        })!) {
            await mkj.WaitForExitAsync();
        }
        if (Directory.Exists(junctionPath)) {
            if (GuestToolsServer.ResolveSafePath(rwDir, ["escape-junction", "secret.txt"], allowMissingLeaf: false, out bool blockedRep) is not null || !blockedRep)
                throw new Exception("GuestToolsServer failed to block NTFS junction reparse point traversal");
        }

        string winRoot = Path.GetPathRoot(Environment.SystemDirectory) ?? "C:\\";
        if (!GuestToolsServer.TryGetVolumeGuidForMountPoint(winRoot, out string sysVolGuid) ||
            !GuestToolsServer.TryResolveVolumeGuidPath(sysVolGuid, out string resolvedRoot) ||
            !string.Equals(resolvedRoot.TrimEnd('\\'), winRoot.TrimEnd('\\'), StringComparison.OrdinalIgnoreCase))
            throw new Exception("Volume GUID pinning roundtrip failed on system drive");

        var clip = new MockClipboardBridge();
        await using var gtServer = new GuestToolsServer(clip, fixedToken: null);
        string testVmId = GuestToolsServer.ComputeVmId(qmpCheckVm);
        string sysDriveLetter = winRoot.TrimEnd('\\', ':');
        gtServer.RegisterVm(new GuestToolsServer.VmShareRegistration(
            testVmId,
            qmpCheckVm,
            [
                new GuestToolsServer.SharedFolderConfig("Work", rwDir, ReadOnly: false),
                new GuestToolsServer.SharedFolderConfig("Refs", roDir, ReadOnly: true)
            ],
            [new GuestToolsServer.SharedDriveConfig(sysDriveLetter, sysVolGuid)]));

        using var httpHandler = new System.Net.Http.HttpClientHandler { UseProxy = false };
        using var http = new System.Net.Http.HttpClient(httpHandler) { BaseAddress = new Uri($"http://127.0.0.1:{gtServer.Port}") };
        var unauth = await http.GetAsync("/v1/status");
        if (unauth.StatusCode != HttpStatusCode.Unauthorized)
            throw new Exception($"Expected 401 for unauthenticated GuestTools call, got {unauth.StatusCode}");

        http.DefaultRequestHeaders.Authorization = new System.Net.Http.Headers.AuthenticationHeaderValue("Bearer", gtServer.Token);
        var stResp = await http.GetAsync("/v1/status");
        stResp.EnsureSuccessStatusCode();
        string stJson = await stResp.Content.ReadAsStringAsync();
        if (!stJson.Contains(testVmId, StringComparison.Ordinal))
            throw new Exception("GuestTools /v1/status missing registered VM");

        // Clipboard text + ETag 304
        var txtPost = await http.PostAsync("/v1/clipboard/text", new System.Net.Http.ByteArrayContent(Encoding.UTF8.GetBytes("日本語コピー 📋")));
        txtPost.EnsureSuccessStatusCode();
        var txtGet = await http.GetAsync("/v1/clipboard/text");
        if (await txtGet.Content.ReadAsStringAsync() != "日本語コピー 📋")
            throw new Exception("GuestTools UTF-8 clipboard roundtrip failed");
        var txtEtag = txtGet.Headers.ETag?.Tag ?? throw new Exception("Missing clipboard text ETag");
        using (var condReq = new System.Net.Http.HttpRequestMessage(System.Net.Http.HttpMethod.Get, "/v1/clipboard/text")) {
            condReq.Headers.TryAddWithoutValidation("If-None-Match", txtEtag);
            var condResp = await http.SendAsync(condReq);
            if (condResp.StatusCode != HttpStatusCode.NotModified)
                throw new Exception("Clipboard text If-None-Match did not return 304");
        }

        // Clipboard image reject non-PNG, accept valid PNG + ETag 304
        var badPng = await http.PostAsync("/v1/clipboard/image", new System.Net.Http.ByteArrayContent(Encoding.ASCII.GetBytes("not-a-png")));
        if (badPng.StatusCode != HttpStatusCode.BadRequest && badPng.StatusCode != HttpStatusCode.UnsupportedMediaType)
            throw new Exception("GuestTools accepted non-PNG image payload");
        byte[] samplePng = [0x89, 0x50, 0x4E, 0x47, 0x0D, 0x0A, 0x1A, 0x0A, 0, 0, 0, 13, 0x49, 0x48, 0x44, 0x52, 0, 0, 0, 1, 0, 0, 0, 1, 8, 2, 0, 0, 0];
        (await http.PostAsync("/v1/clipboard/image", new System.Net.Http.ByteArrayContent(samplePng))).EnsureSuccessStatusCode();
        var pngGet = await http.GetAsync("/v1/clipboard/image");
        if (!(await pngGet.Content.ReadAsByteArrayAsync()).SequenceEqual(samplePng))
            throw new Exception("GuestTools PNG image clipboard roundtrip failed");

        // WebDAV PUT / GET / MKCOL / PROPFIND / read-only enforcement / drives read-only
        (await http.PutAsync($"/dav/{testVmId}/Work/note.txt", new System.Net.Http.ByteArrayContent("guest-data"u8.ToArray()))).EnsureSuccessStatusCode();
        if (await http.GetStringAsync($"/dav/{testVmId}/Work/note.txt") != "guest-data")
            throw new Exception("WebDAV PUT/GET roundtrip failed");
        var roPut = await http.PutAsync($"/dav/{testVmId}/Refs/blocked.txt", new System.Net.Http.ByteArrayContent("nope"u8.ToArray()));
        if (roPut.StatusCode != HttpStatusCode.Forbidden)
            throw new Exception("WebDAV allowed write on read-only share");
        var drvPut = await http.PutAsync($"/dav/{testVmId}/drives/{sysDriveLetter}/blocked.txt", new System.Net.Http.ByteArrayContent("nope"u8.ToArray()));
        if (drvPut.StatusCode != HttpStatusCode.Forbidden)
            throw new Exception("WebDAV allowed write under read-only /drives/");
        using (var infProp = new System.Net.Http.HttpRequestMessage(new System.Net.Http.HttpMethod("PROPFIND"), $"/dav/{testVmId}/")) {
            infProp.Headers.TryAddWithoutValidation("Depth", "infinity");
            var infResp = await http.SendAsync(infProp);
            if (infResp.StatusCode != HttpStatusCode.Forbidden)
                throw new Exception("WebDAV allowed Depth: infinity");
        }
        using (var propReq = new System.Net.Http.HttpRequestMessage(new System.Net.Http.HttpMethod("PROPFIND"), $"/dav/{testVmId}/")) {
            propReq.Headers.TryAddWithoutValidation("Depth", "1");
            var propResp = await http.SendAsync(propReq);
            if ((int)propResp.StatusCode != 207)
                throw new Exception($"Expected 207 Multi-Status, got {propResp.StatusCode}");
            string xml = await propResp.Content.ReadAsStringAsync();
            if (!xml.Contains($"/dav/{testVmId}/Work/", StringComparison.Ordinal) ||
                !xml.Contains($"/dav/{testVmId}/drives/", StringComparison.Ordinal))
                throw new Exception("WebDAV PROPFIND root listing missing Work or drives");
        }

        // 4. Golden Gate Setup Manager deferred engine prerequisite + safe SMBIOS presets + Hao ARM64 status checks
        string deferredJson = await Services.NativeStatusService.GetPrerequisitesJsonAsync("", AppContext.BaseDirectory, 4, 8192, CancellationToken.None, allowDeferredEngine: true);
        using (var dDoc = JsonDocument.Parse(deferredJson)) {
            var dChecks = dDoc.RootElement.GetProperty("checks").EnumerateArray().ToArray();
            var engCheck = dChecks.First(c => c.GetProperty("id").GetString() == "engine");
            var addonCheck = dChecks.First(c => c.GetProperty("id").GetString() == "guest_addon");
            if (engCheck.GetProperty("required").GetBoolean() || !engCheck.GetProperty("ready").GetBoolean() ||
                addonCheck.GetProperty("required").GetBoolean() || !addonCheck.GetProperty("ready").GetBoolean())
                throw new Exception("Deferred engine prerequisite gate did not allow pre-setup progression.");
        }

        if (!Services.NativeOpenCoreService.GoldenGateSafeModels.Any(m => m.Model == "MacBookPro16,1") ||
            !Services.NativeOpenCoreService.GoldenGateSafeModels.Any(m => m.Model == "iMac20,1") ||
            !Services.NativeOpenCoreService.GoldenGateSafeModels.Any(m => m.Model == "MacPro7,1"))
            throw new Exception("Golden Gate safe SMBIOS preset list missing required verified models.");

        if (!VmActionPolicy.CanRun("GetHaoStatus", "running", true, true) ||
            !VmActionPolicy.CanRun("PrepareArm64App", "running", true, true) ||
            !VmActionPolicy.CanRun("RunArm64App", "running", true, true) ||
            VmActionPolicy.CanRun("RunArm64App", "stopped", true, true))
            throw new Exception("VmActionPolicy Hao ARM64 running-state gate failed.");

        string sampleHao = JsonSerializer.Serialize(new {
            schema = 1,
            available = true,
            arch_label = "x86_64 + ARM64 (Hao)",
            arm64_apps = new[] {
                new { name = "ArmOnly.app", path = "/Applications/ArmOnly.app", arm64_only = true, prepared = true }
            }
        });
        var (haoSummary, haoPaths) = MainWindow.ParseHaoStatusSummary(sampleHao);
        if (!haoSummary.Contains("x86_64 + ARM64 (Hao)", StringComparison.Ordinal) || haoPaths.Length != 1 || haoPaths[0] != "/Applications/ArmOnly.app")
            throw new Exception("MainWindow.ParseHaoStatusSummary returned unexpected result: " + haoSummary);

        try {
            await Services.NativeVmControlService.PrepareArm64AppAsync(qmpCheckVm, "/Applications/NotAnApp");
            throw new Exception("PrepareArm64AppAsync accepted non-.app bundle path.");
        } catch (InvalidDataException) { }
    }
}
