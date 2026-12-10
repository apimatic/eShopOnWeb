using System;
using System.Collections.Generic;

namespace Microsoft.eShopWeb.PublicApi.Billing;

public record BrandDto(int Id, string? Name);

public record PlanDto(int Id, string Handle, string Name, decimal MonthlyPrice, long PriceInCents, BrandDto? Brand);

public record ListPlansResponse(IReadOnlyList<PlanDto> Plans, bool Truncated);

public record SubscriptionDto(
    int Id, string? Reference, string? State, string? PlanHandle, string? PlanName,
    bool Paid, bool PaidUndetermined, long BalanceInCents,
    DateTimeOffset? NextBillingAt, DateTimeOffset? CanceledAt);

public record UsageEntryDto(long? Id, string? Memo, decimal Quantity, DateTimeOffset? RecordedAt);

public record ComponentUsageDto(int? ComponentId, string? ComponentHandle, string? Name, string? Unit, decimal TotalQuantity, IReadOnlyList<UsageEntryDto> Entries);

public record UsageResponse(int SubscriptionId, string Date, IReadOnlyList<ComponentUsageDto> Components, bool Truncated);

public record CurrencyPriceDto(int? Id, string? Currency, double? Price, string? FormattedPrice);

public record SubscribeRequest { public string? PlanHandle { get; set; } }
public record SwitchPlanRequest { public string? PlanHandle { get; set; } }
public record CreatePlanRequest
{
    public string? Name { get; set; }
    public decimal MonthlyPrice { get; set; }
    public int CatalogBrandId { get; set; }
}
public record CurrencyPriceRequest
{
    public string? Currency { get; set; }
    public decimal Price { get; set; }
}
public record NextBillingDateRequest { public DateOnly? Date { get; set; } }
