using System;

namespace Microsoft.eShopWeb.PublicApi.Billing;

/// <summary>A billing request the app cannot carry out; carries the HTTP status and a caller-safe reason.</summary>
public class BillingException : Exception
{
    public int Status { get; }

    public BillingException(int status, string reason, Exception? inner = null) : base(reason, inner)
    {
        Status = status;
    }

    public static BillingException NotFound(string reason) => new(404, reason);
    public static BillingException Conflict(string reason) => new(409, reason);
    public static BillingException Invalid(string reason) => new(422, reason);
}
