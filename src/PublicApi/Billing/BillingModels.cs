using System;
using System.Collections.Generic;

namespace Microsoft.eShopWeb.PublicApi.Billing;

/// <summary>A failure the endpoints turn into an HTTP status and a reason.</summary>
public class BillingException : Exception
{
    public BillingException(int status, string message, int? maxioStatus = null, bool unknownOutcome = false, Exception? inner = null)
        : base(message, inner)
    {
        Status = status;
        MaxioStatus = maxioStatus;
        UnknownOutcome = unknownOutcome;
    }

    /// <summary>The status our caller gets.</summary>
    public int Status { get; }

    /// <summary>The status Maxio answered with, when it answered.</summary>
    public int? MaxioStatus { get; }

    /// <summary>True when a write may have reached Maxio but its result is unknown.</summary>
    public bool UnknownOutcome { get; }
}

public record PlanDto(int Id, string Handle, string Name, decimal MonthlyPrice, int Interval, string IntervalUnit, int BrandId, string? BrandName);

public class ListPlansResponse
{
    public List<PlanDto> Plans { get; set; } = new();

    /// <summary>True when a page ceiling cut the list short.</summary>
    public bool Truncated { get; set; }
}

public record SubscriptionDto(
    int Id,
    string State,
    string? PlanHandle,
    string? PlanName,
    int? PlanId,
    bool Paid,
    DateTimeOffset? NextBillingAt,
    DateTimeOffset? CanceledAt);

public record UsageDayResponse(int SubscriptionId, string Date, decimal TotalQuantity, bool Truncated, List<ComponentUsageDto> Components);

public record ComponentUsageDto(int ComponentId, string? Name, string? UnitName, decimal Quantity, bool Truncated);

public record CurrencyPriceDto(int PlanId, string Currency, decimal Price);

public record NextBillingDateDto(int SubscriptionId, string State, DateTimeOffset? NextBillingAt);

public class CreateSubscriptionRequest : BaseRequest
{
    public string? PlanHandle { get; set; }
}

public class SwitchPlanRequest : BaseRequest
{
    public string? PlanHandle { get; set; }
}

public class CreatePlanRequest : BaseRequest
{
    public string? Name { get; set; }
    public decimal? MonthlyPrice { get; set; }
    public int? CatalogBrandId { get; set; }
}

public class CreateCurrencyPriceRequest : BaseRequest
{
    public string? Currency { get; set; }
    public decimal? Price { get; set; }
}

public class NextBillingDateRequest : BaseRequest
{
    /// <summary>Calendar date, yyyy-MM-dd.</summary>
    public string? Date { get; set; }
}
