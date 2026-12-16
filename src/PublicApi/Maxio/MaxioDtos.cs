using System;
using System.Collections.Generic;

namespace Microsoft.eShopWeb.PublicApi.Maxio;

public sealed class PlanDto
{
    public int? Id { get; set; }
    public string? Handle { get; set; }
    public string? Name { get; set; }
    public long? PriceInCents { get; set; }
    public int? Interval { get; set; }
    public string? IntervalUnit { get; set; }
    public int? ProductFamilyId { get; set; }
    public string? ProductFamilyName { get; set; }
    public string? Brand { get; set; }
    public int? DefaultProductPricePointId { get; set; }
}

public sealed class PlansResponse
{
    public IReadOnlyList<PlanDto> Plans { get; set; } = Array.Empty<PlanDto>();
    public bool Truncated { get; set; }
}

public sealed class SubscriptionDto
{
    public int? Id { get; set; }
    public string? State { get; set; }
    public int? ProductId { get; set; }
    public string? ProductHandle { get; set; }
    public string? ProductName { get; set; }
    public int? CustomerId { get; set; }
    public string? CustomerReference { get; set; }
    public long? BalanceInCents { get; set; }
    public bool Paid { get; set; }
    public DateTimeOffset? CurrentPeriodEndsAt { get; set; }
    public DateTimeOffset? CreatedAt { get; set; }
    public DateTimeOffset? CanceledAt { get; set; }
    public string? Currency { get; set; }
    public string? Reference { get; set; }
}

public sealed class SubscribeResponse
{
    public SubscriptionDto Subscription { get; set; } = new();
    public bool Created { get; set; }
}

public sealed class UsageComponentDto
{
    public int ComponentId { get; set; }
    public string? Name { get; set; }
    public decimal Quantity { get; set; }
    public int OverageQuantity { get; set; }
}

public sealed class UsageResponse
{
    public int SubscriptionId { get; set; }
    public string Date { get; set; } = string.Empty;
    public decimal TotalQuantity { get; set; }
    public bool Truncated { get; set; }
    public IReadOnlyList<UsageComponentDto> Components { get; set; } = Array.Empty<UsageComponentDto>();
}

public sealed class CurrencyPriceDto
{
    public int? Id { get; set; }
    public string? Currency { get; set; }
    public double? Price { get; set; }
    public string? Role { get; set; }
    public int? ProductPricePointId { get; set; }
}

public sealed class PlanCurrencyPricesResponse
{
    public IReadOnlyList<CurrencyPriceDto> CurrencyPrices { get; set; } = Array.Empty<CurrencyPriceDto>();
}

public sealed class NextBillingDateResponse
{
    public int SubscriptionId { get; set; }
    public DateTimeOffset? NextBillingDate { get; set; }
    public string? State { get; set; }
    public string? ProductHandle { get; set; }
}

public sealed class SubscribeRequest
{
    public string? PlanHandle { get; set; }
    public string? Handle { get; set; }
    public string? Plan { get; set; }
}

public sealed class SubscriptionRequest
{
    public SubscriptionRequest(int subscriptionId)
    {
        SubscriptionId = subscriptionId;
    }

    public int SubscriptionId { get; init; }
}

public sealed class SwitchPlanBody
{
    public string? PlanHandle { get; set; }
    public string? Handle { get; set; }
    public string? Plan { get; set; }
}

public sealed class SwitchPlanRequest
{
    public SwitchPlanRequest(int subscriptionId, string? planHandle)
    {
        SubscriptionId = subscriptionId;
        PlanHandle = planHandle;
    }

    public int SubscriptionId { get; init; }
    public string? PlanHandle { get; init; }
}

public sealed class UsageRequest
{
    public UsageRequest(int subscriptionId, string? date)
    {
        SubscriptionId = subscriptionId;
        Date = date;
    }

    public int SubscriptionId { get; init; }
    public string? Date { get; init; }
}

public sealed class CreatePlanRequest
{
    public string? Name { get; set; }
    public decimal MonthlyPrice { get; set; }
    public decimal? Price { get; set; }
    public int BrandId { get; set; }
    public string? Brand { get; set; }
}

public sealed class CurrencyPriceBody
{
    public string? Currency { get; set; }
    public decimal Price { get; set; }
    public int? PriceInCents { get; set; }
}

public sealed class CurrencyPriceRequest
{
    public CurrencyPriceRequest(int planId, string? currency, decimal price, int? priceInCents)
    {
        PlanId = planId;
        Currency = currency;
        Price = price;
        PriceInCents = priceInCents;
    }

    public int PlanId { get; init; }
    public string? Currency { get; init; }
    public decimal Price { get; init; }
    public int? PriceInCents { get; init; }
}

public sealed class NextBillingDateBody
{
    public DateTimeOffset Date { get; set; }
    public DateTimeOffset? NextBillingDate { get; set; }
    public DateTimeOffset? NextBillingAt { get; set; }
}

public sealed class NextBillingDateRequest
{
    public NextBillingDateRequest(int subscriptionId, DateTimeOffset date)
    {
        SubscriptionId = subscriptionId;
        Date = date;
    }

    public int SubscriptionId { get; init; }
    public DateTimeOffset Date { get; init; }
}
