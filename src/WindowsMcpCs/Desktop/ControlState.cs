namespace WindowsMcpCs.Desktop;

/// <summary>
/// Desktop-control ownership, simplified from the Python fork: an outer
/// call that needs control takes ownership, Batch holds it across steps,
/// and it is released immediately when the outer call ends. Consent
/// overlay/countdown of the Python version is not reproduced; see README
/// limitations. State is reported honestly by ControlStatus.
/// </summary>
public sealed class ControlState
{
    private readonly object _gate = new();
    private int _depth;
    public DateTimeOffset? Since { get; private set; }

    public bool Held { get { lock (_gate) return _depth > 0; } }

    public IDisposable Acquire()
    {
        lock (_gate)
        {
            if (_depth == 0) Since = DateTimeOffset.Now;
            _depth++;
        }
        return new Releaser(this);
    }

    public void ForceRelease()
    {
        lock (_gate) { _depth = 0; Since = null; }
    }

    private sealed class Releaser(ControlState owner) : IDisposable
    {
        private bool _done;
        public void Dispose()
        {
            if (_done) return;
            _done = true;
            lock (owner._gate)
            {
                owner._depth = Math.Max(0, owner._depth - 1);
                if (owner._depth == 0) owner.Since = null;
            }
        }
    }
}
