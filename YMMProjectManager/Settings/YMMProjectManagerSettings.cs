using System.IO;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.Json.Serialization;
using YMMProjectManager.Infrastructure;
using YukkuriMovieMaker.Plugin;

namespace YMMProjectManager.Settings;

//CSJ,class=YMMProjectManagerSettings,プロジェクト管理設定
public sealed partial class YMMProjectManagerSettings : SettingsBase<YMMProjectManagerSettings>
{
    //CSJ,field=SettingsDirectoryName,設定ディレクトリ名
    private const string SettingsDirectoryName = "settings";
    //CSJ,field=SettingsFileName,設定ファイル名前
    private const string SettingsFileName = "YMMProjectManagerSettings.json";

    private static readonly object SaveLock = new();
    private readonly string settingsPath;
    private readonly Action? beforePublish;
    private bool hasConfirmedSettings;
    private SettingsVersion? confirmedVersion;
    internal string? RetainedBackupPath { get; private set; }

    private sealed record SettingsVersion((ulong, Guid) Identity, string Sha256);

    //CSJ,property=Current,現在の
    public static YMMProjectManagerSettings Current { get; private set; } = new();

    //CSJ,property=Category,分類
    public override SettingsCategory Category => SettingsCategory.None;
    //CSJ,property=Name,名前
    public override string Name => "プロジェクトマネージャー";
    //CSJ,property=HasSettingView,設定ビューの有無
    public override bool HasSettingView => true;
    //CSJ,property=SettingView,設定ビュー
    public override object? SettingView => new YMMProjectManagerSettingsView(this);

    //CSJ,property=SearchFolders,検索フォルダー一覧
    public List<string> SearchFolders { get; private set; } = [];

    //CSJ,method=Initialize,初期化する
    public override void Initialize()
    {
        Reload();
        Current = this;
    }

    public YMMProjectManagerSettings() : this(GetSettingsFilePath())
    {
        Current = this;
    }

    internal YMMProjectManagerSettings(string settingsPath, Action? beforePublish = null)
    {
        this.settingsPath = Path.GetFullPath(settingsPath);
        this.beforePublish = beforePublish;
        Reload();
    }

    //CSJ,method=GetSearchFolders,検索フォルダー一覧を取得する
    public IReadOnlyList<string> GetSearchFolders()
    {
        lock (SaveLock) return SearchFolders.ToArray();
    }

    //CSJ,method=SetSearchFolders,検索フォルダー一覧を設定する
    public bool SetSearchFolders(IEnumerable<string> folders)
    {
        lock (SaveLock)
        {
            if (!hasConfirmedSettings) return false;
            RetainedBackupPath = null;
            try
            {
                return TrySave(NormalizeFolders(folders));
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or InvalidDataException)
            {
                return false;
            }
        }
    }

    //CSJ,method=Reload,再読み込みする
    public void Reload() => TryReload();

    internal bool TryReload()
    {
        lock (SaveLock)
        {
            try
            {
                using var input = OpenCurrent(allowRename: false);
                var bytes = input is null ? null : ReadSettings(input);
                var data = bytes is null ? null : DecodeSettings(bytes)
                    ?? throw new InvalidDataException("Invalid settings.");
                var folders = NormalizeFolders(data?.SearchFolders ?? []);
                confirmedVersion = input is null ? null : GetVersion(input, bytes!);
                SearchFolders = folders;
                hasConfirmedSettings = true;
                RetainedBackupPath = null;
                return true;
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or InvalidDataException or JsonException)
            {
                // Preserve the last confirmed values and prevent saves until a reload succeeds.
                hasConfirmedSettings = false;
                return false;
            }
        }
    }

    private bool TrySave(List<string> folders)
    {
        var directory = Path.GetDirectoryName(settingsPath)!;
        var parent = Path.GetDirectoryName(directory)
            ?? throw new IOException("The settings directory needs a containing directory.");
        using var fence = OwnedFilePublication.DirectoryFence.Open(parent, enforceShare: true);
        Directory.CreateDirectory(directory);
        var directoryHandle = fence.Add(directory);
        using var original = OpenCurrent(allowRename: true);
        var originalBytes = original is null ? null : ReadSettings(original);
        var currentVersion = original is null ? null : GetVersion(original, originalBytes!);
        if (currentVersion != confirmedVersion) return false;

        var data = originalBytes is null ? new PersistedSettings() : DecodeSettings(originalBytes);
        if (data is null) return false;
        data.SearchFolders = folders;
        var bytes = JsonSerializer.SerializeToUtf8Bytes(data,
            new JsonSerializerOptions { WriteIndented = true });
        var operationId = Guid.NewGuid();
        using var output = OwnedFilePublication.CreateOwnedOutputFile(StagedSettingsPath(operationId), readBack: original is not null);
        var parkedPath = PreviousSettingsPath(operationId);
        FileStream? receipt = null;
        var parked = false;
        var published = false;
        try
        {
            var stagedVersion = GetVersion(output, bytes);
            if (original is not null)
            {
                ProjectListReplacement.VerifyCompatibleFileMetadata(original, output, settingsPath);
                File.SetCreationTimeUtc(output.SafeFileHandle, File.GetCreationTimeUtc(original.SafeFileHandle));
            }
            output.Write(bytes);
            output.Flush(flushToDisk: true);
            if (original is not null)
            {
                receipt = PrepareRecoveryReceipt(operationId, currentVersion!, stagedVersion,
                    ProjectFileEvidence.ReadPhysicalIdentity(directoryHandle));
                OwnedFilePublication.RenameOpenedPath(original.SafeFileHandle, parkedPath);
                parked = true;
            }

            beforePublish?.Invoke();
            OwnedFilePublication.RenameOpenedPath(output.SafeFileHandle, settingsPath);
            published = true;
            confirmedVersion = stagedVersion;
            SearchFolders = folders;
            if (parked) parked = !OwnedFilePublication.TryDeleteOpenedPath(original!.SafeFileHandle);
            return true;
        }
        finally
        {
            if (!published)
            {
                if (parked)
                {
                    try
                    {
                        OwnedFilePublication.RenameOpenedPath(original!.SafeFileHandle, settingsPath);
                        parked = false;
                    }
                    catch (IOException)
                    {
                        // A competing file occupies the active path. Keep both files.
                        RetainedBackupPath = parkedPath;
                        PluginDiagnostics.Logger.Info($"Settings rollback preserved {Path.GetFileName(parkedPath)}.");
                    }
                }
                // A failed rollback needs both files and the receipt to recognize the interrupted save.
                if (!parked) OwnedFilePublication.TryDeleteOpenedPath(output.SafeFileHandle);
            }
            if (receipt is not null)
            {
                if (!parked) OwnedFilePublication.TryDeleteOpenedPath(receipt.SafeFileHandle);
                receipt.Dispose();
            }
        }
    }

    private FileStream? OpenCurrent(bool allowRename)
    {
        try
        {
            File.GetAttributes(settingsPath);
        }
        catch (IOException ex) when (ex is FileNotFoundException or DirectoryNotFoundException)
        {
            var retained = FindPreviousSettings();
            if (retained.Length == 0) return null;
            RetainedBackupPath = retained.Length == 1 ? retained[0] : Path.GetDirectoryName(settingsPath);
            throw new IOException("The current settings name is missing while previous data is retained.");
        }

        return OpenSettingsFile(settingsPath, allowRename);
    }

    private static byte[] ReadSettings(FileStream input)
    {
        if (input.Length > Array.MaxLength) throw new InvalidDataException("The settings file exceeds the read limit.");
        var bytes = new byte[(int)input.Length];
        input.ReadExactly(bytes);
        return bytes;
    }

    private static SettingsVersion GetVersion(FileStream input, byte[] bytes) =>
        new(ProjectFileEvidence.ReadPhysicalIdentity(input), Convert.ToHexString(SHA256.HashData(bytes)));

    private static PersistedSettings? DecodeSettings(byte[] bytes)
    {
        string text;
        try { text = UnicodeFileText.Decode(bytes); }
        catch (DecoderFallbackException error)
        {
            throw new InvalidDataException("Invalid settings text encoding.", error);
        }
        using var json = JsonDocument.Parse(text);
        if (json.RootElement.ValueKind != JsonValueKind.Object) return null;
        var fields = new HashSet<string>(StringComparer.Ordinal);
        foreach (var field in json.RootElement.EnumerateObject())
            if (!fields.Add(field.Name)) throw new InvalidDataException("Duplicate settings property.");
        return json.RootElement.Deserialize<PersistedSettings>();
    }

    //CSJ,method=NormalizeFolders,フォルダー一覧を正規化する
    private static List<string> NormalizeFolders(IEnumerable<string> folders)
    {
        return folders
            .Where(folder => !string.IsNullOrWhiteSpace(folder))
            .Select(folder => NormalizePath(folder.Trim()))
            .Distinct(StringComparer.OrdinalIgnoreCase)
            .ToList();
    }

    //CSJ,method=NormalizePath,パスを正規化する
    private static string NormalizePath(string path)
    {
        try
        {
            return Path.GetFullPath(path);
        }
        catch
        {
            return path;
        }
    }

    //CSJ,method=GetSettingsFilePath,設定ファイルパスを取得する
    private static string GetSettingsFilePath()
    {
        //CSJ,variable=assemblyDirectory,アセンブリディレクトリ
        var assemblyDirectory = Path.GetDirectoryName(typeof(YMMProjectManagerSettings).Assembly.Location) ?? AppContext.BaseDirectory;
        return Path.Combine(assemblyDirectory, SettingsDirectoryName, SettingsFileName);
    }

    //CSJ,class=PersistedSettings,永続化済み設定
    private sealed class PersistedSettings
    {
        //CSJ,property=SearchFolders,検索フォルダー一覧
        public List<string>? SearchFolders { get; set; }
        [JsonExtensionData]
        public Dictionary<string, JsonElement>? ExtensionData { get; set; }
    }
}
