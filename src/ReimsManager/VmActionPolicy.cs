using System.Globalization;
using System.Text.RegularExpressions;

namespace ReimsManager;

/// <summary>One fail-closed action policy for buttons, menus and event handlers.</summary>
internal static class VmActionPolicy
{
    internal static bool CanRun(string action, string state, bool hasVm, bool hasEngine)
    {
        if (!hasEngine) return false;
        if (action == "InstallUsbDk") return !hasVm || state is "stopped" or "unprepared";
        if (action is "EnableWhpx" or "CreateBridge") return !hasVm || state is "stopped" or "unprepared";
        if (!hasVm) return false;
        return action switch {
            "Status" or "CollectLogs" => true,
            "Setup" or "ImportDisk" => state == "unprepared",
            "Start" => state is "stopped" or "shutdown",
            "Clipboard" => state is "running" or "unknown",
            "PowerOff" or "Restart" or "Pause" or "Pair" or "ApplyResolution" or "AttachUsb" or "EnableCursorAid" or "DisableCursorAid" or "MoveCursorToMainDisplay" or "MoveCursorToExtendedDisplay" or "HideHostCursor" or "LightenExtendedDisplay" or "RestoreExtendedDisplay" => state == "running",
            "ShowHostCursor" => state is "running" or "paused" or "stopped" or "shutdown" or "prelaunch" or "suspended",
            "ListUsb" => state is "running" or "stopped" or "shutdown" or "paused" or "prelaunch" or "suspended",
            "DetachUsb" or "ResetIphoneUsb" => state is "running" or "stopped",
            "SetCpuPinning" or "SetSharing" => state is "stopped" or "shutdown" or "running" or "paused" or "prelaunch" or "suspended",
            "DeployGuestTools" or "GetHaoStatus" or "PrepareArm64App" or "RunArm64App" => state == "running",
            "Resume" => state is "paused" or "prelaunch" or "suspended",
            "Exit" => state is "running" or "shutdown",
            "ForceExit" => state is "running" or "paused" or "prelaunch" or "suspended" or "shutdown" or "io-error" or "internal-error" or "guest-panicked" or "watchdog",
            "Console" => state is "running" or "paused" or "prelaunch" or "suspended",
            "GetIdentity" => state is "stopped" or "running" or "paused" or "shutdown" or "prelaunch" or "suspended",
            "SetHardware" or "ExpandDisk" or "OptimizeDisk" or "SnapshotCreate" or "SnapshotRestore" or "SetIdentity" or "GenerateIdentity" or "ApplyBootProfile" or "EnableGoldenGateProfile" or "DisableGoldenGateProfile" or "EnableGuestBridge" or "DisableGuestBridge" or "PrepareUpdates" or "BuildEngine" or "SetResolution" or "SetNetwork" or "RemoveBridge" or "InstallTap" or "PrepareWifi" or "DisableWifi" => state == "stopped",
            _ => false
        };
    }

    internal static bool IsMacOsOnly(string action) => action is
        "GetIdentity" or "SetIdentity" or "GenerateIdentity" or "ApplyBootProfile" or "EnableGoldenGateProfile" or
        "DisableGoldenGateProfile" or "EnableGuestBridge" or "DisableGuestBridge" or "PrepareUpdates" or
        "Pair" or "Clipboard" or "ApplyResolution" or "SetResolution" or "EnableCursorAid" or "DisableCursorAid" or
        "MoveCursorToMainDisplay" or "MoveCursorToExtendedDisplay" or "HideHostCursor" or "ShowHostCursor" or
        "LightenExtendedDisplay" or "RestoreExtendedDisplay" or "DeployGuestTools" or "GetHaoStatus" or
        "PrepareArm64App" or "RunArm64App" or "SetSharing";

    internal static string[] StartArguments(bool withInstaller) => withInstaller ? ["-WithInstaller"] : [];

    internal static string StateLabel(string state) => state switch {
        "running" => UiText.T("実行中"), "shutdown" => UiText.T("電源オフ"), "paused" => UiText.T("一時停止"),
        "suspended" => UiText.T("サスペンド"), "stopped" => UiText.T("完全停止"), "unprepared" => UiText.T("未セットアップ"),
        "prelaunch" => UiText.T("起動待ち"), "unknown" => UiText.T("状態を確認できません"), _ => UiText.T("要確認: ") + state
    };

    internal static string Label(string action) => action switch {
        "Start" => UiText.T("VM を起動"), "PowerOff" => UiText.T("macOS をシャットダウン"), "Restart" => UiText.T("macOS を再起動"),
        "Exit" => UiText.T("VM を完全終了"), "ForceExit" => UiText.T("VM を強制終了"), "Pause" => UiText.T("VM を一時停止"), "Resume" => UiText.T("VM を再開"),
        "Setup" => UiText.T("仮想ディスクとインストーラーを準備"), "ImportDisk" => UiText.T("元ディスクを保持して取り込み"),
        "SetHardware" => UiText.T("ハードウェア設定を保存"), "SnapshotCreate" => UiText.T("スナップショットを保存"), "SnapshotRestore" => UiText.T("スナップショットを復元"),
        "ExpandDisk" => UiText.T("仮想ディスクを拡張"), "OptimizeDisk" => UiText.T("ディスク差分を整理"), "Pair" => UiText.T("SSH の指紋を確認"),
        "SetIdentity" => UiText.T("Mac の識別情報を保存"), "GenerateIdentity" => UiText.T("Mac の識別情報を生成"), "CollectLogs" => UiText.T("診断ログを収集"),
        "ApplyBootProfile" => UiText.T("OpenCore の起動プロファイルを再適用"),
        "EnableGoldenGateProfile" => UiText.T("Golden Gate PoC 設定を適用"), "DisableGoldenGateProfile" => UiText.T("Golden Gate PoC 設定を解除"),
        "EnableGuestBridge" => UiText.T("GPU 互換ブリッジを適用"), "DisableGuestBridge" => UiText.T("GPU 互換ブリッジを解除"),
        "RemoveBridge" => UiText.T("ブリッジを解除して NAT に復帰"),
        "InstallTap" => UiText.T("専用 TAP ドライバーを準備"),
        "PrepareWifi" => UiText.T("Wi-Fi 互換接続を準備"), "DisableWifi" => UiText.T("Wi-Fi 互換接続を解除"),
        "EnableCursorAid" => UiText.T("カーソル互換表示を有効化"), "DisableCursorAid" => UiText.T("カーソル互換表示を無効化"),
        "MoveCursorToMainDisplay" => UiText.T("カーソルを VM 本体の画面へ移動"), "MoveCursorToExtendedDisplay" => UiText.T("カーソルを拡張画面へ移動"),
        "HideHostCursor" => UiText.T("Windows 側のカーソルを隠す"), "ShowHostCursor" => UiText.T("Windows 側のカーソルを表示"),
        "LightenExtendedDisplay" => UiText.T("拡張画面を軽量化"), "RestoreExtendedDisplay" => UiText.T("拡張画面の画質を戻す"),
        "ApplyResolution" => UiText.T("ゲストの解像度を変更"),
        "ListUsb" => UiText.T("USB デバイスを取得"), "AttachUsb" => UiText.T("USB の接続を確認"), "DetachUsb" => UiText.T("USB の登録を解除"),
        "ResetIphoneUsb" => UiText.T("iPhone 復元エラーをリセット"),
        "SetCpuPinning" => UiText.T("CPU ピン留め設定を保存"),
        "SetSharing" => UiText.T("共有フォルダー設定を保存"),
        "DeployGuestTools" => UiText.T("Guest Tools を macOS へ導入"),
        "GetHaoStatus" => UiText.T("ARM64 (Hao) 実行環境を確認"),
        "PrepareArm64App" => UiText.T("ARM64 アプリを準備"),
        "RunArm64App" => UiText.T("ARM64 アプリを起動"),
        "GenerateStandaloneIdentity" => UiText.T("SMBIOS を事前生成"),
        "InstallUsbDk" => UiText.T("USB 転送ドライバーを導入"), _ => action
    };
}

internal static class ManagerValidation
{
    internal static bool Integer(string text, int min, int max, int multiple, out int value) =>
        int.TryParse(text.Trim(), NumberStyles.None, CultureInfo.InvariantCulture, out value) &&
        value >= min && value <= max && value % multiple == 0;

    internal static bool SnapshotName(string text) => Regex.IsMatch(text, @"\A[A-Za-z0-9][A-Za-z0-9_.-]{0,63}\z", RegexOptions.CultureInvariant);
    internal static bool Resolution(string value) => value is "1280x720" or "1920x1080" or "2560x1440" or "3840x2160";
    internal static bool Host(string value) => value.Length == 0 || Regex.IsMatch(value, @"\A[A-Za-z0-9][A-Za-z0-9.:-]*\z", RegexOptions.CultureInvariant);
}
