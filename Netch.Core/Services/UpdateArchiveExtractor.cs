using System.Diagnostics;
using System.IO.Compression;
using SharpCompress.Archives;
using SharpCompress.Archives.SevenZip;
using SharpCompress.Common;

namespace Netch.Services;

public sealed record ArchiveExtractProgress(long ExtractedBytes, long TotalBytes, int ProcessedEntries, int TotalEntries,
    string? CurrentEntry)
{
    public double Percent => TotalBytes > 0 ? 100.0 * ExtractedBytes / TotalBytes
        : TotalEntries > 0 ? 100.0 * ProcessedEntries / TotalEntries : 100;
}

public static class UpdateArchiveExtractor
{
    private sealed record Entry(string Name, long Length, string Destination, Func<Stream> Open);

    private static readonly byte[] SevenZipMagic = [0x37, 0x7A, 0xBC, 0xAF, 0x27, 0x1C];

    // The 2.1.2 release used a 256 MiB LZMA2 dictionary.
    static UpdateArchiveExtractor() => DictionarySizeLimits.Lzma2 = Math.Max(DictionarySizeLimits.Lzma2, 256L * 1024 * 1024);

    public static bool IsSupportedArchiveName(string? fileName) =>
        !string.IsNullOrWhiteSpace(fileName) &&
        (fileName.EndsWith(".7z", StringComparison.OrdinalIgnoreCase) ||
         fileName.EndsWith(".zip", StringComparison.OrdinalIgnoreCase));

    public static bool IsSevenZipSignature(ReadOnlySpan<byte> header) =>
        header.Length >= SevenZipMagic.Length && header[..SevenZipMagic.Length].SequenceEqual(SevenZipMagic);

    public static bool IsZipSignature(ReadOnlySpan<byte> header) =>
        header.Length >= 2 && header[0] == 0x50 && header[1] == 0x4B;

    public static void ExtractToDirectory(string archivePath, string destinationDirectory) =>
        ExtractToDirectory(archivePath, destinationDirectory, null);

    public static void ExtractToDirectory(string archivePath, string destinationDirectory,
        IProgress<ArchiveExtractProgress>? progress, CancellationToken cancellationToken = default,
        Action<long>? checkSpace = null)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(archivePath);
        ArgumentException.ThrowIfNullOrWhiteSpace(destinationDirectory);

        cancellationToken.ThrowIfCancellationRequested();
        Span<byte> header = stackalloc byte[6];
        int read;
        using (var stream = File.OpenRead(archivePath))
            read = stream.ReadAtLeast(header, header.Length, throwOnEndOfStream: false);

        var signature = header[..read];
        var root = Path.TrimEndingDirectorySeparator(Path.GetFullPath(destinationDirectory));
        Directory.CreateDirectory(root);

        if (IsSevenZipSignature(signature))
        {
            using var archive = SevenZipArchive.OpenArchive(archivePath);
            var files = archive.Entries.Where(entry => !entry.IsDirectory).ToArray();
            var total = files.Sum(entry => entry.Size);
            checkSpace?.Invoke(total);
            using var reader = archive.ExtractAllEntries();
            CopyEntries(ReadEntries(), total, files.Length, progress, cancellationToken);
            return;

            IEnumerable<Entry> ReadEntries()
            {
                while (reader.MoveToNextEntry())
                {
                    cancellationToken.ThrowIfCancellationRequested();
                    var entry = reader.Entry;
                    var name = entry.Key ?? throw new InvalidDataException("The archive contains an unnamed entry.");
                    var path = EntryPath(root, name);
                    if (entry.IsDirectory)
                        Directory.CreateDirectory(path);
                    else
                        yield return new Entry(name, entry.Size, path, reader.OpenEntryStream);
                }
            }
        }

        if (IsZipSignature(signature))
        {
            using var archive = ZipFile.OpenRead(archivePath);
            var files = new List<(ZipArchiveEntry Entry, string Destination)>();
            foreach (var entry in archive.Entries)
            {
                var path = EntryPath(root, entry.FullName);
                if (entry.Name.Length == 0)
                    Directory.CreateDirectory(path);
                else
                    files.Add((entry, path));
            }
            checkSpace?.Invoke(files.Sum(file => file.Entry.Length));
            ExtractZipEntries(files, progress, cancellationToken);
            return;
        }

        throw new InvalidDataException($"Unsupported update archive format: {Path.GetFileName(archivePath)}");
    }

    public static void ExtractZipEntries(IEnumerable<(ZipArchiveEntry Entry, string Destination)> entries,
        IProgress<ArchiveExtractProgress>? progress, CancellationToken cancellationToken)
    {
        var files = entries.Select(file => new Entry(file.Entry.FullName, file.Entry.Length, file.Destination,
            file.Entry.Open)).ToArray();
        CopyEntries(files, files.Sum(file => file.Length), files.Length, progress, cancellationToken);
    }

    private static string EntryPath(string root, string name)
    {
        if (name.Contains(':') || Path.IsPathRooted(name))
            throw new InvalidDataException($"Archive entry is outside the update directory: {name}");

        var path = Path.GetFullPath(name, root);
        if (path.Equals(root, StringComparison.OrdinalIgnoreCase))
            return root;

        var prefix = Path.EndsInDirectorySeparator(root) ? root : root + Path.DirectorySeparatorChar;
        if (!path.StartsWith(prefix, StringComparison.OrdinalIgnoreCase))
            throw new InvalidDataException($"Archive entry is outside the update directory: {name}");
        return path;
    }

    private static void CopyEntries(IEnumerable<Entry> files, long total, int totalEntries,
        IProgress<ArchiveExtractProgress>? progress, CancellationToken token)
    {
        var completed = 0L;
        var processed = 0;
        var buffer = new byte[81920];
        var sample = Stopwatch.StartNew();
        foreach (var file in files)
        {
            progress?.Report(new ArchiveExtractProgress(completed, total, processed, totalEntries, file.Name));
            token.ThrowIfCancellationRequested();
            Directory.CreateDirectory(Path.GetDirectoryName(file.Destination) ?? throw new InvalidDataException(file.Name));
            using var source = file.Open();
            using var target = File.Create(file.Destination);
            while (true)
            {
                token.ThrowIfCancellationRequested();
                var count = source.Read(buffer);
                if (count == 0)
                    break;
                target.Write(buffer, 0, count);
                completed += count;
                if (sample.ElapsedMilliseconds >= 200)
                {
                    progress?.Report(new ArchiveExtractProgress(completed, total, processed, totalEntries, file.Name));
                    sample.Restart();
                }
            }
            if (target.Length != file.Length)
                throw new InvalidDataException($"Archive entry has an unexpected size: {file.Name}");
            processed++;
        }
        token.ThrowIfCancellationRequested();
        progress?.Report(new ArchiveExtractProgress(completed, total, processed, totalEntries, null));
    }
}
