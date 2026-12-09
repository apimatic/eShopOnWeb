using System;

namespace Microsoft.eShopWeb.PublicApi.Maxio;

/// <summary>A request the app cannot carry out; answered as a 4xx (or 5xx) with the reason.</summary>
public class BillingException : Exception
{
    public int StatusCode { get; }

    public BillingException(int statusCode, string message, Exception? inner = null) : base(message, inner)
    {
        StatusCode = statusCode;
    }

    public static BillingException NotFound(string m) => new(404, m);
    public static BillingException Conflict(string m) => new(409, m);
    public static BillingException Invalid(string m) => new(422, m);
}
