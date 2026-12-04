using System;
using System.Collections.Generic;

namespace Microsoft.eShopWeb.PublicApi.Maxio;

public class PlanDto
{
    public int Id { get; set; }
    public string Handle { get; set; } = string.Empty;
    public string Name { get; set; } = string.Empty;
    public string? Description { get; set; }
    public long PriceInCents { get; set; }
    public decimal MonthlyPrice => PriceInCents / 100m;
    public int? Interval { get; set; }
    public string? IntervalUnit { get; set; }
    public string? Brand { get; set; }
}

public class ListPlansResponse
{
    public List<PlanDto> Plans { get; set; } = new();

    /// <summary>True when the walk over Maxio's pages hit the safety ceiling and the list is incomplete.</summary>
    public bool Truncated { get; set; }
}

public class SubscriptionDto
{
    public int Id { get; set; }
    public string? State { get; set; }
    public string? PlanHandle { get; set; }
    public string? PlanName { get; set; }

    /// <summary>true when nothing is owed on the subscription; false when money is still owed.</summary>
    public bool Paid { get; set; }
    public bool PaidCheckComplete { get; set; } = true;
    public long BalanceInCents { get; set; }
    public DateTimeOffset? NextBillingAt { get; set; }
    public DateTimeOffset? CurrentPeriodEndsAt { get; set; }
    public bool CancelAtEndOfPeriod { get; set; }
    public DateTimeOffset? AutomaticallyResumeAt { get; set; }
    public string? Message { get; set; }
}

public class UsageEntryDto
{
    public long? Id { get; set; }
    public decimal Quantity { get; set; }
    public string? Memo { get; set; }
    public DateTimeOffset? CreatedAt { get; set; }
}

public class UsageComponentDto
{
    public int ComponentId { get; set; }
    public string? Name { get; set; }
    public string? Unit { get; set; }
    public decimal TotalQuantity { get; set; }
    public List<UsageEntryDto> Entries { get; set; } = new();
}

public class UsageDto
{
    public int SubscriptionId { get; set; }
    public string Date { get; set; } = string.Empty;
    public decimal TotalQuantity { get; set; }
    public List<UsageComponentDto> Components { get; set; } = new();
    public bool Truncated { get; set; }
}

public class CurrencyPriceDto
{
    public int? Id { get; set; }
    public string? Currency { get; set; }
    public double? Price { get; set; }
    public string? Role { get; set; }
}

public class PlanCurrencyPricesDto
{
    public int PlanId { get; set; }
    public string Handle { get; set; } = string.Empty;
    public List<CurrencyPriceDto> CurrencyPrices { get; set; } = new();
}

public class SubscribeRequest
{
    public string? PlanHandle { get; set; }
}

public class SwitchPlanRequest
{
    public string? PlanHandle { get; set; }
}

public class CreatePlanRequest
{
    public string? Name { get; set; }
    public decimal MonthlyPrice { get; set; }
    public string? Brand { get; set; }
}

public class CurrencyPriceRequest
{
    public string? Currency { get; set; }
    public decimal Price { get; set; }
}

public class NextBillingDateRequest
{
    public DateOnly? Date { get; set; }
}
