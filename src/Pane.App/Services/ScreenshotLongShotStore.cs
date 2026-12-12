namespace Pane.Services;

// 条带按采集顺序连续写。横向条带自身仍按行排列，编码一批 PNG 行时可以连续读取每条带。
internal sealed class ScreenshotLongShotStore : IDisposable
{
    const int BlockSize = 1 << 22;
    const int ResidentBlocks = 16;
    readonly List<byte[]> blocks = [];
    FileStream? spill;
    int spilled;
    internal int Length { get; private set; }
    internal string? BackingFile => spill?.Name;

    internal void Append(ReadOnlySpan<byte> data)
    {
        while (!data.IsEmpty)
        {
            int offset = Length % BlockSize;
            if (offset == 0)
            {
                if (blocks.Count == ResidentBlocks)
                {
                    string dir = Path.Combine(Path.GetTempPath(), "Pane");
                    Directory.CreateDirectory(dir);
                    spill ??= new FileStream(Path.Combine(dir, $"longshot-{Guid.NewGuid():N}.tmp"),
                        FileMode.CreateNew, FileAccess.ReadWrite, FileShare.Read, 4096, FileOptions.DeleteOnClose);
                    spill.Position = (long)spilled * BlockSize;
                    spill.Write(blocks[0]);
                    var recycle = blocks[0];
                    blocks.RemoveAt(0);
                    blocks.Add(recycle);
                    spilled++;
                }
                else blocks.Add(GC.AllocateUninitializedArray<byte>(BlockSize));
            }
            int n = Math.Min(BlockSize - offset, data.Length);
            data[..n].CopyTo(blocks[^1].AsSpan(offset));
            data = data[n..];
            Length += n;
        }
    }

    internal void Read(int address, Span<byte> output)
    {
        while (!output.IsEmpty)
        {
            int block = address / BlockSize, offset = address % BlockSize;
            int n = Math.Min(output.Length, BlockSize - offset);
            if (block < spilled)
            {
                spill!.Position = address;
                spill.ReadExactly(output[..n]);
            }
            else blocks[block - spilled].AsSpan(offset, n).CopyTo(output);
            address += n;
            output = output[n..];
        }
    }

    public void Dispose() { spill?.Dispose(); blocks.Clear(); }
}
