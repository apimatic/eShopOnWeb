using System;
using System.Collections.Generic;
using System.Threading;
using System.Threading.Tasks;

namespace Microsoft.eShopWeb.PublicApi.Subscriptions;

public sealed class SubscriptionPlansRequest : BaseRequest
{
    internal string? AuthenticatedName { get; set; }
}

public sealed class SubscribeToPlanRequest : BaseRequest
{
    public string PlanHandle { get; init; } = string.Empty;
    internal string? AuthenticatedName { get; set; }
}

public sealed class MySubscriptionsRequest : BaseRequest
{
    internal string? AuthenticatedName { get; set; }
}

public sealed class SubscriptionPlansResponse : BaseResponse
{
    public SubscriptionPlansResponse(Guid correlationId) : base(correlationId)
    {
    }

    public SubscriptionPlansResponse()
    {
    }

    public List<SubscriptionPlanDto> Plans { get; set; } = new();
}

public sealed class MySubscriptionsResponse : BaseResponse
{
    public MySubscriptionsResponse(Guid correlationId) : base(correlationId)
    {
    }

    public MySubscriptionsResponse()
    {
    }

    public List<SubscriptionDto> Subscriptions { get; set; } = new();
}

public sealed class SubscribeToPlanResponse : BaseResponse
{
    public SubscribeToPlanResponse(Guid correlationId) : base(correlationId)
    {
    }

    public SubscribeToPlanResponse()
    {
    }

    public SubscriptionDto Subscription { get; set; } = new();
}

public sealed class SubscriptionPlanDto
{
    public string Handle { get; set; } = string.Empty;
    public string Name { get; set; } = string.Empty;
    public string? Description { get; set; }
    public long PriceInCents { get; set; }
    public decimal Price { get; set; }
    public string Currency { get; set; } = string.Empty;
    public int BillingInterval { get; set; }
    public string BillingIntervalUnit { get; set; } = string.Empty;
}

public sealed class SubscriptionDto
{
    public long Id { get; set; }
    public string PlanHandle { get; set; } = string.Empty;
    public string PlanName { get; set; } = string.Empty;
    public long PriceInCents { get; set; }
    public decimal Price { get; set; }
    public string Currency { get; set; } = string.Empty;
    public int BillingInterval { get; set; }
    public string BillingIntervalUnit { get; set; } = string.Empty;
    public string State { get; set; } = string.Empty;
    public DateTimeOffset? NextBillingDate { get; set; }
    public DateTimeOffset? CreatedAt { get; set; }
}

public sealed class SubscriptionBillingException : Exception
{
    public SubscriptionBillingException(int statusCode, string message) : base(message)
    {
        StatusCode = statusCode;
    }

    public int StatusCode { get; }
}

public interface ISubscriptionBillingService
{
    Task<IReadOnlyList<SubscriptionPlanDto>> GetPlansAsync(CancellationToken cancellationToken);
    Task<SubscriptionDto> SubscribeAsync(string? authenticatedName, string planHandle, CancellationToken cancellationToken);
    Task<IReadOnlyList<SubscriptionDto>> GetMySubscriptionsAsync(string? authenticatedName, CancellationToken cancellationToken);
}
