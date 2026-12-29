using System;
using System.Collections.Generic;
using System.Security.Claims;
using System.Threading;
using Microsoft.AspNetCore.Http;
using Microsoft.eShopWeb.PublicApi.Maxio;

namespace Microsoft.eShopWeb.PublicApi.SubscriptionEndpoints;

/// <summary>Body of POST /api/subscriptions and POST /api/subscriptions/{id}/switch.</summary>
public class PlanHandleBody
{
    public string? PlanHandle { get; set; }
}

/// <summary>Internal call context: caller identity comes from the JWT, never from the body.</summary>
public record SubscriptionCall(string? UserName, int SubscriptionId, string? PlanHandle, CancellationToken Ct)
{
    public static string? UserOf(ClaimsPrincipal user) => user.FindFirst(ClaimTypes.Name)?.Value;
}

public class ListSubscriptionPlansResponse : BaseResponse
{
    public List<PlanInfo> Plans { get; set; } = new();
    public bool IsComplete { get; set; }
}

public class ListMySubscriptionsResponse : BaseResponse
{
    public List<SubscriptionInfo> Subscriptions { get; set; } = new();
}

public class SubscriptionResponse : BaseResponse
{
    public SubscriptionInfo? Subscription { get; set; }
    public int SubscriptionId { get; set; }
    public string? PlanHandle { get; set; }
    public string? PlanName { get; set; }
    public long? PriceInCents { get; set; }
    public string? State { get; set; }
    public DateTimeOffset? NextBillingDate { get; set; }
    public DateTimeOffset? CanceledAt { get; set; }

    public static SubscriptionResponse From(SubscriptionInfo s) => new()
    {
        Subscription = s,
        SubscriptionId = s.SubscriptionId,
        PlanHandle = s.PlanHandle,
        PlanName = s.PlanName,
        PriceInCents = s.PriceInCents,
        State = s.State,
        NextBillingDate = s.NextBillingDate,
        CanceledAt = s.CanceledAt,
    };
}

public static class SubscriptionResults
{
    public static IResult Failure(MaxioServiceException ex) =>
        Results.Json(new { statusCode = ex.StatusCode, message = ex.Message }, statusCode: ex.StatusCode);
}
