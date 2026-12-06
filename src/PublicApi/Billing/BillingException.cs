using System;

namespace Microsoft.eShopWeb.PublicApi.Billing;

/// <summary>A request the app cannot carry out: answered with <see cref="Status"/> and <see cref="Reason"/>.</summary>
public class BillingException : Exception
{
    public int Status { get; }
    public string Reason { get; }
    /// <summary>The Maxio status that caused this, when Maxio answered (0 otherwise).</summary>
    public int MaxioStatus { get; }
    /// <summary>True when the connection failed after Maxio may have acted.</summary>
    public bool OutcomeUnknown { get; init; }

    public BillingException(int status, string reason, int maxioStatus = 0, Exception? inner = null)
        : base(reason, inner)
    {
        Status = status;
        Reason = reason;
        MaxioStatus = maxioStatus;
    }

    public static BillingException NotFound(string reason) => new(404, reason);
    public static BillingException Conflict(string reason) => new(409, reason);
    public static BillingException Invalid(string reason) => new(422, reason);
    public static BillingException BadRequest(string reason) => new(400, reason);
}
