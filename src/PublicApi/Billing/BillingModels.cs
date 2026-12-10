using System.Collections.Generic;

namespace Microsoft.eShopWeb.PublicApi.Billing;

public class BillingException : System.Exception
{
    public int Status { get; }
    public BillingException(int status, string message, System.Exception? inner = null) : base(message, inner) { Status = status; }
}

public record PlanDto(int PlanId, string Handle, string Name, decimal MonthlyPrice, string? Currency, string? Brand);

public record PlanListResponse(IReadOnlyList<PlanDto> Plans, bool Complete);

public record SubscriptionDto(int SubscriptionId, string State, string? PlanHandle, string? PlanName, bool? Paid, string? PaidDetermination);

public record UsageRecordDto(long? Id, decimal Quantity, string? Memo, System.DateTimeOffset? RecordedAt);

public record UsageComponentDto(int ComponentId, string? Handle, string? Name, string? Unit, decimal TotalQuantity, IReadOnlyList<UsageRecordDto> Records);

public record UsageResponse(int SubscriptionId, string Date, IReadOnlyList<UsageComponentDto> Components, bool Truncated);

public record CurrencyPriceDto(int PlanId, string Currency, decimal Price);

public record NextBillingDateDto(int SubscriptionId, string State, System.DateTimeOffset? NextBillingAt);

public record SubscribeRequest(string? PlanHandle);
public record SwitchRequest(string? PlanHandle);
public record CreatePlanRequest(string? Name, decimal? MonthlyPrice, string? Brand);
public record CurrencyPriceRequest(string? Currency, decimal? Price);
public record NextBillingDateRequest(string? Date);
