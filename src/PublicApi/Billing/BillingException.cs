using System;
using Microsoft.AspNetCore.Http;

namespace Microsoft.eShopWeb.PublicApi.Billing;

/// <summary>The app cannot carry out the request: answered as a 4xx (or 5xx when Maxio is unavailable) with a reason.</summary>
public class BillingException : Exception
{
    public int StatusCode { get; }

    public BillingException(int statusCode, string message, Exception? inner = null) : base(message, inner)
    {
        StatusCode = statusCode;
    }

    public IResult ToResult() => Results.Json(new { statusCode = StatusCode, message = Message }, statusCode: StatusCode);
}
