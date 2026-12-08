using System.IO;
using System.Text.Json;

namespace ReimsManager;

internal sealed record VmEntry(string Name, string File, string Directory, string? Problem = null)
{
    public bool IsAvailable => Problem is null;
    public string Subtitle => IsAvailable ? Directory : UiText.T("見つからない / 読み込めない · ") + Directory;
    public override string ToString() => Name;
}

internal static class VmLibrary
{
    internal static string DefaultRoot {
        get {
            string documents = Environment.GetFolderPath(Environment.SpecialFolder.MyDocuments);
            return Path.Combine(documents.Length > 0 ? documents : Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "Reims", "Virtual Machines");
        }
    }

    internal static VmEntry PlanCreate(string parent, string name)
    {
        if (!Path.IsPathFullyQualified(parent)) throw new ArgumentException(UiText.T("保存先は参照ボタンから選択するか、完全なパスを入力してください。"));
        if (string.IsNullOrWhiteSpace(name) || name.Length > 80 || name.IndexOfAny(Path.GetInvalidFileNameChars()) >= 0 ||
            name != name.TrimEnd('.', ' ') || name is "." or ".." ||
            System.Text.RegularExpressions.Regex.IsMatch(name.Split('.')[0], "^(CON|PRN|AUX|NUL|COM[1-9]|LPT[1-9])$", System.Text.RegularExpressions.RegexOptions.IgnoreCase))
            throw new ArgumentException(UiText.T("VM の名前を確認してください。区切り文字や Windows の予約名は使用できません。"));
        string directory = Path.Combine(Path.GetFullPath(parent), name);
        return Validate(Path.Combine(directory, name + ".reimsvm"), name, directory);
    }

    internal static VmEntry Registered(string file)
    {
        try { return Open(file); }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException or JsonException or ArgumentException or InvalidOperationException or KeyNotFoundException or FormatException) {
            string name = file, directory = "";
            try { name = Path.GetFileNameWithoutExtension(file); directory = Path.GetDirectoryName(Path.GetFullPath(file))!; }
            catch (ArgumentException) { }
            return new(name, file, directory, error.Message);
        }
    }

    private static VmEntry Validate(string file, string name, string directory)
    {
        file = Path.GetFullPath(file);
        string package = Path.GetDirectoryName(file)!;
        directory = Path.GetFullPath(directory, package);
        if (!string.Equals(directory, package, StringComparison.OrdinalIgnoreCase) &&
            !directory.StartsWith(package.TrimEnd(Path.DirectorySeparatorChar) + Path.DirectorySeparatorChar, StringComparison.OrdinalIgnoreCase))
            throw new InvalidDataException(UiText.T("VM のデータは VM ファイルと同じフォルダー内に置いてください。"));
        if (string.IsNullOrWhiteSpace(name) || directory.TrimEnd(Path.DirectorySeparatorChar) == Path.GetPathRoot(directory)?.TrimEnd(Path.DirectorySeparatorChar))
            throw new InvalidDataException(UiText.T("VM の名前または保存先が不正です。"));
        return new(name, file, directory);
    }

    internal static VmEntry Open(string file)
    {
        file = Path.GetFullPath(file);
        using var json = JsonDocument.Parse(System.IO.File.ReadAllText(file));
        var value = json.RootElement;
        if (value.GetProperty("schema").GetInt32() != 1) throw new InvalidDataException(UiText.T("この VM ファイルの形式には対応していません。"));
        return Validate(file, value.GetProperty("name").GetString() ?? "", value.GetProperty("directory").GetString() ?? throw new InvalidDataException(UiText.T("VM のデータ保存先がありません。")));
    }

    internal static void DeleteFiles(VmEntry entry, string engineRoot)
    {
        Services.AtomicFileStore.WithNamedMutex(
            $"Local\\ReimsManager.VmMutation.{Services.AtomicFileStore.VmMutexIdentity(entry.Directory)}", 5000,
            "Another VM operation is in progress. Wait for it to finish, then retry.",
            () => {
                var current = Open(entry.File);
                if (!string.Equals(current.Directory, entry.Directory, StringComparison.OrdinalIgnoreCase))
                    throw new IOException("The VM's data folder changed after it was selected.");

                string folder = Path.TrimEndingDirectorySeparator(current.Directory);
                string package = Path.GetDirectoryName(current.File)!;
                if (SameOrInside(ManagerSettings.DataDirectory, folder) || SameOrInside(DefaultRoot, folder) ||
                    (!string.IsNullOrWhiteSpace(engineRoot) && SameOrInside(Path.GetFullPath(engineRoot), folder)) ||
                    (SameOrInside(package, folder) &&
                     !string.Equals(Path.GetFileName(folder), Path.GetFileNameWithoutExtension(current.File), StringComparison.OrdinalIgnoreCase)))
                    throw new IOException("The selected folder is shared or is not a dedicated VM package.");

                var library = ManagerSettings.Load(out var warning);
                if (warning is not null) throw new IOException("The current library could not be verified.");
                foreach (string registered in library.VirtualMachines) {
                    if (string.Equals(registered, current.File, StringComparison.OrdinalIgnoreCase))
                        throw new IOException("The VM was registered again before its files could be deleted.");
                    var other = Registered(registered);
                    if (SameOrInside(Path.GetFullPath(other.File), folder) ||
                        (other.Directory.Length > 0 && (SameOrInside(other.Directory, folder) || SameOrInside(folder, other.Directory))))
                        throw new IOException("This VM shares its data folder with another library entry.");
                }
                for (DirectoryInfo? ancestor = new(folder); ancestor is not null; ancestor = ancestor.Parent) {
                    if ((ancestor.Attributes & FileAttributes.ReparsePoint) != 0)
                        throw new IOException("VM folders reached through a junction or symbolic link cannot be deleted here.");
                }
                Services.AtomicFileStore.AssertNoReparsePointsInTree(current.File);
                Services.AtomicFileStore.AssertNoReparsePointsInTree(folder);
                if (System.IO.Directory.EnumerateFiles(folder, "*.reimsvm", SearchOption.AllDirectories)
                    .Any(file => !string.Equals(file, current.File, StringComparison.OrdinalIgnoreCase)))
                    throw new IOException("The VM folder contains another VM descriptor.");
                Services.AtomicFileStore.AssertVmStopped(folder);

                System.IO.Directory.Delete(folder, recursive: true);
                if (!SameOrInside(current.File, folder)) System.IO.File.Delete(current.File);
            });
    }

    private static bool SameOrInside(string path, string folder) =>
        string.Equals(Path.TrimEndingDirectorySeparator(path), Path.TrimEndingDirectorySeparator(folder), StringComparison.OrdinalIgnoreCase) ||
        path.StartsWith(Path.TrimEndingDirectorySeparator(folder) + Path.DirectorySeparatorChar, StringComparison.OrdinalIgnoreCase);

    internal static VmEntry Create(string file, string directory)
    {
        var entry = Validate(file, Path.GetFileNameWithoutExtension(file), directory);
        if (System.IO.File.Exists(entry.File)) throw new IOException(UiText.T("VM ファイルは既に存在します。"));
        if (System.IO.File.Exists(entry.Directory) || System.IO.Directory.Exists(entry.Directory) && System.IO.Directory.EnumerateFileSystemEntries(entry.Directory).Any())
            throw new IOException(UiText.T("この保存先には既にデータがあります。別の VM 名を選択してください。"));
        string parent = Path.GetDirectoryName(entry.File)!;
        string relative = Path.GetRelativePath(parent, entry.Directory);
        byte[] content = JsonSerializer.SerializeToUtf8Bytes(new { schema = 1, name = entry.Name, directory = relative });
        System.IO.Directory.CreateDirectory(parent);
        string temporary = Path.Combine(parent, ".reims-create-" + Guid.NewGuid().ToString("N") + ".tmp");
        try {
            using (var stream = new FileStream(temporary, FileMode.CreateNew, FileAccess.Write, FileShare.None)) {
                stream.Write(content); stream.Flush(flushToDisk: true);
            }
            System.IO.File.Move(temporary, entry.File, overwrite: false);
        } finally { if (System.IO.File.Exists(temporary)) System.IO.File.Delete(temporary); }
        return entry;
    }
}
