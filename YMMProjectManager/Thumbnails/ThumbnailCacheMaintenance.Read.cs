using System.Globalization;
using System.IO;
using System.Security.Cryptography;
using Microsoft.Win32.SafeHandles;

namespace YMMProjectManager.Infrastructure.Output;

internal static partial class ThumbnailCacheMaintenance
{
    internal static bool HasReceipt(string path)
    {
        try
        {
            _ = File.GetAttributes(Path.Combine(path, ReceiptName));
            return true;
        }
        catch (FileNotFoundException)
        {
            return false;
        }
    }

    internal static void VerifyListFrame(string path, SafeFileHandle frame, long maxFrameBytes)
    {
        var folder = Path.GetDirectoryName(path)!;
        if (!HasReceipt(folder)) return; // Existing legacy caches have no receipt.
        var name = Path.GetFileName(path);
        if (!int.TryParse(Path.GetFileNameWithoutExtension(name), NumberStyles.None, CultureInfo.InvariantCulture, out var slot) ||
            slot >= ThumbnailCachePublication.SlotCount || name != slot.ToString("D3", CultureInfo.InvariantCulture) + ".png")
            throw new IOException("Invalid cache frame name.");

        using var directory = OwnedFilePublication.OpenOrdinaryPath(folder, expectDirectory: true, allowRename: false,
            FileShare.ReadWrite, enforceDirectoryShare: true);
        using var pins = new CaptureFiles();
        var receipt = PinReceipt(folder, ProjectFileEvidence.ReadPhysicalIdentity(directory), pins, allowDelete: false);
        using var hash = IncrementalHash.CreateHash(HashAlgorithmName.SHA256);
        VerifyFrame(frame, name, receipt.Frames[slot], maxFrameBytes, new byte[64 * 1024], hash, default);
    }

    internal static void ReadVerifiedFrames(string path, long maxFrameBytes, Action<int, SafeFileHandle> read, CancellationToken token)
    {
        using var fence = OwnedFilePublication.DirectoryFence.Open(path, enforceShare: true);
        using var directory = OwnedFilePublication.OpenOrdinaryPath(path, expectDirectory: true, allowRename: false,
            FileShare.ReadWrite, enforceDirectoryShare: true);
        using var files = PinExactCapture(path, ProjectFileEvidence.ReadPhysicalIdentity(directory),
            allowDelete: false, verifyContents: true, token: token, maxFrameBytes: maxFrameBytes);
        for (var slot = 0; slot < ThumbnailCachePublication.SlotCount; slot++)
        {
            token.ThrowIfCancellationRequested();
            // PinExactCapture opens the completion marker and receipt before the numbered frames.
            read(slot, files.Handles[slot + 2]);
        }
    }
}
