namespace RemoteSwitcher.Protocol.Messages;

internal static class BinaryHelpers
{
    public static void WriteBytes(BinaryWriter w, byte[] data)
    {
        w.Write(data.Length);
        w.Write(data);
    }

    public static byte[] ReadBytes(BinaryReader r)
    {
        int length = r.ReadInt32();
        if (length < 0 || length > ProtocolConstants.MaxMessageSize || length > Remaining(r))
            throw new InvalidDataException($"Invalid byte array length {length}.");
        byte[] data = r.ReadBytes(length);
        if (data.Length != length) throw new EndOfStreamException();
        return data;
    }

    /// <summary>
    /// An item count. Every item takes at least one byte, so a count beyond the bytes left is rejected before
    /// the caller allocates an array for it.
    /// </summary>
    public static int ReadCount(BinaryReader r, int max)
    {
        int count = r.ReadInt32();
        if (count < 0 || count > max || count > Remaining(r)) throw new InvalidDataException($"Invalid item count {count}.");
        return count;
    }

    private static long Remaining(BinaryReader r) =>
        r.BaseStream.CanSeek ? r.BaseStream.Length - r.BaseStream.Position : long.MaxValue;

    public static void WriteNullableString(BinaryWriter w, string? value)
    {
        w.Write(value != null);
        if (value != null) w.Write(value);
    }

    public static string? ReadNullableString(BinaryReader r) => r.ReadBoolean() ? r.ReadString() : null;

    public static Guid ReadGuid(BinaryReader r)
    {
        byte[] bytes = r.ReadBytes(16);
        if (bytes.Length != 16) throw new EndOfStreamException();
        return new Guid(bytes);
    }
}
