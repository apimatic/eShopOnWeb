using System;
using System.Net;

namespace Microsoft.eShopWeb.PublicApi.Billing;

/// <summary>A request the app cannot carry out. Rendered by ExceptionMiddleware as a 4xx/5xx with a reason.</summary>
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
    public static BillingException Unprocessable(string reason) => new(422, reason);
}
