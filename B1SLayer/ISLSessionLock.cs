using System;
using System.Threading;
using System.Threading.Tasks;

using Microsoft.Extensions.Caching.Distributed;

namespace B1SLayer;

/// <summary>
///     A lock held while logging in to a session, for applications that share a session between processes through an
///     <see cref="IDistributedCache" />. Implemented by the application on top of its distributed lock, and set through
///     <see cref="SLConnectionOptions.SessionLock" /> or <see cref="B1SLayerSettings.SessionLock" />.
/// </summary>
/// <remarks>
///     <para>
///         The connections of one process sharing a session already log in one at a time, and a connection waiting for
///         its turn uses the session another one obtained instead of logging in again. This lock extends that to the
///         connections of other processes and servers, which would otherwise each log in when they find no session at
///         the same moment. It isn't needed when a single process uses the session.
///     </para>
///     <para>
///         The lock only avoids redundant logins and is never required for a request to succeed, so an implementation
///         should wait for a limited time and return null when it can't acquire the lock, which lets the login proceed
///         without it. A connection also proceeds without the lock when waiting for its turn in the process and then for
///         the lock takes longer than its <see cref="SLConnectionOptions.DefaultRequestTimeout" />, in which case a lock
///         acquired later is released right away.
///     </para>
///     <para>
///         An exception thrown while acquiring the lock fails the login and the request that needed it, and is reported
///         to the <see cref="SLConnection.OnError(System.Func{SLCallContext,System.Threading.Tasks.Task})" /> handlers.
///         One thrown while releasing it is ignored, as the login has its outcome by then.
///     </para>
///     <para>
///         The lock doesn't have to be reentrant. A connection acquires it only in its turn among the connections of
///         the process, and a call event handler that needs the session of the login it runs in logs in without it.
///     </para>
/// </remarks>
public interface ISLSessionLock
{
    /// <summary>
    ///     Acquires the lock for a login to the given session.
    /// </summary>
    /// <param name="sessionCacheKey">
    ///     The <see cref="SLConnection.SessionCacheKey" /> of the session, which identifies it across every process
    ///     sharing the cache. A lock kept in the same store as the cache must derive a name of its own from it, such
    ///     as by adding a prefix, or it would overwrite the session stored under this key.
    /// </param>
    /// <param name="cancellationToken">
    ///     A token to stop waiting for the lock, cancelled by the caller of the request or when the connection proceeds
    ///     without the lock.
    /// </param>
    /// <returns>
    ///     A handle that releases the lock when disposed, or null when the lock couldn't be acquired and the login
    ///     should proceed without it.
    /// </returns>
    Task<IAsyncDisposable?> AcquireAsync(string sessionCacheKey, CancellationToken cancellationToken = default);
}
