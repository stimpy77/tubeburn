using TubeBurn.WebExport;

namespace TubeBurn.WebExport.Tests;

public sealed class AssetBundlerTests : IDisposable
{
    private readonly string _outputDir;

    public AssetBundlerTests()
    {
        _outputDir = Path.Combine(Path.GetTempPath(), "tubeburn-assetbundler-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(_outputDir);
    }

    public void Dispose()
    {
        try { Directory.Delete(_outputDir, recursive: true); } catch { /* best effort */ }
    }

    [Fact]
    public void Bundle_MissingFile_ReturnsEmptyString()
    {
        var bundler = new AssetBundler(_outputDir);
        Assert.Equal(string.Empty, bundler.Bundle(null));
        Assert.Equal(string.Empty, bundler.Bundle(""));
        Assert.Equal(string.Empty, bundler.Bundle("C:\\does\\not\\exist.jpg"));
        Assert.Equal(0, bundler.AssetCount);
    }

    [Fact]
    public void Bundle_JpegFile_CopiesAndReturnsRelativePath()
    {
        var src = Path.Combine(_outputDir, "source.jpg");
        File.WriteAllBytes(src, JpegBytes(1024));

        var bundler = new AssetBundler(_outputDir);
        var relPath = bundler.Bundle(src);

        Assert.StartsWith("assets/", relPath);
        Assert.EndsWith(".jpg", relPath);
        Assert.Equal(1, bundler.AssetCount);
        Assert.True(File.Exists(Path.Combine(_outputDir, "assets", Path.GetFileName(relPath))));
    }

    [Fact]
    public void Bundle_SameBytesTwice_DedupsToSameFile()
    {
        var srcA = Path.Combine(_outputDir, "a.jpg");
        var srcB = Path.Combine(_outputDir, "b.jpg");
        var bytes = JpegBytes(2048);
        File.WriteAllBytes(srcA, bytes);
        File.WriteAllBytes(srcB, bytes);

        var bundler = new AssetBundler(_outputDir);
        var relA = bundler.Bundle(srcA);
        var relB = bundler.Bundle(srcB);

        Assert.Equal(relA, relB);
        Assert.Equal(1, bundler.AssetCount);
    }

    [Fact]
    public void Bundle_SamePathTwice_UsesCachedResult()
    {
        var src = Path.Combine(_outputDir, "only.jpg");
        File.WriteAllBytes(src, JpegBytes(512));

        var bundler = new AssetBundler(_outputDir);
        var first = bundler.Bundle(src);
        var second = bundler.Bundle(src);

        Assert.Equal(first, second);
        Assert.Equal(1, bundler.AssetCount);
    }

    [Fact]
    public void SniffExtension_DetectsJpegPngWebpGif()
    {
        Assert.Equal(".jpg", AssetBundler.SniffExtension([0xFF, 0xD8, 0xFF, 0xE0, 0, 0]));
        Assert.Equal(".png", AssetBundler.SniffExtension([0x89, 0x50, 0x4E, 0x47, 0x0D, 0x0A, 0x1A, 0x0A, 0, 0]));
        Assert.Equal(".webp", AssetBundler.SniffExtension(
            [0x52, 0x49, 0x46, 0x46, 0, 0, 0, 0, 0x57, 0x45, 0x42, 0x50, 0]));
        Assert.Equal(".gif", AssetBundler.SniffExtension([0x47, 0x49, 0x46, 0x38, 0x39, 0x61, 0]));
        Assert.Null(AssetBundler.SniffExtension([0x00, 0x00, 0x00]));
        Assert.Null(AssetBundler.SniffExtension([]));
    }

    [Fact]
    public void Bundle_MisnamedWebpAsJpg_SniffsCorrectExtension()
    {
        var src = Path.Combine(_outputDir, "lying.jpg");  // named .jpg but bytes are WebP
        var webpBytes = new byte[32];
        webpBytes[0] = 0x52; webpBytes[1] = 0x49; webpBytes[2] = 0x46; webpBytes[3] = 0x46;
        webpBytes[8] = 0x57; webpBytes[9] = 0x45; webpBytes[10] = 0x42; webpBytes[11] = 0x50;
        File.WriteAllBytes(src, webpBytes);

        var bundler = new AssetBundler(_outputDir);
        var rel = bundler.Bundle(src);

        Assert.EndsWith(".webp", rel);
    }

    // JPEG with SOI marker, then JUNK body — just needs first 3 bytes for sniff.
    private static byte[] JpegBytes(int totalLength)
    {
        var bytes = new byte[Math.Max(totalLength, 3)];
        bytes[0] = 0xFF; bytes[1] = 0xD8; bytes[2] = 0xFF;
        // Rest stays 0x00 — unique per size so different files → different hashes.
        for (var i = 3; i < bytes.Length; i++) bytes[i] = (byte)(i & 0xFF);
        return bytes;
    }
}
