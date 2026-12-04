using System;
using System.Threading;

namespace Microsoft.eShopWeb.PublicApi.Billing;

/// <summary>A failure the endpoint answers with a 4xx/5xx status and a reason.</summary>
public class BillingException : Exception
{
    public int Status { get; }

    public BillingException(int status, string message, Exception? inner = null) : base(message, inner)
    {
        Status = status;
    }

    public static BillingException NotFound(string message) => new(404, message);
    public static BillingException Conflict(string message) => new(409, message);
    public static BillingException BadRequest(string message) => new(400, message);
    public static BillingException Unprocessable(string message) => new(422, message);
}

/// <summary>A write whose connection failed (or whose success body was unreadable): Maxio may have acted.</summary>
public sealed class BillingUnknownOutcomeException : BillingException
{
    public BillingUnknownOutcomeException(string message, Exception? inner = null) : base(502, message, inner) { }
}

/// <summary>Holds the last non-2xx body Maxio sent for the call in progress (read by the gateway's error mapper).</summary>
public sealed class MaxioErrorBody
{
    public static readonly AsyncLocal<MaxioErrorBody?> Current = new();
    public string? Body { get; set; }
}
