using System;
using System.Collections.Generic;
using System.ComponentModel.DataAnnotations;
using System.Text.Json.Serialization;
using Microsoft.eShopWeb.ApplicationCore.Interfaces;

namespace Microsoft.eShopWeb.PublicApi.SubscriptionEndpoints;

[JsonUnmappedMemberHandling(JsonUnmappedMemberHandling.Disallow)]
public sealed class SubscribeRequest : BaseRequest
{
    [Required, StringLength(255)]
    public string PlanHandle { get; init; } = "";

    // Identity stores email but not personal names. These fields are used only on first signup.
    [StringLength(100, MinimumLength = 1)]
    public string? FirstName { get; init; }

    [StringLength(100, MinimumLength = 1)]
    public string? LastName { get; init; }
}

public sealed class SubscribeResponse(Guid correlationId, Subscription subscription) : BaseResponse(correlationId)
{
    public Subscription Subscription { get; } = subscription;
}

public sealed class ListPlansResponse(IReadOnlyList<SubscriptionPlan> plans) : BaseResponse
{
    public IReadOnlyList<SubscriptionPlan> Plans { get; } = plans;
}

public sealed class MySubscriptionsResponse(IReadOnlyList<Subscription> subscriptions) : BaseResponse
{
    public IReadOnlyList<Subscription> Subscriptions { get; } = subscriptions;
}
