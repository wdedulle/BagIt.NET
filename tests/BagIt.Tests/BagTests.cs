using System.Text;
using Xunit;

namespace BagIt.Tests;

public sealed class BagTests : IDisposable
{
    private readonly string _root = Path.Combine(Path.GetTempPath(), "bagit-tests-" + Guid.NewGuid().ToString("N"));

    public BagTests() => Directory.CreateDirectory(_root);

    public void Dispose()
    {
        if (Directory.Exists(_root))
        {
            Directory.Delete(_root, recursive: true);
        }
    }

    private string NewSourceDir(params (string Name, string Content)[] files)
    {
        var dir = Path.Combine(_root, "src-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(dir);
        foreach (var (name, content) in files)
        {
            var path = Path.Combine(dir, name);
            Directory.CreateDirectory(Path.GetDirectoryName(path)!);
            // Encoding.UTF8 would emit a byte-order mark and skew the expected Payload-Oxum sizes.
            File.WriteAllText(path, content, new UTF8Encoding(false));
        }
        return dir;
    }

    private static Bag CreateBag(string dir, string checksum = "sha512") =>
        Bag.Create(dir, checksums: [checksum]);

    [Fact]
    public void Create_MovesPayloadIntoDataAndWritesTagFilesAndManifests()
    {
        var dir = NewSourceDir(("a.txt", "hello"), ("sub/b.txt", "world!"));

        var bag = CreateBag(dir);

        Assert.True(File.Exists(Path.Combine(dir, "data", "a.txt")));
        Assert.True(File.Exists(Path.Combine(dir, "data", "sub", "b.txt")));
        Assert.True(File.Exists(Path.Combine(dir, "bagit.txt")));
        Assert.True(File.Exists(Path.Combine(dir, "manifest-sha512.txt")));
        Assert.True(File.Exists(Path.Combine(dir, "tagmanifest-sha512.txt")));
        Assert.Equal("1.0", bag.VersionString);
        Assert.Equal("bag-info.txt", bag.TagFileName);
        Assert.Equal("11.2", bag.Info["Payload-Oxum"][0]);
        Assert.True(bag.IsValid());
    }

    [Fact]
    public void Validate_ReportsChecksumMismatchForChangedFile()
    {
        var dir = NewSourceDir(("a.txt", "hello"));
        CreateBag(dir);
        File.WriteAllText(Path.Combine(dir, "data", "a.txt"), "jello");

        var bag = new Bag(dir);
        // Same size, so the fast Payload-Oxum check cannot see the change.
        bag.Validate(fast: true);

        var ex = Assert.Throws<BagValidationException>(() => bag.Validate());
        var mismatch = Assert.Single(ex.Details.OfType<ChecksumMismatch>());
        Assert.Equal("data/a.txt", mismatch.Path);
        Assert.Equal("sha512", mismatch.Algorithm);
    }

    [Fact]
    public void Validate_ReportsMissingAndUnexpectedFiles()
    {
        var dir = NewSourceDir(("keep.txt", "1"), ("gone.txt", "2"));
        CreateBag(dir);
        File.Delete(Path.Combine(dir, "data", "gone.txt"));
        // Same file count and byte total, so Payload-Oxum passes and completeness is what fails.
        File.WriteAllText(Path.Combine(dir, "data", "extra.txt"), "2");

        var ex = Assert.Throws<BagValidationException>(() => new Bag(dir).Validate(completenessOnly: true));

        Assert.Contains(ex.Details, d => d is FileMissing { Path: "data/gone.txt" });
        Assert.Contains(ex.Details, d => d is UnexpectedFile { Path: "data/extra.txt" });
    }

    [Fact]
    public void Validate_FastRejectsPayloadSizeMismatch()
    {
        var dir = NewSourceDir(("a.txt", "hello"));
        CreateBag(dir);
        File.WriteAllText(Path.Combine(dir, "data", "a.txt"), "hello, longer now");

        var ex = Assert.Throws<BagValidationException>(() => new Bag(dir).Validate(fast: true));

        Assert.Contains("Payload-Oxum validation failed", ex.Message);
    }

    [Fact]
    public void Validate_RejectsByteOrderMarkInBagItTxt()
    {
        var dir = NewSourceDir(("a.txt", "hello"));
        CreateBag(dir);
        var bagit = Path.Combine(dir, "bagit.txt");
        var content = File.ReadAllBytes(bagit);
        File.WriteAllBytes(bagit, [0xEF, 0xBB, 0xBF, .. content]);

        var bag = new Bag(dir);

        var ex = Assert.Throws<BagValidationException>(() => bag.Validate());
        Assert.Contains("byte-order mark", ex.Message);
    }

    [Fact]
    public void Open_RejectsUnsafePathInManifest()
    {
        var dir = NewSourceDir(("a.txt", "hello"));
        CreateBag(dir);
        File.AppendAllText(Path.Combine(dir, "manifest-sha512.txt"), $"{new string('0', 128)} ../outside.txt\n");

        Assert.Throws<BagException>(() => new Bag(dir));
    }

    [Fact]
    public void FetchEntries_ParsesFetchTxtAndReportsFilesNotYetPresent()
    {
        var dir = NewSourceDir(("a.txt", "hello"));
        CreateBag(dir);
        File.WriteAllText(
            Path.Combine(dir, "fetch.txt"),
            "https://example.org/remote.txt 5 data/remote.txt\n");

        var bag = new Bag(dir);

        var entry = Assert.Single(bag.FetchEntries());
        Assert.Equal(new FetchEntry("https://example.org/remote.txt", "5", "data/remote.txt"), entry);
        Assert.Equal(["data/remote.txt"], bag.CompareFetchWithFs());
    }

    [Fact]
    public void Save_WithManifests_RecalculatesPayloadOxumAfterPayloadChange()
    {
        var dir = NewSourceDir(("a.txt", "hello"));
        CreateBag(dir);
        var bag = new Bag(dir);
        File.WriteAllText(Path.Combine(dir, "data", "new.txt"), "abc");

        bag.Save(manifests: true);

        Assert.Equal("8.2", new Bag(dir).Info["Payload-Oxum"][0]);
        Assert.True(new Bag(dir).IsValid());
    }
}
