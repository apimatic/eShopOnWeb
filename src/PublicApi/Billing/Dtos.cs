using System;
using System.Collections.Generic;

namespace Microsoft.eShopWeb.PublicApi.Billing;

public record PlanDto(int Id, string? Handle, string? Name, string? Description, long? PriceInCents, int? Interval,
    string? IntervalUnit, string? Brand, string? FamilyHandle, bool RequiresCreditCard);

public record SubscribeRequest(string? PlanHandle);
public record SwitchRequest(string? PlanHandle);
public record AddPlanRequest(string? Name, decimal MonthlyPrice, string? Brand, int? BrandId, string? Description);
public record CurrencyPriceRequest(string? Currency, decimal Price);
public record NextBillingDateRequest(string? Date);

public record SubscriptionDto(int Id, string? State, PlanDto? Plan, long BalanceInCents, bool Paid,
    DateTimeOffset? CurrentPeriodEndsAt, DateTimeOffset? NextBillingAt, DateTimeOffset? CanceledAt,
    bool? CancelAtEndOfPeriod, DateTimeOffset? AutomaticallyResumeAt, string? Note = null);

public record UsageEntryDto(DateTimeOffset? At, decimal Quantity, string? Memo);
public record ComponentUsageDto(int ComponentId, string? Handle, string? Name, string? UnitName, decimal Quantity,
    List<UsageEntryDto> Entries);
public record DayUsageDto(int SubscriptionId, string Date, List<ComponentUsageDto> Components);

public record CurrencyPriceDto(int PlanId, int PricePointId, string Currency, double Price);
public record NextBillingDateDto(int SubscriptionId, string State, DateTimeOffset? NextBillingAt);
