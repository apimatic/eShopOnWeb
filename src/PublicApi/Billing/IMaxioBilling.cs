using System;
using System.Collections.Generic;
using System.Threading.Tasks;

namespace Microsoft.eShopWeb.PublicApi.Billing;

/// <summary>Billing operations backed by Maxio. Every failure surfaces as a <see cref="BillingException"/>.</summary>
public interface IMaxioBilling
{
    Task<IReadOnlyList<PlanDto>> ListPlansAsync(string username);
    Task<SubscriptionDto> SubscribeAsync(string username, string planHandle);
    Task<SubscriptionDto> GetSubscriptionAsync(string username, int subscriptionId);
    Task<SubscriptionDto> PauseAsync(string username, int subscriptionId);
    Task<SubscriptionDto> ResumeAsync(string username, int subscriptionId);
    Task<SubscriptionDto> CancelAsync(string username, int subscriptionId);
    Task<SubscriptionDto> RestartAsync(string username, int subscriptionId);
    Task<SubscriptionDto> SwitchAsync(string username, int subscriptionId, string planHandle);
    Task<UsageDayDto> GetUsageAsync(string username, int subscriptionId, DateOnly date);
    Task<PlanDto> CreatePlanAsync(string name, decimal monthlyPrice, string brand);
    Task<CurrencyPriceDto> SetCurrencyPriceAsync(int planId, string currency, decimal price);
    Task<SubscriptionDto> SetNextBillingDateAsync(int subscriptionId, DateOnly date);
}
