using System;
using System.Collections.Generic;

namespace Microsoft.eShopWeb.PublicApi.Maxio;

public class PlanDto
{
    public int Id { get; set; }
    public string Handle { get; set; } = string.Empty;
    public string Name { get; set; } = string.Empty;
    public long PriceInCents { get; set; }
    public decimal Price { get; set; }
    public string Brand { get; set; } = string.Empty;
    public int? Interval { get; set; }
    public string? IntervalUnit { get; set; }
}

public class PlanListResponse
{
    public List<PlanDto> Plans { get; set; } = new();
    public bool Truncated { get; set; }
}

public class SubscriptionDto
{
    public int Id { get; set; }
    public string? State { get; set; }
    public string? ProductHandle { get; set; }
    public long? BalanceInCents { get; set; }
    public bool? Paid { get; set; }
    public DateTimeOffset? CurrentPeriodEndsAt { get; set; }
    public DateTimeOffset? NextAssessmentAt { get; set; }
    public DateTimeOffset? CanceledAt { get; set; }
    public string? CancellationMessage { get; set; }
}

public class SubscriptionUsageComponentDto
{
    public int ComponentId { get; set; }
    public string? Name { get; set; }
    public string? UnitName { get; set; }
    public decimal Quantity { get; set; }
}

public class SubscriptionUsageResponse
{
    public int SubscriptionId { get; set; }
    public DateOnly Date { get; set; }
    public List<SubscriptionUsageComponentDto> Components { get; set; } = new();
    public decimal TotalQuantity { get; set; }
    public bool Truncated { get; set; }
}

public class CurrencyPriceDto
{
    public string? Currency { get; set; }
    public double? Price { get; set; }
    public string? FormattedPrice { get; set; }
    public string? Role { get; set; }
    public int? ProductPricePointId { get; set; }
}

public class CurrencyPricesResponseDto
{
    public List<CurrencyPriceDto> CurrencyPrices { get; set; } = new();
}

public class SubscribeRequest
{
    public string PlanHandle { get; set; } = string.Empty;
}

public class SwitchPlanRequest
{
    public string PlanHandle { get; set; } = string.Empty;
}

public class CreatePlanRequest
{
    public string Name { get; set; } = string.Empty;
    public decimal MonthlyPrice { get; set; }
    public int BrandId { get; set; }
    public string? Description { get; set; }
}

public class CreateCurrencyPriceRequest
{
    public string Currency { get; set; } = string.Empty;
    public int Price { get; set; }
}

public class SetNextBillingDateRequest
{
    public string Date { get; set; } = string.Empty;
}

public class NoRequest
{
}

public class SubscriptionIdRequest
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

public class SwitchSubscriptionRequest
{
    public int SubscriptionId { get; set; }
    public string PlanHandle { get; set; } = string.Empty;
}

public class UsageRequest
{
    public int SubscriptionId { get; set; }
    public string? Date { get; set; }
}

public class CreateCurrencyPriceCommand
{
    public int PlanId { get; set; }
    public CreateCurrencyPriceRequest Body { get; set; } = new();
}

public class SetNextBillingDateCommand
{
    public int SubscriptionId { get; set; }
    public SetNextBillingDateRequest Body { get; set; } = new();
}
