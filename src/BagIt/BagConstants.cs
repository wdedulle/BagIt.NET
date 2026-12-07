namespace BagIt;

/// <summary>Constants that define the BagIt checksum defaults and layout.</summary>
public static class BagConstants
{
    /// <summary>Checksum algorithms used when creating a bag without explicit algorithms.</summary>
    public static IReadOnlyList<string> DefaultChecksums { get; } = ["sha256", "sha512"];

    /// <summary>
    /// Manifest algorithm names recognised by the library. Algorithms the current platform cannot provide
    /// (for example SHA-3 on older Windows builds) are skipped when creating bags and ignored when reading them.
    /// </summary>
    public static IReadOnlyList<string> ChecksumAlgorithms { get; } =
        ["md5", "sha1", "sha256", "sha384", "sha512", "sha3_256", "sha3_384", "sha3_512"];

    internal const int HashBlockSize = 512 * 1024;
    internal const string DataDirectoryName = "data";
    internal const string ProjectUrl = "https://github.com/LibraryOfCongress/bagit-python";
}
