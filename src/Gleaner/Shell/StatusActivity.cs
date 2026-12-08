namespace Gleaner.Shell;

/// <summary>
/// Running activities shown on the left of the status bar (text + progress). Begin/Dispose happen on the UI thread;
/// <see cref="StatusActivity.Report"/> may be called from any thread (the status timer picks up the latest value).
/// </summary>
internal sealed class ActivityTracker
{
    private readonly List<StatusActivity> _active = new();

    /// <summary>
    /// Raised on the UI thread when an activity has ended. A new activity is shown by the next status timer tick (a short
    /// one never flickers into view), but an ended one must not stay on the status bar until then.
    /// </summary>
    public event EventHandler? Ended;

    public StatusActivity Begin(string text)
    {
        var activity = new StatusActivity(this, text);
        _active.Add(activity);
        return activity;
    }

    /// <summary>The most recently started activity that is still running, or null.</summary>
    public StatusActivity? Current => _active.Count == 0 ? null : _active[^1];

    internal void End(StatusActivity activity)
    {
        if (_active.Remove(activity)) Ended?.Invoke(this, EventArgs.Empty);
    }
}

internal sealed class StatusActivity : IDisposable
{
    private readonly ActivityTracker _owner;
    private volatile ActivityState _state;
    private bool _disposed;

    internal StatusActivity(ActivityTracker owner, string text)
    {
        _owner = owner;
        _state = new ActivityState(text, 0, 0);
    }

    public ActivityState State => _state;

    /// <summary>Sets text and progress; <paramref name="total"/> &lt;= 0 means unknown (marquee).</summary>
    public void Report(string text, long done = 0, long total = 0) => _state = new ActivityState(text, done, total);

    public void Dispose()
    {
        if (_disposed) return;
        _disposed = true;
        _owner.End(this);
    }
}

internal sealed record ActivityState(string Text, long Done, long Total);

/// <summary>An <see cref="IProgress{T}"/> that runs the handler synchronously on the reporting thread.</summary>
internal sealed class InlineProgress<T> : IProgress<T>
{
    private readonly Action<T> _handler;

    public InlineProgress(Action<T> handler) => _handler = handler;

    public void Report(T value) => _handler(value);
}
