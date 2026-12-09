using System;
using System.Net;

namespace Microsoft.eShopWeb.PublicApi.Billing;

/// <summary>An expected refusal: the app cannot carry out the request. Becomes a 4xx/5xx with a reason.</summary>
public class BillingException : Exception
{
    public int StatusCode { get; }

    public BillingException(int statusCode, string reason, Exception? inner = null) : base(reason, inner)
    {
        StatusCode = statusCode;
    }

    public static BillingException BadRequest(string reason) => new((int)HttpStatusCode.BadRequest, reason);
    public static BillingException NotFound(string reason) => new((int)HttpStatusCode.NotFound, reason);
    public static BillingException Conflict(string reason) => new((int)HttpStatusCode.Conflict, reason);
}
