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
///     many connections, or connections with a key of their own, from accumulating them. That is also why a failed login
///     is only known to those that were waiting while it failed, and never to a caller that comes later.
/// </remarks>
internal sealed class SessionLoginGate
{
    private static readonly Dictionary<string, SessionLoginGate> Gates = new(StringComparer.Ordinal);

    // The turns held by the async flow that is running, innermost first
    private static readonly AsyncLocal<Turn?> CurrentTurn = new();

    private readonly SemaphoreSlim _semaphore = new(1, 1);
    private readonly string _sessionCacheKey;

    // The turn that is held and those waited for. Guarded by the lock on Gates
    private readonly List<Turn> _turns = [];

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
    /// <param name="acceptsFailure">
    ///     Whether the caller takes the failure of a login it waited for as its own, given the connection that login was
    ///     made by and how it failed. Null for a caller that always acts on its turn.
    /// </param>
    /// <returns>
    ///     The turn, which ends when disposed.
    /// </returns>
    public static async Task<Turn> EnterAsync(string sessionCacheKey, CancellationToken cancellationToken, Func<SLConnection, SharedLoginFailure, bool>? acceptsFailure = null)
    {
        if (sessionCacheKey == null)
        {
            throw new ArgumentNullException(nameof(sessionCacheKey));
        }

        var (gate, turn) = Lease(sessionCacheKey, acceptsFailure);

        try
        {
            await gate._semaphore.WaitAsync(cancellationToken).ConfigureAwait(false);
        }
        catch
        {
            gate.Return(turn);
            throw;
        }

        return turn;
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

    private static (SessionLoginGate Gate, Turn Turn) Lease(string sessionCacheKey, Func<SLConnection, SharedLoginFailure, bool>? acceptsFailure)
    {
        lock (Gates)
        {
            if (!Gates.TryGetValue(sessionCacheKey, out var gate))
            {
                gate = new SessionLoginGate(sessionCacheKey);
                Gates.Add(sessionCacheKey, gate);
            }

            var turn = new Turn(gate, acceptsFailure);
            gate._turns.Add(turn);
            return (gate, turn);
        }
    }

    private void Return(Turn turn)
    {
        lock (Gates)
        {
            _turns.Remove(turn);

            if (_turns.Count > 0)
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
        private readonly Func<SLConnection, SharedLoginFailure, bool>? _acceptsFailure;
        private SessionLoginGate? _gate;

        internal Turn(SessionLoginGate gate, Func<SLConnection, SharedLoginFailure, bool>? acceptsFailure)
        {
            _gate = gate;
            _acceptsFailure = acceptsFailure;
            SessionCacheKey = gate._sessionCacheKey;
        }

        internal string SessionCacheKey { get; }

        internal Turn? Outer { get; private set; }

        internal bool IsHeld => Volatile.Read(ref _gate) != null;

        /// <summary>
        ///     Gets the failure of the login this turn was waited for, or null when there was none to take over.
        /// </summary>
        public SharedLoginFailure? Failure { get; private set; }

        /// <summary>
        ///     Hands the failure of the login made in this turn to those waiting right now that accept it. Each gets the
        ///     first one it accepts, so a login of a connection it has nothing to do with doesn't replace it.
        /// </summary>
        public void ShareFailure(SLConnection connection, SharedLoginFailure failure)
        {
            if (Volatile.Read(ref _gate) is not { } gate)
            {
                return;
            }

            lock (Gates)
            {
                foreach (var turn in gate._turns)
                {
                    if (!ReferenceEquals(turn, this) && turn.Failure == null && turn._acceptsFailure?.Invoke(connection, failure) == true)
                    {
                        turn.Failure = failure;
                    }
                }
            }
        }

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
            gate.Return(this);
        }
    }
}
