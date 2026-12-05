using System;
using System.Net;

namespace Microsoft.eShopWeb.PublicApi.Billing;

/// <summary>An answer the app gives when it cannot carry out a request: a status and a caller-safe reason.</summary>
public class BillingException : Exception
{
    public int StatusCode { get; }

    public BillingException(int statusCode, string message, Exception? inner = null) : base(message, inner)
    {
        StatusCode = statusCode;
    }

    public static BillingException BadRequest(string message) => new((int)HttpStatusCode.BadRequest, message);
    public static BillingException NotFound(string message) => new((int)HttpStatusCode.NotFound, message);
    public static BillingException Conflict(string message) => new((int)HttpStatusCode.Conflict, message);
}
