using System.Diagnostics;
using System.IO;
using System.Text.Json;
using System.Windows;
using System.Windows.Controls;
using Microsoft.Win32;

namespace ReimsManager;

public partial class MainWindow
{
    private readonly List<VmEntry> machines = [];
    private bool consoleDetached;
    private string VmDirectory => selectedEntry?.Directory ?? Path.Combine(ManagerSettings.DataDirectory, "Setup");

    private void LoadLibrary()
    {
        machines.Clear();
        foreach (string path in settings.VirtualMachines.Distinct(StringComparer.OrdinalIgnoreCase)) {
            var entry = VmLibrary.Registered(path);
            machines.Add(entry);
            if (!entry.IsAvailable) AppendLog(UiText.Format($"VM を読み込めません: {path}\n{entry.Problem}\n"));
        }
        UpdateLibraryView();
        if (machines.Count > 0) Library.SelectedItem = machines.FirstOrDefault(x => string.Equals(x.File, settings.SelectedVm, StringComparison.OrdinalIgnoreCase)) ?? machines[0];
        else if (selectedEntry is not null) { selectedEntry = null; ResetVmContext(); }
        // Disconnected drives and malformed descriptors must not disappear on the next save.
        UpdatePowerControls();
    }

    private bool AddVm(VmEntry entry)
    {
        int existing = machines.FindIndex(x => string.Equals(x.File, entry.File, StringComparison.OrdinalIgnoreCase));
        if (existing < 0) machines.Add(entry); else machines[existing] = entry;
        settings.RegisterVm(entry.File);
        bool saved = SavePreferences();
        LibrarySearch.Clear();
        UpdateLibraryView();
        Library.SelectedItem = machines.FirstOrDefault(x => string.Equals(x.File, entry.File, StringComparison.OrdinalIgnoreCase));
        return saved;
    }

    private async void VmChanged(object sender, SelectionChangedEventArgs e)
    {
        if (Tabs is null || restoringSelection || e.Source != Library || Library.SelectedItem is not VmEntry entry || entry == selectedEntry) return;
        if (IsUiBusy || !DiscardPendingChanges()) {
            restoringSelection = true;
            try { Library.SelectedItem = selectedEntry; }
            finally { restoringSelection = false; }
            return;
        }
        selectedEntry = entry;
        ResetVmContext();
        VmTitle.Text = entry.Name; VmLocation.Text = entry.Directory;
        settings.SelectedVm = entry.File;
        SavePreferences();
        if (!selfTest) {
            await RefreshState();
            if (entry.IsAvailable && entry == selectedEntry && !closing && HasEngine && currentState != "unprepared") await ReadIdentity();
        }
    }

    internal void OpenVmFile(string file)
    {
        if (IsUiBusy) return;
        try {
            var entry = VmLibrary.Open(file);
            if (!DiscardPendingChanges() || !RestoreSettingsDrafts()) return;
            AddVm(entry);
        } catch (Exception error) { ShowError(error.Message); }
    }

    private void OpenVm(object sender, RoutedEventArgs e)
    {
        if (IsUiBusy) return;
        var dialog = new OpenFileDialog { Filter = UiText.T("Reims 仮想マシン|*.reimsvm"), Title = UiText.T("保存済みの VM を開く") };
        if (dialog.ShowDialog(this) == true) OpenVmFile(dialog.FileName);
    }

    private async void ReloadLibrary(object sender, RoutedEventArgs e)
    {
        if (IsUiBusy || !DiscardPendingChanges() || !RestoreSettingsDrafts()) return;
        var saved = ManagerSettings.Load(out var warning);
        bool engineChanged = saved.EngineRoot != settings.EngineRoot || saved.QemuExecutable != settings.QemuExecutable;
        bool adoptEngine = !HasVm || currentState is "stopped" or "unprepared";
        settings.SynchronizeFrom(saved, adoptEngine);
        if (engineChanged) {
            if (adoptEngine) { Root.Text = settings.EngineRoot; ResetVmContext(); }
            else ShowError(UiText.T("別のウィンドウでエンジンの設定が変わりました。現在の接続を維持しています。VM の完全終了後にライブラリを更新すると反映します。"));
        }
        LoadLibrary();
        RestoreClipboardPreference();
        loadedHardware = false;
        if (warning is not null) ShowError(warning);
        await RefreshState();
    }

    private void OpenPreferencesFolder(object sender, RoutedEventArgs e)
    {
        try {
            Directory.CreateDirectory(ManagerSettings.DataDirectory);
            Process.Start(new ProcessStartInfo(ManagerSettings.DataDirectory) { UseShellExecute = true });
        } catch (Exception error) { ShowError(error.Message); }
    }

    private async void ImportPreferences(object sender, RoutedEventArgs e)
    {
        if (IsUiBusy || !DiscardPendingChanges()) return;
        var dialog = new OpenFileDialog { Filter = UiText.T("Reims Manager の設定|*.json"), FileName = "settings.json", Title = UiText.T("以前のアプリ設定を取り込む") };
        if (dialog.ShowDialog(this) != true) return;
        try {
            if (!RestoreSettingsDrafts()) return;
            settings.Import(dialog.FileName);
            Root.Text = settings.EngineRoot;
            LoadLibrary();
            RestoreClipboardPreference();
            loadedHardware = false;
            if (settings.LastSaveWarning is { } warning) ShowError(warning);
            await RefreshState();
        } catch (Exception error) { ShowError(error.Message); }
    }

    private VmEntry? CreateVm()
    {
        if (!HasEngine) { ShowError(UiText.T("先に Reims エンジンを設定してください。VM ファイルはまだ作成していません。")); return null; }
        var dialog = new SaveFileDialog { Filter = UiText.T("Reims 仮想マシン|*.reimsvm"), DefaultExt = ".reimsvm", AddExtension = true,
            FileName = "macOS.reimsvm", Title = UiText.T("新しい VM の名前と保存先"), OverwritePrompt = true,
            InitialDirectory = Directory.Exists(VmLibrary.DefaultRoot) ? VmLibrary.DefaultRoot : Environment.GetFolderPath(Environment.SpecialFolder.MyDocuments) };
        if (dialog.ShowDialog(this) != true || !DiscardPendingChanges()) return null;
        string directory = Path.Combine(Path.GetDirectoryName(dialog.FileName)!, Path.GetFileNameWithoutExtension(dialog.FileName) + ".data");
        try {
            var entry = VmLibrary.Create(dialog.FileName, directory);
            hardwareDirty = identityDirty = false;
            return AddVm(entry) ? entry : null;
        } catch (Exception error) { ShowError(error.Message); return null; }
    }

    private async void NewVm(object sender, RoutedEventArgs e) => await OpenNewVmWizardAsync(goldenGateMode: false);

    private async void NewGoldenGateVm(object sender, RoutedEventArgs e) => await OpenNewVmWizardAsync(goldenGateMode: true);

    private async Task OpenNewVmWizardAsync(bool goldenGateMode)
    {
        if (IsUiBusy || !DiscardPendingChanges()) return;
        NewVmRequest? request = null;
        string? ggEngineRoot = null;
        busy = true; UpdatePowerControls();
        try {
            var wizard = new NewVmWindow(
                (action, arguments, elevate, cancellation) => Execute(action, arguments, elevate, cancellation: cancellation),
                checkOnLoad: true,
                allowDeferredEngine: !HasEngine,
                goldenGateSetupMode: goldenGateMode) { Owner = this };
            if (wizard.ShowDialog() == true) request = wizard.Request;
            if (request is null) return;
            if (request.GoldenGateProfile || request.GoldenGateAutoDownload || request.Installer.EndsWith(".ipsw", StringComparison.OrdinalIgnoreCase)) {
                ggEngineRoot = ResolveOrInstallGoldenGateEngineRoot(autoInstall: true);
                if (ggEngineRoot is null) return;
                if (!HasEngine) ConfigureEngine(ggEngineRoot);
            } else if (!HasEngine && !SelectSetupEngine(continueToVm: true,
                    lockFile: request.GuestOs is "windows" or "linux" ? "winq-engine-lock.json" : "engine-lock.json")) {
                return;
            }
        } catch (Exception error) { ShowError(error.Message); return; }
        finally { busy = false; UpdatePowerControls(); }
        if (request is null) return;
        try {
            string? smbiosJson = request.SmbiosIdentityJson;
            if (request.GoldenGateProfile && string.IsNullOrWhiteSpace(smbiosJson)) {
                busy = true; OperationStatus.Text = UiText.T("安全な SMBIOS ID を生成しています…"); OperationProgressBanner.Visibility = Visibility.Visible; UpdatePowerControls();
                try {
                    string effectiveEngine = !string.IsNullOrWhiteSpace(ggEngineRoot) ? ggEngineRoot : settings.EngineRoot;
                    smbiosJson = await Services.NativeOpenCoreService.GenerateStandaloneIdentityJsonAsync(
                        effectiveEngine,
                        request.SmbiosModel ?? "MacBookPro16,1",
                        statusCancellation.Token);
                } finally {
                    busy = false; OperationProgressBanner.Visibility = Visibility.Collapsed; UpdatePowerControls();
                }
            }

            if (request.GuestOs is "linux" or "windows") {
                await Services.NativeVenusProfile.RequireVenusAsync(
                    settings.EngineRoot, Services.NativeToolRunner.ResolveEngineTool(settings.EngineRoot, "qemu"), statusCancellation.Token);
                Services.NativeStatusService.VerifyEnginePackage(settings.EngineRoot, venus: true);
            }

            var entry = VmLibrary.Create(request.Vm.File, request.Vm.Directory);
            hardwareDirty = identityDirty = false;
            if (!AddVm(entry)) return;
            bool isIpswOrAuto = request.GoldenGateAutoDownload || request.Installer.EndsWith(".ipsw", StringComparison.OrdinalIgnoreCase);
            Iso.Text = isIpswOrAuto ? "" : request.Installer;
            NewDiskSize.Text = request.DiskGiB.ToString();
            Cpus.Text = request.Cpus.ToString(); Memory.Text = request.MemoryMiB.ToString();
            await RefreshState();
            if (entry != selectedEntry) return;
            var setupArgs = new List<string> {
                "-DiskGiB", request.DiskGiB.ToString(),
                "-Cpus", request.Cpus.ToString(),
                "-MemoryMiB", request.MemoryMiB.ToString()
            };
            if (request.GoldenGateAutoDownload) {
                setupArgs.Add("-AutoDownloadGoldenGate");
            } else {
                setupArgs.Add("-Iso");
                setupArgs.Add(request.Installer);
            }
            if (request.GuestOs == "linux") setupArgs.Add("-Linux");
            if (request.GuestOs == "windows")
                setupArgs.AddRange(["-Windows", "-VirtioIso", request.VirtioIso, "-VenusIso", request.VenusIso]);
            if (request.GoldenGateProfile) setupArgs.Add("-GoldenGateProfile");
            if (!string.IsNullOrWhiteSpace(ggEngineRoot)) {
                setupArgs.Add("-EngineRootOverride");
                setupArgs.Add(ggEngineRoot);
            }
            if (!await Operate("Setup", [.. setupArgs], input: smbiosJson)) return;
            ConnectIso.IsChecked = !isIpswOrAuto;
            if (request.AutoStart) {
                await StartPreparedVm(entry, request.Cpus, request.MemoryMiB);
                if (request.GoldenGateProfile && entry == selectedEntry && currentState == "running" && !closing)
                    _ = MonitorGoldenGateSetupAssistantAsync(entry, statusCancellation.Token);
            } else {
                StatusDetail.Text = request.GuestOs is "linux" or "windows" ? "VM prepared. Start it to boot from the installer ISO." : UiText.T("VM の準備ができました。上の「起動」から macOS のインストール・起動を始められます。");
                UpdatePowerControls();
            }
        } catch (Exception error) { ShowError(error.Message); }
    }

    private string? ResolveOrInstallGoldenGateEngineRoot(bool autoInstall = false)
    {
        var candidateRoots = new List<string>();
        if (!string.IsNullOrWhiteSpace(settings.EngineRoot))
            candidateRoots.Add(settings.EngineRoot);
        foreach (var vm in machines) {
            try {
                string cfg = Path.Combine(vm.Directory, "state", "config.json");
                if (File.Exists(cfg)) {
                    var node = ReimsManager.Services.AtomicFileStore.ReadJsonNode(cfg).AsObject();
                    if (node["engine_root"]?.GetValue<string>() is { Length: > 0 } root)
                        candidateRoots.Add(root);
                }
            } catch { }
        }
        if (ReimsManager.Services.NativeEngineService.TryFindInstalledGoldenGateEngine(candidateRoots) is { } existing)
            return existing;
        return SelectOrDownloadEngineFolder("golden-gate-engine-lock.json", autoStart: autoInstall);
    }

    private async Task MonitorGoldenGateSetupAssistantAsync(VmEntry entry, CancellationToken cancellation)
    {
        string tmpPpm = Path.Combine(Path.GetTempPath(), $"reims-gg-setup-{Guid.NewGuid():N}.ppm");
        try {
            StatusDetail.Text = UiText.T("macOS Setup Assistant（「こんにちは」）画面の起動を待機しています…");
            var deadline = DateTime.UtcNow.AddMinutes(15);
            while (DateTime.UtcNow < deadline && !cancellation.IsCancellationRequested && !closing && entry == selectedEntry && currentState == "running") {
                try {
                    string rtPath = Path.Combine(entry.Directory, "state", "runtime.json");
                    if (File.Exists(rtPath)) {
                        var rt = Services.AtomicFileStore.ReadJsonNode(rtPath).AsObject();
                        int qmpPort = rt["qmp_port"]?.GetValue<int>() ?? 0;
                        if (qmpPort > 0) {
                            using var _ = await Services.QmpClient.ExecuteAsync(qmpPort, "screendump", new { filename = tmpPpm }, cancellation);
                            if (IsBrightSetupScreenPpm(tmpPpm)) {
                                StatusDetail.Text = UiText.T("macOS セットアップ画面（「こんにちは」）が起動しました。画面の案内に従って初期設定を行ってください。");
                                AppendLog($"[{DateTime.Now:HH:mm:ss}] Golden Gate: macOS Setup Assistant screen ready.\n");
                                return;
                            }
                        }
                    }
                } catch when (!cancellation.IsCancellationRequested) { }
                await Task.Delay(TimeSpan.FromSeconds(5), cancellation);
            }
        } catch (OperationCanceledException) {
        } finally {
            try { if (File.Exists(tmpPpm)) File.Delete(tmpPpm); } catch { }
        }
    }

    private static bool IsBrightSetupScreenPpm(string ppmPath)
    {
        if (!File.Exists(ppmPath)) return false;
        byte[] raw = File.ReadAllBytes(ppmPath);
        if (raw.Length < 64 || raw[0] != (byte)'P' || raw[1] != (byte)'6') return false;
        int idx = 2, tokenCount = 0, width = 0, height = 0;
        while (tokenCount < 3 && idx < raw.Length) {
            while (idx < raw.Length && raw[idx] is (byte)' ' or (byte)'\t' or (byte)'\r' or (byte)'\n') idx++;
            if (idx < raw.Length && raw[idx] == (byte)'#') {
                while (idx < raw.Length && raw[idx] != (byte)'\n') idx++;
                continue;
            }
            int start = idx;
            while (idx < raw.Length && raw[idx] is not ((byte)' ' or (byte)'\t' or (byte)'\r' or (byte)'\n')) idx++;
            string tok = System.Text.Encoding.ASCII.GetString(raw, start, idx - start);
            if (int.TryParse(tok, out int val)) {
                if (tokenCount == 0) width = val;
                else if (tokenCount == 1) height = val;
            }
            tokenCount++;
        }
        idx++;
        if (width < 640 || height < 480 || idx + width * height * 3 > raw.Length) return false;
        long centerSum = 0, samples = 0;
        int x0 = width / 4, x1 = width * 3 / 4, y0 = height / 4, y1 = height * 3 / 4;
        for (int y = y0; y < y1; y += 16) {
            for (int x = x0; x < x1; x += 16) {
                int off = idx + (y * width + x) * 3;
                centerSum += (raw[off] + raw[off + 1] + raw[off + 2]) / 3;
                samples++;
            }
        }
        return samples > 0 && (centerSum / samples) >= 135;
    }

    private async Task StartPreparedVm(VmEntry entry, int cpus, int memory)
    {
        long version = contextVersion;
        busy = true; UpdatePowerControls();
        SetupRequirements? requirements = null;
        try {
            string[] args = ["-Cpus", cpus.ToString(), "-MemoryMiB", memory.ToString()];
            if (IsVenusVm) args = [..args, IsWindowsVm ? "-Windows" : "-Linux"];
            requirements = SetupRequirements.Parse(await Execute("GetPrerequisites", args, cancellation: statusCancellation.Token));
        } catch (Exception error) { ShowError(UiText.T("自動起動を保留しました。必要条件を確認してから起動してください。\n") + error.Message); }
        finally { busy = false; UpdatePowerControls(); }
        if (version != contextVersion || entry != selectedEntry || closing) return;
        if (requirements?.StartReady == true) await Operate("Start");
        else { StatusDetail.Text = UiText.T("VM の準備は完了しました。自動起動は保留しています。空き RAM と Windows の再起動要否を確認してください。"); UpdatePowerControls(); }
    }

    private async void ImportVm(object sender, RoutedEventArgs e)
    {
        if (IsUiBusy || !DiscardPendingChanges()) return;
        if (!HasEngine) {
            busy=true; UpdatePowerControls();
            try { if (!SelectSetupEngine()) return; }
            catch (Exception error) { ShowError(error.Message); return; }
            finally { busy=false; UpdatePowerControls(); }
        }
        var disk = new OpenFileDialog { Filter = UiText.T("仮想ディスク|*.vmdk;*.qcow2;*.img;*.raw"), Title = UiText.T("完全に停止した VM のディスクを選択（元データは保持）") };
        if (disk.ShowDialog(this) != true) return;
        var ggChoice = MessageBox.Show(
            this,
            UiText.T("取り込む仮想ディスクを macOS 27 Golden Gate (Experimental / Route A) 構成にしますか？") + "\n\n" +
            UiText.T("「はい」: Golden Gate (reims-graphics-pci / 緩和プロファイル)") + "\n" +
            UiText.T("「いいえ」: 標準構成 (Tahoe / apple-gfx-pci)"),
            UiText.T("仮想ディスクの取り込み構成"),
            MessageBoxButton.YesNoCancel,
            MessageBoxImage.Question);
        if (ggChoice == MessageBoxResult.Cancel) return;
        string? ggEngineRoot = null;
        if (ggChoice == MessageBoxResult.Yes) {
            busy = true; UpdatePowerControls();
            try { ggEngineRoot = ResolveOrInstallGoldenGateEngineRoot(); }
            catch (Exception error) { ShowError(error.Message); return; }
            finally { busy = false; UpdatePowerControls(); }
            if (ggEngineRoot is null) return;
        }
        if (CreateVm() is not { } entry) return;
        await RefreshState();
        if (entry != selectedEntry) return;
        var importArgs = new List<string> { "-DiskPath", disk.FileName };
        if (ggChoice == MessageBoxResult.Yes) {
            importArgs.Add("-GoldenGateProfile");
            if (!string.IsNullOrWhiteSpace(ggEngineRoot)) {
                importArgs.Add("-EngineRootOverride");
                importArgs.Add(ggEngineRoot);
            }
        }
        if (await Operate("ImportDisk", [.. importArgs])) { await ReadIdentity(); Tabs.SelectedIndex = 0; }
    }

    private void RevealVm(object sender, RoutedEventArgs e)
    {
        if (selectedEntry is null) return;
        string? folder = Directory.Exists(VmDirectory) ? VmDirectory : Path.GetDirectoryName(selectedEntry!.File);
        try {
            if (Directory.Exists(folder)) Process.Start(new ProcessStartInfo(folder) { UseShellExecute = true });
            else ShowError(UiText.T("VM の保存先が見つかりません。ドライブの接続を確認してください。"));
        } catch (Exception error) { ShowError(error.Message); }
    }

    private async void RemoveVmFromLibrary(object sender, RoutedEventArgs e)
    {
        if (IsUiBusy || selectedEntry is not { } entry) return;
        if (currentState is not ("stopped" or "unprepared" or "unknown")) {
            ShowError(UiText.T("実行中または一時停止中の VM は一覧から削除できません。先に完全終了してください。"));
            return;
        }
        if (!DiscardPendingChanges() || !RestoreSettingsDrafts()) return;
        bool canDelete = entry.IsAvailable && Directory.Exists(entry.Directory) &&
            currentState is "stopped" or "unprepared";
        var delete = new CheckBox {
            Content = UiText.T("Also permanently delete VM files"), IsEnabled = canDelete,
            Margin = new Thickness(0, 12, 0, 6)
        };
        var actions = new StackPanel { Orientation = Orientation.Horizontal, HorizontalAlignment = HorizontalAlignment.Right };
        var cancel = new Button { Content = UiText.T("キャンセル"), IsCancel = true, MinWidth = 90 };
        var remove = new Button { Content = UiText.T("Remove from Library"), MinWidth = 120, Margin = new Thickness(8, 0, 0, 0) };
        actions.Children.Add(cancel);
        actions.Children.Add(remove);
        var content = new StackPanel { Margin = new Thickness(20) };
        content.Children.Add(new TextBlock {
            Text = UiText.Format($"Remove “{entry.Name}” from the library?"), TextWrapping = TextWrapping.Wrap
        });
        content.Children.Add(delete);
        content.Children.Add(new TextBlock {
            Text = canDelete ? entry.Directory : UiText.T("File deletion requires an accessible, fully stopped VM."),
            TextWrapping = TextWrapping.Wrap, Margin = new Thickness(0, 0, 0, 16)
        });
        content.Children.Add(actions);
        var dialog = new Window {
            Title = UiText.T("Remove from Library"), Owner = this, Content = content, Width = 480,
            SizeToContent = SizeToContent.Height, ResizeMode = ResizeMode.NoResize,
            WindowStartupLocation = WindowStartupLocation.CenterOwner, ShowInTaskbar = false
        };
        delete.Checked += (_, _) => remove.Content = UiText.T("Remove and Delete Files");
        delete.Unchecked += (_, _) => remove.Content = UiText.T("Remove from Library");
        remove.Click += (_, _) => dialog.DialogResult = true;
        if (dialog.ShowDialog() != true) return;

        var registrations = settings.VirtualMachines;
        string? selection = settings.SelectedVm;
        settings.VirtualMachines = registrations
            .Where(path => !string.Equals(path, entry.File, StringComparison.OrdinalIgnoreCase)).ToList();
        settings.SelectedVm = "";
        if (!SavePreferences()) {
            settings.VirtualMachines = registrations;
            settings.SelectedVm = selection;
            return;
        }

        Exception? deletionError = null;
        if (delete.IsChecked == true) {
            busy = true;
            UpdatePowerControls();
            try {
                await Task.Run(() => VmLibrary.DeleteFiles(entry, settings.EngineRoot));
            } catch (Exception error) {
                deletionError = error;
            } finally { busy = false; }
        }
        selectedEntry = null;
        ResetVmContext();
        LoadLibrary();
        await RefreshState();
        if (deletionError is not null)
            ShowError(UiText.Format($"Removed from the library. File deletion did not complete for {entry.Directory}. {deletionError.Message}"));
    }

    private void ShowPowerMenu(object sender, RoutedEventArgs e)
    {
        var menu = ((Button)sender).ContextMenu;
        menu.FontFamily = FontFamily; menu.FontSize = FontSize;
        menu.PlacementTarget = (Button)sender; menu.IsOpen = true;
    }
    private void PrepareStartConsole()
    {
        consoleDetached = false; presentation.ShowConsole(); Tabs.SelectedIndex = 1;
    }
    private async void MenuAction(object sender, RoutedEventArgs e) => await Operate(((MenuItem)sender).Tag.ToString()!);
    private void OpenSoundSettings(object sender, RoutedEventArgs e) => Process.Start(new ProcessStartInfo("ms-settings:sound") { UseShellExecute = true });
    private void PopOutConsole(object sender, RoutedEventArgs e)
    {
        if (IsUiBusy || !RequireAction("Console") || !TryCloseSettings()) return;
        consoleDetached = true; ConsoleView.Detach(); ConsoleView.Visibility = Visibility.Hidden;
        ConsolePlaceholder.Visibility = Visibility.Visible; UpdatePowerControls();
    }
    private void DockConsole(object sender, RoutedEventArgs e)
    {
        if (IsUiBusy || !RequireAction("Console") || !TryCloseSettings()) return;
        consoleDetached = false; presentation.ShowConsole(); Tabs.SelectedIndex = 1;
        UpdatePowerControls(); UpdateLayout(); UpdateConsole();
    }
    private void TabChanged(object sender, SelectionChangedEventArgs e) { if (e.Source == Tabs && ConsoleView is not null) { SyncNavigation(); UpdateConsole(); UpdatePowerControls(); } }

    private void UpdateConsole()
    {
        if (SettingsOpen || OverlayOpen || consoleDetached) { ConsoleView.Visibility = Visibility.Hidden; return; }
        if (selfTest && !useFixtureConsole || latest.ValueKind != JsonValueKind.Object) return;
        if (currentState is "shutdown" or "stopped" or "unprepared") {
            ConsoleView.Visibility = Visibility.Hidden; ConsolePlaceholder.Visibility = Visibility.Visible; return;
        }
        // Never attach a new child from stale metadata after an unknown status result.
        if (currentState == "unknown") {
            ConsoleView.Visibility = ConsoleView.Attached ? Visibility.Visible : Visibility.Hidden;
            ConsolePlaceholder.Visibility = ConsoleView.Attached ? Visibility.Collapsed : Visibility.Visible;
            return;
        }
        if (latest.TryGetProperty("runtime", out var runtime) && runtime.ValueKind == JsonValueKind.Object) {
            try {
                ConsoleView.Visibility = Visibility.Visible;
                if (ConsoleView.Attach(runtime.GetProperty("pid").GetInt32(), runtime.GetProperty("start_ticks").GetInt64(), runtime.GetProperty("executable").GetString()!)) {
                    ConsolePlaceholder.Visibility = Visibility.Collapsed; return;
                }
            } catch (Exception error) { AppendLog(error.Message + "\n"); }
        }
        ConsoleView.Visibility = Visibility.Hidden; ConsolePlaceholder.Visibility = Visibility.Visible;
    }
}
