using System;
using System.Collections.Generic;
using System.Linq;
using System.Net;

namespace Microsoft.eShopWeb.PublicApi.Payments;

public sealed class PayPalApiException : Exception
{
    public PayPalApiException(
        HttpStatusCode statusCode,
        string name,
        string message,
        string? debugId,
        IReadOnlyList<string> issues)
        : base(BuildMessage(statusCode, name, message, debugId, issues))
    {
        StatusCode = statusCode;
        PayPalErrorName = name;
        PayPalMessage = message;
        DebugId = debugId;
        Issues = issues;
    }

    public HttpStatusCode StatusCode { get; }
    public string PayPalErrorName { get; }
    public string PayPalMessage { get; }
    public string? DebugId { get; }
    public IReadOnlyList<string> Issues { get; }

    private static string BuildMessage(
        HttpStatusCode statusCode,
        string name,
        string message,
        string? debugId,
        IReadOnlyList<string> issues)
    {
        var detail = issues.Count > 0 ? $" ({string.Join("; ", issues)})" : string.Empty;
        var debug = string.IsNullOrWhiteSpace(debugId) ? string.Empty : $" [debug_id={debugId}]";
        return $"PayPal returned {(int)statusCode} {name}: {message}{detail}{debug}";
    }
}
