using System.Globalization;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Abstractions;
using IOPath = System.IO.Path;

namespace BagIt;

/// <summary>A row of <c>fetch.txt</c>: the URL to fetch from, the expected size, and the bag-relative filename.</summary>
/// <param name="Url">The source URL.</param>
/// <param name="Size">The expected size as written in the file (may be <c>-</c>).</param>
/// <param name="Filename">The bag-relative path the file should be written to.</param>
public sealed record FetchEntry(string Url, string Size, string Filename);

/// <summary>A BagIt bag: a directory containing a <c>data/</c> payload, tag files, and checksum manifests.</summary>
public sealed class Bag
{
    private readonly ILogger _logger;
    private readonly List<string> _algorithms = [];
    private readonly Dictionary<string, string> _normalizedFilesystemNames = new(StringComparer.Ordinal);
    private readonly Dictionary<string, string> _normalizedManifestNames = new(StringComparer.Ordinal);
    private Dictionary<string, Dictionary<string, string>> _entries = new(StringComparer.Ordinal);
    private (int Major, int Minor) _versionInfo;
    private string _tagFileName = string.Empty;

    /// <summary>Opens the bag at <paramref name="path"/>.</summary>
    /// <exception cref="BagException">The bag cannot be read or its bagit.txt is invalid.</exception>
    public Bag(string path, ILogger? logger = null)
    {
        Path = IOPath.GetFullPath(path);
        _logger = logger ?? NullLogger.Instance;
        Open();
    }

    /// <summary>The absolute path of the bag directory.</summary>
    public string Path { get; }

    /// <summary>The <c>BagIt-Version</c> value from bagit.txt, such as <c>1.0</c>.</summary>
    public string VersionString { get; private set; } = string.Empty;

    /// <summary>The parsed <c>MAJOR.MINOR</c> version.</summary>
    public (int Major, int Minor) VersionInfo => _versionInfo;

    /// <summary>The <c>Tag-File-Character-Encoding</c> used for tag files and manifests.</summary>
    public string TagFileEncoding { get; private set; } = "utf-8";

    /// <summary>The name of the bag-info tag file for this bag version (<c>bag-info.txt</c> or <c>package-info.txt</c>).</summary>
    public string TagFileName => _tagFileName;

    /// <summary>All tags read from bagit.txt.</summary>
    public Dictionary<string, List<string>> Tags { get; private set; } = new(StringComparer.Ordinal);

    /// <summary>Metadata read from the bag-info tag file. Modify it and call <see cref="Save"/> to persist changes.</summary>
    public Dictionary<string, List<string>> Info { get; private set; } = new(StringComparer.Ordinal);

    /// <summary>The checksum algorithms found in the bag's manifests.</summary>
    public IReadOnlyList<string> Algorithms => _algorithms;

    /// <summary>Manifest entries: bag-relative path, then algorithm name, then the expected checksum.</summary>
    public IReadOnlyDictionary<string, IReadOnlyDictionary<string, string>> Entries =>
        _entries.ToDictionary(kv => kv.Key, kv => (IReadOnlyDictionary<string, string>)kv.Value, StringComparer.Ordinal);

    /// <summary>Returns the bag path.</summary>
    public override string ToString() => Path;

    /// <summary>
    /// Converts a directory into a bag in place: the contents move into <c>data/</c>, manifests and tag files are written,
    /// and the bag is opened.
    /// </summary>
    /// <param name="bagDir">The directory to convert.</param>
    /// <param name="bagInfo">Extra bag-info metadata. <c>Bagging-Date</c> and <c>Bag-Software-Agent</c> are added if absent.</param>
    /// <param name="processes">Number of parallel workers used to calculate checksums; values below 1 use the default.</param>
    /// <param name="checksums">Algorithms to write manifests for. Defaults to <see cref="BagConstants.DefaultChecksums"/>.</param>
    /// <param name="encoding">Encoding used for manifests.</param>
    /// <param name="logger">Optional logger.</param>
    /// <exception cref="BagException">The directory is missing, cannot be read, or cannot be moved.</exception>
    public static Bag Create(
        string bagDir,
        IDictionary<string, string>? bagInfo = null,
        int processes = 1,
        IEnumerable<string>? checksums = null,
        string encoding = "utf-8",
        ILogger? logger = null)
    {
        logger ??= NullLogger.Instance;
        var dir = IOPath.GetFullPath(bagDir);
        var algorithms = (checksums ?? BagConstants.DefaultChecksums).ToList();

        logger.LogInformation("Creating bag for directory {BagDir}", dir);
        if (!Directory.Exists(dir))
        {
            logger.LogError("Bag directory {BagDir} does not exist", dir);
            throw new BagException($"Bag directory {dir} does not exist");
        }

        EnsureBaggable(dir, logger);

        logger.LogInformation("Creating data directory");
        var tempData = IOPath.Combine(dir, $"tmp-{Guid.NewGuid():N}");
        var tempName = IOPath.GetFileName(tempData);
        Directory.CreateDirectory(tempData);
        foreach (var entry in Directory.EnumerateFileSystemEntries(dir).ToList())
        {
            if (IOPath.GetFileName(entry) == tempName)
            {
                continue;
            }

            var destination = IOPath.Combine(tempData, IOPath.GetFileName(entry));
            logger.LogInformation("Moving {Source} to {Destination}", entry, destination);
            if (Directory.Exists(entry))
            {
                Directory.Move(entry, destination);
            }
            else
            {
                File.Move(entry, destination);
            }
        }

        var dataDir = IOPath.Combine(dir, BagConstants.DataDirectoryName);
        Directory.Move(tempData, dataDir);

        // Keep the payload directory's permissions aligned with the original directory, as bagit-python does.
        if (!OperatingSystem.IsWindows())
        {
            File.SetUnixFileMode(dataDir, File.GetUnixFileMode(dir));
        }

        var (totalBytes, totalFiles) = BagFiles.MakeManifests(dir, processes, algorithms, encoding, logger);

        logger.LogInformation("Creating bagit.txt");
        BagFiles.WriteText(
            IOPath.Combine(dir, "bagit.txt"),
            "BagIt-Version: 1.0\nTag-File-Character-Encoding: UTF-8\n",
            "utf-8");

        logger.LogInformation("Creating bag-info.txt");
        var info = new Dictionary<string, List<string>>(StringComparer.Ordinal);
        if (bagInfo is not null)
        {
            foreach (var (key, value) in bagInfo)
            {
                info[key] = [value];
            }
        }
        if (!info.ContainsKey("Bagging-Date"))
        {
            info["Bagging-Date"] = [DateTime.Now.ToString("yyyy-MM-dd", CultureInfo.InvariantCulture)];
        }
        if (!info.ContainsKey("Bag-Software-Agent"))
        {
            var version = typeof(Bag).Assembly.GetName().Version!.ToString(3);
            info["Bag-Software-Agent"] = [$"BagIt.NET v{version} <{BagConstants.ProjectUrl}>"];
        }
        info["Payload-Oxum"] = [$"{totalBytes}.{totalFiles}"];
        BagFiles.WriteTagFile(IOPath.Combine(dir, "bag-info.txt"), info, "utf-8");

        foreach (var algorithm in algorithms)
        {
            BagFiles.WriteTagManifest(algorithm, dir, "utf-8", logger);
        }

        return new Bag(dir, logger);
    }

    /// <summary>
    /// Persists changes to <see cref="Info"/> and regenerates tag manifests.
    /// </summary>
    /// <param name="processes">Number of parallel workers used when recalculating checksums.</param>
    /// <param name="manifests">When true, the payload manifests and Payload-Oxum are recalculated. Use this only after changing the payload.</param>
    /// <exception cref="BagException">The bag directory is missing or cannot be read or written.</exception>
    public void Save(int processes = 1, bool manifests = false)
    {
        if (!Directory.Exists(Path))
        {
            throw new BagException($"Cannot save bag to non-existent or inaccessible directory {Path}");
        }

        EnsureBaggable(Path, _logger);

        if (manifests)
        {
            var (totalBytes, totalFiles) = BagFiles.MakeManifests(Path, processes, _algorithms, TagFileEncoding, _logger);
            _logger.LogInformation("Updating Payload-Oxum in {TagFileName}", _tagFileName);
            Info["Payload-Oxum"] = [$"{totalBytes}.{totalFiles}"];
        }

        BagFiles.WriteTagFile(IOPath.Combine(Path, _tagFileName), Info, TagFileEncoding);

        foreach (var algorithm in _algorithms)
        {
            BagFiles.WriteTagManifest(algorithm, Path, TagFileEncoding, _logger);
        }

        LoadManifests();
    }

    /// <summary>Returns true when the bag's Payload-Oxum is present in its bag-info.</summary>
    public bool HasOxum() => Info.ContainsKey("Payload-Oxum");

    /// <summary>Lists the manifest files present in the bag root (<c>manifest-*.txt</c>).</summary>
    public IEnumerable<string> ManifestFiles() =>
        BagConstants.ChecksumAlgorithms
            .Select(a => IOPath.Combine(Path, $"manifest-{a}.txt"))
            .Where(f => File.Exists(f));

    /// <summary>Lists the tag manifest files present in the bag root (<c>tagmanifest-*.txt</c>).</summary>
    public IEnumerable<string> TagManifestFiles() =>
        BagConstants.ChecksumAlgorithms
            .Select(a => IOPath.Combine(Path, $"tagmanifest-{a}.txt"))
            .Where(f => File.Exists(f));

    /// <summary>Lists payload files on disk as bag-relative paths using <c>/</c> separators.</summary>
    public IEnumerable<string> PayloadFiles()
    {
        foreach (var relativePath in BagFiles.WalkFiles(Path, BagConstants.DataDirectoryName))
        {
            _normalizedFilesystemNames[BagUnicode.Normalize(relativePath)] = relativePath;
            yield return relativePath;
        }
    }

    /// <summary>
    /// Compares manifest entries with the payload on disk. Returns the paths only present in the manifests and the
    /// paths only present on disk.
    /// </summary>
    public (List<string> OnlyInManifest, List<string> OnlyOnFilesystem) CompareManifestsWithFs()
    {
        // Compare after Unicode normalization so normalization changes made by the filesystem are not reported as errors.
        var filesOnFs = PayloadFiles().Select(BagUnicode.Normalize).ToHashSet(StringComparer.Ordinal);
        var filesInManifest = PayloadEntryPaths().Select(BagUnicode.Normalize).ToHashSet(StringComparer.Ordinal);

        if (IsAtLeast(0, 97))
        {
            foreach (var missing in MissingOptionalTagFiles())
            {
                filesInManifest.Add(BagUnicode.Normalize(missing));
            }
        }

        var onlyOnFs = filesOnFs.Except(filesInManifest, StringComparer.Ordinal)
            .Select(n => _normalizedFilesystemNames[n])
            .OrderBy(p => p, StringComparer.Ordinal)
            .ToList();
        var onlyInManifest = filesInManifest.Except(filesOnFs, StringComparer.Ordinal)
            .Select(n => _normalizedManifestNames[n])
            .OrderBy(p => p, StringComparer.Ordinal)
            .ToList();
        return (onlyInManifest, onlyOnFs);
    }

    /// <summary>Returns the fetch.txt filenames that are not yet present in the payload.</summary>
    public List<string> CompareFetchWithFs()
    {
        var onFs = PayloadFiles().ToHashSet(StringComparer.Ordinal);
        return FilesToBeFetched()
            .Where(f => !onFs.Contains(f))
            .Distinct(StringComparer.Ordinal)
            .OrderBy(f => f, StringComparer.Ordinal)
            .ToList();
    }

    /// <summary>Parses fetch.txt, if present.</summary>
    /// <exception cref="BagException">A line is malformed or refers to a path outside the bag.</exception>
    public IReadOnlyList<FetchEntry> FetchEntries()
    {
        var fetchPath = IOPath.Combine(Path, "fetch.txt");
        var result = new List<FetchEntry>();
        if (!File.Exists(fetchPath))
        {
            return result;
        }

        foreach (var rawLine in BagFiles.SplitLines(BagFiles.ReadText(fetchPath, TagFileEncoding)))
        {
            var line = rawLine.Trim();
            if (line.Length == 0)
            {
                continue;
            }

            var fields = SplitFields(line, 3);
            if (fields.Count != 3)
            {
                throw new BagException($"Malformed line in fetch.txt: {line}");
            }

            var filename = fields[2];
            if (IsDangerous(filename))
            {
                throw new BagException($"Path \"{filename}\" in \"{fetchPath}\" is unsafe");
            }
            result.Add(new FetchEntry(fields[0], fields[1], filename));
        }
        return result;
    }

    /// <summary>Returns the bag-relative filenames listed in fetch.txt.</summary>
    public IEnumerable<string> FilesToBeFetched() => FetchEntries().Select(e => e.Filename);

    /// <summary>Checks that every fetch.txt URL is well formed.</summary>
    /// <exception cref="BagException">A URL is malformed.</exception>
    public void ValidateFetch()
    {
        foreach (var entry in FetchEntries())
        {
            if (!BagFiles.IsWellFormedUrl(entry.Url))
            {
                throw new BagException($"Malformed URL in fetch.txt: {entry.Url}");
            }
        }
    }

    /// <summary>
    /// Checks the structure and contents of the bag against the BagIt specification.
    /// </summary>
    /// <param name="processes">Number of parallel workers used to recalculate checksums.</param>
    /// <param name="fast">Check only the file count and total size from Payload-Oxum instead of recalculating checksums.</param>
    /// <param name="completenessOnly">Check that manifests and payload agree, without recalculating checksums.</param>
    /// <exception cref="BagException">The bag is invalid.</exception>
    public void Validate(int processes = 1, bool fast = false, bool completenessOnly = false)
    {
        ValidateStructure();
        ValidateBagItTxt();
        ValidateFetch();
        ValidateContents(processes, fast, completenessOnly);
    }

    /// <summary>Returns true when <see cref="Validate"/> succeeds, and false when it throws a <see cref="BagException"/>.</summary>
    public bool IsValid(int processes = 1, bool fast = false, bool completenessOnly = false)
    {
        try
        {
            Validate(processes, fast, completenessOnly);
            return true;
        }
        catch (BagException)
        {
            return false;
        }
    }

    private void Open()
    {
        var bagitPath = IOPath.Combine(Path, "bagit.txt");
        if (!File.Exists(bagitPath))
        {
            throw new BagException($"Expected bagit.txt does not exist: {bagitPath}");
        }

        Tags = BagFiles.LoadTagFile(bagitPath, "utf-8");
        var missingTags = new[] { "BagIt-Version", "Tag-File-Character-Encoding" }
            .Where(t => !Tags.ContainsKey(t))
            .ToList();
        if (missingTags.Count > 0)
        {
            throw new BagException($"Missing required tag in bagit.txt: {string.Join(", ", missingTags)}");
        }

        VersionString = Tags["BagIt-Version"][0];
        _versionInfo = ParseVersion(VersionString);

        if (IsAtLeast(0, 93) && !IsAtLeast(0, 96))
        {
            _tagFileName = "package-info.txt";
        }
        else if (IsAtLeast(0, 96) && _versionInfo.Major < 2)
        {
            _tagFileName = "bag-info.txt";
        }
        else
        {
            throw new BagException($"Unsupported bag version: {VersionString}");
        }

        TagFileEncoding = Tags["Tag-File-Character-Encoding"][0];
        if (!BagFiles.TryGetEncoding(TagFileEncoding, out _))
        {
            throw new BagValidationException($"Unsupported encoding: {TagFileEncoding}");
        }

        var infoPath = IOPath.Combine(Path, _tagFileName);
        if (File.Exists(infoPath))
        {
            Info = BagFiles.LoadTagFile(infoPath, TagFileEncoding);
        }

        LoadManifests();
    }

    private void LoadManifests()
    {
        _entries = new Dictionary<string, Dictionary<string, string>>(StringComparer.Ordinal);

        var manifests = ManifestFiles().ToList();
        if (IsAtLeast(0, 97))
        {
            // From v0.97, tag manifests also describe tag files that must be verified.
            manifests.AddRange(TagManifestFiles());
        }

        foreach (var manifestPath in manifests)
        {
            var fileName = IOPath.GetFileName(manifestPath);
            var search = fileName.Contains("tagmanifest-", StringComparison.Ordinal) ? "tagmanifest-" : "manifest-";
            var algorithm = fileName.Replace(search, string.Empty).Replace(".txt", string.Empty);
            if (!_algorithms.Contains(algorithm))
            {
                _algorithms.Add(algorithm);
            }

            var text = BagFiles.ReadText(manifestPath, TagFileEncoding);
            if (text.StartsWith(BagFiles.ByteOrderMark, StringComparison.Ordinal))
            {
                if (BagFiles.IsUtf8(TagFileEncoding))
                {
                    _logger.LogWarning(
                        "{ManifestFile} is encoded using UTF-8 but contains an unnecessary byte-order mark, which is not in compliance with the BagIt RFC",
                        manifestPath);
                }
                text = text[1..];
            }

            foreach (var rawLine in BagFiles.SplitLines(text))
            {
                var line = rawLine.Trim();
                // Ignore blank lines and comments.
                if (line.Length == 0 || line.StartsWith('#'))
                {
                    continue;
                }

                // Format is CHECKSUM FILENAME
                var entry = SplitFields(line, 2);
                if (entry.Count != 2)
                {
                    _logger.LogError("{Bag}: Invalid {Algorithm} manifest entry: {Line}", Path, algorithm, line);
                    continue;
                }

                var entryHash = entry[0];
                var entryPath = BagFiles.DecodeFilename(BagFiles.NormalizeRelativePath(entry[1].TrimStart('*')));

                if (IsDangerous(entryPath))
                {
                    throw new BagException($"Path \"{entryPath}\" in manifest \"{manifestPath}\" is unsafe");
                }

                if (!_entries.TryGetValue(entryPath, out var entryHashes))
                {
                    entryHashes = new Dictionary<string, string>(StringComparer.Ordinal);
                    _entries[entryPath] = entryHashes;
                }

                if (entryHashes.TryGetValue(algorithm, out var existingHash))
                {
                    if (existingHash != entryHash)
                    {
                        throw new BagException(
                            $"{Path}: {algorithm} manifest lists {entryPath} multiple times with conflicting values");
                    }

                    var message = $"{Path}: {algorithm} manifest lists {entryPath} multiple times with the same value";
                    if (IsAtLeast(1, 0))
                    {
                        throw new BagException(message);
                    }
                    _logger.LogWarning("{Message}", message);
                }

                entryHashes[algorithm] = entryHash;
            }
        }

        foreach (var key in _entries.Keys)
        {
            _normalizedManifestNames[BagUnicode.Normalize(key)] = key;
        }
    }

    private void ValidateStructure()
    {
        var dataDir = IOPath.Combine(Path, BagConstants.DataDirectoryName);
        if (!Directory.Exists(dataDir))
        {
            throw new BagValidationException($"Expected data directory {dataDir} does not exist");
        }

        if (!ManifestFiles().Any())
        {
            throw new BagValidationException("No manifest files found");
        }

        if (!File.Exists(IOPath.Combine(Path, "bagit.txt")))
        {
            throw new BagValidationException($"Expected {Path} to contain \"bagit.txt\"");
        }
    }

    private void ValidateBagItTxt()
    {
        // Read raw bytes: the check is for a UTF-8 byte-order mark, which text decoding would hide.
        using var stream = File.OpenRead(IOPath.Combine(Path, "bagit.txt"));
        Span<byte> header = stackalloc byte[3];
        var read = stream.ReadAtLeast(header, header.Length, throwOnEndOfStream: false);
        if (read == 3 && header[0] == 0xEF && header[1] == 0xBB && header[2] == 0xBF)
        {
            throw new BagValidationException("bagit.txt must not contain a byte-order mark");
        }
    }

    private void ValidateContents(int processes, bool fast, bool completenessOnly)
    {
        if (fast && !HasOxum())
        {
            throw new BagValidationException("Fast validation requires bag-info.txt to include Payload-Oxum");
        }

        // Fail early on a cheap count and size check.
        ValidateOxum();

        if (fast)
        {
            return;
        }

        ValidateCompleteness();

        if (completenessOnly)
        {
            return;
        }

        ValidateEntries(processes);
    }

    private void ValidateOxum()
    {
        if (!Info.TryGetValue("Payload-Oxum", out var values) || values.Count == 0)
        {
            return;
        }

        if (values.Count > 1)
        {
            _logger.LogWarning("bag-info.txt defines multiple Payload-Oxum values!");
        }

        var oxum = values[0];
        var separator = oxum.IndexOf('.');
        if (separator < 0)
        {
            throw new BagException($"Malformed Payload-Oxum value: {oxum}");
        }

        var byteText = oxum[..separator];
        var countText = oxum[(separator + 1)..];
        if (!IsAsciiDigits(byteText) || !IsAsciiDigits(countText) ||
            !long.TryParse(byteText, CultureInfo.InvariantCulture, out var expectedBytes) ||
            !long.TryParse(countText, CultureInfo.InvariantCulture, out var expectedFiles))
        {
            throw new BagException($"Malformed Payload-Oxum value: {oxum}");
        }

        long totalBytes = 0;
        long totalFiles = 0;
        foreach (var payloadFile in PayloadFiles())
        {
            totalBytes += new FileInfo(BagFiles.ToFullPath(Path, payloadFile)).Length;
            totalFiles++;
        }

        if (expectedFiles != totalFiles || expectedBytes != totalBytes)
        {
            throw new BagValidationException(
                "Payload-Oxum validation failed. " +
                $"Expected {expectedFiles} files and {expectedBytes} bytes " +
                $"but found {totalFiles} files and {totalBytes} bytes");
        }
    }

    private void ValidateCompleteness()
    {
        var (onlyInManifest, onlyOnFs) = CompareManifestsWithFs();
        var errors = new List<ManifestErrorDetail>();

        foreach (var path in onlyInManifest)
        {
            var error = new FileMissing(path);
            _logger.LogWarning("{Message}", error.ToString());
            errors.Add(error);
        }
        foreach (var path in onlyOnFs)
        {
            var error = new UnexpectedFile(path);
            _logger.LogWarning("{Message}", error.ToString());
            errors.Add(error);
        }

        if (errors.Count > 0)
        {
            throw new BagValidationException("Bag is incomplete", errors);
        }
    }

    private void ValidateEntries(int processes)
    {
        var manifestPaths = _entries.Keys.ToList();
        var results = new (string Path, Dictionary<string, string> Computed, Dictionary<string, string> Stored)[manifestPaths.Count];
        var options = new ParallelOptions { MaxDegreeOfParallelism = BagFiles.ToDegree(processes) };

        Parallel.For(0, manifestPaths.Count, options, i =>
        {
            var relativePath = manifestPaths[i];
            var stored = _entries[relativePath];
            var algorithms = stored.Keys.Where(a => _algorithms.Contains(a)).ToList();
            var fsName = _normalizedFilesystemNames.TryGetValue(BagUnicode.Normalize(relativePath), out var found)
                ? found
                : relativePath;
            var fullPath = BagFiles.ToFullPath(Path, fsName);

            Dictionary<string, string> computed;
            try
            {
                computed = BagFiles.HashFile(fullPath, algorithms, out _);
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
            {
                // Report read failures as checksum mismatches, as bagit-python does.
                var message = $"Could not read {fullPath}: {ex.Message}";
                computed = algorithms.ToDictionary(a => a, _ => message, StringComparer.Ordinal);
            }

            results[i] = (relativePath, computed, stored);
        });

        var errors = new List<ManifestErrorDetail>();
        foreach (var (relativePath, computed, stored) in results)
        {
            foreach (var (algorithm, foundDigest) in computed)
            {
                var expected = stored[algorithm].ToLowerInvariant();
                if (expected != foundDigest)
                {
                    var error = new ChecksumMismatch(relativePath, algorithm, expected, foundDigest);
                    _logger.LogWarning("{Message}", error.ToString());
                    errors.Add(error);
                }
            }
        }

        if (errors.Count > 0)
        {
            throw new BagValidationException("Bag validation failed", errors);
        }
    }

    private IEnumerable<string> PayloadEntryPaths() =>
        _entries.Keys.Where(k => k.StartsWith(BagConstants.DataDirectoryName + "/", StringComparison.Ordinal));

    private IEnumerable<string> TagFileEntryPaths() =>
        _entries.Keys.Where(k => !k.StartsWith(BagConstants.DataDirectoryName + "/", StringComparison.Ordinal));

    private IEnumerable<string> MissingOptionalTagFiles() =>
        TagFileEntryPaths().Where(p => !File.Exists(BagFiles.ToFullPath(Path, p)));

    private bool IsDangerous(string path) => BagFiles.IsDangerous(Path, path);

    private bool IsAtLeast(int major, int minor) =>
        _versionInfo.Major > major || (_versionInfo.Major == major && _versionInfo.Minor >= minor);

    private static (int Major, int Minor) ParseVersion(string version)
    {
        var parts = version.Split('.', 2);
        var numbers = parts.Select(p => int.TryParse(p, NumberStyles.Integer, CultureInfo.InvariantCulture, out var n) ? n : -1).ToArray();
        if (numbers.Any(n => n < 0))
        {
            throw new BagException($"Bag version numbers must be MAJOR.MINOR numbers, not {version}");
        }
        return (numbers[0], numbers.Length > 1 ? numbers[1] : 0);
    }

    /// <summary>Checks that every file and directory can be moved (writable) and read.</summary>
    private static void EnsureBaggable(string dir, ILogger logger)
    {
        var unbaggable = BagFiles.FindUnbaggable(dir);
        if (unbaggable.Count > 0)
        {
            logger.LogError("Unable to write to the following directories and files:\n{Paths}", string.Join("\n", unbaggable));
            throw new BagException("Missing permissions to move all files and directories");
        }

        var (unreadableDirs, unreadableFiles) = BagFiles.FindUnreadable(dir);
        if (unreadableDirs.Count > 0 || unreadableFiles.Count > 0)
        {
            if (unreadableDirs.Count > 0)
            {
                logger.LogError("The following directories do not have read permissions:\n{Paths}", string.Join("\n", unreadableDirs));
            }
            if (unreadableFiles.Count > 0)
            {
                logger.LogError("The following files do not have read permissions:\n{Paths}", string.Join("\n", unreadableFiles));
            }
            throw new BagException("Read permissions are required to calculate file fixities");
        }
    }

    /// <summary>Splits a line on whitespace into at most <paramref name="max"/> fields; the last field keeps any embedded whitespace.</summary>
    private static List<string> SplitFields(string line, int max)
    {
        var fields = new List<string>();
        var i = 0;
        while (fields.Count < max - 1)
        {
            while (i < line.Length && char.IsWhiteSpace(line[i]))
            {
                i++;
            }
            if (i >= line.Length)
            {
                break;
            }

            var start = i;
            while (i < line.Length && !char.IsWhiteSpace(line[i]))
            {
                i++;
            }
            fields.Add(line[start..i]);
        }

        while (i < line.Length && char.IsWhiteSpace(line[i]))
        {
            i++;
        }
        if (i < line.Length)
        {
            fields.Add(line[i..]);
        }
        return fields;
    }

    private static bool IsAsciiDigits(string value) =>
        value.Length > 0 && value.All(c => c is >= '0' and <= '9');
}
