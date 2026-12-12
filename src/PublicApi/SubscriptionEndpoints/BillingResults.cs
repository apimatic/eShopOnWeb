using System;
using System.Collections.Generic;
using Microsoft.AspNetCore.Http;
using Microsoft.eShopWeb.PublicApi.Billing;

namespace Microsoft.eShopWeb.PublicApi.SubscriptionEndpoints;

/// <summary>The one mapping from billing failures to HTTP responses, shared by every subscription endpoint.</summary>
public static class BillingResults
{
    public static IResult From(BillingException ex, Guid correlationId)
    {
        var (status, title) = ex.Kind switch
        {
            BillingFailureKind.PlanNotOffered => (StatusCodes.Status400BadRequest, "Unknown subscription plan"),
            BillingFailureKind.Rejected => (StatusCodes.Status422UnprocessableEntity, "Subscription request rejected"),
            BillingFailureKind.OutcomeUnknown => (StatusCodes.Status503ServiceUnavailable, "Subscription outcome not confirmed"),
            // Our quota is spent, or we cannot proceed without the provider having answered badly: retry later.
            _ when ex.ProviderStatus is null or StatusCodes.Status429TooManyRequests => (StatusCodes.Status503ServiceUnavailable, "Billing temporarily unavailable"),
            _ => (StatusCodes.Status502BadGateway, "Billing temporarily unavailable"),
        };

        var extensions = new Dictionary<string, object?> { ["correlationId"] = correlationId };
        if (ex.Details.Count > 0)
            extensions["errors"] = ex.Details;

        // ex.Message is caller-safe by construction (BillingException never carries SDK text).
        return Results.Problem(detail: ex.Message, statusCode: status, title: title, extensions: extensions);
    }
}
