using System;
using System.Net;

namespace Microsoft.eShopWeb.PublicApi.Payments;

/// <summary>A failure the caller can be told about. Carries a caller-safe message only.</summary>
public sealed class PaymentException : Exception
{
    public HttpStatusCode Status { get; }
    public string Code { get; }
    public string? DebugId { get; }

    public PaymentException(HttpStatusCode status, string code, string message, string? debugId = null, Exception? inner = null)
        : base(message, inner)
    {
        Status = status;
        Code = code;
        DebugId = debugId;
    }

    public static PaymentException NotFound(string what) => new(HttpStatusCode.NotFound, "not_found", $"{what} not found.");
    public static PaymentException Conflict(string message) => new(HttpStatusCode.Conflict, "conflict", message);
    public static PaymentException Invalid(string message) => new(HttpStatusCode.BadRequest, "invalid_request", message);
}
