using System;
using System.Collections.Generic;

namespace Microsoft.eShopWeb.PublicApi.Subscriptions;

public sealed class MaxioOptions
{
    public string? ApiKey { get; set; }
    public string? Subdomain { get; set; }
    public string? ProductFamilyHandle { get; set; }
    public string? BaseUrl { get; set; }
}

public record SubscriptionPlan(string Handle, string Name, long PriceInCents, string Currency, int Interval, string IntervalUnit, string PaymentCollectionMethod,
    long? InitialChargeInCents, long? TrialPriceInCents, int? TrialInterval, string? TrialIntervalUnit, bool? RequirePaymentMethod, bool? Taxable);
public record SubscriptionView(long Id, string? PlanHandle, string? PlanName, long PriceInCents, string Currency, int? Interval, string? IntervalUnit, string State, DateTimeOffset? NextBillingDate, string? PaymentCollectionMethod);
public record SubscribeRequest(string? PlanHandle);
public record PlanListResponse(IReadOnlyList<SubscriptionPlan> Plans);
public record SubscriptionListResponse(IReadOnlyList<SubscriptionView> Subscriptions);
