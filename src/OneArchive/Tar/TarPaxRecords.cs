using System.Collections;
using System.Collections.Immutable;

namespace RecursiveAI.OneArchive.Tar;

/// <summary>
/// The pax records that global headers have put in force. Every change costs the same however many records there are,
/// and the merged view can be shared by all the entries it applies to, so a large set of records is paid for once.
/// </summary>
internal sealed class TarGlobalRecords : IReadOnlyList<KeyValuePair<string, string>>
{
    // Records in the order they came. Removed ones stay until the next compaction.
    private readonly List<(long Sequence, KeyValuePair<string, string> Record)> _records = [];
    private readonly Dictionary<string, (long Since, int Records, long Size)> _keys = new(StringComparer.Ordinal);
    private long _sequence;
    private int _live;

    /// <summary>Gets the characters of the keys and values in force, plus four for each record.</summary>
    public long Size { get; private set; }

    /// <summary>Gets the last value of every key.</summary>
    public ImmutableSortedDictionary<string, string> Values { get; private set; } = ImmutableSortedDictionary.Create<string, string>(StringComparer.Ordinal);

    /// <summary>Gets <see cref="Values"/> without the keys an entry has properties for.</summary>
    public ImmutableSortedDictionary<string, string> Extras { get; private set; } = ImmutableSortedDictionary.Create<string, string>(StringComparer.Ordinal);

    public int Count => _live;

    public KeyValuePair<string, string> this[int index]
    {
        get
        {
            Compact();
            return _records[index].Record;
        }
    }

    public void Add(KeyValuePair<string, string> record, bool isExtra)
    {
        long size = record.Key.Length + record.Value.Length + 4;
        var key = _keys.TryGetValue(record.Key, out var known) ? known : (Since: _sequence, Records: 0, Size: 0L);
        _keys[record.Key] = (key.Since, key.Records + 1, key.Size + size);
        _records.Add((_sequence++, record));
        _live++;
        Size += size;
        Values = Values.SetItem(record.Key, record.Value);
        if (isExtra)
        {
            Extras = Extras.SetItem(record.Key, record.Value);
        }
    }

    public void Remove(string key)
    {
        if (!_keys.Remove(key, out var known))
        {
            return;
        }

        _live -= known.Records;
        Size -= known.Size;
        Values = Values.Remove(key);
        Extras = Extras.Remove(key);
        if (_records.Count - _live > _live)
        {
            Compact();
        }
    }

    public IEnumerator<KeyValuePair<string, string>> GetEnumerator()
    {
        Compact();
        foreach ((_, KeyValuePair<string, string> record) in _records)
        {
            yield return record;
        }
    }

    IEnumerator IEnumerable.GetEnumerator() => GetEnumerator();

    private void Compact()
    {
        if (_records.Count != _live)
        {
            _records.RemoveAll(r => !_keys.TryGetValue(r.Record.Key, out var key) || r.Sequence < key.Since);
        }
    }
}

/// <summary>An entry's own records laid over shared global ones, without copying the latter.</summary>
internal sealed class TarLayeredRecords : IReadOnlyDictionary<string, string>
{
    private readonly IReadOnlyDictionary<string, string> _shared;

    // A null value hides the shared record of that key.
    private readonly Dictionary<string, string?> _own = new(StringComparer.Ordinal);

    public TarLayeredRecords(IReadOnlyDictionary<string, string> shared, IEnumerable<KeyValuePair<string, string>> own)
    {
        _shared = shared;
        foreach (KeyValuePair<string, string> r in own)
        {
            // POSIX: a record with an empty value removes the keyword.
            _own[r.Key] = r.Value.Length == 0 ? null : r.Value;
        }

        Count = shared.Count;
        foreach ((string key, string? value) in _own)
        {
            bool under = shared.ContainsKey(key);
            Count += value is null ? (under ? -1 : 0) : (under ? 0 : 1);
        }
    }

    public int Count { get; }

    public IEnumerable<string> Keys => this.Select(static r => r.Key);

    public IEnumerable<string> Values => this.Select(static r => r.Value);

    public string this[string key] => TryGetValue(key, out string? value) ? value : throw new KeyNotFoundException($"No pax record '{key}'.");

    public bool ContainsKey(string key) => TryGetValue(key, out _);

    public bool TryGetValue(string key, [System.Diagnostics.CodeAnalysis.MaybeNullWhen(false)] out string value)
    {
        if (_own.TryGetValue(key, out string? own))
        {
            value = own;
            return own is not null;
        }

        return _shared.TryGetValue(key, out value);
    }

    public IEnumerator<KeyValuePair<string, string>> GetEnumerator()
    {
        foreach (KeyValuePair<string, string> r in _shared)
        {
            if (!_own.ContainsKey(r.Key))
            {
                yield return r;
            }
        }

        foreach ((string key, string? value) in _own)
        {
            if (value is not null)
            {
                yield return new(key, value);
            }
        }
    }

    IEnumerator IEnumerable.GetEnumerator() => GetEnumerator();
}
