namespace RecursiveAI.OneCompress.Ppmd;

/// <summary>
/// Which parts of a model's memory have been written, so that memory handed on to another model can be cleared at a cost that follows
/// the data decoded, not the size of the model. A model writes in three places: text, growing up from the bottom; units taken from the
/// low end, between the lowest the units area has started and the highest the low pointer has been (plus one unit for the guard
/// written at that pointer); and units taken from the high end, down to the lowest the high pointer has been.
/// </summary>
internal struct PpmdWritten
{
    private int _textEnd;
    private int _lowStart;
    private int _lowEnd;
    private int _highStart;

    public PpmdWritten()
    {
        _lowStart = _highStart = int.MaxValue;
    }

    /// <summary>Text was written below <paramref name="end"/>.</summary>
    public void Text(int end) => _textEnd = Math.Max(_textEnd, end);

    /// <summary>The units area now starts at <paramref name="start"/>.</summary>
    public void UnitsStart(int start) => _lowStart = Math.Min(_lowStart, start);

    /// <summary>The two allocation pointers; call before they are moved back and before clearing.</summary>
    public void Pointers(int low, int high)
    {
        _lowEnd = Math.Max(_lowEnd, low);
        _highStart = Math.Min(_highStart, high);
    }

    /// <summary>Zeroes everything written to <paramref name="memory"/>, a model that ends at <paramref name="end"/>.</summary>
    public readonly void Clear(byte[] memory, int end)
    {
        memory.AsSpan(0, _textEnd).Clear();
        memory.AsSpan(_lowStart, Math.Min(_lowEnd + PpmdTables.UnitSize, end) - _lowStart).Clear();
        memory.AsSpan(_highStart, end - _highStart).Clear();
    }
}
