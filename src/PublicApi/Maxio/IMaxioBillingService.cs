using System;
using System.Threading;
using System.Threading.Tasks;

namespace Microsoft.eShopWeb.PublicApi.Maxio;

/// <summary>The caller as the JWT (and the identity store) describes them.</summary>
public record Caller(string Name, string? Email);

/// <summary>
/// The one front for every Maxio call. Failures surface as <see cref="BillingException"/>,
/// which carries the HTTP status and the reason the endpoint answers with.
/// </summary>
public interface IMaxioBillingService
{
    Task<PlanList> ListPlansAsync(CancellationToken ct);
    Task<SubscriptionDto> SubscribeAsync(Caller caller, string planHandle, CancellationToken ct);
    Task<SubscriptionDto> GetSubscriptionAsync(string caller, int subscriptionId, CancellationToken ct);
    Task<SubscriptionDto> PauseAsync(string caller, int subscriptionId, CancellationToken ct);
    Task<SubscriptionDto> ResumeAsync(string caller, int subscriptionId, CancellationToken ct);
    Task<SubscriptionDto> CancelAsync(string caller, int subscriptionId, CancellationToken ct);
    Task<SubscriptionDto> RestartAsync(string caller, int subscriptionId, CancellationToken ct);
    Task<SubscriptionDto> SwitchPlanAsync(string caller, int subscriptionId, string planHandle, CancellationToken ct);
    Task<DailyUsage> GetUsageAsync(string caller, int subscriptionId, DateOnly date, CancellationToken ct);
    Task<PlanDto> CreatePlanAsync(string name, decimal monthlyPrice, int? brandId, string? brandName, CancellationToken ct);
    Task<CurrencyPriceDto> SetCurrencyPriceAsync(int planId, string currency, decimal price, CancellationToken ct);
    Task<NextBillingDateDto> SetNextBillingDateAsync(int subscriptionId, DateOnly date, CancellationToken ct);
}
