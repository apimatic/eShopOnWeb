using System;
using System.Collections.Generic;
using System.Text.Json;

namespace Microsoft.eShopWeb.PublicApi.Billing;

public class BillingProblem
{
    public string Reason { get; set; } = string.Empty;
}

public class PlanDto
{
    public int? Id { get; set; }
    public string? Handle { get; set; }
    public string? Name { get; set; }
    public long? PriceInCents { get; set; }
    public string? Brand { get; set; }
    public int? Interval { get; set; }
    public string? IntervalUnit { get; set; }
    public bool? RequireCreditCard { get; set; }
}

public class PlansResponse
{
    public List<PlanDto> Plans { get; set; } = new();
    public bool Complete { get; set; }
}

public class SubscriptionDto
{
    public int? Id { get; set; }
    public string? Reference { get; set; }
    public string? State { get; set; }
    public bool Paid { get; set; }
    public long? BalanceInCents { get; set; }
    public string? PlanHandle { get; set; }
    public string? PlanName { get; set; }
    public string? PaymentCollectionMethod { get; set; }
    public DateTimeOffset? CurrentPeriodEndsAt { get; set; }
    public DateTimeOffset? NextAssessmentAt { get; set; }
    public DateTimeOffset? CanceledAt { get; set; }
    public DateTimeOffset? AutomaticallyResumeAt { get; set; }
}

public class UsageComponentDto
{
    public int? ComponentId { get; set; }
    public string? Name { get; set; }
    public string? UnitName { get; set; }
    public decimal Quantity { get; set; }
    public int OverageQuantity { get; set; }
}

public class UsageDayDto
{
    public int SubscriptionId { get; set; }
    public string Date { get; set; } = string.Empty;
    public DateTimeOffset From { get; set; }
    public DateTimeOffset To { get; set; }
    public List<UsageComponentDto> Components { get; set; } = new();
    public decimal TotalQuantity { get; set; }
    public int TotalOverageQuantity { get; set; }
    public bool Complete { get; set; }
}

public class CurrencyPriceDto
{
    public string? Currency { get; set; }
    public double? Price { get; set; }
    public string? Role { get; set; }
    public int? ProductPricePointId { get; set; }
}

public class CurrencyPricesDto
{
    public int ProductPricePointId { get; set; }
    public List<CurrencyPriceDto> CurrencyPrices { get; set; } = new();
}

public class CreateSubscriptionRequest
{
    public string? PlanHandle { get; set; }
    public string? Handle { get; set; }
    public string? Plan { get; set; }
}

public class SwitchSubscriptionRequest
{
    public string? PlanHandle { get; set; }
    public string? Handle { get; set; }
    public string? Plan { get; set; }
}

public class CreatePlanRequest
{
    public string? Name { get; set; }
    public int MonthlyPriceInCents { get; set; }
    public int BrandId { get; set; }
    public decimal? MonthlyPrice { get; set; }
    public decimal? Price { get; set; }
    public JsonElement? Brand { get; set; }
}

public class CreateCurrencyPriceRequest
{
    public string? Currency { get; set; }
    public int PriceInCents { get; set; }
    public decimal? Price { get; set; }
}

public class SetNextBillingDateRequest
{
    public string? Date { get; set; }
    public string? NextBillingDate { get; set; }
}

public class SubscriptionIdRequest
{
    public SubscriptionIdRequest()
    {
    }

    public SubscriptionIdRequest(int subscriptionId)
    {
        SubscriptionId = subscriptionId;
    }

    public int SubscriptionId { get; set; }
}

public class SwitchSubscriptionOperationRequest
{
    public SwitchSubscriptionOperationRequest()
    {
    }

    public SwitchSubscriptionOperationRequest(int subscriptionId, SwitchSubscriptionRequest body)
    {
        SubscriptionId = subscriptionId;
        PlanHandle = body.PlanHandle ?? body.Handle ?? body.Plan;
    }

    public int SubscriptionId { get; set; }
    public string? PlanHandle { get; set; }
}

public class SubscriptionUsageRequest
{
    public SubscriptionUsageRequest()
    {
    }

    public SubscriptionUsageRequest(int subscriptionId, string? date)
    {
        SubscriptionId = subscriptionId;
        Date = date;
    }

    public int SubscriptionId { get; set; }
    public string? Date { get; set; }
}

public class PlanIdRequest
{
    public PlanIdRequest()
    {
    }

    public PlanIdRequest(int planId, CreateCurrencyPriceRequest body)
    {
        PlanId = planId;
        Currency = body.Currency;
        PriceInCents = body.PriceInCents != 0
            ? body.PriceInCents
            : body.Price.HasValue
                ? (int)Math.Round(body.Price.Value * 100m)
                : 0;
    }

    public int PlanId { get; set; }
    public string? Currency { get; set; }
    public int PriceInCents { get; set; }
}

public class NextBillingDateOperationRequest
{
    public NextBillingDateOperationRequest()
    {
    }

    public NextBillingDateOperationRequest(int subscriptionId, SetNextBillingDateRequest body)
    {
        SubscriptionId = subscriptionId;
        Date = body.Date ?? body.NextBillingDate;
    }

    public int SubscriptionId { get; set; }
    public string? Date { get; set; }
}
