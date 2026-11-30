using System;
using System.IO;
using System.Text;
using FluxMux.Avalonia.Services;
using Xunit;

namespace FluxMux.Avalonia.Tests;

/// <summary>
/// ReadBasaltModelShape must parse the main architecture's KV fields from a .basalt file's embedded
/// GGUF metadata, and must NOT let a sub-architecture (e.g. "dspark") overwrite the main model's
/// values. Model-agnostic: the main-arch prefix comes from general.architecture.
/// </summary>
public sealed class BasaltModelShapeTests : IDisposable
{
    private readonly string _folder = Path.Combine(Path.GetTempPath(), "fluxmux-basalt-shape-" + Guid.NewGuid().ToString("N"));

    public BasaltModelShapeTests() => Directory.CreateDirectory(_folder);

    public void Dispose()
    {
        try
        {
            Directory.Delete(_folder, recursive: true);
        }
        catch
        {
            // Temp folder; best-effort.
        }
    }

    /// <summary>
    /// Builds a minimal .basalt file: 8-byte magic "BASALTMF", version, nSections, then a section
    /// table with a single "meta" section pointing at a JSON blob containing gguf_kv.
    /// </summary>
    private string WriteBasalt(string name, string ggufKvJson)
    {
        var path = Path.Combine(_folder, name);
        var metaBytes = Encoding.UTF8.GetBytes(ggufKvJson);
        const int headerSize = 64;
        const int entrySize = 128;
        int nSections = 1;
        int tableSize = nSections * entrySize;
        int metaOffset = headerSize + tableSize;

        using var fs = File.Create(path);
        using var bw = new BinaryWriter(fs, new System.Text.UTF8Encoding(false), leaveOpen: true);

        bw.Write(Encoding.ASCII.GetBytes("BASALTMF"));
        bw.Write(1); // version
        bw.Write(nSections);
        int headerWritten = 16;
        while (headerWritten < headerSize)
        {
            bw.Write((byte)0);
            headerWritten++;
        }

        var nameBytes = Encoding.UTF8.GetBytes("meta");
        bw.Write(nameBytes);
        for (int i = nameBytes.Length; i < 64; i++) bw.Write((byte)0);
        bw.Write((long)metaOffset);
        bw.Write((long)metaBytes.Length);
        int entryWritten = 64 + 8 + 8;
        while (entryWritten < entrySize)
        {
            bw.Write((byte)0);
            entryWritten++;
        }

        bw.Write(metaBytes);
        return path;
    }

    [Fact]
    public void ReadBasaltModelShape_ParsesMainArchAndIgnoresSubArch()
    {
        string json = """
        {
          "gguf_kv": {
            "general.architecture": "inkling2",
            "inkling2.block_count": 24,
            "inkling2.embedding_length": 2304,
            "inkling2.context_length": 1048576,
            "inkling2.attention.head_count": 24,
            "inkling2.attention.head_count_kv": 8,
            "inkling2.attention.key_length": 128,
            "inkling2.attention.sliding_window": 1024,
            "inkling2.attention.sliding_window_pattern": [1,1,1,1,1,0,1,1,1,1,1,0,1,1,1,1,1,0,1,1,1,1,1,0],
            "inkling2.loop.count": 3,
            "inkling2.loop.start": 6,
            "inkling2.loop.end": 18,
            "inkling2.dspark.block_count": 3,
            "inkling2.dspark.attention.head_count": 24,
            "inkling2.dspark.attention.head_count_kv": 16,
            "inkling2.dspark.attention.key_length": 256,
            "inkling2.dspark.attention.sliding_window": 512,
            "inkling2.dspark.attention.sliding_window_pattern": [1,0,1]
          }
        }
        """;
        var path = WriteBasalt("test.basalt", json);
        var shape = BasaltEngineService.ReadBasaltModelShape(path);

        Assert.NotNull(shape);
        Assert.Equal("basalt", shape!.Architecture);
        Assert.Equal(24, shape.BlockCount);
        Assert.Equal(2304, shape.EmbeddingLength);
        Assert.Equal(24, shape.HeadCount);
        Assert.Equal(8, shape.HeadCountKv);
        Assert.Equal(128, shape.KeyLength);
        Assert.Equal(1024, shape.SlidingWindow);
        Assert.Equal(24, shape.SlidingWindowLayers.Length);
        Assert.False(shape.SlidingWindowLayers[5]);
        Assert.Equal(3, shape.LoopCount);
        Assert.Equal(6, shape.LoopStart);
        Assert.Equal(18, shape.LoopEnd);
    }

    [Fact]
    public void ReadBasaltModelShape_HandlesPerLayerHeadCountArrays()
    {
        string json = """
        {
          "gguf_kv": {
            "general.architecture": "futuremodel",
            "futuremodel.block_count": 40,
            "futuremodel.embedding_length": 4096,
            "futuremodel.attention.head_count": [32, 32, 48, 48],
            "futuremodel.attention.head_count_kv": [8, 8, 12, 12],
            "futuremodel.attention.key_length": 128,
            "futuremodel.attention.sliding_window_pattern": [1,0,1,0]
          }
        }
        """;
        var path = WriteBasalt("arrays.basalt", json);
        var shape = BasaltEngineService.ReadBasaltModelShape(path);

        Assert.NotNull(shape);
        Assert.Equal(48, shape!.HeadCount);
        Assert.Equal(12, shape.HeadCountKv);
        Assert.Equal(4, shape.SlidingWindowLayers.Length);
        Assert.True(shape.SlidingWindowLayers[0]);
        Assert.False(shape.SlidingWindowLayers[1]);
    }

    [Fact]
    public void ReadBasaltModelShape_ReturnsNullForNonBasaltFile()
    {
        var path = Path.Combine(_folder, "notbasalt.basalt");
        File.WriteAllBytes(path, new byte[] { 0x47, 0x47, 0x4F, 0x46, 0, 0, 0, 0 });
        Assert.Null(BasaltEngineService.ReadBasaltModelShape(path));
    }

    [Fact]
    public void ReadBasaltModelShape_ReturnsNullForMissingFile()
    {
        Assert.Null(BasaltEngineService.ReadBasaltModelShape(Path.Combine(_folder, "missing.basalt")));
    }
}
