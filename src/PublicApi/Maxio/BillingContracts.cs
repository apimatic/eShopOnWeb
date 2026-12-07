using System;
using System.Collections.Generic;

namespace Microsoft.eShopWeb.PublicApi.Maxio;

public sealed class SubscribeRequest
{
    public string? PlanHandle { get; set; }
    public string? Handle { get; set; }
    public string? ProductHandle { get; set; }
    public string? Plan { get; set; }
}

public sealed class SwitchPlanRequest
{
    public string? PlanHandle { get; set; }
    public string? Handle { get; set; }
    public string? ProductHandle { get; set; }
    public string? Plan { get; set; }
}

public sealed class CreatePlanRequest
{
    public string? Name { get; set; }
    public long? PriceInCents { get; set; }
    public decimal? MonthlyPrice { get; set; }
    public decimal? Price { get; set; }
    public int? BrandId { get; set; }
    public string? Brand { get; set; }
    public string? Description { get; set; }
}

public sealed class CurrencyPriceRequest
{
    public string? Currency { get; set; }
    public decimal? Price { get; set; }
    public int? PriceInCents { get; set; }
    public decimal? Amount { get; set; }
}

public sealed class NextBillingDateRequest
{
    public string? Date { get; set; }
    public string? NextBillingDate { get; set; }
}

public sealed record CustomerDto(
    int? Id,
    string? Reference,
    string? Email,
    string? FirstName,
    string? LastName);

public sealed record PlanDto(
    int? Id,
    string? Name,
    string? Handle,
    long? PriceInCents,
    int? Interval,
    string? IntervalUnit,
    int? ProductFamilyId,
    string? ProductFamilyName,
    string? ProductFamilyHandle,
    int? BrandId,
    bool Archived);

public sealed record PlanListResponse(
    Guid CorrelationId,
    IReadOnlyList<PlanDto> Plans,
    bool Truncated);

public sealed record SubscriptionDto(
    Guid CorrelationId,
    int? Id,
    string? State,
    string? Reference,
    bool? Paid,
    long? BalanceInCents,
    DateTimeOffset? CurrentPeriodEndsAt,
    DateTimeOffset? NextAssessmentAt,
    DateTimeOffset? CanceledAt,
    bool? CancelAtEndOfPeriod,
    PlanDto? Product,
    CustomerDto? Customer);

public sealed record UsageComponentDto(
    int? ComponentId,
    string? Name,
    string? UnitName,
    string? Kind,
    decimal Quantity,
    int UsageCount);

public sealed record SubscriptionUsageResponse(
    Guid CorrelationId,
    int? SubscriptionId,
    string Date,
    IReadOnlyList<UsageComponentDto> Components,
    bool Truncated);

public sealed record CurrencyPriceDto(
    int? Id,
    string? Currency,
    double? Price,
    string? Role,
    int? ProductPricePointId);

public sealed record CurrencyPricesResponse(
    Guid CorrelationId,
    int? PlanId,
    int? ProductPricePointId,
    IReadOnlyList<CurrencyPriceDto> CurrencyPrices);

public sealed record BillingErrorResponse(string Error);
