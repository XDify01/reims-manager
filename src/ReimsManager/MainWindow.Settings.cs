using System.Windows;
using System.Windows.Controls;

namespace ReimsManager;

public partial class MainWindow
{
    private bool applyingSettings;
    private HardwareDraft? committedHardware;
    private IdentityDraft? committedIdentity;

    private sealed record HardwareDraft(string Memory, string Cpus, string Iso, string Host, string Resolution,
        object? Tap, string Uplink, string Forwarder, int UsbBackend, bool Installer, bool Nat, bool Sound, bool Microphone, string VirtioIso, string VenusIso);
    private sealed record IdentityDraft(string Model, string Serial, string Mlb, string Uuid, string Rom);

    private HardwareDraft CaptureHardwareDraft() => new(Memory.Text, Cpus.Text, HardwareIsoPath.Text, GuestHost.Text,
        Selected(Resolution), Tap.SelectedItem, SelectedUplink, hardwareForwarder, UsbBackend.SelectedIndex, HardwareIso.IsChecked == true,
        Nat.IsChecked == true, Sound.IsChecked == true, Microphone.IsChecked == true, HardwareVirtioIso.Text, HardwareVenusIso.Text);
    private IdentityDraft CaptureIdentityDraft() => new(IdentityModel.Text, IdentitySerial.Text, IdentityMlb.Text, IdentityUuid.Text, IdentityRom.Text);
    private void RememberHardwareDraft() => committedHardware = CaptureHardwareDraft();
    private void RememberIdentityDraft() => committedIdentity = CaptureIdentityDraft();

    private static bool SameNetwork(HardwareDraft left, HardwareDraft right) =>
        left.Nat == right.Nat && Equals(left.Tap, right.Tap) && left.Uplink == right.Uplink &&
        left.Host == right.Host && left.Forwarder == right.Forwarder;
    private bool NetworkDraftChanged => !loadedHardware || committedHardware is not { } saved ||
        !SameNetwork(CaptureHardwareDraft(), saved);

    private void OpenSettings(object sender, RoutedEventArgs e)
    {
        if (IsUiBusy || !HasVm) return;
        Tabs.SelectedIndex = 3;
        SettingsSectionNav.SelectedIndex = 0;
        SyncNavigation(); UpdatePowerControls();
    }

    private void OpenSettingsCategory(object sender, RoutedEventArgs e)
    {
        if (IsUiBusy || !HasVm) return;
        if (sender is FrameworkElement { Tag: "usb" }) {
            Tabs.SelectedIndex = 2;
            SyncNavigation(); UpdatePowerControls();
        }
    }

    private bool TryCloseSettings()
    {
        if (IsUiBusy) return false;
        if (!SettingsOpen) return true;
        if (!DiscardPendingChanges()) return false;
        if (!RestoreSettingsDrafts()) return false;
        Tabs.SelectedIndex = presentation.Focused(false, consoleDetached) ? 1 : 0;
        UpdatePowerControls(); UpdateConsole();
        return true;
    }

    // Restore only staged form values. Never reset the VM context, clipboard service,
    // USB registrations, snapshots or any committed disk/guest operation on Cancel.
    private bool RestoreSettingsDrafts()
    {
        if (hardwareDirty && committedHardware is null || identityDirty && committedIdentity is null) {
            ShowError(UiText.T("元の設定をまだ読み込めていません。変更を保持しました。状態を更新して確認してください。"));
            return false;
        }
        loadingHardware = loadingIdentity = true;
        try {
            if (hardwareDirty && committedHardware is { } h) {
                Memory.Text = h.Memory; Cpus.Text = h.Cpus; HardwareIsoPath.Text = h.Iso; GuestHost.Text = h.Host;
                HardwareVirtioIso.Text = h.VirtioIso; HardwareVenusIso.Text = h.VenusIso;
                SelectResolutionItems(h.Resolution);
                Tap.SelectedItem = h.Tap; SelectSavedUplink(h.Uplink); UsbBackend.SelectedIndex = h.UsbBackend;
                hardwareForwarder = h.Forwarder;
                HardwareIso.IsChecked = h.Installer; Nat.IsChecked = h.Nat; Bridge.IsChecked = !h.Nat;
                Sound.IsChecked = h.Sound; Microphone.IsChecked = h.Microphone;
            }
            if (identityDirty && committedIdentity is { } i) {
                IdentityModel.Text = i.Model; IdentitySerial.Text = i.Serial; IdentityMlb.Text = i.Mlb;
                IdentityUuid.Text = i.Uuid; IdentityRom.Text = i.Rom;
            }
            hardwareDirty = identityDirty = false;
        } finally { loadingHardware = loadingIdentity = false; }
        UpdatePowerControls(); return true;
    }

    private async void ApplySettings(object sender, RoutedEventArgs e) => await ApplySettingsInteractiveAsync();

    private async Task ApplySettingsInteractiveAsync()
    {
        if (IsUiBusy || !HasVm) return;
        bool identityConfirmed = false;
        if (!selfTest && hardwareDirty && RequireAction("SetHardware")) {
            // Validate local hardware fields and guest host before prompting elevated host network changes.
            if (!ValidateHardwareCore(checkNetwork: false)) return;
            if (NetworkDraftChanged && !ManagerValidation.Host(GuestHost.Text.Trim())) {
                InvalidField(GuestHost, UiText.T("macOS の IP アドレスまたはホスト名を確認してください。"));
                return;
            }
            if (identityDirty) {
                if (!RequireAction("SetIdentity") || !ConfirmIdentityChange()) return;
                identityConfirmed = true;
            }
            if (Bridge.IsChecked == true && string.IsNullOrEmpty(SelectedUplink) && Physical.SelectedValue is string pId && pId.Length > 0) {
                syncingNetworkSelection = true;
                try { SelectSavedUplink(pId); }
                finally { syncingNetworkSelection = false; }
            }
            if (NetworkDraftChanged) {
                if (Bridge.IsChecked == true && (Uplink.SelectedItem is NetworkUplink { Kind: "wifi" } || WifiForwarderState.IsMacNat(hardwareForwarder))) {
                    string savedId = latest.ValueKind == System.Text.Json.JsonValueKind.Object &&
                        latest.TryGetProperty("network_uplink_id", out var idProp) ? idProp.GetString() ?? "" : "";
                    bool needsWifiPrepare = !string.IsNullOrEmpty(SelectedUplink) &&
                        (wifiForwarder is not { Kind: WifiForwarderState.MacNat, Configured: true, Ipv6Enabled: true } || SelectedUplink != savedId);
                    if (needsWifiPrepare && wifiForwarder is { KnownKind: true }) {
                        syncingNetworkSelection = true;
                        try { Physical.SelectedValue = SelectedUplink; }
                        finally { syncingNetworkSelection = false; }
                        UpdateWifiControls();
                        bool termsAccepted = wifiForwarder.Installed || PacketFilterTerms.IsChecked == true;
                        string prompt = termsAccepted
                            ? UiText.T("Wi-Fi ブリッジを使うには、先に管理者権限で「Wi-Fi 互換接続の準備」を実行してから設定を保存する必要があります。\n\n今すぐ準備を実行して、変更を保存しますか？")
                            : UiText.T("Wi-Fi ブリッジを使うには、Windows パケットフィルタードライバー（WinpkFilter / ntkernel.com）の導入条件に同意し、管理者権限で互換接続を準備する必要があります。\n\n条件に同意して、今すぐ準備と設定保存を実行しますか？");
                        var answer = MessageBox.Show(this, prompt, UiText.T("Wi-Fi 互換接続の準備"), MessageBoxButton.YesNo, MessageBoxImage.Question);
                        if (answer != MessageBoxResult.Yes) {
                            OpenBridgeTab(this, new RoutedEventArgs());
                            return;
                        }
                        if (!termsAccepted) {
                            PacketFilterTerms.IsChecked = true;
                            UpdateWifiControls();
                        }
                        if (!await PrepareWifiCore()) return;
                        if (!hardwareDirty && !identityDirty) return;
                    }
                } else if (WifiForwarderState.IsMacNat(hardwareForwarder) &&
                           (Nat.IsChecked == true || (Bridge.IsChecked == true && Uplink.SelectedItem is NetworkUplink u && u.Kind != "wifi")) &&
                           wifiForwarder is { KnownKind: true }) {
                    var answer = MessageBox.Show(
                        this,
                        UiText.T("NAT または別アダプターへ切り替える前に、管理者権限で「Wi-Fi 互換接続を解除」して専用 TAP 設定を復元する必要があります。\n\n今すぐ解除して設定を保存しますか？"),
                        UiText.T("Wi-Fi 互換接続の解除"),
                        MessageBoxButton.YesNo,
                        MessageBoxImage.Question);
                    if (answer != MessageBoxResult.Yes) {
                        OpenBridgeTab(this, new RoutedEventArgs());
                        return;
                    }
                    if (!await DisableWifiCore()) return;
                    if (!hardwareDirty && !identityDirty) return;
                }
            }
        }
        await ApplySettingsDrafts(identityConfirmed);
    }

    private async Task<bool> ApplySettingsDrafts(bool identityConfirmed = false)
    {
        if (IsUiBusy || !HasVm) return false;
        if (!hardwareDirty && !identityDirty) return true;
        if (hardwareDirty && (!RequireAction("SetHardware") || !ValidateHardware())) return false;
        // Ask before either write. Cancelling identity consent must not save hardware first.
        if (identityDirty && (!RequireAction("SetIdentity") || (!identityConfirmed && !ConfirmIdentityChange()))) return false;
        bool wasDirtyHardware = hardwareDirty, wasDirtyIdentity = identityDirty;
        applyingSettings = true; UpdatePowerControls();
        try {
            return await SettingsCommitSequence.Apply(
                wasDirtyHardware, wasDirtyIdentity,
                () => SaveHardwareCore(),
                () => SaveIdentityCore(confirm: false));
        } finally {
            applyingSettings = false;
            UpdatePowerControls();
        }
    }
}
