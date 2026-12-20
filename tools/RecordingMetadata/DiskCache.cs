using System.IO.Compression;
using System.Security.Cryptography;
using System.Text;

namespace Relisten.RecordingMetadata;

/// One command owns the read-only packs it opened at startup. New responses
/// stay in separate files, so a repaired entry supersedes its packed copy.
internal sealed class DiskCache : IDisposable
{
    private readonly List<ZipArchive> packs = [];
    public string Root { get; }

    public DiskCache(string root)
    {
        Root = Path.GetFullPath(root);
        var directory = Path.Combine(Root, "packs");
        if (!Directory.Exists(directory))
        {
            return;
        }

        try
        {
            foreach (
                var path in Directory
                    .EnumerateFiles(directory, "*.zip")
                    .OrderDescending(StringComparer.Ordinal)
            )
            {
                packs.Add(ZipFile.OpenRead(path));
            }
        }
        catch
        {
            Dispose();
            throw;
        }
    }

    public void Dispose()
    {
        foreach (var pack in packs)
        {
            pack.Dispose();
        }
    }

    public static string Key(string input) =>
        Convert.ToHexStringLower(SHA256.HashData(Encoding.UTF8.GetBytes(input)));

    // Older snapshots used a flat directory of uncompressed responses.
    public string Entry(string folder, string key)
    {
        var original = Path.Combine(Root, folder, key);
        return File.Exists(original) ? original : Path.Combine(Root, folder, key[..2], key + ".gz");
    }

    public async Task<byte[]?> TryReadAsync(
        string folder,
        string key,
        int limit,
        CancellationToken cancellation
    )
    {
        var path = Entry(folder, key);
        if (File.Exists(path))
        {
            return await ReadFileAsync(path, limit, cancellation);
        }

        var name = folder + "/" + key;
        foreach (var pack in packs)
        {
            cancellation.ThrowIfCancellationRequested();
            // Entries share a seekable stream. Hold the lock through the last
            // byte, then let the caller parse the response outside the lock.
            lock (pack)
            {
                if (pack.GetEntry(name) is { } entry)
                {
                    return ReadEntry(entry, limit);
                }
            }
        }

        return null;
    }

    private static byte[] ReadEntry(ZipArchiveEntry entry, int limit)
    {
        if (entry.Length > limit)
        {
            throw new InvalidDataException("Oversize packed resource.");
        }

        using var stream = entry.Open();
        var data = new byte[entry.Length];
        try
        {
            stream.ReadExactly(data);
        }
        catch (EndOfStreamException ex)
        {
            throw new InvalidDataException("Truncated packed resource.", ex);
        }

        if (stream.ReadByte() != -1 || System.IO.Hashing.Crc32.HashToUInt32(data) != entry.Crc32)
        {
            throw new InvalidDataException("Invalid packed resource.");
        }

        return data;
    }

    private static async Task<byte[]> ReadFileAsync(
        string path,
        int limit,
        CancellationToken cancellation
    )
    {
        await using var file = File.OpenRead(path);
        var compressed = path.EndsWith(".gz", StringComparison.Ordinal);
        if (!compressed && file.Length > limit)
        {
            throw new InvalidDataException("Oversize cached resource.");
        }

        // ISIZE is the uncompressed byte count in the gzip footer. Enforce the
        // original size limit before allocating, then check the entire stream.
        if (compressed && file.Length < 18)
        {
            throw new InvalidDataException("Truncated cached resource.");
        }

        var size = file.Length;
        if (compressed)
        {
            file.Seek(-4, SeekOrigin.End);
            var footer = new byte[4];
            file.ReadExactly(footer);
            size = System.Buffers.Binary.BinaryPrimitives.ReadUInt32LittleEndian(footer);
            file.Position = 0;
        }

        if (size > limit)
        {
            throw new InvalidDataException("Oversize cached resource.");
        }

        using var zip = compressed ? new GZipStream(file, CompressionMode.Decompress) : null;
        Stream reader = (Stream?)zip ?? file;
        var bytes = new byte[size];
        try
        {
            await reader.ReadExactlyAsync(bytes, cancellation);
            if (compressed && reader.ReadByte() != -1)
            {
                throw new InvalidDataException("Invalid cached resource length.");
            }

            return bytes;
        }
        catch (EndOfStreamException ex)
        {
            throw new InvalidDataException("Truncated cached resource.", ex);
        }
    }

    public static async Task SaveAsync(string path, byte[] data, CancellationToken cancellation)
    {
        Directory.CreateDirectory(Path.GetDirectoryName(path)!);
        var temp = path + "." + Guid.NewGuid().ToString("N");
        try
        {
            if (path.EndsWith(".gz", StringComparison.Ordinal))
            {
                await using var file = File.Create(temp);
                await using var zip = new GZipStream(file, CompressionLevel.Optimal);
                await zip.WriteAsync(data, cancellation);
            }
            else
            {
                await File.WriteAllBytesAsync(temp, data, cancellation);
            }
            System.IO.File.Move(temp, path, true);
        }
        finally
        {
            System.IO.File.Delete(temp);
        }
    }
}
