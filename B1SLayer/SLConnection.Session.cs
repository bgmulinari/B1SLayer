using System;
using System.Linq;
using System.Net.Http;
using System.Net.Security;
using System.Security.Cryptography.X509Certificates;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;

using Microsoft.Extensions.Caching.Distributed;

namespace B1SLayer;

public partial class SLConnection
{
    private readonly Func<string, string>? _getServiceLayerConnectionContext;
    private readonly object? _providedTransport;
    private readonly Func<HttpRequestMessage, X509Certificate2?, X509Chain?, SslPolicyErrors, bool>? _serverCertificateValidationCallback;
    private readonly bool _validateServerCertificate;
    private readonly int _ssoSessionTimeout;
    private SLLoginResponse _loginResponse = new();
    private SessionCookieCacheEntry? _sessionCookieCache;

    /// <summary>
    ///     Performs a POST Login request with the provided information, regardless of the current session state.
    /// </summary>
    /// <remarks>
    ///     <para>
    ///         Manually performing the Login is often unnecessary because it will be performed automatically anyway whenever
    ///         needed.
    ///     </para>
    ///     <para>
    ///         A login always concerns the session account and never carries an access token. On a connection that also has
    ///         session credentials it doesn't change which identity requests run with, which remains up to
    ///         <see cref="SLConnectionOptions.IdentityResolver" />. An access token can't be exchanged for a session.
    ///     </para>
    /// </remarks>
    /// <exception cref="InvalidOperationException">
    ///     This connection authenticates with access tokens and has no session credentials.
    /// </exception>
    /// <param name="cancellationToken">
    ///     A token to cancel the asynchronous operation.
    /// </param>
    public async Task<SLLoginResponse> LoginAsync(CancellationToken cancellationToken = default)
    {
        await ExecuteLoginAsync(cancellationToken: cancellationToken).ConfigureAwait(false);
        return LoginResponse;
    }

    /// <summary>
    ///     Logs in to the Service Layer, one caller at a time per session.
    /// </summary>
    /// <remarks>
    ///     <para>
    ///         The connections using a session take turns, in this process through the <see cref="SessionLoginGate" />
    ///         and across processes through the <see cref="SessionLock" />, when there is one. A caller that only
    ///         needs a session uses the one another caller obtained in the meantime instead of logging in again, or
    ///         fails with it when that login failed and its own would have been the same.
    ///     </para>
    ///     <para>
    ///         A caller that has waited for its turn as long as a login may take fails with a timeout. Logging in anyway
    ///         would have every waiting caller do so at once, on a Service Layer that isn't answering.
    ///     </para>
    /// </remarks>
    /// <param name="skipIfSessionRefreshed">
    ///     Whether the login should be skipped when the cached session no longer matches
    ///     <paramref name="staleSessionValue" />, meaning another caller has already refreshed it.
    /// </param>
    /// <param name="staleSessionValue">
    ///     The cached session value the caller deemed invalid, or null when the caller found no session.
    /// </param>
    /// <param name="attemptNumber">
    ///     The attempt of the request the login is part of.
    /// </param>
    /// <param name="cancellationToken">
    ///     A token to cancel the asynchronous operation.
    /// </param>
    private async Task ExecuteLoginAsync(bool skipIfSessionRefreshed = false, string? staleSessionValue = null, int attemptNumber = 1, CancellationToken cancellationToken = default)
    {
        EnsureSessionCredentials();

        // Read once, so a key changed during the login doesn't split it between two sessions
        var sessionCacheKey = SessionCacheKey;
        var loginTimeout = LoginTimeout ?? DefaultRequestTimeout;

        using var waitTimeout = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        waitTimeout.CancelAfter(loginTimeout);

        // A caller that asked for a login of its own gets one, whatever came of the one it waited for
        Func<SLConnection, SharedLoginFailure, bool>? acceptsFailure = skipIfSessionRefreshed
            ? (other, failure) => WouldFailLike(other, failure, loginTimeout)
            : null;

        var isWithinLogin = SessionLoginGate.IsHeldByCurrentFlow(sessionCacheKey);
        using var turn = await WaitForLoginTurnAsync(sessionCacheKey, waitTimeout.Token, cancellationToken, acceptsFailure).ConfigureAwait(false);

        if (turn == null && !isWithinLogin)
        {
            var timeout = new SLTimeoutException($"Waiting for another login to the same session timed out after {loginTimeout}.", null) { IsLoginFailure = true, RequestMayHaveBeenSent = false };
            await RaiseOnLoginErrorBeforeSendAsync(attemptNumber, timeout).ConfigureAwait(false);
            throw timeout;
        }

        turn?.FlowToCallees();

        // Another caller may have already refreshed the session while this one awaited its turn;
        // logging in again would needlessly create (and orphan) yet another session
        if (skipIfSessionRefreshed && await IsSessionRefreshedAsync(sessionCacheKey, staleSessionValue, cancellationToken).ConfigureAwait(false))
        {
            return;
        }

        if (turn?.Failure is { } sharedFailure)
        {
            throw sharedFailure.CreateException();
        }

        if (IsUsingSingleSignOn)
        {
            // Obtains session context from UI API method
            var connectionContext = _getServiceLayerConnectionContext!(ServiceLayerRoot.ToString());
            var cookies = CreateCookieJarFromConnectionContext(connectionContext);
            await SetSessionCookiesAsync(sessionCacheKey, cookies, TimeSpan.FromMinutes(_ssoSessionTimeout), cancellationToken).ConfigureAwait(false);
            _loginResponse.LastLogin = DateTime.Now;
            _loginResponse.SessionTimeout = _ssoSessionTimeout;
            _loginResponse.SessionId = cookies.Find("B1SESSION")?.Value;

            return;
        }

        // A caller without its turn is a call event handler of the login holding the lock
        if (turn == null || SessionLock is not { } sessionLock)
        {
            await SendLoginAsync(sessionCacheKey, turn, loginTimeout, attemptNumber, cancellationToken).ConfigureAwait(false);
            return;
        }

        var sessionLockHandle = await AcquireSessionLockAsync(sessionLock, sessionCacheKey, attemptNumber, waitTimeout.Token, cancellationToken).ConfigureAwait(false);

        try
        {
            // The connection of another process may have logged in while this one waited for the lock. Checked
            // without the lock as well, since that process may still hold it after storing its session
            if (!skipIfSessionRefreshed || !await IsSessionRefreshedAsync(sessionCacheKey, staleSessionValue, cancellationToken).ConfigureAwait(false))
            {
                await SendLoginAsync(sessionCacheKey, turn, loginTimeout, attemptNumber, cancellationToken).ConfigureAwait(false);
            }
        }
        finally
        {
            await ReleaseSessionLockAsync(sessionLockHandle).ConfigureAwait(false);
        }
    }

    /// <summary>
    ///     Whether a login of this connection would have failed just like the given one of a connection sharing its session.
    /// </summary>
    /// <remarks>
    ///     The key of the session is not enough to tell, as it is the same after a change of password, and can be set to
    ///     anything. Call event handlers can't be compared, so what they add to a login is not taken into account.
    /// </remarks>
    private bool WouldFailLike(SLConnection other, SharedLoginFailure failure, TimeSpan loginTimeout)
    {
        // A login given more time than the one that timed out may well succeed
        if (failure.IsTimeout
            && failure.LoginTimeout != Timeout.InfiniteTimeSpan
            && (loginTimeout == Timeout.InfiniteTimeSpan || loginTimeout > failure.LoginTimeout))
        {
            return false;
        }

        return ReferenceEquals(this, other)
               || !IsUsingSingleSignOn
               && !other.IsUsingSingleSignOn
               && ServiceLayerRoot == other.ServiceLayerRoot
               && string.Equals(CompanyDB, other.CompanyDB, StringComparison.Ordinal)
               && string.Equals(UserName, other.UserName, StringComparison.Ordinal)
               && string.Equals(Password, other.Password, StringComparison.Ordinal)
               && Language == other.Language
               && ReferenceEquals(_providedTransport, other._providedTransport)
               && _validateServerCertificate == other._validateServerCertificate
               && _serverCertificateValidationCallback == other._serverCertificateValidationCallback;
    }

    /// <summary>
    ///     Waits for the turn to log in to the given session.
    /// </summary>
    /// <returns>
    ///     The turn, or null when there is none to be had: the wait used up its time, or the caller is a call event
    ///     handler of the login that holds the turn.
    /// </returns>
    private static async Task<SessionLoginGate.Turn?> WaitForLoginTurnAsync(string sessionCacheKey, CancellationToken waitToken, CancellationToken cancellationToken,
        Func<SLConnection, SharedLoginFailure, bool>? acceptsFailure = null)
    {
        if (SessionLoginGate.IsHeldByCurrentFlow(sessionCacheKey))
        {
            return null;
        }

        try
        {
            return await SessionLoginGate.EnterAsync(sessionCacheKey, waitToken, acceptsFailure).ConfigureAwait(false);
        }
        catch (OperationCanceledException ex) when (cancellationToken.IsCancellationRequested)
        {
            // The wait runs on a token of its own, which must not be the one the caller gets to see
            throw new OperationCanceledException(ex.Message, ex, cancellationToken);
        }
        catch (OperationCanceledException)
        {
            return null;
        }
    }

    /// <summary>
    ///     Acquires the lock of the given session shared with other processes.
    /// </summary>
    /// <returns>
    ///     The handle of the lock, or null when it wasn't acquired, including when the wait used up its time.
    /// </returns>
    private async Task<IAsyncDisposable?> AcquireSessionLockAsync(ISLSessionLock sessionLock, string sessionCacheKey, int attemptNumber, CancellationToken waitToken, CancellationToken cancellationToken)
    {
        Task<IAsyncDisposable?>? acquisition = null;

        try
        {
            acquisition = sessionLock.AcquireAsync(sessionCacheKey, waitToken) ?? Task.FromResult<IAsyncDisposable?>(null);

            // Waited for separately, as an implementation ignoring its token would otherwise hold up the login for good
            return await acquisition.WithCancellation(waitToken).ConfigureAwait(false);
        }
        catch (OperationCanceledException ex) when (waitToken.IsCancellationRequested)
        {
            _ = ReleaseSessionLockWhenAcquiredAsync(acquisition);

            if (cancellationToken.IsCancellationRequested)
            {
                throw new OperationCanceledException(ex.Message, ex, cancellationToken);
            }

            return null;
        }
        catch (Exception ex)
        {
            // Reported as a failed login, which it is, although nothing was sent
            await RaiseOnLoginErrorBeforeSendAsync(attemptNumber, ex).ConfigureAwait(false);
            throw;
        }
    }

    /// <summary>
    ///     Releases the lock of an acquisition nobody waits for anymore, once and if it is acquired.
    /// </summary>
    private static async Task ReleaseSessionLockWhenAcquiredAsync(Task<IAsyncDisposable?>? acquisition)
    {
        if (acquisition == null)
        {
            return;
        }

        try
        {
            await ReleaseSessionLockAsync(await acquisition.ConfigureAwait(false)).ConfigureAwait(false);
        }
        catch (Exception)
        {
            // The outcome of the acquisition no longer matters to anyone
        }
    }

    private static async Task ReleaseSessionLockAsync(IAsyncDisposable? sessionLockHandle)
    {
        if (sessionLockHandle == null)
        {
            return;
        }

        try
        {
            await sessionLockHandle.DisposeAsync().ConfigureAwait(false);
        }
        catch (Exception)
        {
            // The login has its outcome by now, which a lock that only avoids redundant logins must not replace
        }
    }

    /// <summary>
    ///     Whether the cached session is a valid one other than the given stale one.
    /// </summary>
    private async Task<bool> IsSessionRefreshedAsync(string sessionCacheKey, string? staleSessionValue, CancellationToken cancellationToken)
    {
        var cachedValue = await DistributedCache.GetStringAsync(sessionCacheKey, cancellationToken).ConfigureAwait(false);

        return !string.Equals(cachedValue, staleSessionValue, StringComparison.Ordinal) && DeserializeSessionCookies(cachedValue) != null;
    }

    /// <summary>
    ///     Performs the POST Login request to the Service Layer and stores the session it returns.
    /// </summary>
    /// <remarks>
    ///     Its failure is shared from here and not where the turn ends, so it only reaches the callers that came before the
    ///     login was over, its call event handlers included, and not those that came while the lock shared with other
    ///     processes was being released.
    /// </remarks>
    private async Task SendLoginAsync(string sessionCacheKey, SessionLoginGate.Turn? turn, TimeSpan loginTimeout, int attemptNumber, CancellationToken cancellationToken)
    {
        // The Login exchange has a fixed wire format, so it deliberately bypasses the user-configurable serializer options
        var loginBody = JsonSerializer.SerializeToUtf8Bytes(new { CompanyDB, UserName, Password, Language }, ProtocolSerializerOptions);
        using var requestMessage = CreateResourceRequestMessage(HttpMethod.Post, "Login", content: HttpExtensions.CreateJsonContent(loginBody));

        // The RequestBody helper is deliberately not populated for the call event handlers so the
        // password doesn't end up in logs through it (the raw request message remains accessible)
        var callContext = new SLCallContext { RequestMessage = requestMessage, AttemptNumber = attemptNumber, IsLogin = true };

        try
        {
            await SendCoreAsync(callContext, SLRequestCredential.None, null, HttpCompletionOption.ResponseContentRead, loginTimeout, cancellationToken).ConfigureAwait(false);
        }
        catch (Exception)
        {
            // The failure of the call itself, as a call event handler may have thrown another exception over it, which
            // is that connection's own matter
            FailLogin(callContext.Exception);
            throw;
        }

        using var response = callContext.ResponseMessage!;
        var responseContent = await response.ReadStringAsync(cancellationToken).ConfigureAwait(false);

        SLLoginResponse? parsedLoginResponse;

        try
        {
            parsedLoginResponse = JsonSerializer.Deserialize<SLLoginResponse>(responseContent, ProtocolSerializerOptions);
        }
        catch (JsonException jsonException)
        {
            // A successful status with an unparseable body (e.g. an HTML page served by an intermediary)
            // surfaces as the library's typed exception, carrying the status and body for diagnosis
            var failure = new SLException($"The login response could not be parsed. Status code {(int)response.StatusCode} ({response.StatusCode}).",
                null,
                response.StatusCode,
                responseContent,
                jsonException);
            FailLogin(failure);
            throw failure;
        }

        _loginResponse = parsedLoginResponse ?? new SLLoginResponse();
        _loginResponse.LastLogin = DateTime.Now;

        // The captured cookies cover every response in the login's redirect chain, so cookies
        // issued on intermediate hops (e.g. a load balancer's affinity cookie) are preserved
        await SetSessionCookiesAsync(sessionCacheKey, callContext.ResponseCookies ?? new SLCookieJar(), TimeSpan.FromMinutes(_loginResponse.SessionTimeout), cancellationToken).ConfigureAwait(false);
        return;

        void FailLogin(Exception? failure)
        {
            if (failure is SLException exception)
            {
                exception.IsLoginFailure = true;
                exception.RequestMayHaveBeenSent = false;
            }

            if (turn != null && SharedLoginFailure.From(failure, loginTimeout) is { } sharedFailure)
            {
                turn.ShareFailure(this, sharedFailure);
            }
        }
    }

    /// <summary>
    ///     Obtains the current session cookies from the distribued cache.
    ///     A login is performed if no valid cookies are retrieved from cache.
    /// </summary>
    /// <param name="rejectedSessionValue">
    ///     The cached value of a session the Service Layer has rejected, which counts as no session, or null.
    /// </param>
    /// <param name="attemptNumber">
    ///     The attempt of the request the session is for.
    /// </param>
    /// <param name="cancellationToken">
    ///     A token to cancel the asynchronous operation.
    /// </param>
    /// <returns>
    ///     The current session cookies to be used in each request.
    /// </returns>
    internal async Task<SLCookieJar?> GetSessionCookiesAsync(string? rejectedSessionValue = null, int attemptNumber = 1, CancellationToken cancellationToken = default)
    {
        var cookiesString = await DistributedCache.GetStringAsync(SessionCacheKey, cancellationToken).ConfigureAwait(false);
        var cookieJar = DeserializeSessionCookies(cookiesString);

        if (cookieJar != null && !string.Equals(cookiesString, rejectedSessionValue, StringComparison.Ordinal))
        {
            await DistributedCache.RefreshAsync(SessionCacheKey, cancellationToken).ConfigureAwait(false);
            return cookieJar;
        }

        // A cached value that can't be parsed (e.g. it was created by a previous B1SLayer version) is replaced by the
        // login. It isn't removed here, out of turn, where the session of a login just completed could be removed instead
        await ExecuteLoginAsync(skipIfSessionRefreshed: true, staleSessionValue: cookiesString, attemptNumber: attemptNumber, cancellationToken: cancellationToken).ConfigureAwait(false);
        cookiesString = await DistributedCache.GetStringAsync(SessionCacheKey, cancellationToken).ConfigureAwait(false);
        return DeserializeSessionCookies(cookiesString);
    }

    /// <summary>
    ///     Gets the serialized form of the given session cookies, reusing the memoized cache value when possible.
    /// </summary>
    private string? GetSerializedSessionValue(SLCookieJar? sessionCookies)
    {
        var cachedEntry = _sessionCookieCache;

        return cachedEntry != null && ReferenceEquals(cachedEntry.Jar, sessionCookies)
            ? cachedEntry.SerializedValue
            : sessionCookies?.Serialize();
    }

    /// <summary>
    ///     Deserializes the cached session cookie value, memoizing the parsed jar so the same
    ///     value isn't reparsed on every request while the session remains active.
    /// </summary>
    private SLCookieJar? DeserializeSessionCookies(string? cookiesString)
    {
        if (string.IsNullOrEmpty(cookiesString))
        {
            return null;
        }

        var cachedEntry = _sessionCookieCache;

        if (cachedEntry != null && string.Equals(cachedEntry.SerializedValue, cookiesString, StringComparison.Ordinal))
        {
            return cachedEntry.Jar;
        }

        var cookieJar = SLCookieJar.Deserialize(cookiesString);

        if (cookieJar != null)
        {
            _sessionCookieCache = new SessionCookieCacheEntry { SerializedValue = cookiesString, Jar = cookieJar };
        }

        return cookieJar;
    }

    /// <summary>
    ///     Sets the given session cookies to the distributed cache.
    /// </summary>
    /// <param name="sessionCacheKey">
    ///     The key of the session in the cache.
    /// </param>
    /// <param name="cookies">
    ///     The cookies to be set to the distributed cache.
    /// </param>
    /// <param name="slidingExpiration">
    ///     The sliding expiration time for the session cache.
    /// </param>
    /// <param name="cancellationToken">
    ///     A token to cancel the asynchronous operation.
    /// </param>
    private async Task SetSessionCookiesAsync(string sessionCacheKey, SLCookieJar? cookies, TimeSpan slidingExpiration, CancellationToken cancellationToken = default)
    {
        var cookieString = cookies?.Serialize();

        if (!string.IsNullOrEmpty(cookieString))
        {
            await DistributedCache.SetStringAsync(sessionCacheKey,
                    cookieString,
                    new DistributedCacheEntryOptions
                    {
                        SlidingExpiration = slidingExpiration
                    },
                    cancellationToken)
                .ConfigureAwait(false);
        }
    }

    /// <summary>
    ///     Removes the current active session from the distributed cache.
    /// </summary>
    /// <param name="cancellationToken">
    ///     A token to cancel the asynchronous operation.
    /// </param>
    public Task InvalidateSessionCacheAsync(CancellationToken cancellationToken = default) => DistributedCache.RemoveAsync(SessionCacheKey, cancellationToken);

    /// <summary>
    ///     Creates a <see cref="SLCookieJar" /> instance from the context string obtained from the UI API method
    ///     "GetServiceLayerConnectionContext";
    /// </summary>
    /// <param name="connectionContext">
    ///     The connection context string obtained from UI API.
    /// </param>
    /// <returns>
    ///     A <see cref="SLCookieJar" /> instance containing session cookies obtained after a successful authentication.
    /// </returns>
    private SLCookieJar CreateCookieJarFromConnectionContext(string connectionContext)
    {
        var cookieJar = new SLCookieJar();

        // Mirrors the scoping of cookies obtained through a regular login: session cookies are
        // scoped to the Service Layer root path and host, ROUTEID to the whole server
        var rootPath = ServiceLayerRoot.AbsolutePath.TrimEnd('/');
        rootPath = rootPath.Length == 0 ? "/" : rootPath;

        // Attribute segments (e.g. "path=/b1s/v1") are naturally ignored by the cookie name
        // whitelist below, so no substring filtering is needed (a substring check would also
        // drop cookies whose value merely contains the attribute name)
        var cookies = connectionContext.Replace(',', ';')
            .Split(';')
            .Where(x => !string.IsNullOrEmpty(x) && x.Contains('='));

        foreach (var cookie in cookies)
        {
            var cookieKeyValue = cookie.Split('=');

            if (cookieKeyValue.Length != 2)
            {
                continue;
            }

            if (cookieKeyValue[0].Equals("B1SESSION", StringComparison.OrdinalIgnoreCase) || cookieKeyValue[0].Equals("CompanyDB", StringComparison.OrdinalIgnoreCase))
            {
                cookieJar.AddOrReplace(new SLCookie
                {
                    Name = cookieKeyValue[0],
                    Value = cookieKeyValue[1],
                    Path = rootPath,
                    OriginHost = ServiceLayerRoot.Host,
                    HttpOnly = true,
                    Secure = true
                });
            }
            else if (cookieKeyValue[0].Equals("ROUTEID", StringComparison.OrdinalIgnoreCase))
            {
                cookieJar.AddOrReplace(new SLCookie
                {
                    Name = cookieKeyValue[0],
                    Value = cookieKeyValue[1],
                    Path = "/",
                    OriginHost = ServiceLayerRoot.Host,
                    Secure = true
                });
            }
        }

        return cookieJar;
    }

    /// <summary>
    ///     Performs a POST Logout request, ending the current session.
    /// </summary>
    /// <remarks>
    ///     A logout always concerns the session account, and neither ends nor revokes access tokens. To sign a user out
    ///     of an access token, use the end session endpoint of the OpenID Connect provider (see
    ///     <see cref="SLOidcProviderMetadata.EndSessionEndpoint" />);
    ///     the Service Layer keeps accepting an access token until it expires, even after that.
    /// </remarks>
    /// <exception cref="InvalidOperationException">
    ///     This connection authenticates with access tokens and has no session credentials.
    /// </exception>
    /// <param name="cancellationToken">
    ///     A token to cancel the asynchronous operation.
    /// </param>
    public async Task LogoutAsync(CancellationToken cancellationToken = default)
    {
        EnsureSessionCredentials();

        var currentSessionCookies = await GetSessionCookiesAsync(cancellationToken: cancellationToken).ConfigureAwait(false);

        if (currentSessionCookies == null)
        {
            return;
        }

        using var requestMessage = CreateResourceRequestMessage(HttpMethod.Post, "Logout", currentSessionCookies);
        var callContext = new SLCallContext { RequestMessage = requestMessage, AttemptNumber = 1 };
        await SendCoreAsync(callContext, SLRequestCredential.ForSession(currentSessionCookies), null, HttpCompletionOption.ResponseContentRead, null, cancellationToken).ConfigureAwait(false);
        callContext.ResponseMessage!.Dispose();

        await RemoveSessionAsync(SessionCacheKey, GetSerializedSessionValue(currentSessionCookies), cancellationToken).ConfigureAwait(false);
        _loginResponse = new SLLoginResponse();
    }

    /// <summary>
    ///     Removes the given session from the cache, unless another caller has replaced it in the meantime.
    /// </summary>
    /// <remarks>
    ///     Done in the turn of a login, as that is when a session is replaced. That of another process can still be
    ///     removed in the brief moment between the check and the removal, which a cache has no way to do as one.
    /// </remarks>
    private async Task RemoveSessionAsync(string sessionCacheKey, string? sessionValue, CancellationToken cancellationToken)
    {
        using var waitTimeout = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        waitTimeout.CancelAfter(DefaultRequestTimeout);

        using var turn = await WaitForLoginTurnAsync(sessionCacheKey, waitTimeout.Token, cancellationToken).ConfigureAwait(false);
        var cachedValue = await DistributedCache.GetStringAsync(sessionCacheKey, cancellationToken).ConfigureAwait(false);

        if (string.Equals(cachedValue, sessionValue, StringComparison.Ordinal))
        {
            await DistributedCache.RemoveAsync(sessionCacheKey, cancellationToken).ConfigureAwait(false);
        }
    }

    /// <summary>
    ///     Memoizes the last parsed session cookies so the cached value isn't reparsed on every request.
    /// </summary>
    private sealed class SessionCookieCacheEntry
    {
        public string SerializedValue { get; set; } = null!;
        public SLCookieJar Jar { get; set; } = null!;
    }
}
