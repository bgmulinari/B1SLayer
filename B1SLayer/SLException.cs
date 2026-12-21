using System;
using System.Collections.Generic;
using System.Net;

namespace B1SLayer;

/// <summary>
///     Represents a Service Layer exception.
/// </summary>
public class SLException : Exception
{
    internal SLException(string? message, SLErrorDetails? errorDetails, Exception? innerException) : base(message, innerException)
    {
        ErrorDetails = errorDetails;
    }

    internal SLException(string? message, SLErrorDetails? errorDetails, HttpStatusCode? statusCode, string? responseContent, Exception? innerException = null)
        : base(message, innerException)
    {
        ErrorDetails = errorDetails;
        StatusCode = statusCode;
        ResponseContent = responseContent;
    }

    /// <summary>
    ///     Gets the error details of a Service Layer exception.
    ///     Null when the response body was not a parseable Service Layer error.
    /// </summary>
    public SLErrorDetails? ErrorDetails { get; }

    /// <summary>
    ///     Gets the HTTP status code of the response that caused this exception, or null when no response was received.
    /// </summary>
    public HttpStatusCode? StatusCode { get; }

    /// <summary>
    ///     Gets the raw content of the response that caused this exception, or null when no response was received.
    /// </summary>
    public string? ResponseContent { get; }

    /// <summary>
    ///     Gets whether this is the failure to log in for a session, instead of the failure of the request that needed it.
    /// </summary>
    /// <remarks>
    ///     A Service Layer that can't be reached at all fails a login with an <see cref="System.Net.Http.HttpRequestException" />,
    ///     as it does any request.
    /// </remarks>
    public bool IsLoginFailure { get; internal set; }

    /// <summary>
    ///     Gets whether the request may have been sent to the Service Layer, by this attempt or an earlier one, in which
    ///     case what it asked for may have been done. A login doesn't count as the request.
    /// </summary>
    /// <remarks>
    ///     False only when it is certain that nothing was sent, which makes it safe to send the request again. That is the
    ///     case when the login a request started with failed. True doesn't mean that anything was done: it stays true, for
    ///     example, for a request that was answered with a 401 before the login failed.
    /// </remarks>
    public bool RequestMayHaveBeenSent { get; internal set; } = true;

    /// <summary>
    ///     Gets the failures of the earlier attempts of the request, in the order they happened. Empty when there were
    ///     none.
    /// </summary>
    /// <remarks>
    ///     Not available for a request that ends with a failure to get its identity or access token, which is thrown as it
    ///     is. The <see cref="SLConnection.OnError(Action{SLCallContext})" /> handlers get to see the failure of every attempt.
    /// </remarks>
    public IReadOnlyList<Exception> PreviousFailures { get; internal set; } = [];
}
