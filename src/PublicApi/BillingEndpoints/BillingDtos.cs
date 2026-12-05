using System;
using System.Collections.Generic;

namespace Microsoft.eShopWeb.PublicApi.BillingEndpoints;

public class PlanDto
{
    public int Id { get; set; }
    public string Handle { get; set; } = string.Empty;
    public string Name { get; set; } = string.Empty;
    public decimal MonthlyPrice { get; set; }
    public string? Brand { get; set; }
    public List<CurrencyPriceDto> CurrencyPrices { get; set; } = new();
}

public class CurrencyPriceDto
{
    public string Currency { get; set; } = string.Empty;
    public decimal Price { get; set; }
}

public class SubscriptionDto
{
    public int Id { get; set; }
    public string? State { get; set; }
    public string? PlanHandle { get; set; }
    public string? PlanName { get; set; }
    public bool? Paid { get; set; }
    public DateTimeOffset? NextBillingDate { get; set; }
}

public class UsageDto
{
    public long? Id { get; set; }
    public int? ComponentId { get; set; }
    public string? ComponentHandle { get; set; }
    public string? ComponentName { get; set; }
    public string? Quantity { get; set; }
    public string? Memo { get; set; }
    public DateTimeOffset? RecordedAt { get; set; }
}

public class SubscribeRequest
{
    public string? PlanHandle { get; set; }
}

public class SwitchPlanRequest
{
    public string? PlanHandle { get; set; }
}

public class CreatePlanRequest
{
    public string? Name { get; set; }
    public decimal? MonthlyPrice { get; set; }
    public string? Brand { get; set; }
}

public class CurrencyPriceRequest
{
    public string? Currency { get; set; }
    public decimal? Price { get; set; }
}

public class NextBillingDateRequest
{
    public string? Date { get; set; }
}

public class UsageResponse
{
    public string Date { get; set; } = string.Empty;
    public List<UsageDto> Usages { get; set; } = new();
}

/// <summary>An application-level refusal that is answered to the caller as an HTTP status with a reason.</summary>
public class BillingException : Exception
{
    public int StatusCode { get; }

    public BillingException(int statusCode, string message, Exception? inner = null) : base(message, inner)
    {
        StatusCode = statusCode;
    }
}
