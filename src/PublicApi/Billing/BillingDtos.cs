using System;
using System.Collections.Generic;

namespace Microsoft.eShopWeb.PublicApi.Billing;

public class PlanDto
{
    public int? Id { get; set; }
    public string? Handle { get; set; }
    public string? Name { get; set; }
    public string? Description { get; set; }
    public long? PriceInCents { get; set; }
    public decimal? MonthlyPrice { get; set; }
    public int? Interval { get; set; }
    public string? IntervalUnit { get; set; }
    public string? Brand { get; set; }
}

public class ListPlansResponse
{
    public List<PlanDto> Plans { get; set; } = new();
    /// <summary>True when the result was cut short by the page cap.</summary>
    public bool Truncated { get; set; }
}

public class SubscriptionDto
{
    public int? Id { get; set; }
    public string? State { get; set; }
    public string? PlanHandle { get; set; }
    public string? PlanName { get; set; }
    public long? BalanceInCents { get; set; }
    /// <summary>True when the shopper owes nothing on the subscription.</summary>
    public bool? Paid { get; set; }
    public DateTimeOffset? NextBillingAt { get; set; }
    public DateTimeOffset? CanceledAt { get; set; }
}

public class UsageComponentDto
{
    public int? ComponentId { get; set; }
    public string? ComponentHandle { get; set; }
    public string? Name { get; set; }
    public string? UnitName { get; set; }
    public decimal Quantity { get; set; }
    public int Records { get; set; }
}

public class UsageResponse
{
    public int SubscriptionId { get; set; }
    public string Date { get; set; } = string.Empty;
    public List<UsageComponentDto> Components { get; set; } = new();
    /// <summary>True when a page cap cut the read short; totals are then incomplete.</summary>
    public bool Truncated { get; set; }
}

public class CurrencyPriceDto
{
    public int PlanId { get; set; }
    public string Currency { get; set; } = string.Empty;
    public decimal Price { get; set; }
    public string? FormattedPrice { get; set; }
}

public class NextBillingDateDto
{
    public int SubscriptionId { get; set; }
    public string NextBillingDate { get; set; } = string.Empty;
}

public class BillingException : Exception
{
    public int Status { get; }
    public BillingException(int status, string message, Exception? inner = null) : base(message, inner) { Status = status; }
}
