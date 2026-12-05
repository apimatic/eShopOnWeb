using System;
using System.Collections.Generic;

namespace Microsoft.eShopWeb.PublicApi.BillingEndpoints;

public record PlanDto(int Id, string Handle, string Name, string? Description, decimal Price, string? Brand);
public record ListPlansResponse(List<PlanDto> Plans, bool Truncated);

public record PlanHandleRequest(string? PlanHandle);
public record SubscriptionDto(int Id, string? State, string? PlanHandle, string? PlanName, bool Paid, long? BalanceInCents, DateTimeOffset? NextBillingAt, DateTimeOffset? CanceledAt);

public record UsageRecordDto(long? Id, string? Memo, string? Quantity, DateTimeOffset? CreatedAt);
public record ComponentUsageDto(int? ComponentId, string? ComponentHandle, string? Name, List<UsageRecordDto> Usages, bool Truncated);
public record DailyUsageResponse(int SubscriptionId, string Date, List<ComponentUsageDto> Components);

public record CreatePlanRequest(string? Name, decimal? MonthlyPrice, string? Brand);
public record CurrencyPriceRequest(string? Currency, decimal? Price);
public record NextBillingDateRequest(string? Date);
