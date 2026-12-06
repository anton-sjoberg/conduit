using System.Text.Json;
using System.Text.Json.Serialization.Metadata;

namespace Conduit.Core.Utilities;

public static class AtomicFileWriter
{
    public static async Task WriteJsonAtomicAsync<T>(
        string filePath,
        T value,
        JsonTypeInfo<T> typeInfo,
        CancellationToken ct = default)
    {
        var directory = Path.GetDirectoryName(filePath);
        if (!string.IsNullOrEmpty(directory))
        {
            Directory.CreateDirectory(directory);
        }

        var tempPath = $"{filePath}.{Environment.ProcessId}.{Guid.NewGuid():N}.tmp";
        try
        {
            await using (var fs = new FileStream(
                tempPath,
                FileMode.Create,
                FileAccess.Write,
                FileShare.None,
                bufferSize: 4096,
                useAsync: true))
            {
                await JsonSerializer.SerializeAsync(fs, value, typeInfo, ct).ConfigureAwait(false);
                await fs.FlushAsync(ct).ConfigureAwait(false);
            }

            MoveWithRetry(tempPath, filePath);
        }
        catch
        {
            TryDelete(tempPath);
            throw;
        }
    }

    public static async Task<T?> ReadJsonAsync<T>(
        string filePath,
        JsonTypeInfo<T> typeInfo,
        CancellationToken ct = default)
    {
        if (!File.Exists(filePath))
        {
            return default;
        }

        await using var fs = new FileStream(
            filePath,
            FileMode.Open,
            FileAccess.Read,
            FileShare.ReadWrite,
            bufferSize: 4096,
            useAsync: true);

        return await JsonSerializer.DeserializeAsync(fs, typeInfo, ct).ConfigureAwait(false);
    }

    public static void TryDelete(string? path)
    {
        if (string.IsNullOrEmpty(path))
        {
            return;
        }

        try
        {
            if (File.Exists(path))
            {
                File.Delete(path);
            }
        }
        catch
        {
            // Best-effort cleanup of temp/sidecar files.
        }
    }

    private static void MoveWithRetry(string sourcePath, string destinationPath)
    {
        const int maxAttempts = 5;
        for (var attempt = 1; attempt <= maxAttempts; attempt++)
        {
            try
            {
                File.Move(sourcePath, destinationPath, overwrite: true);
                return;
            }
            catch (IOException) when (attempt < maxAttempts)
            {
                Thread.Sleep(attempt * 15);
            }
            catch (UnauthorizedAccessException) when (attempt < maxAttempts)
            {
                Thread.Sleep(attempt * 15);
            }
        }
    }
}
