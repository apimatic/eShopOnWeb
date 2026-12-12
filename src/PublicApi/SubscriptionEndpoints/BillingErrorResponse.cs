using System.Collections.Generic;
using Microsoft.AspNetCore.Http;
using Microsoft.eShopWeb.PublicApi.Billing;

namespace Microsoft.eShopWeb.PublicApi.SubscriptionEndpoints;

/// <summary>Error body for the subscription endpoints. Never carries provider internals.</summary>
public class BillingErrorResponse
{
    public int StatusCode { get; set; }
    public string Message { get; set; } = string.Empty;

    /// <summary>Provider validation messages the caller can act on (e.g. why a subscription was refused).</summary>
    public List<string> Errors { get; set; } = new();

    public static IResult From(BillingException ex) => Results.Json(
        new BillingErrorResponse
        {
            StatusCode = ex.HttpStatus,
            Message = ex.Message,
            Errors = new List<string>(ex.Errors),
        },
        statusCode: ex.HttpStatus);

    public static IResult Unauthorized() => Results.Json(
        new BillingErrorResponse
        {
            StatusCode = StatusCodes.Status401Unauthorized,
            Message = "The token does not identify a known user.",
        },
        statusCode: StatusCodes.Status401Unauthorized);
}
