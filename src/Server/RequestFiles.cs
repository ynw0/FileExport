using System.Buffers;
using System.Security.Cryptography;

namespace FileExport.Server;

internal sealed class RequestFiles
{
    internal const long MaxSize = 50 * 1024 * 1024;
    private readonly string root;

    internal RequestFiles(string path)
    {
        if (!Path.IsPathFullyQualified(path)) throw new ArgumentException("文件库目录必须为绝对路径。");
        root = path;
        Directory.CreateDirectory(root);
    }

    internal string Original(Guid fileId) => Path.Combine(root, fileId.ToString("N") + ".original");
    internal string Preview(Guid fileId, Guid version) => Path.Combine(root, $"{fileId:N}.{version:N}.txt");
    internal string PreviewPages(Guid fileId, Guid version) => Path.Combine(root, $"{fileId:N}.{version:N}.pages");

    internal static bool ValidName(string name) =>
        name.Length is >= 1 and <= 180 && !name.Any(char.IsControl) &&
        name.IndexOfAny(['/', '\\', ':', '*', '?', '"', '<', '>', '|']) < 0 &&
        name == name.Trim() && !name.EndsWith('.') &&
        !System.Text.RegularExpressions.Regex.IsMatch(name.Split('.')[0],
            "^(CON|PRN|AUX|NUL|COM[0-9¹²³]|LPT[0-9¹²³])$", System.Text.RegularExpressions.RegexOptions.IgnoreCase);

    internal async Task<(long Length, string Digest)> SaveAsync(Guid id, Stream input, CancellationToken ct)
    {
        long length = 0;
        using var hash = IncrementalHash.CreateHash(HashAlgorithmName.SHA256);
        byte[] buffer = ArrayPool<byte>.Shared.Rent(64 * 1024);
        try
        {
            await using var output = new FileStream(Original(id), FileMode.CreateNew, FileAccess.Write,
                FileShare.None, buffer.Length, FileOptions.Asynchronous);
            int read;
            while ((read = await input.ReadAsync(buffer, ct)) != 0)
            {
                length += read;
                if (length > MaxSize) throw new InvalidDataException("单文件最大为 50 MiB。");
                hash.AppendData(buffer, 0, read);
                await output.WriteAsync(buffer.AsMemory(0, read), ct);
            }
            if (length == 0) throw new InvalidDataException("文件为空。");
            output.Flush(flushToDisk: true);
            return (length, Convert.ToHexString(hash.GetHashAndReset()));
        }
        catch
        {
            File.Delete(Original(id));
            throw;
        }
        finally { ArrayPool<byte>.Shared.Return(buffer, clearArray: true); }
    }
}
