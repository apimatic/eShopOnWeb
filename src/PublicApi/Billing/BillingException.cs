using System;
using System.Net;

namespace Microsoft.eShopWeb.PublicApi.Billing;

/// <summary>An error the app answers with a 4xx/5xx and a reason.</summary>
public class BillingException : Exception
{
    public int StatusCode { get; }
    /// <summary>True when Maxio refused the call (so the provider's record should be re-read).</summary>
    public bool FromProvider { get; }

    public BillingException(int statusCode, string message, bool fromProvider = false, Exception? inner = null)
        : base(message, inner)
    {
        StatusCode = statusCode;
        FromProvider = fromProvider;
    }

    public static BillingException BadRequest(string message) => new(400, message);
    public static BillingException NotFound(string message) => new(404, message);
    public static BillingException Conflict(string message) => new(409, message);
    public static BillingException Unprocessable(string message) => new(422, message);
}
