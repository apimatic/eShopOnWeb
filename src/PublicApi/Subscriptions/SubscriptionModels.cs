using System;
using System.Collections.Generic;

namespace Microsoft.eShopWeb.PublicApi.Subscriptions;

public sealed class SubscriptionPlanDto
{
    public string Handle { get; set; } = string.Empty;
    public string Name { get; set; } = string.Empty;
    public string? Description { get; set; }
    public int PriceInCents { get; set; }
    public int BillingInterval { get; set; }
    public string? IntervalUnit { get; set; }
    public bool RequiresPaymentMethod { get; set; }
    public string ProductFamilyHandle { get; set; } = string.Empty;
}

public sealed class SubscriptionDto
{
    public string Id { get; set; } = string.Empty;
    public string State { get; set; } = string.Empty;
    public string PlanHandle { get; set; } = string.Empty;
    public string PlanName { get; set; } = string.Empty;
    public int PriceInCents { get; set; }
    public int BillingInterval { get; set; }
    public string? IntervalUnit { get; set; }
    public DateTimeOffset? NextBillingAt { get; set; }
    public DateTimeOffset? ActivatedAt { get; set; }
    public DateTimeOffset? CreatedAt { get; set; }
    public string? PaymentCollectionMethod { get; set; }
    public string? CustomerReference { get; set; }
}

public sealed class SubscriptionPlanListResponse : BaseResponse
{
    public SubscriptionPlanListResponse(Guid correlationId) : base(correlationId) { }
    public SubscriptionPlanListResponse() { }

    public List<SubscriptionPlanDto> Plans { get; set; } = new List<SubscriptionPlanDto>();
}

public sealed class SubscribeRequest : BaseRequest
{
    public string ProductHandle { get; init; } = string.Empty;
}

public sealed class SubscribeResponse : BaseResponse
{
    public SubscribeResponse(Guid correlationId) : base(correlationId) { }
    public SubscribeResponse() { }

    public SubscriptionDto Subscription { get; set; } = new();
    public bool CreatedNewSubscription { get; set; }
}

public sealed class MySubscriptionListResponse : BaseResponse
{
    public MySubscriptionListResponse(Guid correlationId) : base(correlationId) { }
    public MySubscriptionListResponse() { }

    public ICollection<SubscriptionDto> Subscriptions { get; set; } = new List<SubscriptionDto>();
}

public sealed class SubscriptionPlanNotFoundException : Exception
{
    public SubscriptionPlanNotFoundException(string handle, string familyHandle)
        : base($"Plan '{handle}' was not found in product family '{familyHandle}'.") { }
}

public sealed class PaymentMethodRequiredException : Exception
{
    public PaymentMethodRequiredException(string handle)
        : base($"Plan '{handle}' requires a payment method. This endpoint only enrolls plans that do not require card capture.") { }
}
