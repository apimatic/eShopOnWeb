using System.Collections.Generic;
using System.ComponentModel.DataAnnotations;
using System.Text.Json.Serialization;
using Microsoft.eShopWeb.ApplicationCore.Interfaces;

namespace Microsoft.eShopWeb.PublicApi.SubscriptionEndpoints;

[JsonUnmappedMemberHandling(JsonUnmappedMemberHandling.Disallow)]
public class SubscribeRequest : BaseRequest
{
    [Required, MaxLength(255)]
    public string ProductHandle { get; set; } = string.Empty;
}

public record ListPlansResponse(IReadOnlyList<SubscriptionPlan> Plans);

public record MySubscriptionsResponse(IReadOnlyList<Subscription> Subscriptions);
