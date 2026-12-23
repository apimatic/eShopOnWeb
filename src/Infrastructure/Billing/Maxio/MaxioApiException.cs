using System;
using System.Collections.Generic;
using System.Net;

namespace Microsoft.eShopWeb.Infrastructure.Billing.Maxio;

/// <summary>
/// Maxio answered a request with a non-success status.
/// </summary>
public sealed class MaxioApiException : Exception
{
    public MaxioApiException(string operationId, HttpStatusCode statusCode, IReadOnlyList<string> errors)
        : base($"Maxio operation '{operationId}' failed with HTTP {(int)statusCode}" +
               (errors.Count == 0 ? "." : $": {string.Join(" ", errors)}"))
    {
        OperationId = operationId;
        StatusCode = statusCode;
        Errors = errors;
    }

    /// <summary>The <c>operationId</c> of the failed operation in the Maxio OpenAPI document.</summary>
    public string OperationId { get; }

    public HttpStatusCode StatusCode { get; }

    /// <summary>Messages extracted from the error body; empty when the body carried none.</summary>
    public IReadOnlyList<string> Errors { get; }
}

/// <summary>
/// Maxio could not be reached, timed out, or answered with something that is not the
/// documented response for the operation.
/// </summary>
public sealed class MaxioTransportException : Exception
{
    public MaxioTransportException(string operationId, string message, Exception? innerException = null)
        : base($"Maxio operation '{operationId}' failed: {message}", innerException)
    {
        OperationId = operationId;
    }

    public string OperationId { get; }
}
