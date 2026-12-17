using System.Collections.Generic;
using System.Linq;
using BlazorShared.Models;
using Microsoft.AspNetCore.Mvc;
using Microsoft.eShopWeb.ApplicationCore.Entities.Billing;
using CoreSubscriptionPlan = Microsoft.eShopWeb.ApplicationCore.Entities.Billing.SubscriptionPlanDto;
using CoreSubscriptionSummary = Microsoft.eShopWeb.ApplicationCore.Entities.Billing.SubscriptionSummaryDto;

namespace Microsoft.eShopWeb.PublicApi.SubscriptionEndpoints;

public static class SubscriptionEndpointMapping
{
    public static SubscriptionPlanDto MapPlan(CoreSubscriptionPlan source)
    {
        return new SubscriptionPlanDto
        {
            ProductId = source.ProductId,
            Handle = source.Handle,
            Name = source.Name,
            Description = source.Description,
            PriceInCents = source.PriceInCents,
            Price = source.Price,
            Interval = source.Interval,
            IntervalUnit = source.IntervalUnit,
            RequireCreditCard = source.RequireCreditCard,
            Taxable = source.Taxable
        };
    }

    public static SubscriptionDto MapSubscription(CoreSubscriptionSummary source)
    {
        return new SubscriptionDto
        {
            SubscriptionId = source.SubscriptionId,
            CustomerId = source.CustomerId,
            ProductId = source.ProductId,
            PlanHandle = source.PlanHandle,
            PlanName = source.PlanName,
            PriceInCents = source.PriceInCents,
            Price = source.Price,
            Interval = source.Interval,
            IntervalUnit = source.IntervalUnit,
            State = source.State,
            NextBillingDate = source.NextBillingDate,
            CurrentPeriodEndsAt = source.CurrentPeriodEndsAt,
            NextAssessmentAt = source.NextAssessmentAt,
            Reference = source.Reference
        };
    }

    public static ActionResult ToActionResult(BillingFailure failure)
    {
        var statusCode = MapStatusCode(failure);
        var error = new ErrorDetails
        {
            StatusCode = statusCode,
            Message = failure.Details is { Count: > 0 }
                ? string.Join("; ", failure.Details)
                : failure.Message
        };
        return new ObjectResult(error) { StatusCode = statusCode };
    }

    public static int MapStatusCode(BillingFailure failure)
    {
        return failure.Kind switch
        {
            BillingFailureKind.InvalidRequest => 400,
            BillingFailureKind.Conflict => 409,
            BillingFailureKind.NotFound => 404,
            BillingFailureKind.ProviderUnavailable => failure.ProviderStatusCode == 429 ? 503 : 502,
            BillingFailureKind.ProviderRejected => MapProviderRejectedStatus(failure.ProviderStatusCode),
            _ => 500
        };
    }

    private static int MapProviderRejectedStatus(int? providerStatusCode)
    {
        if (providerStatusCode is int code
            && code >= 400
            && code < 500
            && code != 401
            && code != 403
            && code != 429)
        {
            return code;
        }

        return 502;
    }
}
