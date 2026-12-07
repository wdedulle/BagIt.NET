using System.Security.Cryptography;
using System.Text;
using System.Text.RegularExpressions;
using Microsoft.Extensions.Logging;
using IOPath = System.IO.Path;

namespace BagIt;

/// <summary>Filesystem, encoding, hashing, and tag-file helpers shared by <see cref="Bag"/>.</summary>
internal static class BagFiles
{
    internal const string ByteOrderMark = "\ufeff";

    private static readonly Dictionary<string, HashAlgorithmName> HashNames = new(StringComparer.Ordinal)
    {
        ["md5"] = HashAlgorithmName.MD5,
        ["sha1"] = HashAlgorithmName.SHA1,
        ["sha256"] = HashAlgorithmName.SHA256,
        ["sha384"] = HashAlgorithmName.SHA384,
        ["sha512"] = HashAlgorithmName.SHA512,
        ["sha3_256"] = HashAlgorithmName.SHA3_256,
        ["sha3_384"] = HashAlgorithmName.SHA3_384,
        ["sha3_512"] = HashAlgorithmName.SHA3_512,
    };

    private static readonly Regex TagManifestNameRegex = new(@"^tagmanifest-.+\.txt$", RegexOptions.CultureInvariant);

    private static readonly StringComparison PathComparison =
        OperatingSystem.IsWindows() ? StringComparison.OrdinalIgnoreCase : StringComparison.Ordinal;

    private sealed record FileChecksum(string Path, long Size, Dictionary<string, string> Digests);

    // ----- Encodings and text -----

    internal static Encoding GetEncoding(string name) =>
        Encoding.GetEncoding(name, EncoderFallback.ExceptionFallback, DecoderFallback.ExceptionFallback);

    internal static bool TryGetEncoding(string name, out Encoding encoding)
    {
        try
        {
            encoding = GetEncoding(name);
            return true;
        }
        catch (ArgumentException)
        {
            encoding = Encoding.UTF8;
            return false;
        }
    }

    internal static bool IsUtf8(string name) =>
        TryGetEncoding(name, out var encoding) && encoding.CodePage == Encoding.UTF8.CodePage;

    internal static string ReadText(string path, string encodingName)
    {
        try
        {
            return GetEncoding(encodingName).GetString(File.ReadAllBytes(path));
        }
        catch (DecoderFallbackException ex)
        {
            throw new BagException($"Could not decode {path} as {encodingName}: {ex.Message}", ex);
        }
    }

    internal static void WriteText(string path, string content, string encodingName) =>
        File.WriteAllBytes(path, GetEncoding(encodingName).GetBytes(content));

    /// <summary>Splits text into lines, keeping line terminators and treating CRLF and CR as LF.</summary>
    internal static IEnumerable<string> SplitLines(string text)
    {
        var normalized = text.Replace("\r\n", "\n").Replace('\r', '\n');
        var start = 0;
        for (var i = 0; i < normalized.Length; i++)
        {
            if (normalized[i] == '\n')
            {
                yield return normalized[start..(i + 1)];
                start = i + 1;
            }
        }
        if (start < normalized.Length)
        {
            yield return normalized[start..];
        }
    }

    // ----- Tag files (RFC 2822 style "Name: value" with folded continuation lines) -----

    internal static Dictionary<string, List<string>> LoadTagFile(string path, string encodingName)
    {
        var text = ReadText(path, encodingName);
        if (text.StartsWith(ByteOrderMark, StringComparison.Ordinal))
        {
            text = text[1..];
        }

        var tags = new Dictionary<string, List<string>>(StringComparer.Ordinal);
        foreach (var (name, value) in ParseTags(text, IOPath.GetFileName(path)))
        {
            if (tags.TryGetValue(name, out var values))
            {
                values.Add(value);
            }
            else
            {
                tags[name] = [value];
            }
        }
        return tags;
    }

    internal static IEnumerable<(string Name, string Value)> ParseTags(string text, string fileName)
    {
        string? tagName = null;
        string? tagValue = null;

        foreach (var line in SplitLines(text))
        {
            if (line.Length == 0 || string.IsNullOrWhiteSpace(line))
            {
                continue;
            }

            if (char.IsWhiteSpace(line[0]) && tagValue is not null)
            {
                // Folded continuation line
                tagValue += line;
                continue;
            }

            if (!string.IsNullOrEmpty(tagName))
            {
                yield return (tagName, tagValue!.Trim());
            }

            if (!line.Contains(':'))
            {
                throw new BagValidationException($"{fileName} contains invalid tag: {line.Trim()}");
            }

            var parts = line.Trim().Split(':', 2);
            tagName = parts[0].Trim();
            tagValue = parts[1];
        }

        if (!string.IsNullOrEmpty(tagName))
        {
            yield return (tagName, tagValue!.Trim());
        }
    }

    internal static void WriteTagFile(string path, IReadOnlyDictionary<string, List<string>> info, string encodingName)
    {
        var sb = new StringBuilder();
        foreach (var header in info.Keys.OrderBy(k => k, StringComparer.Ordinal))
        {
            foreach (var value in info[header])
            {
                // Strip line breaks so they cannot corrupt the tag file.
                sb.Append(header).Append(": ").Append(value.Replace("\r", "").Replace("\n", "")).Append('\n');
            }
        }
        WriteText(path, sb.ToString(), encodingName);
    }

    // ----- Manifest filename encoding -----

    internal static string EncodeFilename(string s) => s.Replace("\r", "%0D").Replace("\n", "%0A");

    internal static string DecodeFilename(string s) =>
        s.Replace("%0D", "\r", StringComparison.OrdinalIgnoreCase)
         .Replace("%0A", "\n", StringComparison.OrdinalIgnoreCase);

    /// <summary>Equivalent of <c>os.path.normpath</c> for <c>/</c>-separated bag paths.</summary>
    internal static string NormalizeRelativePath(string path)
    {
        var parts = new List<string>();
        foreach (var part in path.Split('/'))
        {
            if (part.Length == 0 || part == ".")
            {
                continue;
            }
            if (part == ".." && parts.Count > 0 && parts[^1] != "..")
            {
                parts.RemoveAt(parts.Count - 1);
            }
            else
            {
                parts.Add(part);
            }
        }

        var prefix = path.StartsWith('/') ? "/" : string.Empty;
        var result = prefix + string.Join('/', parts);
        return result.Length == 0 ? "." : result;
    }

    internal static string ToFullPath(string root, string relativePath) =>
        IOPath.Combine(root, relativePath.Replace('/', IOPath.DirectorySeparatorChar));

    // ----- Path safety -----

    /// <summary>Returns true when a path is absolute, home-relative, or resolves outside the bag.</summary>
    internal static bool IsDangerous(string bagPath, string path)
    {
        if (IOPath.IsPathRooted(path) || path == "~" || path.StartsWith("~/", StringComparison.Ordinal) ||
            path.StartsWith("~\\", StringComparison.Ordinal))
        {
            return true;
        }

        var bagRoot = IOPath.GetFullPath(bagPath).TrimEnd(IOPath.DirectorySeparatorChar, IOPath.AltDirectorySeparatorChar);
        var target = IOPath.GetFullPath(IOPath.Combine(bagPath, path))
            .TrimEnd(IOPath.DirectorySeparatorChar, IOPath.AltDirectorySeparatorChar);

        if (string.Equals(target, bagRoot, PathComparison))
        {
            return false;
        }
        return !target.StartsWith(bagRoot + IOPath.DirectorySeparatorChar, PathComparison);
    }

    internal static bool IsWellFormedUrl(string url) =>
        Uri.TryCreate(url, UriKind.Absolute, out var uri) &&
        (uri.Scheme == Uri.UriSchemeFile || !string.IsNullOrEmpty(uri.Host));

    // ----- Directory walking -----

    /// <summary>Lists files under <paramref name="relativeDir"/> depth-first in sorted order, using <c>/</c> separators.</summary>
    internal static List<string> WalkFiles(string root, string relativeDir)
    {
        var result = new List<string>();
        var start = IOPath.Combine(root, relativeDir);
        if (Directory.Exists(start))
        {
            WalkDirectory(start, relativeDir, result);
        }
        return result;
    }

    private static void WalkDirectory(string fullDir, string relativeDir, List<string> result)
    {
        var fileNames = Directory.EnumerateFiles(fullDir).Select(p => IOPath.GetFileName(p))
            .OrderBy(n => n, StringComparer.Ordinal).ToList();
        var dirNames = Directory.EnumerateDirectories(fullDir).Select(p => IOPath.GetFileName(p))
            .OrderBy(n => n, StringComparer.Ordinal).ToList();

        foreach (var name in fileNames)
        {
            result.Add($"{relativeDir}/{name}");
        }
        foreach (var name in dirNames)
        {
            var child = IOPath.Combine(fullDir, name);
            // Like os.walk, do not follow directory links.
            if (!IsReparsePoint(child))
            {
                WalkDirectory(child, $"{relativeDir}/{name}", result);
            }
        }
    }

    private static bool IsReparsePoint(string path) =>
        (File.GetAttributes(path) & FileAttributes.ReparsePoint) != 0;

    internal static List<(string Path, bool IsDirectory)> EnumerateTree(string root)
    {
        var result = new List<(string Path, bool IsDirectory)>();
        CollectTree(root, result);
        return result;
    }

    private static void CollectTree(string dir, List<(string Path, bool IsDirectory)> result)
    {
        List<string> entries;
        try
        {
            entries = Directory.EnumerateFileSystemEntries(dir).ToList();
        }
        catch (UnauthorizedAccessException)
        {
            return;
        }

        foreach (var entry in entries)
        {
            var isDirectory = Directory.Exists(entry);
            result.Add((entry, isDirectory));
            if (isDirectory && !IsReparsePoint(entry))
            {
                CollectTree(entry, result);
            }
        }
    }

    // ----- Permissions -----

    internal static bool CanRead(string path)
    {
        try
        {
            if (Directory.Exists(path))
            {
                using var enumerator = Directory.EnumerateFileSystemEntries(path).GetEnumerator();
                enumerator.MoveNext();
                return true;
            }

            using (new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete))
            {
            }
            return true;
        }
        catch (Exception ex) when (ex is UnauthorizedAccessException or IOException)
        {
            return false;
        }
    }

    internal static bool CanWrite(string path)
    {
        if (OperatingSystem.IsWindows())
        {
            return (File.GetAttributes(path) & FileAttributes.ReadOnly) == 0;
        }
        return (File.GetUnixFileMode(path) & UnixFileMode.UserWrite) != 0;
    }

    internal static List<string> FindUnbaggable(string dir)
    {
        var unbaggable = new List<string>();
        if (!CanRead(dir))
        {
            unbaggable.Add(dir);
            return unbaggable;
        }
        if (!CanWrite(dir))
        {
            unbaggable.Add(dir);
        }
        foreach (var (path, isDirectory) in EnumerateTree(dir))
        {
            if (isDirectory && !CanWrite(path))
            {
                unbaggable.Add(path);
            }
        }
        return unbaggable;
    }

    internal static (List<string> Directories, List<string> Files) FindUnreadable(string dir)
    {
        var directories = new List<string>();
        var files = new List<string>();
        if (!CanRead(dir))
        {
            directories.Add(dir);
            return (directories, files);
        }
        foreach (var (path, isDirectory) in EnumerateTree(dir))
        {
            if (!CanRead(path))
            {
                (isDirectory ? directories : files).Add(path);
            }
        }
        return (directories, files);
    }

    // ----- Hashing -----

    internal static IncrementalHash? TryCreateHasher(string algorithm)
    {
        if (!HashNames.TryGetValue(algorithm, out var name))
        {
            return null;
        }
        try
        {
            return IncrementalHash.CreateHash(name);
        }
        catch (Exception ex) when (ex is PlatformNotSupportedException or CryptographicException)
        {
            return null;
        }
    }

    /// <summary>Returns the requested algorithms this platform supports, warning about and skipping the rest.</summary>
    internal static IReadOnlyList<string> SupportedAlgorithms(IEnumerable<string> algorithms, ILogger logger)
    {
        var supported = new List<string>();
        foreach (var algorithm in algorithms)
        {
            using var hasher = TryCreateHasher(algorithm);
            if (hasher is null)
            {
                logger.LogWarning("Disabling requested hash algorithm {Algorithm}: it is not supported on this platform", algorithm);
            }
            else
            {
                supported.Add(algorithm);
            }
        }

        if (supported.Count == 0)
        {
            throw new BagException("Unable to continue: none of the requested hash algorithms are supported on this platform");
        }
        return supported;
    }

    /// <summary>Reads a file once and returns lowercase hex digests for each supported algorithm.</summary>
    internal static Dictionary<string, string> HashFile(string fullPath, IEnumerable<string> algorithms, out long totalBytes)
    {
        var hashers = new List<(string Name, IncrementalHash Hasher)>();
        foreach (var algorithm in algorithms)
        {
            var hasher = TryCreateHasher(algorithm);
            if (hasher is not null)
            {
                hashers.Add((algorithm, hasher));
            }
        }

        try
        {
            totalBytes = 0;
            using var stream = File.OpenRead(fullPath);
            var buffer = new byte[BagConstants.HashBlockSize];
            int read;
            while ((read = stream.Read(buffer, 0, buffer.Length)) > 0)
            {
                totalBytes += read;
                foreach (var (_, hasher) in hashers)
                {
                    hasher.AppendData(buffer, 0, read);
                }
            }

            return hashers.ToDictionary(
                h => h.Name,
                h => Convert.ToHexString(h.Hasher.GetHashAndReset()).ToLowerInvariant(),
                StringComparer.Ordinal);
        }
        finally
        {
            foreach (var (_, hasher) in hashers)
            {
                hasher.Dispose();
            }
        }
    }

    // ----- Manifest and tag manifest generation -----

    /// <summary>
    /// Walks <c>data/</c>, computes checksums, writes <c>manifest-*.txt</c> files, and returns the payload totals.
    /// </summary>
    internal static (long TotalBytes, int TotalFiles) MakeManifests(
        string bagDir, int processes, IEnumerable<string> algorithms, string encodingName, ILogger logger)
    {
        logger.LogInformation(
            "Using {ProcessCount} processes to generate manifests: {Algorithms}",
            processes, string.Join(", ", algorithms));

        var algs = SupportedAlgorithms(algorithms, logger);
        var files = WalkFiles(bagDir, BagConstants.DataDirectoryName);
        var checksums = new FileChecksum[files.Count];

        Parallel.For(0, files.Count, new ParallelOptions { MaxDegreeOfParallelism = ToDegree(processes) }, i =>
        {
            logger.LogInformation("Generating manifest lines for file {FileName}", files[i]);
            var digests = HashFile(ToFullPath(bagDir, files[i]), algs, out var size);
            checksums[i] = new FileChecksum(files[i], size, digests);
        });

        var manifestData = new Dictionary<string, List<(string Digest, string Path, long Size)>>(StringComparer.Ordinal);
        foreach (var checksum in checksums)
        {
            foreach (var (algorithm, digest) in checksum.Digests)
            {
                if (!manifestData.TryGetValue(algorithm, out var list))
                {
                    list = new();
                    manifestData[algorithm] = list;
                }
                list.Add((digest, checksum.Path, checksum.Size));
            }
        }

        // An empty payload produces no manifests; bagit-python behaves the same way.
        if (manifestData.Count == 0)
        {
            return (0, 0);
        }

        var fileCounts = new List<int>();
        var byteTotals = new List<long>();
        foreach (var (algorithm, entries) in manifestData)
        {
            var sb = new StringBuilder();
            foreach (var (digest, path, _) in entries)
            {
                sb.Append(digest).Append("  ").Append(EncodeFilename(path)).Append('\n');
            }
            WriteText(IOPath.Combine(bagDir, $"manifest-{algorithm}.txt"), sb.ToString(), encodingName);
            fileCounts.Add(entries.Count);
            byteTotals.Add(entries.Sum(e => e.Size));
        }

        if (fileCounts.Distinct().Count() != 1)
        {
            throw new BagException("Expected the same number of files for each checksum");
        }
        if (byteTotals.Distinct().Count() != 1)
        {
            throw new BagException("Expected the same number of bytes for each checksums");
        }
        return (byteTotals[0], fileCounts[0]);
    }

    internal static void WriteTagManifest(string algorithm, string bagDir, string encodingName, ILogger logger)
    {
        var tagManifestPath = IOPath.Combine(bagDir, $"tagmanifest-{algorithm}.txt");
        logger.LogInformation("Creating {TagManifest}", tagManifestPath);

        var sb = new StringBuilder();
        foreach (var file in FindTagFiles(bagDir))
        {
            if (TagManifestNameRegex.IsMatch(file))
            {
                continue;
            }

            var digests = HashFile(ToFullPath(bagDir, file), [algorithm], out _);
            if (!digests.TryGetValue(algorithm, out var digest))
            {
                throw new BagException($"Unsupported checksum algorithm: {algorithm}");
            }
            sb.Append(digest).Append(' ').Append(file).Append('\n');
        }

        WriteText(tagManifestPath, sb.ToString(), encodingName);
    }

    /// <summary>Lists bag-root tag files and every file in non-payload directories, excluding tagmanifest files.</summary>
    internal static List<string> FindTagFiles(string bagDir)
    {
        var result = new List<string>();
        var names = Directory.EnumerateFileSystemEntries(bagDir)
            .Select(p => IOPath.GetFileName(p))
            .Where(n => n != BagConstants.DataDirectoryName)
            .OrderBy(n => n, StringComparer.Ordinal);

        foreach (var name in names)
        {
            var full = IOPath.Combine(bagDir, name);
            if (File.Exists(full))
            {
                if (!name.StartsWith("tagmanifest-", StringComparison.Ordinal))
                {
                    result.Add(name);
                }
            }
            else if (Directory.Exists(full))
            {
                foreach (var file in WalkFiles(bagDir, name))
                {
                    if (!IOPath.GetFileName(file).StartsWith("tagmanifest-", StringComparison.Ordinal))
                    {
                        result.Add(file);
                    }
                }
            }
        }
        return result;
    }

    /// <summary>Maps the bagit-python <c>processes</c> convention (values below 1 mean "default") to a parallelism degree.</summary>
    internal static int ToDegree(int processes) => processes <= 0 ? -1 : processes;
}
