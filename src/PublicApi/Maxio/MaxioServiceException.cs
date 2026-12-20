using System;
using System.Net;

namespace Microsoft.eShopWeb.PublicApi.Maxio;

/// <summary>
/// Single failure type at the Maxio integration boundary. The message is caller-safe;
/// provider diagnostics stay in the logs.
/// </summary>
public sealed class MaxioServiceException : Exception
{
    public MaxioServiceException(
        string message,
        HttpStatusCode? statusCode = null,
        Exception? innerException = null,
        bool outcomeUnknown = false,
        bool callerError = false)
        : base(message, innerException)
    {
        StatusCode = statusCode;
        OutcomeUnknown = outcomeUnknown;
        CallerError = callerError;
    }

    public HttpStatusCode? StatusCode { get; }
    public bool OutcomeUnknown { get; }
    public bool CallerError { get; }
}
