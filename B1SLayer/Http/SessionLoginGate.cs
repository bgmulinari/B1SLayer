using System;
using System.Collections.Generic;
using System.Threading;
using System.Threading.Tasks;

namespace B1SLayer;

/// <summary>
///     Lets one caller at a time log in to a session, among every connection of the process that uses it.
/// </summary>
/// <remarks>
///     A session is identified by its cache key alone, so connections given cache instances of their own for the same
///     store take turns as well. A gate exists only while it is held or waited for, which keeps a process that creates
///     many connections, or connections with a key of their own, from accumulating them.
/// </remarks>
internal sealed class SessionLoginGate
{
    private static readonly Dictionary<string, SessionLoginGate> Gates = new(StringComparer.Ordinal);

    // The turns held by the async flow that is running, innermost first
    private static readonly AsyncLocal<Turn?> CurrentTurn = new();

    private readonly SemaphoreSlim _semaphore = new(1, 1);
    private readonly string _sessionCacheKey;

    // Guarded by the lock on Gates
    private int _leases;

    private SessionLoginGate(string sessionCacheKey)
    {
        _sessionCacheKey = sessionCacheKey;
    }

    /// <summary>
    ///     Waits for the turn to log in to the session with the given cache key.
    /// </summary>
    /// <param name="sessionCacheKey">
    ///     The key of the session in the cache.
    /// </param>
    /// <param name="cancellationToken">
    ///     A token to stop waiting.
    /// </param>
    /// <returns>
    ///     The turn, which ends when disposed.
    /// </returns>
    public static async Task<Turn> EnterAsync(string sessionCacheKey, CancellationToken cancellationToken)
    {
        if (sessionCacheKey == null)
        {
            throw new ArgumentNullException(nameof(sessionCacheKey));
        }

        var gate = Lease(sessionCacheKey);

        try
        {
            await gate._semaphore.WaitAsync(cancellationToken).ConfigureAwait(false);
        }
        catch
        {
            gate.Return();
            throw;
        }

        return new Turn(gate);
    }

    /// <summary>
    ///     Whether the async flow that is running holds the turn of the given session, as the call event handlers of a
    ///     login do. Waiting for the turn there would be waiting for itself.
    /// </summary>
    public static bool IsHeldByCurrentFlow(string sessionCacheKey)
    {
        for (var turn = CurrentTurn.Value; turn != null; turn = turn.Outer)
        {
            if (turn.IsHeld && string.Equals(turn.SessionCacheKey, sessionCacheKey, StringComparison.Ordinal))
            {
                return true;
            }
        }

        return false;
    }

    /// <summary>
    ///     Whether the session with the given cache key has a gate, meaning a login is in progress or waited for.
    /// </summary>
    internal static bool IsInUse(string sessionCacheKey)
    {
        lock (Gates)
        {
            return Gates.ContainsKey(sessionCacheKey);
        }
    }

    private static SessionLoginGate Lease(string sessionCacheKey)
    {
        lock (Gates)
        {
            if (!Gates.TryGetValue(sessionCacheKey, out var gate))
            {
                gate = new SessionLoginGate(sessionCacheKey);
                Gates.Add(sessionCacheKey, gate);
            }

            gate._leases++;
            return gate;
        }
    }

    private void Return()
    {
        lock (Gates)
        {
            if (--_leases > 0)
            {
                return;
            }

            Gates.Remove(_sessionCacheKey);
        }

        // Nobody holds or waits for the semaphore anymore, and a later caller gets a new gate
        _semaphore.Dispose();
    }

    /// <summary>
    ///     The turn of a caller to log in.
    /// </summary>
    internal sealed class Turn : IDisposable
    {
        private SessionLoginGate? _gate;

        internal Turn(SessionLoginGate gate)
        {
            _gate = gate;
            SessionCacheKey = gate._sessionCacheKey;
        }

        internal string SessionCacheKey { get; }

        internal Turn? Outer { get; private set; }

        internal bool IsHeld => Volatile.Read(ref _gate) != null;

        /// <summary>
        ///     Makes the turn known to everything the calling method goes on to call, see
        ///     <see cref="IsHeldByCurrentFlow" />. Must be called by the method holding the turn itself and not by an
        ///     async method it awaits, whose changes to the flow end with it.
        /// </summary>
        public void FlowToCallees()
        {
            Outer = CurrentTurn.Value;
            CurrentTurn.Value = this;
        }

        public void Dispose()
        {
            // Work started during the turn and left running keeps seeing it, which is why it is also marked as over
            if (Interlocked.Exchange(ref _gate, null) is not { } gate)
            {
                return;
            }

            gate._semaphore.Release();
            gate.Return();
        }
    }
}
