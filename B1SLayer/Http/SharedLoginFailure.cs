using System;
using System.Net.Http;

namespace B1SLayer;

/// <summary>
///     The failure of a login, for the callers that were waiting for it.
/// </summary>
/// <remarks>
///     Each of them gets an exception of its own, because an exception also tells what happened to the request it ends,
///     and because the details of a Service Layer error can be changed by whoever catches it.
/// </remarks>
internal sealed class SharedLoginFailure
{
    private readonly Exception _failure;

    private SharedLoginFailure(Exception failure, TimeSpan loginTimeout)
    {
        _failure = Copy(failure);
        LoginTimeout = loginTimeout;
    }

    /// <summary>
    ///     Gets the time the login was given to complete.
    /// </summary>
    public TimeSpan LoginTimeout { get; }

    /// <summary>
    ///     Gets whether the login failed because that time was over.
    /// </summary>
    public bool IsTimeout => _failure is SLTimeoutException;

    /// <summary>
    ///     Describes the given failure, or returns null when it only concerns the caller it happened to, such as its own
    ///     cancellation.
    /// </summary>
    public static SharedLoginFailure? From(Exception? failure, TimeSpan loginTimeout) =>
        failure is SLException or HttpRequestException ? new SharedLoginFailure(failure, loginTimeout) : null;

    public Exception CreateException() => Copy(_failure);

    private static Exception Copy(Exception failure) => failure switch
    {
        SLTimeoutException timeout => new SLTimeoutException(timeout.Message, timeout.InnerException) { IsLoginFailure = true, RequestMayHaveBeenSent = false },
        SLException exception => new SLException(exception.Message, Copy(exception.ErrorDetails), exception.StatusCode, exception.ResponseContent, exception.InnerException)
        {
            IsLoginFailure = true,
            RequestMayHaveBeenSent = false
        },
#if NET
        HttpRequestException exception => new HttpRequestException(exception.HttpRequestError, exception.Message, exception.InnerException, exception.StatusCode),
#else
        HttpRequestException exception => new HttpRequestException(exception.Message, exception.InnerException),
#endif
        _ => throw new ArgumentOutOfRangeException(nameof(failure))
    };

    private static SLErrorDetails? Copy(SLErrorDetails? details) => details == null
        ? null
        : new SLErrorDetails
        {
            Code = details.Code,
            Message = new SLErrorMessage { Lang = details.Message?.Lang, Value = details.Message?.Value }
        };
}
