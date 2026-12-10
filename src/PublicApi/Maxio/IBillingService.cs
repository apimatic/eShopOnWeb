using System;
using System.Threading;
using System.Threading.Tasks;

namespace Microsoft.eShopWeb.PublicApi.Maxio;

public interface IBillingService
{
    Task<PlanListResponse> ListPlansAsync(CancellationToken ct);
    Task<SubscriptionDto> SubscribeAsync(string caller, string planHandle, CancellationToken ct);
    Task<SubscriptionDto> GetSubscriptionAsync(string caller, int subscriptionId, CancellationToken ct);
    Task<SubscriptionDto> PauseAsync(string caller, int subscriptionId, CancellationToken ct);
    Task<SubscriptionDto> ResumeAsync(string caller, int subscriptionId, CancellationToken ct);
    Task<SubscriptionDto> CancelAsync(string caller, int subscriptionId, CancellationToken ct);
    Task<SubscriptionDto> RestartAsync(string caller, int subscriptionId, CancellationToken ct);
    Task<SubscriptionDto> SwitchAsync(string caller, int subscriptionId, string planHandle, CancellationToken ct);
    Task<UsageResponse> GetUsageAsync(string caller, int subscriptionId, DateOnly date, CancellationToken ct);
    Task<PlanDto> CreatePlanAsync(string name, decimal monthlyPrice, string brand, CancellationToken ct);
    Task<CurrencyPriceDto> AddCurrencyPriceAsync(int planId, string currency, decimal price, CancellationToken ct);
    Task<NextBillingDateDto> SetNextBillingDateAsync(int subscriptionId, DateOnly date, CancellationToken ct);
}
