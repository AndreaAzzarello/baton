namespace Baton.Core.Net;

/// <summary>
/// How many connections one download wants right now. It starts with a few, tries the user's number (the most it may use) and
/// keeps it unless the numbers say the extra connections do harm. In doubt the user's number stands.
/// <list type="bullet">
/// <item>Start: <c>Start</c> connections. When each has delivered <see cref="WarmBytes"/> (the slow start of a new TCP connection is
/// over) the speed of the whole download is measured over <c>Window</c>; then the target doubles (up to the maximum).</item>
/// <item>The speed is measured again over a window that opens when every added connection has delivered <see cref="WarmBytes"/> and
/// at least <c>MinEvaluationDelay</c> has passed (the later of the two, so the slow start of the new ones is not read as a loss).
/// A fall below <c>DropBelow</c> of the earlier speed takes the target back; less than <c>MinGain</c> per added connection keeps the
/// reached value and ends the climb; more goes on climbing.</item>
/// <item>A 429, or a 503, met by an added connection before it delivered anything ends the climb at the connections that deliver.</item>
/// <item>A measure that could not be taken (a connection that never warmed up within the timeout) compares nothing: the climb goes on.</item>
/// </list>
/// Pure: time and counters come in as arguments, so the policy is tested without clocks.
/// </summary>
public sealed class ConnectionRamp
{
    public const long WarmBytes = 256 * 1024;

    private readonly object _gate = new();
    private readonly double _window;
    private readonly double _minEvaluationDelay;
    private readonly double _baseTimeout;
    private readonly double _evaluationTimeout;
    private readonly double _minGain;
    private readonly double _dropBelow;

    private long[] _baseline = [];
    private bool _started;
    private bool _evaluating;
    private bool _windowOpen;
    private bool _warm;
    private double _stepStart;
    private double _windowStart;
    private long _windowBytes;
    private double? _earlierSpeed;
    private int _lo;
    private int _hi;
    private int _previousTarget;

    public ConnectionRamp(int maximum, int start = 4, double window = 0.1, double minEvaluationDelay = 1.0, double baseTimeout = 3.0,
        double evaluationTimeout = 4.0, double minGain = 0.10, double dropBelow = 0.95)
    {
        Maximum = Math.Max(1, maximum);
        Start = Math.Clamp(start, 1, Maximum);
        Target = Start;
        _hi = Start;
        _window = window;
        _minEvaluationDelay = minEvaluationDelay;
        _baseTimeout = baseTimeout;
        _evaluationTimeout = evaluationTimeout;
        _minGain = minGain;
        _dropBelow = dropBelow;
        Done = Start >= Maximum;
    }

    public int Maximum { get; }

    public int Start { get; }

    public int Target { get; private set; }

    /// <summary>The climb is over (the target will not change any more).</summary>
    public bool Done { get; private set; }

    /// <summary>Looks at the counters; <paramref name="now"/> in seconds, <paramref name="workerBytes"/> the bytes each connection slot delivered so far.</summary>
    public void Sample(double now, long totalBytes, ReadOnlySpan<long> workerBytes)
    {
        lock (_gate)
        {
            if (Done)
                return;
            if (!_started)
            {
                _started = true;
                _stepStart = now;
                _baseline = new long[Maximum];
            }

            if (!_windowOpen)
            {
                var elapsed = now - _stepStart;
                var warm = true;
                for (var i = _lo; i < _hi && i < workerBytes.Length; i++)
                    warm &= workerBytes[i] - _baseline[i] >= WarmBytes;
                var delay = _evaluating ? _minEvaluationDelay : 0;
                var timeout = _evaluating ? _evaluationTimeout : _baseTimeout;
                if ((warm && elapsed >= delay) || elapsed >= timeout)
                {
                    _warm = warm;
                    _windowOpen = true;
                    _windowStart = now;
                    _windowBytes = totalBytes;
                }
                return;
            }

            var length = now - _windowStart;
            if (length < _window)
                return;
            Conclude(now, (totalBytes - _windowBytes) / length, workerBytes);
        }
    }

    /// <summary>
    /// An added connection was refused (429 or 503) before it delivered anything: the climb ends at the connections that deliver
    /// (<paramref name="delivering"/>, at least one, at most the current target).
    /// </summary>
    public void Refused(int delivering)
    {
        lock (_gate)
        {
            if (Done)
                return;
            Target = Math.Clamp(delivering, 1, Target);
            Done = true;
        }
    }

    private void Conclude(double now, double speed, ReadOnlySpan<long> workerBytes)
    {
        _windowOpen = false;
        if (!_evaluating)
        {
            _earlierSpeed = _warm ? speed : null;
            Step(now, workerBytes);
            return;
        }

        var added = _hi - _lo;
        if (_earlierSpeed is { } earlier && _warm)
        {
            if (speed < earlier * _dropBelow)
            {
                Target = _previousTarget; // a real fall: the user's number does harm here
                Done = true;
                return;
            }
            if (speed < earlier * (1 + _minGain * added))
            {
                Done = true; // not worth more, not harmful: stay where we are
                return;
            }
        }

        _earlierSpeed = _warm ? speed : null;
        if (Target >= Maximum)
        {
            Done = true;
            return;
        }
        Step(now, workerBytes);
    }

    private void Step(double now, ReadOnlySpan<long> workerBytes)
    {
        if (Target >= Maximum)
        {
            Done = true;
            return;
        }
        _previousTarget = Target;
        Target = Math.Min(Maximum, Target * 2);
        _lo = _previousTarget;
        _hi = Target;
        _evaluating = true;
        _stepStart = now;
        for (var i = 0; i < _baseline.Length && i < workerBytes.Length; i++)
            _baseline[i] = workerBytes[i];
    }
}
