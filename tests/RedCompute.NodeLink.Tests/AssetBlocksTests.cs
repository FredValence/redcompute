using System.Security.Cryptography;
using RedCompute.NodeLink.Assets;
using Xunit;

namespace RedCompute.NodeLink.Tests;

/// <summary>
/// The block list (S8 large-media design 1.2) every write carries: known-answer roots the kernel pins too (computed by an
/// independent implementation, bytes[i] = i % 251), and the incremental checker RedCompute's write route and the node use.
/// </summary>
public sealed class AssetBlocksTests
{
    private const int B = AssetBlocks.BlockSize;

    private static byte[] Pattern(int size)
    {
        var bytes = new byte[size];
        for (var i = 0; i < size; i++) bytes[i] = (byte)(i % 251);
        return bytes;
    }

    [Theory]
    [InlineData(1, 1, "5e70cc90230c21a9c13451f6e810d94813cfff2b6985c443568eb6d459a5e094")]
    [InlineData(B, 1, "e1daae063593803275a8cd4fe420b433e252423c210bc3dae001f933307848f6")]
    [InlineData(B + 1, 2, "e49681cddb6e7b112618282185e157922d9285a6e0fe36d7d7a41fcbaca1d8ff")] // the kernel's pinned vector
    [InlineData(3 * B - 1, 3, "b09766210a61e5b90ee564e1d01f234c72e88a96a620acc9c1266d0ff236f50b")]
    public void Known_answer_roots(int size, int blocks, string root)
    {
        var bytes = Pattern(size);
        var list = AssetBlocks.HashList(bytes);

        Assert.Equal(blocks, AssetBlocks.Count(size));
        Assert.Equal(32 * blocks, list.Length);
        Assert.Equal(32L * blocks, AssetBlocks.ListBytes(size));
        Assert.Equal(root, AssetBlocks.Root(B, size, list));
        Assert.Equal(root, AssetBlocks.RootOf(bytes));
        // Each entry is the SHA-256 of its block; the last one is short.
        for (var i = 0; i < blocks; i++)
        {
            var start = i * B;
            Assert.Equal(SHA256.HashData(bytes.AsSpan(start, Math.Min(B, size - start))), list.AsSpan(i * 32, 32).ToArray());
        }
        // The root is never the file's own SHA-256.
        Assert.NotEqual(Convert.ToHexStringLower(SHA256.HashData(bytes)), root);
    }

    [Fact]
    public void The_root_binds_the_block_size_and_the_size()
    {
        var list = AssetBlocks.HashList(Pattern(B + 1));
        var root = AssetBlocks.Root(B, B + 1, list);
        Assert.NotEqual(root, AssetBlocks.Root(B, B + 2, list));
        Assert.Throws<ArgumentException>(() => AssetBlocks.Root(B, B, list)); // one block, two hashes
        Assert.Throws<ArgumentException>(() => AssetBlocks.Root(B, B + 1, list[..^1]));
    }

    [Theory]
    [InlineData(1, 1)]
    [InlineData(64 * 1024, 7)]
    [InlineData(B, 3)]
    [InlineData(B + 5, 11)]
    public async Task The_checker_hands_on_exactly_the_matching_blocks_whatever_the_chunking(int chunk, int seed)
    {
        var bytes = new byte[3 * B - 1];
        new Random(seed).NextBytes(bytes);
        var checker = new AssetBlockChecker(bytes.Length, AssetBlocks.HashList(bytes));
        var handed = new MemoryStream();
        var calls = 0;

        for (var at = 0; at < bytes.Length; at += chunk)
            Assert.True(await checker.AppendAsync(bytes.AsMemory(at, Math.Min(chunk, bytes.Length - at)), block =>
            {
                calls++;
                handed.Write(block.Span);
                return ValueTask.CompletedTask;
            }));

        Assert.True(checker.Complete);
        Assert.Equal(3, calls); // one call per whole block
        Assert.Equal(bytes, handed.ToArray());
        Assert.Equal(AssetBlocks.RootOf(bytes), checker.ComputedRoot);
    }

    [Theory]
    [InlineData(0)]
    [InlineData(1)]
    [InlineData(2)]
    public async Task A_flipped_byte_stops_the_check_at_its_block_before_any_of_it_is_handed_on(int bad)
    {
        var bytes = Pattern(3 * B - 1);
        var list = AssetBlocks.HashList(bytes);
        var flipped = bytes.ToArray();
        flipped[bad * B + 17] ^= 0x01;
        var checker = new AssetBlockChecker(bytes.Length, list);
        var handed = new MemoryStream();

        var ok = true;
        for (var at = 0; at < flipped.Length && ok; at += 64 * 1024)
            ok = await checker.AppendAsync(flipped.AsMemory(at, Math.Min(64 * 1024, flipped.Length - at)), block =>
            {
                handed.Write(block.Span);
                return ValueTask.CompletedTask;
            });

        Assert.False(ok);
        Assert.Equal(bad, checker.BadBlock);
        Assert.False(checker.Complete);
        Assert.Equal(bytes.AsSpan(0, bad * B).ToArray(), handed.ToArray()); // the blocks before it, nothing of it
        Assert.False(await checker.AppendAsync(new byte[1], _ => throw new InvalidOperationException("nothing more")));
    }

    [Fact]
    public async Task Bytes_beyond_the_size_or_short_of_it_never_complete()
    {
        var bytes = Pattern(B + 1);
        var list = AssetBlocks.HashList(bytes);

        var over = new AssetBlockChecker(bytes.Length, list);
        Assert.False(await over.AppendAsync(bytes.Append((byte)0).ToArray(), _ => ValueTask.CompletedTask));
        Assert.True(over.Overflowed);
        Assert.Null(over.BadBlock);
        Assert.False(over.Complete);

        var shortOne = new AssetBlockChecker(bytes.Length, list);
        Assert.True(await shortOne.AppendAsync(bytes.AsMemory(0, B), _ => ValueTask.CompletedTask));
        Assert.False(shortOne.Complete);
        Assert.Equal(B, shortOne.Received);

        Assert.Throws<ArgumentException>(() => new AssetBlockChecker(bytes.Length, list[..32]));
    }
}
