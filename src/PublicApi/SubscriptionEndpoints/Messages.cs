using System;
using System.Collections.Generic;

namespace Microsoft.eShopWeb.PublicApi.SubscriptionEndpoints;

public sealed record SubscribeRequest(string? PlanHandle);
public sealed record PlanDto(string Handle, string Name, string? Description, long PriceInCents,
    string Currency, int Interval, string IntervalUnit);
public sealed record SubscriptionDto(int Id, string PlanHandle, string? PlanName, long? PriceInCents,
    string? Currency, int? Interval, string? IntervalUnit, string? State,
    DateTimeOffset? NextBillingDate, DateTimeOffset? NextAssessmentAt);
public sealed record PlanList(IReadOnlyList<PlanDto> Plans, bool IsPartial);
public sealed record SubscriptionList(IReadOnlyList<SubscriptionDto> Subscriptions, bool IsPartial,
    bool CustomerPending, IReadOnlyList<string> PendingPlanHandles);
public sealed record Enrollment(string Outcome, SubscriptionDto? Subscription);
