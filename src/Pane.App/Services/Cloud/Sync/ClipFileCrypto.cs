using System.Buffers.Binary;
using System.Security.Cryptography;
using Pane.Contracts;

namespace Pane.Services.Cloud;

// 每个实例只处理同一份不可变文件的一个版本。接收方逐块认证后再写盘。
internal sealed class ClipFileCrypto : IDisposable
{
    readonly AesGcm aes;
    readonly byte[] aad;
    readonly long length;
    internal int Count { get; }

    internal static byte[] DecodeId(string id)
    {
        if (id.Length != 22) throw new FormatException();
        var bytes = CloudKeys.Decode(id);
        if (bytes.Length != 16 || CloudKeys.Encode(bytes) != id) throw new FormatException();
        return bytes;
    }

    internal static byte[] DeriveKey(byte[] dataKey, string id, string version)
    {
        if (dataKey.Length != 32) throw new ArgumentException(nameof(dataKey));
        return HKDF.DeriveKey(HashAlgorithmName.SHA256, dataKey, 32, DecodeId(version),
            [.."pane-file-v1\0"u8, ..DecodeId(id)]);
    }

    internal ClipFileCrypto(byte[] dataKey, ClipFileItem item)
    {
        length = item.Length;
        if (length is < 0 or > ClipFileLimits.LanMaxBytes || item.ChunkBytes != ClipFileLimits.ChunkBytes)
            throw new InvalidDataException();
        Count = Math.Max(1, (int)((length + ClipFileLimits.ChunkBytes - 1) / ClipFileLimits.ChunkBytes));
        aad = [.."pane-chunk-v1\0"u8, ..DecodeId(item.FileId), ..DecodeId(item.Version), ..new byte[16]];
        BinaryPrimitives.WriteInt64BigEndian(aad.AsSpan()[^16..], length);
        BinaryPrimitives.WriteInt32BigEndian(aad.AsSpan()[^8..], Count);
        var key = DeriveKey(dataKey, item.FileId, item.Version);
        try { aes = new AesGcm(key, 16); }
        finally { CryptographicOperations.ZeroMemory(key); }
    }

    internal int PlainSize(int i)
    {
        if ((uint)i >= Count) throw new InvalidDataException("verify_failed");
        return (int)Math.Min(ClipFileLimits.ChunkBytes, length - (long)i * ClipFileLimits.ChunkBytes);
    }

    internal static byte[] Nonce(int i)
    {
        var nonce = new byte[12];
        BinaryPrimitives.WriteInt64BigEndian(nonce.AsSpan(4), i);
        return nonce;
    }

    internal byte[] Aad(int i)
    {
        var result = (byte[])aad.Clone();
        BinaryPrimitives.WriteInt32BigEndian(result.AsSpan()[^4..], i);
        return result;
    }

    internal void Encrypt(int i, ReadOnlySpan<byte> plain, Span<byte> packet)
    {
        if (plain.Length != PlainSize(i) || packet.Length != plain.Length + 17) throw new InvalidDataException();
        packet[0] = 1;
        aes.Encrypt(Nonce(i), plain, packet[1..^16], packet[^16..], Aad(i));
    }

    internal void Decrypt(int i, ReadOnlySpan<byte> packet, Span<byte> plain)
    {
        if (plain.Length != PlainSize(i) || packet.Length != plain.Length + 17 || packet[0] != 1)
            throw new InvalidDataException("verify_failed");
        try { aes.Decrypt(Nonce(i), packet[1..^16], packet[^16..], plain, Aad(i)); }
        catch (CryptographicException e) { throw new InvalidDataException("verify_failed", e); }
    }

    public void Dispose() => aes.Dispose();
}
