namespace RemoteSwitcher.Protocol.Screen;

public readonly record struct RectI(int X, int Y, int Width, int Height);

/// <summary>
/// Finds the changed regions between two 32-bit BGRA frames by comparing fixed-size blocks.
/// Works the same for every capture method, so it does not depend on DXGI dirty rectangles.
/// </summary>
public sealed class TileDiffer
{
    private const int BytesPerPixel = 4;

    public TileDiffer(int blockSize = 64)
    {
        if (blockSize < 8) throw new ArgumentOutOfRangeException(nameof(blockSize));
        BlockSize = blockSize;
    }

    public int BlockSize { get; }

    /// <summary>
    /// Returns changed rectangles. Consecutive changed blocks in one block row are merged into one rectangle.
    /// An empty <paramref name="previous"/> (or one of another size) yields the whole frame.
    /// </summary>
    public IReadOnlyList<RectI> Diff(ReadOnlySpan<byte> previous, ReadOnlySpan<byte> current, int width, int height, int stride)
    {
        if (width <= 0 || height <= 0) return Array.Empty<RectI>();
        if (current.Length < (long)stride * height) throw new ArgumentException("Current frame buffer is too small.", nameof(current));
        if (previous.Length != current.Length) return new[] { new RectI(0, 0, width, height) };

        var result = new List<RectI>();
        int blocksX = (width + BlockSize - 1) / BlockSize;

        for (int top = 0; top < height; top += BlockSize)
        {
            int blockHeight = Math.Min(BlockSize, height - top);
            int runStart = -1;

            for (int bx = 0; bx <= blocksX; bx++)
            {
                bool changed = bx < blocksX && IsBlockChanged(previous, current, bx * BlockSize, top,
                    Math.Min(BlockSize, width - bx * BlockSize), blockHeight, stride);

                if (changed)
                {
                    if (runStart < 0) runStart = bx;
                }
                else if (runStart >= 0)
                {
                    int left = runStart * BlockSize;
                    int right = Math.Min(bx * BlockSize, width);
                    result.Add(new RectI(left, top, right - left, blockHeight));
                    runStart = -1;
                }
            }
        }

        return result;
    }

    private static bool IsBlockChanged(ReadOnlySpan<byte> previous, ReadOnlySpan<byte> current, int left, int top, int blockWidth, int blockHeight, int stride)
    {
        int rowBytes = blockWidth * BytesPerPixel;
        for (int y = top; y < top + blockHeight; y++)
        {
            int offset = y * stride + left * BytesPerPixel;
            if (!previous.Slice(offset, rowBytes).SequenceEqual(current.Slice(offset, rowBytes)))
                return true;
        }
        return false;
    }
}
