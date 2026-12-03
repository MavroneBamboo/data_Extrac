using System.Security.Cryptography;
using System.Text;

namespace AcceptanceFormExtractor.Services;

internal static class RecognitionModelProvenance
{
    private static readonly object Gate = new();
    private static string? _cachedDirectory;
    private static string _cachedHash = "unavailable";

    public static string GetSha256(string? modelDirectory = null)
    {
        modelDirectory ??= Path.Combine(AppContext.BaseDirectory, "subject-ocr", "models", "en_PP-OCRv5_mobile_rec");
        var fullPath = Path.GetFullPath(modelDirectory);
        lock (Gate)
        {
            if (string.Equals(fullPath, _cachedDirectory, StringComparison.OrdinalIgnoreCase)) return _cachedHash;
            _cachedDirectory = fullPath;
            _cachedHash = HashDirectory(fullPath);
            return _cachedHash;
        }
    }

    private static string HashDirectory(string directory)
    {
        if (!Directory.Exists(directory)) return "unavailable";
        var files = Directory.GetFiles(directory, "*", SearchOption.AllDirectories)
            .OrderBy(path => Path.GetRelativePath(directory, path), StringComparer.OrdinalIgnoreCase).ToArray();
        if (files.Length == 0) return "unavailable";

        using var hash = IncrementalHash.CreateHash(HashAlgorithmName.SHA256);
        var buffer = new byte[1024 * 1024];
        foreach (var file in files)
        {
            var relative = Encoding.UTF8.GetBytes(Path.GetRelativePath(directory, file).Replace('\\', '/'));
            hash.AppendData(relative);
            hash.AppendData([0]);
            using var stream = new FileStream(file, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete);
            int read;
            while ((read = stream.Read(buffer, 0, buffer.Length)) > 0) hash.AppendData(buffer, 0, read);
            hash.AppendData([0]);
        }
        return Convert.ToHexString(hash.GetHashAndReset());
    }
}
