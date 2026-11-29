namespace AntigravityQuotaTray.Services;

internal sealed class QuotaPollSchedule
{
    private TimeSpan _nextDue;
    private TimeSpan? _lastStarted;

    public bool IsRunning { get; private set; }

    public bool TryStart(TimeSpan now, TimeSpan interval)
    {
        if (IsRunning || now < _nextDue)
        {
            return false;
        }

        IsRunning = true;
        _lastStarted = now;
        _nextDue = now + interval;
        return true;
    }

    public void Complete() => IsRunning = false;

    public void BringForward(TimeSpan due)
    {
        if (due < _nextDue)
        {
            _nextDue = due;
        }
    }

    public void ChangeInterval(TimeSpan interval)
    {
        if (_lastStarted is { } started)
        {
            _nextDue = started + interval;
        }
    }

    public void RequestOnOpen(TimeSpan now, TimeSpan cooldown)
    {
        if (!IsRunning && (_lastStarted is not { } started || now - started >= cooldown))
        {
            BringForward(now);
        }
    }
}
