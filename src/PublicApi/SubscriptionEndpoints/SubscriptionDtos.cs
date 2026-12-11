using System;
using System.Collections.Generic;
using Microsoft.eShopWeb.ApplicationCore.Interfaces;

namespace Microsoft.eShopWeb.PublicApi.SubscriptionEndpoints;

public class ListSubscriptionPlansResponse : BaseResponse
{
    public ListSubscriptionPlansResponse(Guid correlationId) : base(correlationId) { }
    public ListSubscriptionPlansResponse() { }

    public List<PlanDto> Plans { get; set; } = new();
    /// <summary>False when the plan listing was cut short by the page cap.</summary>
    public bool IsComplete { get; set; } = true;
}

public class CreateSubscriptionRequest : BaseRequest
{
    /// <summary>Handle of the plan to subscribe to; must be one returned by GET /api/subscription-plans.</summary>
    public string? PlanHandle { get; set; }
}

public class SubscriptionResponse : BaseResponse
{
    public SubscriptionResponse(Guid correlationId) : base(correlationId) { }
    public SubscriptionResponse() { }

    public SubscriptionDto? Subscription { get; set; }
}

public class ListMySubscriptionsResponse : BaseResponse
{
    public ListMySubscriptionsResponse(Guid correlationId) : base(correlationId) { }
    public ListMySubscriptionsResponse() { }

    public List<SubscriptionDto> Subscriptions { get; set; } = new();
}

internal static class SubscriptionResults
{
    public static Microsoft.AspNetCore.Http.IResult From(SubscriptionException ex) => ex.Failure switch
    {
        SubscriptionFailure.InvalidRequest or SubscriptionFailure.PlanNotOffered => Problem(400, ex),
        SubscriptionFailure.Rejected => Problem(422, ex),
        SubscriptionFailure.Unavailable => Problem(503, ex),
        SubscriptionFailure.Timeout => Problem(504, ex),
        _ => Problem(502, ex),
    };

    private static Microsoft.AspNetCore.Http.IResult Problem(int status, SubscriptionException ex) =>
        Microsoft.AspNetCore.Http.Results.Json(new { statusCode = status, message = ex.Message, errors = ex.Errors }, statusCode: status);
}
