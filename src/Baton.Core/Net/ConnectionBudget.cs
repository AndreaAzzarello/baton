namespace Baton.Core.Net;

/// <summary>
/// How many connections all downloads together may hold open to one server (scheme, host and port). A connection
/// takes a permit before it starts and gives it back when it ends, or when it only waits (a Retry-After). Every
/// download that runs gets at least one permit; the rest is shared in equal parts. A download without a permit
/// waits in order of arrival, so none is left out.
/// </summary>
public sealed class ConnectionBudget(Func<int> capPerHost)
{
    private readonly object _gate = new();
    private readonly Dictionary<string, HostState> _hosts = [];

    /// <summary>The key of a server: scheme, host and port, lower case.</summary>
    public static string KeyOf(string url) =>
        Uri.TryCreate(url, UriKind.Absolute, out var uri) ? $"{uri.Scheme}://{uri.IdnHost}:{uri.Port}".ToLowerInvariant() : url;

    /// <summary>Permits in use for a server, and requests waiting for one.</summary>
    public (int Used, int Waiting) Snapshot(string host)
    {
        lock (_gate)
            return _hosts.TryGetValue(host, out var state) ? (state.Used, state.Queue.Count) : (0, 0);
    }

    /// <summary>True while a request of this owner waits for a permit.</summary>
    public bool IsWaiting(object owner)
    {
        lock (_gate)
            return _hosts.Values.Any(state => state.Queue.Any(w => ReferenceEquals(w.Owner, owner)));
    }

    /// <summary>
    /// True when another download waits for this server below its equal share and this owner holds more than its share: the owner
    /// should give a permit back at the next safe moment (the permit then goes to the one that waits).
    /// </summary>
    public bool ShouldYield(string host, object owner)
    {
        lock (_gate)
        {
            if (!_hosts.TryGetValue(host, out var state) || state.Queue.Count == 0)
                return false;
            var held = state.Held.GetValueOrDefault(owner);
            if (held <= 1)
                return false;
            var owners = new HashSet<object>(state.Held.Keys, ReferenceEqualityComparer.Instance);
            foreach (var waiting in state.Queue)
                owners.Add(waiting.Owner);
            var share = Math.Max(1, Math.Max(1, capPerHost()) / owners.Count);
            // Only for an owner that waits below its share: one that already has its share and merely wants more does not
            // make the others restart their connections for nothing.
            return held > share && state.Queue.Any(w => !ReferenceEquals(w.Owner, owner) && state.Held.GetValueOrDefault(w.Owner) < share);
        }
    }

    /// <summary>Takes a permit for a server, waiting (without any timeout) while the server's cap is reached.</summary>
    public async Task<ConnectionPermit> AcquireAsync(string host, object owner, CancellationToken ct)
    {
        ct.ThrowIfCancellationRequested();
        var waiter = new Waiter(host, owner);
        var granted = new List<Waiter>();
        lock (_gate)
        {
            if (!_hosts.TryGetValue(host, out var state))
                _hosts[host] = state = new HostState();
            state.Queue.AddLast(waiter.Node);
            Pump(state, granted);
        }
        Complete(granted);

        ConnectionPermit permit;
        if (waiter.Result.Task.IsCompleted)
        {
            permit = waiter.Result.Task.Result;
        }
        else
        {
            await using var registration = ct.Register(static state => ((Action)state!)(), () => Cancel(waiter));
            permit = await waiter.Result.Task;
        }

        if (ct.IsCancellationRequested)
        {
            permit.Dispose(); // granted at the very moment of the cancellation
            ct.ThrowIfCancellationRequested();
        }
        return permit;
    }

    /// <summary>
    /// Takes a permit only if one is free right now and nobody waits for the server (so nobody is passed over); null otherwise.
    /// Never waits: for a connection that may as well be made later.
    /// </summary>
    public ConnectionPermit? TryAcquire(string host, object owner)
    {
        lock (_gate)
        {
            if (!_hosts.TryGetValue(host, out var state))
                _hosts[host] = state = new HostState();
            if (state.Used >= Math.Max(1, capPerHost()) || state.Queue.Count > 0)
            {
                Forget(host);
                return null;
            }
            state.Used++;
            state.Held[owner] = state.Held.GetValueOrDefault(owner) + 1;
            return new ConnectionPermit(this, host, owner);
        }
    }

    /// <summary>Looks again at the waiting requests after the cap changed.</summary>
    public void Refresh()
    {
        var granted = new List<Waiter>();
        lock (_gate)
            foreach (var state in _hosts.Values)
                Pump(state, granted);
        Complete(granted);
    }

    private void Cancel(Waiter waiter)
    {
        bool removed;
        lock (_gate)
        {
            removed = waiter.Node.List is not null;
            if (removed)
            {
                waiter.Node.List!.Remove(waiter.Node);
                Forget(waiter.Host);
            }
        }
        if (removed)
            waiter.Result.TrySetCanceled();
    }

    private void Release(string host, object owner)
    {
        var granted = new List<Waiter>();
        lock (_gate)
        {
            if (!_hosts.TryGetValue(host, out var state))
                return;
            state.Used--;
            if (state.Held[owner] <= 1)
                state.Held.Remove(owner);
            else
                state.Held[owner]--;
            Pump(state, granted);
            Forget(host);
        }
        Complete(granted);
    }

    /// <summary>Gives free permits to the waiting requests: the first whose owner is under its equal share, else the first.</summary>
    private void Pump(HostState state, List<Waiter> granted)
    {
        var cap = Math.Max(1, capPerHost());
        while (state.Used < cap && state.Queue.First is not null)
        {
            var owners = new HashSet<object>(state.Held.Keys, ReferenceEqualityComparer.Instance);
            foreach (var waiting in state.Queue)
                owners.Add(waiting.Owner);
            var share = Math.Max(1, cap / owners.Count);

            var chosen = state.Queue.First!;
            for (var node = state.Queue.First; node is not null; node = node.Next)
                if (state.Held.GetValueOrDefault(node.Value.Owner) < share)
                {
                    chosen = node;
                    break;
                }

            state.Queue.Remove(chosen);
            state.Used++;
            state.Held[chosen.Value.Owner] = state.Held.GetValueOrDefault(chosen.Value.Owner) + 1;
            granted.Add(chosen.Value);
        }
    }

    private void Forget(string host)
    {
        if (_hosts.TryGetValue(host, out var state) && state.Used == 0 && state.Queue.Count == 0)
            _hosts.Remove(host);
    }

    private void Complete(List<Waiter> granted)
    {
        foreach (var waiter in granted)
            waiter.Result.TrySetResult(new ConnectionPermit(this, waiter.Host, waiter.Owner));
    }

    private sealed class HostState
    {
        public int Used;
        public readonly Dictionary<object, int> Held = new(ReferenceEqualityComparer.Instance);
        public readonly LinkedList<Waiter> Queue = new();
    }

    private sealed class Waiter
    {
        public Waiter(string host, object owner)
        {
            Host = host;
            Owner = owner;
            Node = new LinkedListNode<Waiter>(this);
        }

        public string Host { get; }
        public object Owner { get; }
        public LinkedListNode<Waiter> Node { get; }
        public TaskCompletionSource<ConnectionPermit> Result { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
    }

    /// <summary>A permit; disposing it more than once gives it back once.</summary>
    public sealed class ConnectionPermit : IDisposable
    {
        private readonly ConnectionBudget _budget;
        private readonly string _host;
        private readonly object _owner;
        private int _released;

        internal ConnectionPermit(ConnectionBudget budget, string host, object owner)
        {
            _budget = budget;
            _host = host;
            _owner = owner;
        }

        public void Dispose()
        {
            if (Interlocked.Exchange(ref _released, 1) == 0)
                _budget.Release(_host, _owner);
        }
    }
}
