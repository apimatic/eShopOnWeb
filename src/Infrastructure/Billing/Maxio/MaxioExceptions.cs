using System;
using System.Collections.Generic;
using System.Net;

namespace Microsoft.eShopWeb.Infrastructure.Billing.Maxio;

/// <summary>Maxio answered an operation with a non-success HTTP status.</summary>
public sealed class MaxioApiException : Exception
{
    public MaxioApiException(string operation, HttpStatusCode statusCode, IReadOnlyList<string> errors, TimeSpan? retryAfter = null)
        : base($"Maxio operation '{operation}' failed with HTTP {(int)statusCode}.")
    {
        Operation = operation;
        StatusCode = statusCode;
        Errors = errors;
        RetryAfter = retryAfter;
    }

    /// <summary>The spec <c>operationId</c> that failed.</summary>
    public string Operation { get; }

    public HttpStatusCode StatusCode { get; }

    /// <summary>Messages extracted from the spec's error models; empty when the body carried none.</summary>
    public IReadOnlyList<string> Errors { get; }

    public TimeSpan? RetryAfter { get; }

    /// <summary>The request never took effect and repeating it later may succeed (rate limiting or a server-side fault).</summary>
    public bool IsTransient => StatusCode == HttpStatusCode.TooManyRequests || (int)StatusCode >= 500;
}

/// <summary>No usable HTTP response was obtained from Maxio (connection failure or timeout).</summary>
public sealed class MaxioUnreachableException : Exception
{
    public MaxioUnreachableException(string operation, Exception innerException)
        : base($"Maxio operation '{operation}' got no response.", innerException)
    {
        Operation = operation;
    }

    public string Operation { get; }
}

/// <summary>Maxio answered successfully but the payload does not match the specification.</summary>
public sealed class MaxioProtocolException : Exception
{
    public MaxioProtocolException(string operation, string problem, Exception? innerException = null)
        : base($"Maxio operation '{operation}' returned an unexpected payload: {problem}", innerException)
    {
        Operation = operation;
    }

    public string Operation { get; }
}
