using System;
using System.Net;

namespace Microsoft.eShopWeb.PublicApi.Billing;

/// <summary>A request the app cannot carry out: surfaces as a 4xx/5xx with a reason.</summary>
public class BillingException : Exception
{
    public int StatusCode { get; }

    public BillingException(int statusCode, string message, Exception? inner = null) : base(message, inner)
    {
        StatusCode = statusCode;
    }

    public static BillingException BadRequest(string m) => new(400, m);
    public static BillingException NotFound(string m) => new(404, m);
    public static BillingException Conflict(string m) => new(409, m);
    public static BillingException Unprocessable(string m) => new(422, m);
}
