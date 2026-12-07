using System.Diagnostics;
using System.IO;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Media;
using System.Windows.Media.Imaging;
using System.Windows.Threading;
using Microsoft.Win32;

namespace ReimsManager;

public partial class MainWindow : Window
{
    private bool busy, refreshing, loadedHardware, completingOperation;
    private readonly ManagerSettings settings;
    private string currentState = "unprepared";
    private bool HasVm => selectedEntry?.IsAvailable == true;
    private bool HasEngine => Directory.Exists(Root.Text) && File.Exists(settings.QemuExecutable);
    private JsonElement latest;
    private readonly DispatcherTimer timer = new() { Interval = TimeSpan.FromSeconds(5) };
    private readonly bool selfTest;
    private UsbDriverInstallResult? usbDriverInstallResult;

    public MainWindow(bool test = false)
    {
        selfTest = test;
        string? warning = null;
        settings = test ? new ManagerSettings() : ManagerSettings.Load(out warning);
        UiText.SetLanguage(test ? "ja" : settings.Language);
        InitializeComponent();
        InitializeWorkspace();
        changingLanguage = true;
        LanguageChoice.SelectedValue = settings.Language;
        changingLanguage = false;
        clipboardTimer.Tick += async (_, _) => await SyncClipboard();
        Root.Text = settings.EngineRoot;
        PreferencesLocation.Text = ManagerSettings.SettingsFile;
        UpdatePowerControls();
        if (warning is not null) ShowError(warning);
        Loaded += async (_, _) => { if (!selfTest) { LoadLibrary(); await RefreshState(); timer.Start(); } };
        timer.Tick += async (_, _) => { if (!busy) await RefreshState(false); };
        Closed += (_, _) => { timer.Stop(); clipboardTimer.Stop(); usbLivePollTimer?.Stop(); clipboardCancel.Cancel(); statusCancellation.Cancel(); DisposeGuestToolsServer(); ConsoleView.Detach(); };
    }

    private async Task<string> Execute(string action, string[] arguments, bool elevate = false, string? input = null, CancellationToken cancellation = default, Action<int, string>? onProgress = null)
    {
        if (action == "InstallUsbDk") usbDriverInstallResult = null;
        if (selfTest && controlFixtureBackend is not null) {
            string result = await controlFixtureBackend(action);
            if (action == "InstallUsbDk") {
                usbDriverInstallResult = UsbDriverInstallResult.Parse(result);
                usbDriverRestartPending |= usbDriverInstallResult.RestartRequired;
            }
            return result;
        }
        bool allowWithoutEngine = arguments.Any(a => string.Equals(a, "-EngineRootOverride", StringComparison.OrdinalIgnoreCase)) ||
            action == "GenerateStandaloneIdentity" ||
            (action == "GetPrerequisites" && arguments.Any(a => string.Equals(a, "-AllowDeferredEngine", StringComparison.OrdinalIgnoreCase)));
        if (!HasEngine && !allowWithoutEngine) throw new InvalidOperationException(UiText.T("先に Reims エンジンを選択してください。"));
        if (!HasVm && action is not ("GetPrerequisites" or "GetNetworkUplinks" or "EnableWhpx" or "InstallUsbDk" or "InstallTap" or "CreateBridge" or "CollectLogs" or "GenerateStandaloneIdentity"))
            throw new InvalidOperationException(UiText.T("操作する仮想マシンを選択してください。"));
        string root = string.IsNullOrWhiteSpace(Root.Text) ? "" : Path.GetFullPath(Root.Text);
        string output = await Services.ActionRouter.ExecuteAsync(
            action, arguments, root, VmDirectory, HasVm, settings.QemuExecutable, elevate, input,
            warning => AppendLog(warning), cancellation, onProgress);
        if (action == "InstallUsbDk") {
            usbDriverInstallResult = UsbDriverInstallResult.Parse(output);
            usbDriverRestartPending |= usbDriverInstallResult.RestartRequired;
        }
        return output;
    }

    private async Task<bool> Operate(string action, string[]? args = null, bool elevate = false, string? input = null)
    {
        if (!RequireAction(action)) return false;
        if (action == "Start" && (hardwareDirty || identityDirty)) {
            Tabs.SelectedIndex = 3;
            SettingsSectionNav.SelectedIndex = identityDirty && !hardwareDirty ? 3 : 0;
            ShowError(UiText.T("保存していない設定があります。「変更を保存」または「破棄」で確定してから起動してください。"));
            UpdatePowerControls();
            return false;
        }
        if (action == "SnapshotRestore" && !DiscardPendingChanges()) return false;
        if (action == "Restart" && IsVenusVm &&
            !Confirm("Reset this VM now? Unsaved guest work will be lost.")) return false;
        // Menus, keyboard shortcuts and buttons use exactly the same installer preference.
        if (action == "Start") { args = VmActionPolicy.StartArguments(ConnectIso.IsChecked == true); PrepareStartConsole(); }
        InvalidateReadRequests();
        busy = true; Tabs.IsEnabled = false;
        ErrorNotice.Text = ""; Feedback.Visibility = Visibility.Collapsed;
        OperationStatus.Text = VmActionPolicy.Label(action) + UiText.T("しています…");
        OperationProgressBanner.Visibility = Visibility.Visible;
        UpdatePowerControls();
        bool success = false;
        try {
            AppendLog($"[{DateTime.Now:HH:mm:ss}] {VmActionPolicy.Label(action)} — {selectedEntry?.Name}\n");
            string lastProgress = "";
            string result = await Execute(action, args ?? [], elevate, input, CancellationToken.None, (pct, msg) => {
                if (!closing) {
                    Dispatcher.BeginInvoke(() => {
                        if (!closing) {
                            OperationStatus.Text = string.IsNullOrWhiteSpace(msg)
                                ? $"{VmActionPolicy.Label(action)} ({pct}%)"
                                : $"{VmActionPolicy.Label(action)} ({pct}%): {msg}";
                        }
                    });
                }
                if (!string.Equals(msg, lastProgress, StringComparison.Ordinal) && (pct == 100 || pct % 5 == 0 || string.IsNullOrEmpty(lastProgress))) {
                    lastProgress = msg;
                    if (!closing) Dispatcher.BeginInvoke(() => AppendLog($"  [{pct}%] {msg}\n"));
                }
            });
            AppendLog(result + "\n");
            success = true;
            if (action == "SetHardware") hardwareDirty = false;
            if (action == "Start" && IsVenusVm) loadedHardware = false;
            if (action is "SetIdentity" or "GenerateIdentity") identityDirty = false;
            if (action is "SetHardware" or "Setup" or "ImportDisk" or "SnapshotRestore" or "ExpandDisk" or "RemoveBridge" or "EnableGoldenGateProfile" or "DisableGoldenGateProfile") loadedHardware = false;
            if (action == "SnapshotRestore") hardwareDirty = identityDirty = false;
        } catch (Exception error) { AppendLog(error.Message + "\n"); ShowError(error.Message); }
        finally {
            if (action == "RemoveBridge") loadedHardware = false;
            if (action is "PrepareWifi" or "DisableWifi") networkDraftRefreshPending = true;
            busy = false; completingOperation = true;
            OperationProgressBanner.Visibility = Visibility.Collapsed; UpdatePowerControls();
        }
        try { await RefreshState(); }
        finally { completingOperation = false; UpdatePowerControls(); }
        return success;
    }

    private static string Selected(ComboBox combo) => combo.SelectedItem is ComboBoxItem item ? item.Content.ToString()! : combo.SelectedItem?.ToString() ?? "";
    private static void Fill(ComboBox combo, IEnumerable<string> values, bool preserveMissing = false)
    {
        string previous = Selected(combo);
        var choices = values.Distinct(StringComparer.OrdinalIgnoreCase).ToList();
        if (preserveMissing && previous.Length > 0 && !choices.Contains(previous, StringComparer.OrdinalIgnoreCase)) choices.Add(previous);
        combo.ItemsSource = choices;
        combo.SelectedItem = choices.FirstOrDefault(x => string.Equals(x, previous, StringComparison.OrdinalIgnoreCase));
    }

    private void SelectResolutionItems(string resolution)
    {
        syncingResolution = true;
        try {
            foreach (var combo in new[] { Resolution, ConsoleResolution }) {
                if (combo is null) continue;
                var selected = combo.Items.Cast<ComboBoxItem>().FirstOrDefault(x => x.Content?.ToString() == resolution);
                if (selected is null && !string.IsNullOrWhiteSpace(resolution)) {
                    selected = new ComboBoxItem { Content = resolution };
                    combo.Items.Add(selected);
                }
                combo.SelectedItem = selected;
            }
        } finally { syncingResolution = false; }
    }

    private void OverviewResolutionChanged(object sender, SelectionChangedEventArgs e)
    {
        if (syncingResolution || ConsoleResolution is null) return;
        syncingResolution = true;
        try {
            string res = Selected(Resolution);
            var item = ConsoleResolution.Items.Cast<ComboBoxItem>().FirstOrDefault(x => x.Content?.ToString() == res);
            if (item is null && res.Length > 0) { item = new ComboBoxItem { Content = res }; ConsoleResolution.Items.Add(item); }
            ConsoleResolution.SelectedItem = item;
        } finally { syncingResolution = false; }
    }

    private void ConsoleResolutionChanged(object sender, SelectionChangedEventArgs e)
    {
        if (syncingResolution || Resolution is null) return;
        syncingResolution = true;
        try {
            string res = Selected(ConsoleResolution);
            var item = Resolution.Items.Cast<ComboBoxItem>().FirstOrDefault(x => x.Content?.ToString() == res);
            if (item is null && res.Length > 0) { item = new ComboBoxItem { Content = res }; Resolution.Items.Add(item); }
            Resolution.SelectedItem = item;
        } finally { syncingResolution = false; }
        MarkHardwareDirty();
    }

    private async Task RefreshState(bool full = true)
    {
        if (busy || closing) return;
        refreshPending = true; refreshFull |= full;
        if (refreshing) { await refreshCompletion!.Task; return; }
        refreshing = true;
        var completion = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        refreshCompletion = completion;
        try {
            while (refreshPending && !busy && !closing) {
                refreshPending = false;
                bool loadDetails = refreshFull || networkDraftRefreshPending || !loadedHardware || latest.ValueKind != JsonValueKind.Object || selfTest && controlFixtureBackend is not null;
                refreshFull = false;
                if (!HasVm || !HasEngine) {
                    currentState = "unprepared";
                    State.Text = selectedEntry?.IsAvailable == false ? UiText.T("保存先を確認") : !HasVm ? UiText.T("未選択") : UiText.T("エンジン未設定");
                    StatusDetail.Text = selectedEntry?.IsAvailable == false ? selectedEntry.Problem! : !HasEngine ? UiText.T("Reims エンジンを設定してセットアップを始めます。") : UiText.T("VM を作成するか、既存の VM を開いてください。");
                    UpdatePowerControls(); continue;
                }
                long version = contextVersion;
                string requestedVm = VmDirectory;
                var cached = latest.ValueKind == JsonValueKind.Object ? latest.Clone() : default;
                var token = statusCancellation.Token;
                try {
                    JsonElement response;
                    bool pollForwarder = WifiForwarderState.IsMacNat(hardwareForwarder) || WifiForwarderState.IsMacNat(wifiForwarder?.Kind);
                    if (!loadDetails && !pollForwarder) {
                        var live = await LiveVmStatus.Read(requestedVm, token);
                        if (version != contextVersion || busy || closing) continue;
                        if (cached.GetProperty("prepared").GetBoolean() == (live.State == "unprepared")) {
                            refreshPending = refreshFull = true; continue;
                        }
                        var values = JsonNode.Parse(cached.GetRawText())!.AsObject();
                        values["state"] = live.State;
                        values["runtime"] = live.Runtime is { } runtime ? JsonNode.Parse(runtime.GetRawText()) : null;
                        response = JsonSerializer.SerializeToElement(values);
                    } else {
                        using var document = JsonDocument.Parse(await Execute("Status", [], cancellation: token));
                        response = document.RootElement.Clone();
                    }
                    if (version != contextVersion || busy || closing) continue;
                    latest = response;
                    ReadWifiStatus();
                    currentState = latest.GetProperty("state").GetString() ?? "unknown";
                    State.Text = VmActionPolicy.StateLabel(currentState);
                    StatusDetail.Text = currentState switch {
                        "shutdown" => UiText.T("macOS は電源オフです。設定変更には「••• → 完全終了」で QEMU も終了してください。"),
                        "paused" or "suspended" or "prelaunch" => UiText.T("「再開」してから macOS の電源操作を行えます。"),
                        "unprepared" => UiText.T("下の初期セットアップから macOS インストーラーと仮想ディスクを準備してください。"),
                        _ => ""
                    };
                    if (loadDetails) {
                        await RefreshNetworkChoices();
                        if (version != contextVersion || busy || closing) continue;
                        loadingHardware = true;
                        try {
                            Fill(Snapshots, latest.GetProperty("snapshots").EnumerateArray().Select(x => x.GetString()!));
                            string[] taps = latest.GetProperty("taps").EnumerateArray().Select(x => x.GetString()!).ToArray();
                            Fill(Tap, taps, true); Fill(BridgeTap, taps, true);
                        } finally { loadingHardware = false; }
                        RebaseNetworkDraft();
                        bool reloadGuestTools = !loadedHardware;
                        if (!loadedHardware && !hardwareDirty) {
                            if (latest.GetProperty("prepared").GetBoolean()) LoadHardware();
                            loadedHardware = true;
                        }
                        VmSummary.Text = latest.GetProperty("prepared").GetBoolean()
                            ? UiText.Format($"{latest.GetProperty("cpus")} vCPU  ·  {latest.GetProperty("memory_mib").GetDouble() / 1024:0.###} GiB メモリ  ·  {latest.GetProperty("disk_gib")} GiB ディスク  ·  {latest.GetProperty("resolution").GetString()}")
                            : UiText.T("仮想ディスクはまだ準備されていません");
                        UpdateOverviewSummary();
                        ApplyGuestToolsState(reloadGuestTools);
                    }
                    UpdateConsole(); UpdatePowerControls();
                } catch (Exception error) {
                    if (version != contextVersion || busy || closing) continue;
                    currentState = "unknown";
                    State.Text = VmActionPolicy.StateLabel(currentState);
                    StatusDetail.Text = error is OperationCanceledException ? UiText.T("状態取得がタイムアウトしました。「更新」で再試行できます。") : error.Message;
                    UpdatePowerControls();
                }
            }
        } finally { refreshing = false; completion.TrySetResult(); UpdatePowerControls(); }
    }

    private void LoadHardware()
    {
        if (latest.ValueKind != JsonValueKind.Object) return;
        loadingHardware = true;
        try {
            Memory.Text = latest.GetProperty("memory_mib").ToString();
            Cpus.Text = latest.GetProperty("cpus").ToString();
            DiskSize.Text = latest.GetProperty("disk_gib").ToString();
            DiskInfo.Text = UiText.Format($"最大容量: {DiskSize.Text} GiB  ·  {latest.GetProperty("disk").GetString()}");
            Iso.Text = HardwareIsoPath.Text = latest.GetProperty("iso").GetString() ?? "";
            HardwareVirtioIso.Text = latest.TryGetProperty("virtio_iso", out var virtio) ? virtio.GetString() ?? "" : "";
            HardwareVenusIso.Text = latest.TryGetProperty("venus_iso", out var venus) ? venus.GetString() ?? "" : "";
            bool installer = latest.TryGetProperty("connect_installer", out var preference)
                ? preference.GetBoolean() : latest.GetProperty("with_installer").GetBoolean();
            ConnectIso.IsChecked = HardwareIso.IsChecked = installer;
            Nat.IsChecked = latest.GetProperty("network").GetString() == "nat";
            Bridge.IsChecked = !Nat.IsChecked;
            hardwareForwarder = wifiForwarder?.Kind ?? "";
            string adapter = latest.GetProperty("network_adapter").GetString() ?? "";
            if (adapter.Length > 0 && !Tap.Items.Cast<string>().Contains(adapter)) Fill(Tap, Tap.Items.Cast<string>().Append(adapter));
            Tap.SelectedItem = adapter;
            GuestHost.Text = latest.GetProperty("guest_host").GetString() ?? "";
            SelectSavedUplink(latest.TryGetProperty("network_uplink_id", out var uplink) ? uplink.GetString() ?? "" : "");
            if (Bridge.IsChecked == true && SelectedUplink.Length == 0)
                NetworkNotice.Text = UiText.T("以前の TAP 接続を保持しています。接続先を変更する場合は Wi-Fi・有線 LAN を選び、ブリッジを準備してください。");
            Sound.IsChecked = latest.GetProperty("audio").GetString() == "dsound";
            Microphone.IsChecked = latest.TryGetProperty("microphone", out var mic) && mic.GetBoolean();
            UsbBackend.SelectedIndex = latest.TryGetProperty("usb_backend", out var usb) && usb.GetString() == "usbdk" ? 1 : 0;
            string resolution = latest.GetProperty("resolution").GetString() ?? "";
            SelectResolutionItems(resolution);
            hardwareDirty = false; RememberHardwareDraft();
            UpdateOverviewSummary();
        } finally { loadingHardware = false; }
    }

    private void UpdateOverviewSummary()
    {
        if (OverviewCpuValue is null || latest.ValueKind != JsonValueKind.Object) return;
        bool prepared = latest.TryGetProperty("prepared", out var p) && p.GetBoolean();
        if (!prepared) {
            OverviewCpuValue.Text = OverviewMemoryValue.Text = OverviewDiskValue.Text = OverviewNetworkValue.Text = "—";
            OverviewMediaSummary.Text = UiText.T("未セットアップ");
            return;
        }
        OverviewCpuValue.Text = $"{latest.GetProperty("cpus")} vCPU";
        OverviewMemoryValue.Text = $"{latest.GetProperty("memory_mib").GetDouble() / 1024.0:0.#} GiB";
        OverviewDiskValue.Text = $"{latest.GetProperty("disk_gib")} GiB";
        string netMode = latest.TryGetProperty("network", out var nm) ? nm.GetString() ?? "nat" : "nat";
        OverviewNetworkValue.Text = netMode == "bridge"
            ? (WifiForwarderState.IsMacNat(wifiForwarder?.Kind) ? "Wi-Fi" : UiText.T("ブリッジ"))
            : "NAT";
        string res = latest.TryGetProperty("resolution", out var rv) ? rv.GetString() ?? "1920x1080" : "1920x1080";
        bool audioOn = latest.TryGetProperty("audio", out var av) && av.GetString() == "dsound";
        bool micOn = latest.TryGetProperty("microphone", out var mv) && mv.GetBoolean();
        string audioLabel = audioOn ? (micOn ? UiText.T("スピーカー・マイク有効") : UiText.T("スピーカー有効")) : UiText.T("オーディオ無効");
        string isoPath = latest.TryGetProperty("iso", out var iv) ? iv.GetString() ?? "" : "";
        string isoPart = !string.IsNullOrWhiteSpace(isoPath) ? $"  ·  {Path.GetFileName(isoPath)}" : "";
        OverviewMediaSummary.Text = IsVenusVm ? $"Venus  ·  {audioLabel}{isoPart}" : $"{res}  ·  {audioLabel}{isoPart}";
    }

    private void MemoryChanged(object sender, RoutedPropertyChangedEventArgs<double> e)
    {
        if (Memory is null || syncingMemory) return;
        syncingMemory = true;
        try { Memory.Text = ((int)Math.Round(e.NewValue * 1024 / 4) * 4).ToString(System.Globalization.CultureInfo.InvariantCulture); }
        finally { syncingMemory = false; }
    }

    private void OpenAppSettings(object sender, RoutedEventArgs e)
    {
        if (IsUiBusy || AppSettingsOverlay is null) return;
        AppSettingsOverlay.Visibility = Visibility.Visible;
        UpdateWorkspacePresentation();
    }

    private void CloseAppSettings(object sender, RoutedEventArgs e)
    {
        if (AppSettingsOverlay is null) return;
        AppSettingsOverlay.Visibility = Visibility.Collapsed;
        UpdateWorkspacePresentation();
        UpdateConsole();
    }

    internal void ConfigureEngine(string root, string? qemu = null)
    {
        if (HasVm && currentState is not ("stopped" or "unprepared" or "unknown"))
            throw new InvalidOperationException(UiText.T("エンジンを切り替える前に、選択した VM を完全終了してください。"));
        root = Path.GetFullPath(root);
        qemu = string.IsNullOrWhiteSpace(qemu) ? Path.Combine(root, File.Exists(Path.Combine(root, "reims-engine.json")) ? "bin/qemu-system-x86_64.exe" : "build/qemu/qemu-system-x86_64.exe") : Path.GetFullPath(qemu);
        if (!File.Exists(qemu)) throw new FileNotFoundException(UiText.T("Reims 対応 QEMU が見つかりません。エンジンのフォルダーを確認してください。"));
        string oldRoot = settings.EngineRoot, oldQemu = settings.QemuExecutable;
        settings.EngineRoot = root; settings.QemuExecutable = qemu;
        if (!SavePreferences()) {
            settings.EngineRoot = oldRoot; settings.QemuExecutable = oldQemu;
            throw new IOException(UiText.T("エンジンの保存先を記録できませんでした。アプリ設定の保存先を確認して再試行してください。"));
        }
        Root.Text = root;
        ResetVmContext(); UpdatePowerControls();
    }

    private bool SelectSetupEngine(bool continueToVm = false, string lockFile = "engine-lock.json", bool configureDefault = true)
    {
        var dialog = new EngineSetupWindow(continueToVm, lockFile) { Owner = this };
        if (dialog.ShowDialog() != true || dialog.InstalledDirectory is not { } folder) return false;
        if (configureDefault) ConfigureEngine(folder);
        return true;
    }

    private string? SelectOrDownloadEngineFolder(string lockFile, bool autoStart = false)
    {
        var dialog = new EngineSetupWindow(continueToVm: false, lockFile: lockFile, autoStart: autoStart) { Owner = this };
        return dialog.ShowDialog() == true ? dialog.InstalledDirectory : null;
    }

    private async void SetupEngine(object sender, RoutedEventArgs e)
    {
        if (IsUiBusy || !DiscardPendingChanges()) return;
        busy = true; UpdatePowerControls();
        try {
            SelectSetupEngine();
        } catch (Exception error) { ErrorNotice.Text = error.Message; Feedback.Visibility = Visibility.Visible; }
        finally { busy = false; UpdatePowerControls(); }
        await RefreshState();
    }

    private void BrowseRoot(object sender, RoutedEventArgs e)
    {
        if (IsUiBusy || !DiscardPendingChanges()) return;
        var dialog = new OpenFileDialog { Title = UiText.T("Reims 対応の QEMU を選択"), Filter = UiText.T("Reims エンジン|qemu-system-x86_64.exe") };
        if (dialog.ShowDialog(this) != true) return;
        try {
            string folder = Path.GetDirectoryName(dialog.FileName)!;
            for (DirectoryInfo? parent = new(folder); parent is not null; parent = parent.Parent) {
                if (File.Exists(Path.Combine(parent.FullName, "Cargo.toml")) || File.Exists(Path.Combine(parent.FullName, "reims-engine.json"))) {
                    folder = parent.FullName; break;
                }
            }
            ConfigureEngine(folder, dialog.FileName); _ = RefreshState();
        } catch (Exception error) { ErrorNotice.Text = error.Message; Feedback.Visibility = Visibility.Visible; }
    }

    private void UpdatePowerControls()
    {
        if (StartButton is null || WorkspaceNavigation is null || RevealButton is null || SaveHardwareButton is null) return;
        StartButton.IsEnabled = CanOperate("Start");
        PowerOffButton.IsEnabled = CanOperate("PowerOff");
        RestartButton.IsEnabled = CanOperate("Restart");
        ResumeButton.IsEnabled = CanOperate("Resume");
        ConsoleQuickButton.IsEnabled = !IsUiBusy && CanOperate("Console");

        bool resumable = currentState is "paused" or "prelaunch" or "suspended";
        bool running = currentState == "running";
        StartButton.Visibility = !resumable && !running ? Visibility.Visible : Visibility.Collapsed;
        ResumeButton.Visibility = resumable ? Visibility.Visible : Visibility.Collapsed;
        ConsoleQuickButton.Visibility = running || resumable ? Visibility.Visible : Visibility.Collapsed;
        PowerOffButton.Visibility = running ? Visibility.Visible : Visibility.Collapsed;
        RestartButton.Visibility = running ? Visibility.Visible : Visibility.Collapsed;

        PowerMoreButton.IsEnabled = !IsUiBusy && selectedEntry is not null;
        foreach (var item in PowerMoreButton.ContextMenu.Items.OfType<MenuItem>())
            if (item.Tag is string tag) item.IsEnabled = CanOperate(tag);
        if (MenuRevealVm is not null) MenuRevealVm.IsEnabled = selectedEntry is not null;
        if (MenuRefreshVm is not null) MenuRefreshVm.IsEnabled = HasVm && HasEngine && !IsUiBusy && !refreshing;

        EngineNotice.Visibility = HasEngine ? Visibility.Collapsed : Visibility.Visible;
        EngineSummary.Text = HasEngine ? UiText.T("設定済み") : UiText.T("エンジン未設定");
        NewVmWelcomeDescription.Text = HasEngine ? UiText.T("Windows の準備を確認して ISO を選ぶ") : UiText.T("エンジンの準備から始める");
        RevealButton.IsEnabled = selectedEntry is not null;

        foreach (var button in LogicalChildren<Button>(Tabs)) {
            if (button.Tag is string action && !int.TryParse(action, out _)) button.IsEnabled = CanOperate(action);
        }
        UpdateClipboardAvailability();
        foreach (var button in LogicalChildren<Button>(Tabs).Where(x => x.Tag?.ToString() == "SnapshotRestore"))
            button.IsEnabled &= Snapshots.SelectedIndex >= 0;
        UpdateUsbControls();
        UpdateGuestToolsControls();

        ConsoleHeading.Text = currentState switch {
            "stopped" => UiText.T("起動する準備ができました"),
            "unprepared" => UiText.T("macOS をセットアップ"),
            "shutdown" => UiText.T("macOS は電源オフです"),
            "unknown" => UiText.T("VM の状態を確認してください"),
            _ => consoleDetached ? UiText.T("別ウィンドウで表示中") : UiText.T("VM の画面を待っています")
        };
        ConsoleDescription.Text = currentState switch {
            "stopped" => UiText.T("上の「▶ 起動」から macOS を開始できます。"),
            "unprepared" => UiText.T("「概要・構成」タブの初期セットアップからインストーラーを選んでください。"),
            "unknown" => UiText.T("「更新」で状態を取得してから操作を再試行できます。"),
            _ => UiText.T("入力の解放は Ctrl + Alt + Win。画面は別ウィンドウにも切り替えられます。")
        };
        if (selectedEntry?.IsAvailable == false) {
            ConsoleHeading.Text = UiText.T("VM の保存先を確認してください");
            ConsoleDescription.Text = UiText.T("登録は保持しています。保存先を接続してライブラリを更新するか、「開く」で移動先の .reimsvm を選択してください。");
        }
        UpdateWorkspacePresentation();
        ScheduleUsbAutoRefresh();
    }

    private void DismissError(object sender, RoutedEventArgs e) { Feedback.Visibility = Visibility.Collapsed; }

    private string? ChooseIso() { var dialog = new OpenFileDialog { Filter = IsVenusVm ? "Installer ISO|*.iso" : UiText.T("macOS インストーラー|*.iso;*.img|すべてのファイル|*.*") }; return dialog.ShowDialog(this) == true ? dialog.FileName : null; }
    private void BrowseIso(object sender, RoutedEventArgs e) { if (!IsUiBusy && CanOperate("Setup") && ChooseIso() is string path) Iso.Text = path; }
    private void BrowseHardwareDriverIso(object sender, RoutedEventArgs e)
    {
        if (IsUiBusy || !loadedHardware || !IsWindowsVm || !CanOperate("SetHardware")) return;
        var dialog = new OpenFileDialog { Filter = "ISO image|*.iso" };
        if (dialog.ShowDialog(this) == true)
            (sender is FrameworkElement { Tag: "Virtio" } ? HardwareVirtioIso : HardwareVenusIso).Text = dialog.FileName;
    }

    private void BrowseHardwareIso(object sender, RoutedEventArgs e) { if (!IsUiBusy && loadedHardware && CanOperate("SetHardware") && ChooseIso() is string path) HardwareIsoPath.Text = path; }

    private void EjectHardwareIso(object sender, RoutedEventArgs e)
    {
        if (!IsUiBusy && loadedHardware && CanOperate("SetHardware")) {
            HardwareIso.IsChecked = false;
            HardwareIsoPath.Clear();
        }
    }

    private async void Setup(object sender, RoutedEventArgs e)
    {
        if (!RequireAction("Setup")) return;
        if (!File.Exists(Iso.Text.Trim())) { ShowError(UiText.T("使用する ISO ファイルを選択してください。")); Iso.Focus(); return; }
        if (!ManagerValidation.Integer(NewDiskSize.Text, 64, 2048, 1, out _)) { ShowError(UiText.T("ディスク容量は 64〜2048 GiB の整数で指定してください。")); NewDiskSize.Focus(); return; }
        if (!ManagerValidation.Integer(Cpus.Text, 1, Math.Min(64, Environment.ProcessorCount), 1, out int cpus) || !ManagerValidation.Integer(Memory.Text, 4096, 131072, 4, out int memory)) {
            ShowError(UiText.T("CPU・メモリの割り当てを確認してください。")); return;
        }
        var setupArgs = new List<string> { "-Iso", Iso.Text.Trim(), "-DiskGiB", NewDiskSize.Text.Trim(), "-Cpus", cpus.ToString(), "-MemoryMiB", memory.ToString() };
        if (GoldenGateSetupCheck?.IsChecked == true) setupArgs.Add("-GoldenGateProfile");
        if (await Operate("Setup", [.. setupArgs])) {
            ConnectIso.IsChecked = true; loadedHardware = false; await RefreshState();
            if (StartAfterSetup.IsChecked == true && selectedEntry is { } entry) await StartPreparedVm(entry, cpus, memory);
        }
    }

    private async void RefreshClick(object sender, RoutedEventArgs e) => await RefreshDisplayedState();

    private async Task RefreshDisplayedState()
    {
        if (IsUiBusy) return;
        if (!hardwareDirty) loadedHardware = false;
        await RefreshState();
        if (!identityDirty) await ReadIdentity();
    }

    private async void ActionClick(object sender, RoutedEventArgs e)
    {
        string action = ((Button)sender).Tag.ToString()!;
        await Operate(action, action == "Start" && ConnectIso.IsChecked == true ? ["-WithInstaller"] : []);
    }

    private async void SaveSnapshot(object sender, RoutedEventArgs e)
    {
        string name = SnapshotName.Text.Trim();
        if (!ManagerValidation.SnapshotName(name)) { ShowError(UiText.T("名前は半角英数字で始まる 1〜64 文字です。英数字・_・-・. が使えます。")); SnapshotName.Focus(); return; }
        await Operate("SnapshotCreate", ["-Name", name]);
    }

    private async void RestoreSnapshot(object sender, RoutedEventArgs e)
    {
        if (RequireAction("SnapshotRestore") && Snapshots.SelectedIndex >= 0 && Confirm(UiText.T("選択したスナップショットに切り替えます。現在のディスクも保持します。")))
            await Operate("SnapshotRestore", ["-Name", Selected(Snapshots)]);
    }

    private async void ForceExit(object sender, RoutedEventArgs e)
    {
        if (RequireAction("ForceExit") && Confirm(UiText.T("未保存の macOS 作業を失います。強制終了しますか？")))
            await Operate("ForceExit");
    }

    private string[] HardwareArguments()
    {
        var args = new List<string> {
            "-Cpus", Cpus.Text.Trim(), "-MemoryMiB", Memory.Text.Trim(),
            "-Resolution", Selected(Resolution), "-Iso", HardwareIsoPath.Text.Trim(),
            "-Audio", Sound.IsChecked == true ? "dsound" : "none"
        };
        if (IsWindowsVm)
            args.AddRange(["-VirtioIso", HardwareVirtioIso.Text.Trim(), "-VenusIso", HardwareVenusIso.Text.Trim()]);
        if (!NetworkDraftChanged) args.Add("-PreserveNetwork");
        else {
            args.AddRange(["-Network", Bridge.IsChecked == true ? "bridge" : "nat", "-Adapter", Selected(Tap), "-GuestHost", GuestHost.Text.Trim()]);
            if (Bridge.IsChecked == true && SelectedUplink.Length > 0) args.AddRange(["-PhysicalAdapter", SelectedUplink]);
        }
        if (Microphone.IsChecked == true) args.Add("-Microphone");
        args.AddRange(["-UsbBackend", UsbBackend.SelectedIndex == 1 ? "usbdk" : "winusb"]);
        if (HardwareIso.IsChecked == true) args.Add("-WithInstaller");
        return args.ToArray();
    }

    private async Task<bool> SaveHardwareCore()
    {
        if (!RequireAction("SetHardware") || !ValidateHardware()) return false;
        bool saved = await Operate("SetHardware", HardwareArguments());
        if (saved) {
            if (!loadedHardware) {
                RememberHardwareDraft();
                await RefreshState();
            }
            ShowSettingsSaved(UiText.T("ハードウェア設定を保存しました。次回起動から使用します。"));
        }
        return saved;
    }

    private async void ExpandDisk(object sender, RoutedEventArgs e)
    {
        if (!RequireAction("ExpandDisk")) return;
        if (!ManagerValidation.Integer(DiskSize.Text, 64, 2048, 1, out int size) || latest.ValueKind != JsonValueKind.Object || size <= latest.GetProperty("disk_gib").GetInt32()) {
            InvalidField(DiskSize, UiText.T("現在より大きい容量を 64〜2048 GiB の範囲で指定してください。縮小はできません。"));
            return;
        }
        string confirmation = IsVenusVm
            ? UiText.Format($"仮想ディスクを {size} GiB に拡張します。VM 内のパーティションとファイルシステムも拡張してください。")
            : UiText.Format($"仮想ディスクを {size} GiB に拡張します。macOS 側の APFS 拡張も必要です。");
        if (!Confirm(confirmation)) return;
        await Operate("ExpandDisk", ["-DiskGiB", size.ToString()]);
    }

    private async void ApplyResolution(object sender, RoutedEventArgs e) => await ApplyResolutionCore();

    private async Task<bool> ApplyResolutionCore()
    {
        if (!RequireAction("ApplyResolution") || !loadedHardware || committedHardware is null) return false;
        string resolution = Selected(Resolution);
        if (!ManagerValidation.Resolution(resolution)) return InvalidField(Resolution, UiText.T("対応する解像度を選び直してください。"));
        if (!await Operate("ApplyResolution", ["-Resolution", resolution])) return false;
        committedHardware = committedHardware with { Resolution = resolution };
        hardwareDirty = CaptureHardwareDraft() != committedHardware;
        ShowSettingsSaved(UiText.T("解像度を適用・保存しました。次回の VM 起動後も保持します。"));
        UpdatePowerControls();
        return true;
    }

    private void OpenBridgeTab(object sender, RoutedEventArgs e)
    {
        if (SelectedUplink.Length > 0) Physical.SelectedValue = SelectedUplink;
        BridgeTap.SelectedItem = Tap.SelectedItem;
        Tabs.SelectedIndex = 3;
        SettingsSectionNav.SelectedIndex = 2;
        SettingsSectionTabs.SelectedIndex = 2;
        NetworkCard?.BringIntoView();
    }

    private async void InstallTap(object sender, RoutedEventArgs e)
    {
        if (!RequireAction("InstallTap") || !Confirm(UiText.T("Reims 専用の TAP ドライバーを管理者権限で準備します。公式ファイルを取得し、署名を確認して導入します。ブリッジ作成と Windows の再起動は別に行います。続けますか？"))) return;
        var entry = selectedEntry; string resultFile = Path.Combine(VmDirectory, "state", "tap-install-result.json");
        DateTime started = DateTime.UtcNow;
        if (!await Operate("InstallTap", [], true)) {
            ShowError(ErrorNotice.Text + UiText.T("\nドライバーが追加済みの場合があります。接続先と導入ログを確認してから再試行してください。")); return;
        }
        if (entry != selectedEntry || closing) return;
        try {
            var result = TapInstallResult.Read(resultFile, started);
            if (result.RestartRequired) {
                StatusDetail.Text = UiText.T("TAP の準備に Windows の再起動が必要です。作業を保存して再起動し、導入を再実行してください。");
                MessageBox.Show(this, StatusDetail.Text, UiText.T("TAP ドライバー"), MessageBoxButton.OK, MessageBoxImage.Information);
            } else {
                if (result.Owned && result.AdapterName is { } name && BridgeTap.Items.Contains(name)) BridgeTap.SelectedItem = name;
                StatusDetail.Text = UiText.T("TAP の準備ができました。接続先と専用 TAP を選び、必要な場合にブリッジを作成してください。");
            }
            UpdatePowerControls();
        } catch (Exception error) { ShowError(UiText.T("TAP の導入結果を確認できません。ドライバーが追加済みの場合があります。\n") + error.Message); }
    }

    private async void CreateBridge(object sender, RoutedEventArgs e)
    {
        if (!RequireAction("CreateBridge")) return;
        string tap = Selected(BridgeTap);
        if (string.IsNullOrWhiteSpace(tap) || Physical.SelectedItem is not NetworkUplink physical) { ShowError(UiText.T("物理接続先と、詳細にある Reims 専用 TAP を選択してください。")); return; }
        if (Confirm(UiText.Format($"接続先: {physical.DisplayName}\n専用 TAP: {tap}\nWindows の LAN が一時的に切断され、IP アドレスが変わる場合があります。ブリッジを作成しますか？")) &&
            await Operate("CreateBridge", ["-Adapter", tap, "-PhysicalAdapter", physical.Id], true)) {
            Uplink.SelectedValue = physical.Id; Tap.SelectedItem = tap;
            StatusDetail.Text = UiText.T("ブリッジを準備しました。ネットワーク設定でブリッジを選び、適用してください。VM の通信状態は未確認です。");
            UpdatePowerControls();
        }
    }

    private async void RemoveBridge(object sender, RoutedEventArgs e)
    {
        if (!RequireAction("RemoveBridge")) return;
        if (hardwareDirty || identityDirty) { ShowError(UiText.T("未保存の設定を適用またはキャンセルしてから、ブリッジを解除してください。")); return; }
        if (Confirm(UiText.T("この VM に記録されたブリッジを解除し、VM を NAT に戻します。Windows の通信が一時的に切れる場合があります。続けますか？")))
            await Operate("RemoveBridge", [], true);
    }

    private async void Pair(object sender, RoutedEventArgs e) => await Operate("Pair", ["-User", GuestUser.Text, "-Fingerprint", Fingerprint.Text]);
    private async void GenerateIdentity(object sender, RoutedEventArgs e)
    {
        string model = IdentityModel.Text.Trim();
        string[] args = string.IsNullOrWhiteSpace(model) ? [] : ["-Model", model];
        string prompt = string.IsNullOrWhiteSpace(model)
            ? UiText.T("シリアル・MLB・SystemUUID・ROM（MAC）を再生成し、NVRAM を初期化します。")
            : UiText.Format($"モデル「{model}」でシリアル・MLB・SystemUUID・ROM（MAC）を再生成し、NVRAM を初期化します。");
        if (Confirm(prompt) && await Operate("GenerateIdentity", args)) await ReadIdentity();
    }
    private async void EnableWhpx(object sender, RoutedEventArgs e) => await Operate("EnableWhpx", [], true);
    private bool Confirm(string text) => MessageBox.Show(this, text, "Reims Manager", MessageBoxButton.OKCancel, MessageBoxImage.Warning, MessageBoxResult.Cancel) == MessageBoxResult.OK;

    private void SaveImage(string path, FrameworkElement? surface = null)
    {
        var content = surface ?? (FrameworkElement)Content;
        var bitmap = new RenderTargetBitmap((int)Math.Ceiling(content.ActualWidth), (int)Math.Ceiling(content.ActualHeight), 96, 96, PixelFormats.Pbgra32);
        bitmap.Render(content); var png = new PngBitmapEncoder(); png.Frames.Add(BitmapFrame.Create(bitmap));
        using var output = File.Create(path); png.Save(output);
    }
}
