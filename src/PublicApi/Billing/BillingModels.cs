using System;
using System.Collections.Generic;

namespace Microsoft.eShopWeb.PublicApi.Billing;

public record PlanView(int Id, string Handle, string Name, string? Description, decimal Price, string Interval, string? Brand);

public record PlanListView(List<PlanView> Plans, bool Truncated);

public record SubscriptionView(int Id, string State, string? PlanHandle, string? PlanName, bool Paid, decimal BalanceDue,
    DateTimeOffset? CurrentPeriodEndsAt);

public record UsageEntryView(long Id, DateTimeOffset CreatedAt, string Quantity, string? Memo);

public record UsageComponentView(int ComponentId, string? Name, string? UnitName, List<UsageEntryView> Usages, bool Truncated);

public record UsageView(int SubscriptionId, string Date, List<UsageComponentView> Components, bool Truncated);

public record CurrencyPriceView(int PlanId, string Currency, decimal Price);

public record NextBillingView(int SubscriptionId, DateTimeOffset NextBillingAt, string State);
