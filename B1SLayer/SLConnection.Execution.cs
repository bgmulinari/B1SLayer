using System;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;
using System.Net;
using System.Net.Http;
using System.Runtime.ExceptionServices;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;

namespace B1SLayer;

public partial class SLConnection
{
    /// <summary>
    ///     The maximum number of redirects followed for a single request before
    ///     the last redirect response is handed back as the final response.
    /// </summary>
    private const int MaxRedirects = 10;

    private readonly List<Func<SLCallContext, Task>> _afterCallHandlers = [];
    private readonly List<Func<SLCallContext, Task>> _beforeCallHandlers = [];
    private readonly List<Func<SLCallContext, Task>> _onErrorHandlers = [];

    /// <summary>
    ///     Initializes a new instance of the <see cref="SLRequest" /> class that represents a request to the associated
    ///     <see cref="SLConnection" />.
    /// </summary>
    /// <remarks>
    ///     The request can be configured through the fluent methods of <see cref="SLRequest" />.
    /// </remarks>
    /// <param name="resource">
    ///     The resource name to be requested. It may carry its own query string, in which a '%' followed by two hex digits
    ///     is taken as already encoded. For a literal that may hold one, use <see cref="SLRequest.Filter" />.
    /// </param>
    public SLRequest Request(string resource) => new(this, resource);

    /// <summary>
    ///     Initializes a new instance of the <see cref="SLRequest" /> class that represents a request to the associated
    ///     <see cref="SLConnection" />.
    /// </summary>
    /// <remarks>
    ///     The request can be configured through the fluent methods of <see cref="SLRequest" />.
    /// </remarks>
    /// <param name="resource">
    ///     The resource name to be requested.
    /// </param>
    /// <param name="id">
    ///     The entity ID to be requested. A string is the value of the key as it is, so its single quotes are escaped
    ///     by B1SLayer and must not be doubled by the caller.
    /// </param>
    public SLRequest Request(string resource, object id) =>
        // Numeric ids must render culture-invariantly (e.g. "1.5", never "1,5") for the URL to be valid
        new(this,
            // An ID is data, so it must never be able to close its literal, in any encoding, or start a query string
            id is string key
                ? $"{resource}('{key.Replace("'", "''").Replace("%27", "%27%27").Replace("?", "%3F")}')"
                : $"{resource}({Convert.ToString(id, CultureInfo.InvariantCulture)})");

    /// <summary>
    ///     Resolves the identity of the request, ensures a valid session or access token and then executes the request
    ///     built by the provided factory, handing the successful response to the provided handler.
    ///     If the request is unsuccessfull with any return code present in <see cref="HttpStatusCodesToRetry" />,
    ///     it will be retried for <see cref="NumberOfAttempts" /> number of times, waiting <see cref="RetryDelay" /> between
    ///     attempts. The last failure is then thrown, along with the earlier ones.
    /// </summary>
    /// <remarks>
    ///     The identity is resolved once, so a retry can't run the request as another account. The factory runs once
    ///     per attempt, as an <see cref="HttpRequestMessage" /> and its content can not be reused.
    ///     On a 401, a session request logs in again, while a token request asks the token source for a fresh token and
    ///     retries once.
    ///     A token request never falls back to a login, even when the connection has session credentials.
    ///     A request relying on the browser's session surfaces the 401, as only the application holding that session can renew
    ///     it.
    /// </remarks>
    /// <param name="requestFactory">
    ///     Builds the request message of an attempt.
    /// </param>
    /// <param name="responseHandler">
    ///     Turns the successful response into the result.
    /// </param>
    /// <param name="mayRepeat">
    ///     Whether the request may be performed twice, which is what retrying it after anything but a 401 risks, given the
    ///     HTTP method it was sent with. A BeforeCall handler can have changed that.
    /// </param>
    /// <param name="isAllowedStatus">
    ///     Whether an unsuccessful status code counts as a successful response.
    /// </param>
    /// <param name="completionOption">
    ///     When the response counts as received.
    /// </param>
    /// <param name="requestTimeout">
    ///     The timeout of an attempt, or null for the default one.
    /// </param>
    /// <param name="capturedRequestBody">
    ///     The request body to show to the call event handlers.
    /// </param>
    /// <param name="cancellationToken">
    ///     A token to cancel the asynchronous operation.
    /// </param>
    internal async Task<T> ExecuteRequestAsync<T>(
        Func<SLRequestCredential, CancellationToken, Task<HttpRequestMessage>> requestFactory,
        Func<HttpResponseMessage, Task<T>> responseHandler,
        Func<HttpMethod, bool> mayRepeat,
        Func<HttpStatusCode, bool>? isAllowedStatus = null,
        HttpCompletionOption completionOption = HttpCompletionOption.ResponseContentRead,
        TimeSpan? requestTimeout = null,
        byte[]? capturedRequestBody = null,
        CancellationToken cancellationToken = default)
    {
        var loginReattempted = false;
        var tokenRefreshAttempted = false;
        var requestMayHaveBeenSent = false;
        string? rejectedAccessToken = null;
        string? rejectedSessionValue = null;
        var failures = new List<Exception>();
        var numberOfAttempts = NumberOfAttempts;

        if (numberOfAttempts < 1)
        {
            throw new ArgumentException("The number of attempts can not be lower than 1.");
        }

        SLRequestIdentity identity;

        try
        {
            identity = await ResolveIdentityAsync(requestTimeout, cancellationToken).ConfigureAwait(false);
        }
        catch (Exception ex)
        {
            await RaiseOnErrorBeforeSendAsync(requestFactory, SLRequestCredential.None, capturedRequestBody, 1, ex).ConfigureAwait(false);
            throw;
        }

        // Whether the loop goes on after the attempt that just failed. Only then is there anything to wait for
        bool HasNextAttempt(int i) => i + 1 < numberOfAttempts || loginReattempted;

        for (var i = 0; i < numberOfAttempts || loginReattempted; i++)
        {
            loginReattempted = false;
            SLRequestCredential credential;

            if (identity.IsAmbientSession)
            {
                credential = SLRequestCredential.Ambient;
            }
            else if (identity.IsSession)
            {
                EnsureSessionCredentials();

                SLCookieJar? sessionCookies;

                try
                {
                    sessionCookies = await GetSessionCookiesAsync(rejectedSessionValue, i + 1, cancellationToken).ConfigureAwait(false);
                    rejectedSessionValue = null;
                }
                catch (SLException ex) when (ex.IsLoginFailure)
                {
                    ex.RequestMayHaveBeenSent = requestMayHaveBeenSent;
                    failures.Add(ex);

                    // A transient infrastructure failure on the automatic login (e.g. a 502 from a load
                    // balancer) participates in the retry policy; authentication failures end the request
                    if (!IsTransientLoginFailure(ex) || !HasNextAttempt(i))
                    {
                        break;
                    }

                    await Task.Delay(RetryDelay, cancellationToken).ConfigureAwait(false);
                    continue;
                }

                credential = SLRequestCredential.ForSession(sessionCookies);
            }
            else
            {
                var tokenToReplace = rejectedAccessToken;
                string accessToken;

                try
                {
                    accessToken = await RunWithRequestTimeoutAsync(token => AcquireAccessTokenAsync(identity, tokenToReplace, token), "Acquiring the access token", requestTimeout, cancellationToken).ConfigureAwait(false);
                }
                catch (Exception ex)
                {
                    // The empty token only tells the factory that this is a token request, whose message is never sent
                    await RaiseOnErrorBeforeSendAsync(requestFactory, SLRequestCredential.ForToken(identity, string.Empty), capturedRequestBody, i + 1, ex).ConfigureAwait(false);
                    throw;
                }

                // The source has nothing fresher, so sending the same token again can only result in another 401
                if (rejectedAccessToken != null && string.Equals(accessToken, rejectedAccessToken, StringComparison.Ordinal))
                {
                    break;
                }

                rejectedAccessToken = null;
                credential = SLRequestCredential.ForToken(identity, accessToken);
            }

            using var requestMessage = await requestFactory(credential, cancellationToken).ConfigureAwait(false);

            var callContext = new SLCallContext
            {
                RequestMessage = requestMessage,
                RequestBodyBytes = capturedRequestBody,
                AttemptNumber = i + 1,
                Identity = credential.Identity
            };

            try
            {
                await SendCoreAsync(callContext, credential, isAllowedStatus, completionOption, requestTimeout, cancellationToken).ConfigureAwait(false);
            }
            catch (OperationCanceledException)
            {
                throw;
            }
            catch (Exception ex) when (!ReferenceEquals(ex, callContext.Exception))
            {
                // Thrown by a call event handler, so it says nothing about the request, whatever its type. The request may
                // well have succeeded, and must not be sent again because something the handler did was refused
                throw;
            }
            catch (Exception ex) when (ex is SLTimeoutException or HttpRequestException)
            {
                // No response was received, so a retry can't help
                requestMayHaveBeenSent |= callContext.IsSent;
                failures.Add(ex);
                break;
            }
            catch (SLException ex)
            {
                requestMayHaveBeenSent |= callContext.IsSent;
                failures.Add(ex);

                // Whether the request should be retried
                if (ex.StatusCode is not { } statusCode || !HttpStatusCodesToRetry.Contains(statusCode))
                {
                    break;
                }

                // Only a 401 tells that the request wasn't processed. After anything else it may have been
                if (statusCode != HttpStatusCode.Unauthorized && !mayRepeat(requestMessage.Method))
                {
                    break;
                }

                // The browser's session has ended, and only its application can start a new one
                if (statusCode == HttpStatusCode.Unauthorized && credential.IsAmbient)
                {
                    break;
                }

                // A rejected access token is refreshed once. Like the login below, this is an extra attempt: the Service
                // Layer refused the request before processing it. Never a login, as that would run the
                // request as the session account, not as the user it was meant to run as
                if (statusCode == HttpStatusCode.Unauthorized && credential.IsToken)
                {
                    if (tokenRefreshAttempted)
                    {
                        break;
                    }

                    tokenRefreshAttempted = true;
                    rejectedAccessToken = credential.AccessToken;
                    loginReattempted = true;
                }
                // Forces a new login request in case the response is 401 Unauthorized
                else if (statusCode == HttpStatusCode.Unauthorized)
                {
                    if (i >= numberOfAttempts)
                    {
                        break;
                    }

                    rejectedSessionValue = GetSerializedSessionValue(credential.SessionCookies);

                    try
                    {
                        await ExecuteLoginAsync(skipIfSessionRefreshed: true,
                                staleSessionValue: rejectedSessionValue,
                                attemptNumber: i + 1,
                                cancellationToken: cancellationToken)
                            .ConfigureAwait(false);
                        loginReattempted = true;
                        rejectedSessionValue = null;
                    }
                    catch (SLException loginException) when (loginException.IsLoginFailure)
                    {
                        // A transient failure of the forced re-login participates in the retry policy like the request
                        // itself: the next attempt logs in again, as the rejected session is still the cached one
                        loginException.RequestMayHaveBeenSent = requestMayHaveBeenSent;
                        failures.Add(loginException);

                        if (!IsTransientLoginFailure(loginException))
                        {
                            break;
                        }
                    }
                }

                if (!HasNextAttempt(i))
                {
                    break;
                }

                await Task.Delay(RetryDelay, cancellationToken).ConfigureAwait(false);
                continue;
            }

            var response = callContext.ResponseMessage!;

            try
            {
                return await responseHandler(response).ConfigureAwait(false);
            }
            finally
            {
                // On the headers-read path the content is still being streamed to the caller and can't be disposed here
                if (completionOption == HttpCompletionOption.ResponseContentRead)
                {
                    response.Dispose();
                }
            }
        }

        // The last failure is what ended the request, so that is what the caller gets
        var lastFailure = failures[failures.Count - 1];

        // An authentication failure can be an exception its token source keeps and throws again, so it is left as it is
        if (lastFailure is SLException lastException and not SLAuthenticationException)
        {
            failures.RemoveAt(failures.Count - 1);
            lastException.PreviousFailures = failures.AsReadOnly();
            lastException.RequestMayHaveBeenSent = requestMayHaveBeenSent;
        }

        ExceptionDispatchInfo.Capture(lastFailure).Throw();
        throw lastFailure;
    }

    /// <summary>
    ///     Determines whether an automatic login failure is a transient infrastructure failure (e.g. a 502
    ///     from a load balancer) that should participate in the retry policy. Authentication failures
    ///     and timeouts are excluded, propagating immediately.
    /// </summary>
    private bool IsTransientLoginFailure(SLException exception) =>
        exception is not SLTimeoutException
        && exception.StatusCode is { } statusCode
        && statusCode != HttpStatusCode.Unauthorized
        && HttpStatusCodesToRetry.Contains(statusCode);

    /// <summary>
    ///     Reports a failure to get the identity or the access token of a request to the OnError handlers, the same way a
    ///     failed automatic
    ///     login is, as that is where failures get monitored. BeforeCall and AfterCall don't run, as nothing was or will be
    ///     sent.
    /// </summary>
    private async Task RaiseOnErrorBeforeSendAsync(
        Func<SLRequestCredential, CancellationToken, Task<HttpRequestMessage>> requestFactory,
        SLRequestCredential credential,
        byte[]? capturedRequestBody,
        int attemptNumber,
        Exception exception,
        bool isLogin = false)
    {
        if (_onErrorHandlers.Count == 0)
        {
            return;
        }

        HttpRequestMessage? requestMessage = null;

        try
        {
            requestMessage = await requestFactory(credential, CancellationToken.None).ConfigureAwait(false);
        }
        catch (Exception)
        {
            // Only describes the request to the handlers, so it must not replace the failure being reported
        }

        using (requestMessage)
        {
            var now = DateTime.UtcNow;

            await RaiseEventsAsync(_onErrorHandlers,
                    new SLCallContext
                    {
                        RequestMessage = requestMessage,
                        RequestBodyBytes = capturedRequestBody,
                        AttemptNumber = attemptNumber,
                        IsLogin = isLogin,
                        Identity = credential.Identity,
                        Exception = exception,
                        StartedUtc = now,
                        EndedUtc = now
                    })
                .ConfigureAwait(false);
        }
    }

    /// <summary>
    ///     Reports a login that failed before being sent to the OnError handlers.
    /// </summary>
    private Task RaiseOnLoginErrorBeforeSendAsync(int attemptNumber, Exception exception) =>
        RaiseOnErrorBeforeSendAsync((_, _) => Task.FromResult(CreateResourceRequestMessage(HttpMethod.Post, "Login")), SLRequestCredential.None, null, attemptNumber, exception, isLogin: true);

    /// <summary>
    ///     Sends the request message of the given call, invoking the registered call event handlers and enforcing the request timeout.
    /// </summary>
    /// <remarks>
    ///     A response with an unsuccessful status code (unless explicitly allowed) results in a
    ///     <see cref="SLException" /> carrying the error details parsed from the response body.
    ///     Timeouts throw <see cref="SLTimeoutException" />, caller cancellations throw
    ///     <see cref="OperationCanceledException" /> and transport failures surface as <see cref="HttpRequestException" />.
    /// </remarks>
    private async Task SendCoreAsync(
        SLCallContext callContext,
        SLRequestCredential credential,
        Func<HttpStatusCode, bool>? isAllowedStatus,
        HttpCompletionOption completionOption,
        TimeSpan? requestTimeout,
        CancellationToken cancellationToken)
    {
        var requestMessage = callContext.RequestMessage!;

        // BeforeCall handler exceptions deliberately propagate to the caller
        await RaiseEventsAsync(_beforeCallHandlers, callContext).ConfigureAwait(false);

        var effectiveTimeout = requestTimeout ?? DefaultRequestTimeout;
        CancellationTokenSource? timeoutTokenSource = null;
        var sendToken = cancellationToken;

        if (effectiveTimeout != Timeout.InfiniteTimeSpan)
        {
            timeoutTokenSource = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
            timeoutTokenSource.CancelAfter(effectiveTimeout);
            sendToken = timeoutTokenSource.Token;
        }

        callContext.StartedUtc = DateTime.UtcNow;
        var raisingOnError = false;

        try
        {
            callContext.ResponseMessage = await SendWithRedirectsAsync(requestMessage, credential, callContext, completionOption, sendToken).ConfigureAwait(false);
            callContext.Succeeded = callContext.ResponseMessage.IsSuccessStatusCode
                                    || (isAllowedStatus?.Invoke(callContext.ResponseMessage.StatusCode) ?? false);

            if (callContext.Succeeded)
            {
                return;
            }

            // The body read is bounded by the same linked timeout token as the send, as on the
            // headers-read path the body may still be streaming in from the wire at this point
            var responseContent = await callContext.ResponseMessage.ReadStringAsync(sendToken).ConfigureAwait(false);
            callContext.Exception = CreateExceptionFromResponse(callContext.ResponseMessage.StatusCode, responseContent);

            raisingOnError = true;
            await RaiseEventsAsync(_onErrorHandlers, callContext).ConfigureAwait(false);
            raisingOnError = false;

            throw callContext.Exception;
        }
        catch (Exception ex) when (!raisingOnError && !ReferenceEquals(ex, callContext.Exception))
        {
            callContext.Exception = ex;
            await RaiseEventsAsync(_onErrorHandlers, callContext).ConfigureAwait(false);

            // The cancellation is only classified after the OnError handlers ran, as they may have requested it themselves
            if (ex is OperationCanceledException cancelException)
            {
                if (cancellationToken.IsCancellationRequested)
                {
                    callContext.Exception = new OperationCanceledException(cancelException.Message, cancelException, cancellationToken);
                }
                else if (timeoutTokenSource != null)
                {
                    // The caller's token wasn't cancelled, so the cancellation is attributed to the request timeout
                    callContext.Exception = new SLTimeoutException($"The request timed out: {requestMessage.Method} {requestMessage.RequestUri}", cancelException);
                }
                else
                {
                    // With no timeout configured this cancellation originated elsewhere (e.g. HttpClient disposal)
                    throw;
                }

                throw callContext.Exception;
            }

            throw;
        }
        finally
        {
            timeoutTokenSource?.Dispose();
            callContext.EndedUtc = DateTime.UtcNow;

            try
            {
                await RaiseEventsAsync(_afterCallHandlers, callContext).ConfigureAwait(false);
            }
            finally
            {
                // Failed responses are owned by this method and disposed once the handlers had their
                // chance to inspect them, even when an AfterCall handler throws
                if (!callContext.Succeeded)
                {
                    callContext.ResponseMessage?.Dispose();
                }
            }
        }
    }

    /// <summary>
    ///     Sends the request, following redirects itself — the handler has redirects disabled — so
    ///     Set-Cookie headers on every hop are captured and the applicable cookies re-evaluated per hop URL.
    /// </summary>
    private async Task<HttpResponseMessage> SendWithRedirectsAsync(HttpRequestMessage requestMessage, SLRequestCredential credential,
        SLCallContext callContext, HttpCompletionOption completionOption, CancellationToken sendToken)
    {
        var currentRequest = requestMessage;
        SLCookieJar? chainCookies = null;
        var redirectCount = 0;

        try
        {
            while (true)
            {
                HttpResponseMessage response;

                try
                {
                    // The only place requests leave this library: every send path goes through here, on every hop.
                    // Inside the try, as preparing can fail after the token is on the message, which the handlers then get to see
                    var httpClient = PrepareForSend(currentRequest, credential);
                    callContext.IsSent = true;
                    response = await httpClient.SendAsync(currentRequest, completionOption, sendToken).ConfigureAwait(false);
                }
                finally
                {
                    if (credential.IsToken)
                    {
                        RemoveAccessToken(currentRequest);
                    }
                }

                // Cookies set by any response in the chain are merged into a per-call jar seeded from the
                // request's own cookies, so intermediate hops (e.g. a load balancer issuing its affinity
                // cookie on a redirect) are not lost and later hops send the updated cookie set.
                // Token requests carry no cookies, so they ignore the ROUTEID cookie the Service Layer
                // sets on them, and the cookies of an ambient session are the browser's to manage
                if (!credential.IsToken && !credential.IsAmbient && response.Headers.TryGetValues("Set-Cookie", out var setCookieHeaders))
                {
                    chainCookies ??= credential.SessionCookies?.Clone() ?? new SLCookieJar();
                    chainCookies.MergeSetCookieHeaders(setCookieHeaders, currentRequest.RequestUri);
                    callContext.ResponseCookies = chainCookies;
                }

                var redirectRequest = redirectCount < MaxRedirects
                    ? BuildRedirectRequestMessage(currentRequest, response, chainCookies ?? credential.SessionCookies, credential, requestMessage.RequestUri!)
                    : null;

                if (redirectRequest == null)
                {
                    return response;
                }

                redirectCount++;
                response.Dispose();

                if (!ReferenceEquals(currentRequest, requestMessage))
                {
                    // Reused content is owned by the original request message, which the caller disposes
                    currentRequest.Content = null;
                    currentRequest.Dispose();
                }

                currentRequest = redirectRequest;
            }
        }
        finally
        {
            if (!ReferenceEquals(currentRequest, requestMessage))
            {
                currentRequest.Content = null;
                currentRequest.Dispose();
            }
        }
    }

    /// <summary>
    ///     Builds the request message for a redirect hop, or null when the response is not a followable
    ///     redirect. The verb-conversion rules match HttpClient and browsers: 303 always converts to GET,
    ///     301/302 convert only POST, 307/308 preserve the method and body.
    ///     A token request only follows redirects within its original origin, where its credentials are applied again by
    ///     <see cref="PrepareForSend" />; any other redirect is handed back as the final response, so the token never leaves
    ///     it.
    /// </summary>
    private static HttpRequestMessage? BuildRedirectRequestMessage(HttpRequestMessage previousRequest, HttpResponseMessage redirectResponse, SLCookieJar? cookieJar,
        SLRequestCredential credential, Uri originalUri)
    {
        var statusCode = (int)redirectResponse.StatusCode;

        if (statusCode is not (301 or 302 or 303 or 307 or 308) || redirectResponse.Headers.Location is not { } location)
        {
            return null;
        }

        var targetUri = location.IsAbsoluteUri ? location : new Uri(previousRequest.RequestUri!, location);

        // A downgrade from https to http would leak the session cookies over an insecure channel
        if (string.Equals(previousRequest.RequestUri!.Scheme, Uri.UriSchemeHttps, StringComparison.OrdinalIgnoreCase)
            && !string.Equals(targetUri.Scheme, Uri.UriSchemeHttps, StringComparison.OrdinalIgnoreCase))
        {
            return null;
        }

        if (credential.IsToken && !IsSameOrigin(originalUri, targetUri))
        {
            return null;
        }

        var changeToGet = statusCode == 303 || statusCode is 301 or 302 && previousRequest.Method == HttpMethod.Post;

        var redirectRequest = new HttpRequestMessage(changeToGet ? HttpMethod.Get : previousRequest.Method, targetUri)
        {
            Version = previousRequest.Version
        };

        foreach (var header in previousRequest.Headers)
        {
            // The Cookie header is never blindly forwarded — the jar re-decides which cookies are valid
            // for the target URL; Authorization is not forwarded either, and Transfer-Encoding
            // doesn't survive a verb change
            if (header.Key.Equals("Cookie", StringComparison.OrdinalIgnoreCase)
                || header.Key.Equals("Authorization", StringComparison.OrdinalIgnoreCase)
                || changeToGet && header.Key.Equals("Transfer-Encoding", StringComparison.OrdinalIgnoreCase))
            {
                continue;
            }

            redirectRequest.Headers.TryAddWithoutValidation(header.Key, header.Value);
        }

        if (!changeToGet)
        {
            // B1SLayer request bodies are always buffered (byte arrays or seekable memory streams),
            // so the content instance can be re-sent; ownership stays with the original message
            redirectRequest.Content = previousRequest.Content;
        }

        AttachSessionCookies(redirectRequest, cookieJar);
        return redirectRequest;
    }

    /// <summary>
    ///     Creates an <see cref="HttpRequestMessage" /> for the given resource under the Service Layer root.
    /// </summary>
    private HttpRequestMessage CreateResourceRequestMessage(HttpMethod method, string resource, SLCookieJar? sessionCookies = null, HttpContent? content = null)
    {
        var requestMessage = new HttpRequestMessage(method, SLUrl.AppendPathSegment(ServiceLayerRoot.ToString(), resource)) { Content = content };
        AttachSessionCookies(requestMessage, sessionCookies);
        return requestMessage;
    }

    /// <summary>
    ///     Attaches the given session cookies to the request message as a single Cookie header,
    ///     the only shape in which the manually managed cookies reach the wire.
    /// </summary>
    internal static void AttachSessionCookies(HttpRequestMessage requestMessage, SLCookieJar? sessionCookies)
    {
        var cookieHeader = sessionCookies?.GetCookieHeaderFor(requestMessage.RequestUri!);

        if (cookieHeader == null)
        {
            return;
        }

        // Multiple Cookie header fields are not allowed, so an already-set Cookie header (e.g. a
        // user-defined one) is merged with the session cookies, with the existing cookies taking precedence
        if (requestMessage.Headers.TryGetValues("Cookie", out var existingCookieValues))
        {
            requestMessage.Headers.Remove("Cookie");
            cookieHeader = string.Join("; ", existingCookieValues) + "; " + cookieHeader;
        }

        requestMessage.Headers.TryAddWithoutValidation("Cookie", cookieHeader);
    }

    /// <summary>
    ///     Creates the <see cref="SLException" /> for an unsuccessful response, parsing the
    ///     Service Layer error details from the response body whenever possible.
    /// </summary>
    private static SLException CreateExceptionFromResponse(HttpStatusCode statusCode, string responseContent)
    {
        if (!string.IsNullOrWhiteSpace(responseContent))
        {
            try
            {
                var responseError = JsonSerializer.Deserialize<SLResponseError>(responseContent);

                if (responseError?.Error != null)
                {
                    return new SLException(responseError.Error.Message.Value, responseError.Error, statusCode, responseContent);
                }
            }
            catch (Exception)
            {
                // Not a parseable Service Layer error; fall through to the generic exception
            }
        }

        return new SLException($"The request failed with status code {(int)statusCode} ({statusCode}).", null, statusCode, responseContent);
    }

    /// <summary>
    ///     Provides a direct response from the Apache server that can be used for network testing and component monitoring.
    ///     In response to a PING request, the Apache server (load balancer or node) will respond directly with a simple PONG
    ///     response.
    /// </summary>
    /// <remarks>
    ///     This feature is only available on version 9.3 PL10 or above. See SAP Note
    ///     <see href="https://launchpad.support.sap.com/#/notes/2796799">2796799</see> for more details.
    /// </remarks>
    /// <returns>
    ///     A <see cref="SLPingResponse" /> object containing the response details.
    /// </returns>
    /// <param name="cancellationToken">
    ///     A token to cancel the asynchronous operation.
    /// </param>
    public async Task<SLPingResponse> PingAsync(CancellationToken cancellationToken = default) => await ExecutePingAsync("ping/", cancellationToken).ConfigureAwait(false);

    /// <summary>
    ///     Provides a direct response from the Apache server that can be used for network testing and component monitoring.
    ///     In response to a PING request, the Apache server (load balancer or node) will respond directly with a simple PONG
    ///     response.
    /// </summary>
    /// <remarks>
    ///     This feature is only available on version 9.3 PL10 or above. See SAP Note
    ///     <see href="https://launchpad.support.sap.com/#/notes/2796799">2796799</see> for more details.
    /// </remarks>
    /// <param name="node">
    ///     The specific node to be monitored. If not specified, the request will be directed to the load balancer.
    /// </param>
    /// <returns>
    ///     A <see cref="SLPingResponse" /> object containing the response details.
    /// </returns>
    /// <param name="cancellationToken">
    ///     A token to cancel the asynchronous operation.
    /// </param>
    public async Task<SLPingResponse> PingNodeAsync(int? node = null, CancellationToken cancellationToken = default) => await ExecutePingAsync(node.HasValue ? $"ping/node/{node}" : "ping/load-balancer", cancellationToken).ConfigureAwait(false);

    /// <summary>
    ///     Performs the ping request with the provided path segment.
    /// </summary>
    /// <remarks>
    ///     Any status code is allowed, as the ping endpoints report failures through a parseable response
    ///     body rather than exceptions — accordingly, ping failures don't invoke the OnError handlers.
    /// </remarks>
    private async Task<SLPingResponse> ExecutePingAsync(string path, CancellationToken cancellationToken = default)
    {
        cancellationToken.ThrowIfCancellationRequested();

        // The ping endpoints live at the server root, outside the versioned Service Layer path
        using var requestMessage = new HttpRequestMessage(HttpMethod.Get, new Uri(ServiceLayerRoot, "/" + path));

        var callContext = new SLCallContext { RequestMessage = requestMessage, AttemptNumber = 1 };
        await SendCoreAsync(callContext, SLRequestCredential.None, _ => true, HttpCompletionOption.ResponseContentRead, null, cancellationToken).ConfigureAwait(false);
        using var response = callContext.ResponseMessage!;
        var responseContent = await response.ReadStringAsync(cancellationToken).ConfigureAwait(false);

        try
        {
            var pingResponse = JsonSerializer.Deserialize<SLPingResponse>(responseContent, ProtocolSerializerOptions) ?? new SLPingResponse();
            pingResponse.IsSuccessStatusCode = response.IsSuccessStatusCode;
            pingResponse.StatusCode = response.StatusCode;
            return pingResponse;
        }
        catch (JsonException jsonException)
        {
            throw new SLException($"The ping response could not be parsed. Status code {(int)response.StatusCode} ({response.StatusCode}).",
                null,
                response.StatusCode,
                responseContent,
                jsonException);
        }
    }


    /// <summary>
    ///     Sets a <see cref="Func{T, TResult}" /> delegate that is called before every Service Layer request.
    /// </summary>
    /// <remarks>
    ///     The <see cref="SLCallContext" /> object provides various details about the call than can be used for logging and
    ///     error handling.
    ///     Response-related properties will be null in BeforeCall.
    /// </remarks>
    public SLConnection BeforeCall(Func<SLCallContext, Task> action)
    {
        _beforeCallHandlers.Add(action);
        return this;
    }

    /// <summary>
    ///     Sets a <see cref="Action{T}" /> delegate that is called before every Service Layer request.
    /// </summary>
    /// <remarks>
    ///     The <see cref="SLCallContext" /> object provides various details about the call than can be used for logging and
    ///     error handling.
    ///     Response-related properties will be null in BeforeCall.
    /// </remarks>
    public SLConnection BeforeCall(Action<SLCallContext> action)
    {
        _beforeCallHandlers.Add(WrapSyncHandler(action));
        return this;
    }

    /// <summary>
    ///     Sets a <see cref="Func{T, TResult}" /> delegate that is called after every Service Layer request.
    /// </summary>
    /// <remarks>
    ///     The <see cref="SLCallContext" /> object provides various details about the call than can be used for logging and
    ///     error handling.
    /// </remarks>
    public SLConnection AfterCall(Func<SLCallContext, Task> action)
    {
        _afterCallHandlers.Add(action);
        return this;
    }

    /// <summary>
    ///     Sets a <see cref="Action{T}" /> delegate that is called after every Service Layer request.
    /// </summary>
    /// <remarks>
    ///     The <see cref="SLCallContext" /> object provides various details about the call than can be used for logging and
    ///     error handling.
    /// </remarks>
    public SLConnection AfterCall(Action<SLCallContext> action)
    {
        _afterCallHandlers.Add(WrapSyncHandler(action));
        return this;
    }

    /// <summary>
    ///     Sets a <see cref="Func{T, TResult}" /> delegate that is called after every unsuccessful Service Layer request,
    ///     including one that failed before being sent, because its identity or access token couldn't be obtained.
    /// </summary>
    /// <remarks>
    ///     The <see cref="SLCallContext" /> object provides various details about the call than can be used for logging and
    ///     error handling.
    /// </remarks>
    public SLConnection OnError(Func<SLCallContext, Task> action)
    {
        _onErrorHandlers.Add(action);
        return this;
    }

    /// <summary>
    ///     Sets a <see cref="Action{T}" /> delegate that is called after every unsuccessful Service Layer request,
    ///     including one that failed before being sent, because its identity or access token couldn't be obtained.
    /// </summary>
    /// <remarks>
    ///     The <see cref="SLCallContext" /> object provides various details about the call than can be used for logging and
    ///     error handling.
    /// </remarks>
    public SLConnection OnError(Action<SLCallContext> action)
    {
        _onErrorHandlers.Add(WrapSyncHandler(action));
        return this;
    }

    private static Func<SLCallContext, Task> WrapSyncHandler(Action<SLCallContext> action)
    {
        return callContext =>
        {
            action(callContext);
            return Task.CompletedTask;
        };
    }

    private static async Task RaiseEventsAsync(List<Func<SLCallContext, Task>> handlers, SLCallContext callContext)
    {
        foreach (var handler in handlers)
        {
            await handler(callContext).ConfigureAwait(false);
        }
    }
}
