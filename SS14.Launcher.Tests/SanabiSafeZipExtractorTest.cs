#nullable enable
using System;
using System.IO;
using System.IO.Compression;
using System.Text;
using System.Threading;
using System.Threading.Tasks;
using NUnit.Framework;
using Sanabi.Framework.Misc;

namespace SS14.Launcher.Tests;

/// <summary>
///     <see cref="SafeZipExtractor"/> guards external-mod zip extraction against decompression-bomb inputs: too many
///         files, too many bytes, and absurd per-file compression ratios. These bounds are the only thing between a
///         malicious mod zip and the user's disk, so each limit gets a test that trips it plus a happy path proving a
///         normal zip still extracts.
/// </summary>
[TestFixture]
public sealed class SanabiSafeZipExtractorTest
{
    private string _work = "";

    [SetUp]
    public void SetUp() => _work = Directory.CreateTempSubdirectory("sanabi-zip-test").FullName;

    [TearDown]
    public void TearDown()
    {
        if (Directory.Exists(_work))
            Directory.Delete(_work, recursive: true);
    }

    private string MakeZip(string name, Action<ZipArchive> build)
    {
        var path = Path.Combine(_work, name);
        using var stream = File.Create(path);
        using var archive = new ZipArchive(stream, ZipArchiveMode.Create);
        build(archive);
        return path;
    }

    private static void AddEntry(ZipArchive archive, string entryName, byte[] content)
    {
        var entry = archive.CreateEntry(entryName, CompressionLevel.Optimal);
        using var entryStream = entry.Open();
        entryStream.Write(content);
    }

    [Test]
    public async Task ExtractsANormalZip()
    {
        var zip = MakeZip("ok.zip", archive =>
        {
            AddEntry(archive, "readme.txt", Encoding.UTF8.GetBytes("hello"));
            AddEntry(archive, "nested/data.bin", new byte[] { 1, 2, 3, 4 });
        });
        var outDir = Path.Combine(_work, "out");

        await new SafeZipExtractor().ExtractSafelyAsync(zip, outDir);

        Assert.That(File.ReadAllText(Path.Combine(outDir, "readme.txt")), Is.EqualTo("hello"));
        Assert.That(File.ReadAllBytes(Path.Combine(outDir, "nested", "data.bin")), Is.EqualTo(new byte[] { 1, 2, 3, 4 }),
            "Nested entries must land under the extraction root.");
    }

    [Test]
    public void RejectsTooManyFiles()
    {
        var zip = MakeZip("manyfiles.zip", archive =>
        {
            for (var i = 0; i < 3; i++)
                AddEntry(archive, $"f{i}.txt", new byte[] { (byte)i });
        });

        var extractor = new SafeZipExtractor(maxFiles: 2);

        var ex = Assert.ThrowsAsync<InvalidOperationException>(
            () => extractor.ExtractSafelyAsync(zip, Path.Combine(_work, "out")));
        Assert.That(ex!.Message, Does.Contain("too many files"));
    }

    [Test]
    public void RejectsTooManyTotalBytes()
    {
        // 200 incompressible bytes against a 10-byte cap: trips the size limit, not the ratio limit.
        var payload = new byte[200];
        new Random(1).NextBytes(payload);
        var zip = MakeZip("big.zip", archive => AddEntry(archive, "big.bin", payload));

        var extractor = new SafeZipExtractor(maxTotalBytes: 10);

        var ex = Assert.ThrowsAsync<InvalidOperationException>(
            () => extractor.ExtractSafelyAsync(zip, Path.Combine(_work, "out")));
        Assert.That(ex!.Message, Does.Contain("size limit"));
    }

    [Test]
    public void RejectsSuspiciousCompressionRatio()
    {
        // 2 MiB of zeros deflates to a few KiB: a ratio far above the default cap of 100, the classic zip bomb.
        var zeros = new byte[2 * 1024 * 1024];
        var zip = MakeZip("bomb.zip", archive => AddEntry(archive, "bomb.bin", zeros));

        // Total uncompressed size (2 MiB) is under the default 45 MiB cap, so only the ratio check can fire here.
        var extractor = new SafeZipExtractor();

        var ex = Assert.ThrowsAsync<InvalidOperationException>(
            () => extractor.ExtractSafelyAsync(zip, Path.Combine(_work, "out")));
        Assert.That(ex!.Message, Does.Contain("compression ratio"));
    }

    [Test]
    public void RejectsPathTraversalEntry()
    {
        // Zip-slip: an entry whose name climbs out of the extraction root must be refused, not written next door.
        var zip = MakeZip("slip.zip", archive => AddEntry(archive, "../escaped.txt", Encoding.UTF8.GetBytes("pwned")));
        var outDir = Path.Combine(_work, "out");

        var ex = Assert.ThrowsAsync<InvalidOperationException>(() => new SafeZipExtractor().ExtractSafelyAsync(zip, outDir));
        Assert.That(ex!.Message, Does.Contain("outside the target directory"));
        // Nothing may have been written outside the root.
        Assert.That(File.Exists(Path.Combine(_work, "escaped.txt")), Is.False);
    }

    [Test]
    public void RejectsDeepPathTraversalEntry()
    {
        var zip = MakeZip("slip2.zip", archive => AddEntry(archive, "a/b/../../../escaped.txt", new byte[] { 1 }));

        var ex = Assert.ThrowsAsync<InvalidOperationException>(
            () => new SafeZipExtractor().ExtractSafelyAsync(zip, Path.Combine(_work, "out")));
        Assert.That(ex!.Message, Does.Contain("outside the target directory"));
    }

    [Test]
    public void AcceptsLegitimateNestedPaths()
    {
        // Negative control: a path that merely contains ".." internally but stays within the root is fine, proving
        // the guard checks the resolved location rather than blanket-rejecting the "..".
        var zip = MakeZip("nested.zip", archive => AddEntry(archive, "a/b/../c/ok.txt", Encoding.UTF8.GetBytes("ok")));
        var outDir = Path.Combine(_work, "out");

        Assert.DoesNotThrowAsync(() => new SafeZipExtractor().ExtractSafelyAsync(zip, outDir));
        Assert.That(File.ReadAllText(Path.Combine(outDir, "a", "c", "ok.txt")), Is.EqualTo("ok"));
    }

    [Test]
    public void HonoursCancellation()
    {
        var zip = MakeZip("cancel.zip", archive => AddEntry(archive, "a.txt", new byte[] { 1 }));

        using var cts = new CancellationTokenSource();
        cts.Cancel();
        var extractor = new SafeZipExtractor(cancellationToken: cts.Token);

        Assert.ThrowsAsync<OperationCanceledException>(
            () => extractor.ExtractSafelyAsync(zip, Path.Combine(_work, "out")));
    }
}
