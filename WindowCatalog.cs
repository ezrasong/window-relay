namespace WindowRelay;

// One opaque ID per eligible window, scoped to this connection. Local titles,
// paths, handles and process IDs never appear in an Alt+Tab announcement.
internal sealed record WindowEntry(Guid Token, Offer Offer)
{
    public const int Capacity = 24;
    public const int MaxBytes = 1 + Capacity * (18 + Offer.Limit);

    public static byte[] Encode(IEnumerable<WindowEntry> entries)
    {
        var rows = entries.ToArray();
        if (rows.Length > Capacity) throw new InvalidDataException();
        using var stream = new MemoryStream();
        using var writer = new BinaryWriter(stream);
        writer.Write((byte)rows.Length);
        foreach (var row in rows)
        {
            writer.Write(row.Token.ToByteArray());
            var bytes = row.Offer.Pack();
            writer.Write((ushort)bytes.Length);
            writer.Write(bytes);
        }
        return stream.ToArray();
    }

    public static WindowEntry[] Decode(ReadOnlySpan<byte> data)
    {
        if (data.IsEmpty || data[0] > Capacity) throw new InvalidDataException();
        var entries = new WindowEntry[data[0]];
        var seen = new HashSet<Guid>();
        data = data[1..];
        for (int i = 0; i < entries.Length; i++)
        {
            if (data.Length < 18) throw new InvalidDataException();
            var token = new Guid(data[..16]);
            int size = System.Buffers.Binary.BinaryPrimitives.ReadUInt16LittleEndian(data[16..]);
            if (token == Guid.Empty || !seen.Add(token) || size > Offer.Limit || data.Length < 18 + size)
                throw new InvalidDataException();
            entries[i] = new(token, Offer.Read(data.Slice(18, size).ToArray()));
            data = data[(18 + size)..];
        }
        if (!data.IsEmpty) throw new InvalidDataException();
        return entries;
    }
}

internal sealed class WindowCatalog
{
    readonly Dictionary<WindowKey, Guid> entries = [];
    public bool All { get; private set; }
    public bool Enabled => All || entries.Count != 0;
    public bool Contains(WindowKey key) => entries.ContainsKey(key);
    public void SetAll(bool all)
    {
        All = all;
        entries.Clear();
    }
    public void Toggle(WindowKey key)
    {
        if (All || entries.Remove(key)) return;
        if (entries.Count < WindowEntry.Capacity) entries.Add(key, Guid.NewGuid());
    }
    public WindowKey? Resolve(Guid token) => entries.FirstOrDefault(e => e.Value == token).Key;

    public WindowEntry[] Refresh(IEnumerable<WindowKey> windows, bool control)
    {
        var eligible = windows.ToHashSet();
        foreach (var key in entries.Keys.Where(k => !eligible.Contains(k)).ToArray()) entries.Remove(key);
        if (All)
            foreach (var key in eligible)
            {
                if (entries.Count == WindowEntry.Capacity) break;
                if (!entries.ContainsKey(key)) entries.Add(key, Guid.NewGuid());
            }
        return entries.Select(e => new WindowEntry(e.Value, new(e.Key.App, control))).ToArray();
    }
}
