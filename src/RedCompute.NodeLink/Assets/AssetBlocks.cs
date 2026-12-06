using System.Buffers.Binary;
using System.Security.Cryptography;

namespace RedCompute.NodeLink.Assets;

/// <summary>
/// An asset's block list (S8 large-media design 1.2, carried by every write so later range reads find the same list):
/// the file cut into <see cref="BlockSize"/> blocks (the last one short), each block's SHA-256 (32 raw bytes), and the
/// list's root, the lower-case hex SHA-256 of <c>"leaf.asset-blocks.v1\n" || u64be(blockSize) || u64be(size) ||
/// blockHash[0] || … || blockHash[n-1]</c>. The domain line keeps a root from ever equalling a whole-file SHA-256 or
/// another signed payload. The one computation RedCompute's routes, the node and the tests use; the kernel computes the
/// same (the known-answer vectors are in AssetBlocksTests).
/// </summary>
public static class AssetBlocks
{
    /// <summary>The only block size accepted for now (1 MiB).</summary>
    public const int BlockSize = 1024 * 1024;

    /// <summary>Bytes per block hash in the list.</summary>
    public const int HashBytes = 32;

    private static readonly byte[] DomainLine = "leaf.asset-blocks.v1\n"u8.ToArray();

    /// <summary><c>ceil(size / blockSize)</c>; 0 for an empty file.</summary>
    public static long Count(long size, int blockSize = BlockSize)
    {
        if (size < 0 || blockSize <= 0) throw new ArgumentOutOfRangeException(nameof(size));
        return (size + blockSize - 1) / blockSize;
    }

    /// <summary>The list's length in bytes: 32 per block.</summary>
    public static long ListBytes(long size, int blockSize = BlockSize) => Count(size, blockSize) * HashBytes;

    /// <summary>The block list of <paramref name="bytes"/> (32 raw bytes per block).</summary>
    public static byte[] HashList(ReadOnlySpan<byte> bytes, int blockSize = BlockSize)
    {
        var list = new byte[ListBytes(bytes.Length, blockSize)];
        for (var i = 0; i * HashBytes < list.Length; i++)
        {
            var start = (long)i * blockSize;
            SHA256.HashData(bytes.Slice((int)start, (int)Math.Min(blockSize, bytes.Length - start)), list.AsSpan(i * HashBytes, HashBytes));
        }
        return list;
    }

    /// <summary>The root of <paramref name="hashList"/> for a file of <paramref name="size"/> bytes, lower-case hex.</summary>
    public static string Root(int blockSize, long size, ReadOnlySpan<byte> hashList)
    {
        if (hashList.Length != ListBytes(size, blockSize)) throw new ArgumentException("The list does not have one hash per block.", nameof(hashList));
        using var sha = IncrementalHash.CreateHash(HashAlgorithmName.SHA256);
        Span<byte> number = stackalloc byte[8];
        sha.AppendData(DomainLine);
        BinaryPrimitives.WriteUInt64BigEndian(number, (ulong)blockSize);
        sha.AppendData(number);
        BinaryPrimitives.WriteUInt64BigEndian(number, (ulong)size);
        sha.AppendData(number);
        sha.AppendData(hashList);
        return Convert.ToHexStringLower(sha.GetHashAndReset());
    }

    /// <summary>The root of <paramref name="bytes"/>' own block list.</summary>
    public static string RootOf(ReadOnlySpan<byte> bytes, int blockSize = BlockSize) => Root(blockSize, bytes.Length, HashList(bytes, blockSize));
}

/// <summary>
/// Checks a file's bytes against a block list as they arrive, one block at a time: each block is held until it is
/// whole (the last one short), hashed and compared with its list entry, and only then handed on. A wrong block stops
/// the check before any of its bytes is handed on (<see cref="BadBlock"/>); so do bytes beyond the size
/// (<see cref="Overflowed"/>). What it hashed is its own list (<see cref="ComputedRoot"/>), equal to the expected one
/// exactly when every block passed.
/// </summary>
public sealed class AssetBlockChecker
{
    private readonly byte[] _expected;
    private readonly byte[] _computed;
    private readonly byte[] _block;
    private readonly int _blockSize;
    private int _filled;
    private int _index;

    /// <param name="size">The file's size.</param>
    /// <param name="hashList">The expected list (32 bytes per block; checked against the root before this is built).</param>
    /// <param name="blockSize">The list's block size.</param>
    public AssetBlockChecker(long size, ReadOnlySpan<byte> hashList, int blockSize = AssetBlocks.BlockSize)
    {
        if (hashList.Length != AssetBlocks.ListBytes(size, blockSize))
            throw new ArgumentException("The list does not have one hash per block.", nameof(hashList));
        Size = size;
        _blockSize = blockSize;
        _expected = hashList.ToArray();
        _computed = new byte[_expected.Length];
        _block = new byte[(int)Math.Min(blockSize, Math.Max(size, 1))];
    }

    public long Size { get; }

    /// <summary>Bytes taken so far (handed on, or held in the block being filled).</summary>
    public long Received { get; private set; }

    /// <summary>The first block whose bytes did not hash to its list entry; null while none did.</summary>
    public long? BadBlock { get; private set; }

    /// <summary>More bytes than the size arrived.</summary>
    public bool Overflowed { get; private set; }

    /// <summary>Every block arrived and matched.</summary>
    public bool Complete => Received == Size && BadBlock is null && !Overflowed && _filled == 0;

    /// <summary>The root of the hashes of the blocks as received (valid once <see cref="Complete"/>).</summary>
    public string ComputedRoot => AssetBlocks.Root(_blockSize, Size, _computed);

    /// <summary>
    /// Takes <paramref name="data"/>; each block that is now whole and matches its list entry goes to
    /// <paramref name="onBlock"/> (the memory is valid only during the call). False, with nothing more handed on, when
    /// a block does not match or the size is exceeded; every later call is false too.
    /// </summary>
    public async ValueTask<bool> AppendAsync(ReadOnlyMemory<byte> data, Func<ReadOnlyMemory<byte>, ValueTask> onBlock)
    {
        while (!data.IsEmpty)
        {
            if (BadBlock is not null || Overflowed) return false;
            if (Received >= Size)
            {
                Overflowed = true;
                return false;
            }
            var blockStart = (long)_index * _blockSize;
            var blockLength = (int)Math.Min(_blockSize, Size - blockStart);
            var take = (int)Math.Min(blockLength - _filled, data.Length);
            data.Span[..take].CopyTo(_block.AsSpan(_filled));
            _filled += take;
            Received += take;
            data = data[take..];
            if (_filled < blockLength) continue;

            var hash = _computed.AsMemory(_index * AssetBlocks.HashBytes, AssetBlocks.HashBytes);
            SHA256.HashData(_block.AsSpan(0, blockLength), hash.Span);
            if (!CryptographicOperations.FixedTimeEquals(hash.Span, _expected.AsSpan(_index * AssetBlocks.HashBytes, AssetBlocks.HashBytes)))
            {
                BadBlock = _index;
                return false;
            }
            await onBlock(_block.AsMemory(0, blockLength));
            _filled = 0;
            _index++;
        }
        return BadBlock is null && !Overflowed;
    }
}
