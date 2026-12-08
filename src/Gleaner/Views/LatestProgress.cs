namespace Gleaner.Views;

/// <summary>
/// An <see cref="IProgress{T}"/> that only remembers the latest value; the UI polls it with a timer. Unlike
/// <see cref="Progress{T}"/> it never floods the message queue when the reporter calls it for every item.
/// Thread-safe.
/// </summary>
internal sealed class LatestProgress<T> : IProgress<T>
{
    private readonly Lock _lock = new();
    private T? _value;
    private bool _hasValue;

    public void Report(T value)
    {
        lock (_lock)
        {
            _value = value;
            _hasValue = true;
        }
    }

    /// <summary>Returns the value reported since the last call, if any.</summary>
    public bool TryTake(out T value)
    {
        lock (_lock)
        {
            value = _value!;
            bool had = _hasValue;
            _hasValue = false;
            return had;
        }
    }

    public void Reset()
    {
        lock (_lock)
        {
            _value = default;
            _hasValue = false;
        }
    }
}
