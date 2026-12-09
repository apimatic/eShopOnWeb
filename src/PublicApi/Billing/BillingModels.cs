using System.Collections.Generic;
using System.Threading;
using System.Threading.Tasks;
using System;
using System.Collections.Generic;

namespace Microsoft.eShopWeb.PublicApi.Billing;

/// <summary>A refusal the endpoint reports as a 4xx/5xx with a reason.</summary>
public class BillingException : Exception
{
    public int StatusCode { get; }
    public BillingException(int statusCode, string message, Exception? inner = null) : base(message, inner) => StatusCode = statusCode;
}

public record PlanDto(int PlanId, string Handle, string Name, string? Description, string? Brand, long MonthlyPriceInCents);
public record SubscriptionView(int SubscriptionId, string? PlanHandle, string? PlanName, string State, bool Paid, long BalanceInCents, DateTimeOffset? NextBillingAt, DateTimeOffset? CanceledAt);
public record UsageEntry(long? Id, decimal Quantity, string? Memo, DateTimeOffset? CreatedAt);
public record UsageComponent(int? ComponentId, string? Handle, string? Name, string? Unit, decimal TotalQuantity, List<UsageEntry> Usages);
public record UsageView(string Date, List<UsageComponent> Components);
public record CreatedPlanDto(int PlanId, string Handle, string Name, string Brand, long MonthlyPriceInCents);
public record CurrencyPriceDto(string Currency, double? Price, string? FormattedPrice);
public record NextBillingDateDto(int SubscriptionId, string NextBillingDate);

public record SubscribeRequestBody(string? PlanHandle);
public record CreatePlanRequestBody(string? Name, decimal? MonthlyPrice, string? Brand);
public record CurrencyPriceRequestBody(string? Currency, decimal? Price);
public record NextBillingDateRequestBody(string? Date);
public record CancelRequestBody(string? Reason);

public interface IBillingService
{
    Task<List<PlanDto>> ListPlansAsync(CancellationToken ct);
    Task<SubscriptionView> SubscribeAsync(string? caller, string? planHandle, CancellationToken ct);
    Task<SubscriptionView> GetAsync(string? caller, int id, CancellationToken ct);
    Task<SubscriptionView> PauseAsync(string? caller, int id, CancellationToken ct);
    Task<SubscriptionView> ResumeAsync(string? caller, int id, CancellationToken ct);
    Task<SubscriptionView> CancelAsync(string? caller, int id, string? reason, CancellationToken ct);
    Task<SubscriptionView> RestartAsync(string? caller, int id, CancellationToken ct);
    Task<SubscriptionView> SwitchAsync(string? caller, int id, string? planHandle, CancellationToken ct);
    Task<UsageView> GetUsageAsync(string? caller, int id, string? date, CancellationToken ct);
    Task<CreatedPlanDto> CreatePlanAsync(string? name, decimal? price, string? brand, CancellationToken ct);
    Task<CurrencyPriceDto> AddCurrencyPriceAsync(int planId, string? currency, decimal? price, CancellationToken ct);
    Task<NextBillingDateDto> SetNextBillingDateAsync(int id, string? date, CancellationToken ct);
}
