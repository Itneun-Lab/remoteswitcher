namespace RemoteSwitcher.App.Controls;

/// <summary>
/// Reuses full-frame pixel buffers of the current picture size. A 1080p picture is 8 MB and a 4K one 33 MB,
/// so a new array per frame keeps the large object heap and the GC busy. Thread-safe.
/// </summary>
internal sealed class PicturePool
{
    private const int MaxKept = 4;

    private readonly Stack<byte[]> _free = new();
    private int _size;

    public byte[] Rent(int size)
    {
        lock (_free)
        {
            if (size != _size)
            {
                _free.Clear(); // a new picture size: the old buffers are of no use
                _size = size;
            }
            if (_free.Count > 0) return _free.Pop();
        }
        return new byte[size];
    }

    /// <summary>Keeps <paramref name="buffer"/> when it has the current size; anything else is left to the GC.</summary>
    public void Return(byte[] buffer)
    {
        lock (_free)
        {
            if (buffer.Length == _size && _free.Count < MaxKept) _free.Push(buffer);
        }
    }
}
