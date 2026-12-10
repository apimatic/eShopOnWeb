using System;

namespace Microsoft.eShopWeb.PublicApi.Maxio;

/// <summary>A request the app cannot carry out: surfaces as an HTTP status with a reason.</summary>
public class BillingException : Exception
{
    public int Status { get; }

    public BillingException(int status, string message, Exception? inner = null) : base(message, inner)
    {
        Status = status;
    }

    public static BillingException NotFound(string message) => new(404, message);
    public static BillingException BadRequest(string message) => new(400, message);
    public static BillingException Conflict(string message) => new(409, message);
}
