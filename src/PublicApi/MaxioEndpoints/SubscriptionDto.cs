using System;
using MaxioAdvancedBilling.Models;

namespace Microsoft.eShopWeb.PublicApi.MaxioEndpoints;

public class SubscriptionDto
{
    public int Id { get; set; }
    public string? State { get; set; }
    /// <summary>true when the shopper owes nothing on the subscription, false when money is still owed.</summary>
    public bool Paid { get; set; }
    public long BalanceInCents { get; set; }
    public string? PlanHandle { get; set; }
    public string? PlanName { get; set; }
    public DateTimeOffset? CurrentPeriodEndsAt { get; set; }
    public DateTimeOffset? NextAssessmentAt { get; set; }

    /// <summary>Null when Maxio did not report the balance: then "paid" is unknown and must not be claimed.</summary>
    public static SubscriptionDto? From(Subscription s)
    {
        if (s.Id == null || s.BalanceInCents == null) return null;
        return new SubscriptionDto
        {
            Id = s.Id.Value,
            State = s.State?.Value,
            BalanceInCents = s.BalanceInCents.Value,
            Paid = s.BalanceInCents.Value <= 0,
            PlanHandle = s.Product?.Handle,
            PlanName = s.Product?.Name,
            CurrentPeriodEndsAt = s.CurrentPeriodEndsAt,
            NextAssessmentAt = s.NextAssessmentAt,
        };
    }
}

public class PlanDto
{
    public int? Id { get; set; }
    public string? Handle { get; set; }
    public string? Name { get; set; }
    public long? PriceInCents { get; set; }
    public int? Interval { get; set; }
    public string? IntervalUnit { get; set; }
    public string? Brand { get; set; }

    public static PlanDto From(Product p) => new()
    {
        Id = p.Id,
        Handle = p.Handle,
        Name = p.Name,
        PriceInCents = p.PriceInCents,
        Interval = p.Interval,
        IntervalUnit = p.IntervalUnit?.Value,
        Brand = p.ProductFamily?.Name
    };
}

public class PlanHandleRequest : BaseRequest
{
    public string? PlanHandle { get; set; }
}

public class CreatePlanRequest : BaseRequest
{
    public string? Name { get; set; }
    public decimal? MonthlyPrice { get; set; }
    public int? CatalogBrandId { get; set; }
    public string? Brand { get; set; }
}

public class CurrencyPriceRequest : BaseRequest
{
    public string? Currency { get; set; }
    public decimal? Price { get; set; }
}

public class NextBillingDateRequest : BaseRequest
{
    public string? Date { get; set; }
}
