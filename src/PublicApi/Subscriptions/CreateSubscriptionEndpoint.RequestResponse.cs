using System;

namespace Microsoft.eShopWeb.PublicApi.Subscriptions;

public sealed class CreateSubscriptionRequest : BaseRequest
{
    public CreateSubscriptionRequest()
    {
    }

    public CreateSubscriptionRequest(string planHandle, string userId, string email)
    {
        PlanHandle = planHandle;
        UserId = userId;
        Email = email;
    }

    /// <summary>Handle of a plan listed by GET /api/subscription-plans.</summary>
    public string PlanHandle { get; set; } = string.Empty;

    /// <summary>Resolved from the bearer token; never trusted from the request body.</summary>
    public string UserId { get; set; } = string.Empty;

    /// <summary>Resolved from the bearer token; never trusted from the request body.</summary>
    public string Email { get; set; } = string.Empty;
}

public sealed class CreateSubscriptionResponse : BaseResponse
{
    public CreateSubscriptionResponse(Guid correlationId) : base(correlationId)
    {
    }

    public CreateSubscriptionResponse()
    {
    }

    public SubscriptionView Subscription { get; set; } = new();

    /// <summary>True when this call created the subscription; false for an idempotent replay.</summary>
    public bool Created { get; set; }
}
