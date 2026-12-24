namespace GRoom.Infrastructure;

/// <summary>Exponential backoff: initial, 2x, 4x, ... up to max. Not thread-safe.</summary>
public sealed class Backoff(TimeSpan initial, TimeSpan max)
{
    private TimeSpan? _next;

    public TimeSpan Next()
    {
        var delay = _next ?? initial;
        _next = delay * 2 < max ? delay * 2 : max;
        return delay;
    }

    public void Reset() => _next = null;
}
