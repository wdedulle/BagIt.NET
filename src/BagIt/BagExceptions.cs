namespace BagIt;

/// <summary>Base exception for errors reading, creating, or validating a bag.</summary>
public class BagException : Exception
{
    /// <summary>Initializes a new instance with the given message.</summary>
    public BagException(string message) : base(message)
    {
    }

    /// <summary>Initializes a new instance with the given message and inner exception.</summary>
    public BagException(string message, Exception innerException) : base(message, innerException)
    {
    }
}

/// <summary>Raised when a bag does not conform to the BagIt specification or its contents do not match its manifests.</summary>
public class BagValidationException : BagException
{
    /// <summary>Initializes a new instance with an optional list of per-file details.</summary>
    public BagValidationException(string message, IEnumerable<ManifestErrorDetail>? details = null)
        : this(message, details?.ToList() ?? new List<ManifestErrorDetail>())
    {
    }

    private BagValidationException(string message, List<ManifestErrorDetail> details)
        : base(details.Count == 0 ? message : $"{message}: {string.Join("; ", details)}")
    {
        Details = details.AsReadOnly();
    }

    /// <summary>The individual file-level problems that caused the failure.</summary>
    public IReadOnlyList<ManifestErrorDetail> Details { get; }
}

/// <summary>A file-level problem found while validating a bag.</summary>
public abstract class ManifestErrorDetail
{
    /// <summary>Initializes a new instance for the bag-relative <paramref name="path"/>.</summary>
    protected ManifestErrorDetail(string path)
    {
        Path = path;
    }

    /// <summary>The bag-relative path (using <c>/</c> separators) the problem applies to.</summary>
    public string Path { get; }
}

/// <summary>A file whose computed checksum does not match the value in a manifest.</summary>
public sealed class ChecksumMismatch : ManifestErrorDetail
{
    /// <summary>Initializes a new instance.</summary>
    public ChecksumMismatch(string path, string algorithm, string expected, string found) : base(path)
    {
        Algorithm = algorithm;
        Expected = expected;
        Found = found;
    }

    /// <summary>The checksum algorithm name, such as <c>sha256</c>.</summary>
    public string Algorithm { get; }

    /// <summary>The checksum recorded in the manifest.</summary>
    public string Expected { get; }

    /// <summary>The checksum computed from the file, or an error message if the file could not be read.</summary>
    public string Found { get; }

    /// <inheritdoc />
    public override string ToString() =>
        $"{Path} {Algorithm} validation failed: expected=\"{Expected}\" found=\"{Found}\"";
}

/// <summary>A path listed in a manifest that does not exist on the filesystem.</summary>
public sealed class FileMissing : ManifestErrorDetail
{
    /// <summary>Initializes a new instance.</summary>
    public FileMissing(string path) : base(path)
    {
    }

    /// <inheritdoc />
    public override string ToString() => $"{Path} exists in manifest but was not found on filesystem";
}

/// <summary>A payload file that exists on the filesystem but is not listed in any manifest.</summary>
public sealed class UnexpectedFile : ManifestErrorDetail
{
    /// <summary>Initializes a new instance.</summary>
    public UnexpectedFile(string path) : base(path)
    {
    }

    /// <inheritdoc />
    public override string ToString() => $"{Path} exists on filesystem but is not in the manifest";
}

/// <summary>Raised when two filenames differ only by Unicode normalization and therefore are not safely portable.</summary>
public class FileNormalizationConflict : BagException
{
    /// <summary>Initializes a new instance for the two conflicting names.</summary>
    public FileNormalizationConflict(string fileA, string fileB)
        : base($"Unicode normalization conflict for file \"{fileA}\" and \"{fileB}\"")
    {
        FileA = fileA;
        FileB = fileB;
    }

    /// <summary>The first name.</summary>
    public string FileA { get; }

    /// <summary>The second name.</summary>
    public string FileB { get; }
}
