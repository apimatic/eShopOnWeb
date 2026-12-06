using System.Collections.Generic;
using System.Text.Json;

namespace Microsoft.eShopWeb.PublicApi.Billing;

public record BrandDto(int Id, string Name);

public record PlanDto(int Id, string Handle, string Name, long PriceInCents, BrandDto? Brand);

public record PlansResponse(List<PlanDto> Plans, bool Truncated);

public record SubscriptionDto(
    int Id, string? PlanHandle, string? PlanName, string State, bool Paid, long BalanceInCents,
    System.DateTimeOffset? NextBillingAt);

public record ComponentUsageDto(int ComponentId, string? ComponentHandle, string? Name, string? UnitName,
    decimal TotalQuantity, bool Truncated, List<UsageEntryDto> Usages);

public record UsageEntryDto(long? Id, decimal Quantity, System.DateTimeOffset? CreatedAt, string? Memo);

public record UsageResponse(string Date, List<ComponentUsageDto> Components, bool Truncated);

public record CurrencyPriceDto(int PlanId, string Currency, int Price);

public class SubscribeRequest
{
    public string? PlanHandle { get; set; }
    public string? Plan_Handle { get; set; }
    public string? Handle { get; set; }
    public string? Resolve() => FirstNonBlank(PlanHandle, Plan_Handle, Handle);
    internal static string? FirstNonBlank(params string?[] v) { foreach (var s in v) if (!string.IsNullOrWhiteSpace(s)) return s.Trim(); return null; }
}

public class CreatePlanRequest
{
    public string? Name { get; set; }
    public decimal? Price { get; set; }
    /// <summary>A catalog brand id (number) or brand name.</summary>
    public JsonElement? Brand { get; set; }
    public int? CatalogBrandId { get; set; }
}

public class CurrencyPriceRequest
{
    public string? Currency { get; set; }
    public decimal? Price { get; set; }
}

public class NextBillingDateRequest
{
    public string? Date { get; set; }
    public string? NextBillingDate { get; set; }
    public string? Next_Billing_At { get; set; }
    public string? Resolve() => SubscribeRequest.FirstNonBlank(Date, NextBillingDate, Next_Billing_At);
}
