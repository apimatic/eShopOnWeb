using System;
using System.Collections.Generic;
using Microsoft.eShopWeb.PublicApi.MaxioBilling;

namespace Microsoft.eShopWeb.PublicApi.MaxioEndpoints;

public class PlanDto
{
    public int Id { get; set; }
    public string Handle { get; set; } = string.Empty;
    public string Name { get; set; } = string.Empty;
    public string? Description { get; set; }
    public long PriceInCents { get; set; }
    public int? Interval { get; set; }
    public string? IntervalUnit { get; set; }
    public int BrandId { get; set; }
    public string BrandName { get; set; } = string.Empty;
}

public class ListPlansResponse : BaseResponse
{
    public ListPlansResponse()
    {
    }

    public ListPlansResponse(Guid correlationId) : base(correlationId)
    {
    }

    public List<PlanDto> Plans { get; set; } = new List<PlanDto>();
    public bool Truncated { get; set; }
}

public class PlanResponse : BaseResponse
{
    public PlanResponse()
    {
    }

    public PlanResponse(Guid correlationId) : base(correlationId)
    {
    }

    public PlanDto? Plan { get; set; }
}

public class SubscribeBody : BaseRequest
{
    public string PlanHandle { get; set; } = string.Empty;
}

public class SubscriptionDto
{
    public int Id { get; set; }
    public string? State { get; set; }
    public bool Paid { get; set; }
    public long? BalanceInCents { get; set; }
    public string? ProductHandle { get; set; }
    public string? ProductName { get; set; }
    public DateTimeOffset? CurrentPeriodEndsAt { get; set; }
    public DateTimeOffset? NextAssessmentAt { get; set; }
    public string? Reference { get; set; }
}

public class SubscriptionResponseDto : BaseResponse
{
    public SubscriptionResponseDto()
    {
    }

    public SubscriptionResponseDto(Guid correlationId) : base(correlationId)
    {
    }

    public SubscriptionDto? Subscription { get; set; }
}

public class SubscriptionIdRequest : BaseRequest
{
    public SubscriptionIdRequest()
    {
    }

    public SubscriptionIdRequest(int subscriptionId)
    {
        SubscriptionId = subscriptionId;
    }

    public int SubscriptionId { get; set; }
}

public class SwitchBody : BaseRequest
{
    public string PlanHandle { get; set; } = string.Empty;
}

public class SwitchRequest : BaseRequest
{
    public SwitchRequest()
    {
    }

    public SwitchRequest(int subscriptionId, string planHandle)
    {
        SubscriptionId = subscriptionId;
        PlanHandle = planHandle;
    }

    public int SubscriptionId { get; set; }
    public string PlanHandle { get; set; } = string.Empty;
}

public class UsageRequest : BaseRequest
{
    public UsageRequest()
    {
    }

    public UsageRequest(int subscriptionId, DateOnly date)
    {
        SubscriptionId = subscriptionId;
        Date = date;
    }

    public int SubscriptionId { get; set; }
    public DateOnly Date { get; set; }
}

public class UsageLineDto
{
    public int? ComponentId { get; set; }
    public string? ComponentHandle { get; set; }
    public string? ComponentName { get; set; }
    public decimal Quantity { get; set; }
}

public class UsageResponseDto : BaseResponse
{
    public UsageResponseDto()
    {
    }

    public UsageResponseDto(Guid correlationId) : base(correlationId)
    {
    }

    public DateOnly Date { get; set; }
    public decimal TotalQuantity { get; set; }
    public bool Truncated { get; set; }
    public List<UsageLineDto> Components { get; set; } = new List<UsageLineDto>();
}

public class AdminCreatePlanBody : BaseRequest
{
    public string Name { get; set; } = string.Empty;
    public decimal MonthlyPrice { get; set; }
    public int BrandId { get; set; }
}

public class CurrencyPriceBody : BaseRequest
{
    public string Currency { get; set; } = string.Empty;
    public decimal Price { get; set; }
}

public class AdminCurrencyPriceRequest : BaseRequest
{
    public AdminCurrencyPriceRequest()
    {
    }

    public AdminCurrencyPriceRequest(int planId, string currency, decimal price)
    {
        PlanId = planId;
        Currency = currency;
        Price = price;
    }

    public int PlanId { get; set; }
    public string Currency { get; set; } = string.Empty;
    public decimal Price { get; set; }
}

public class NextBillingDateBody : BaseRequest
{
    public DateTimeOffset Date { get; set; }
}

public class AdminNextBillingDateRequest : BaseRequest
{
    public AdminNextBillingDateRequest()
    {
    }

    public AdminNextBillingDateRequest(int subscriptionId, DateTimeOffset date)
    {
        SubscriptionId = subscriptionId;
        Date = date;
    }

    public int SubscriptionId { get; set; }
    public DateTimeOffset Date { get; set; }
}

public class CurrencyPriceResponseDto : BaseResponse
{
    public CurrencyPriceResponseDto()
    {
    }

    public CurrencyPriceResponseDto(Guid correlationId) : base(correlationId)
    {
    }

    public int? Id { get; set; }
    public string? Currency { get; set; }
    public double? Price { get; set; }
    public string? Role { get; set; }
    public int? ProductPricePointId { get; set; }
}

public static class MaxioEndpointMapping
{
    public static PlanDto ToDto(PlanInfo plan) => new()
    {
        Id = plan.ProductId,
        Handle = plan.Handle,
        Name = plan.Name,
        Description = plan.Description,
        PriceInCents = plan.PriceInCents,
        Interval = plan.Interval,
        IntervalUnit = plan.IntervalUnit,
        BrandId = plan.BrandId,
        BrandName = plan.BrandName
    };

    public static SubscriptionDto ToDto(MaxioAdvancedBilling.Models.Subscription subscription) => new()
    {
        Id = subscription.Id ?? 0,
        State = subscription.State?.Value,
        Paid = (subscription.BalanceInCents ?? 0) <= 0,
        BalanceInCents = subscription.BalanceInCents,
        ProductHandle = subscription.Product?.Handle,
        ProductName = subscription.Product?.Name,
        CurrentPeriodEndsAt = subscription.CurrentPeriodEndsAt,
        NextAssessmentAt = subscription.NextAssessmentAt,
        Reference = subscription.Reference
    };
}
