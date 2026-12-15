using System;
using System.Collections.Generic;

namespace Microsoft.eShopWeb.PublicApi.Maxio;

public class SubscriptionIdRequest : BaseRequest
{
    public int SubscriptionId { get; init; }

    public SubscriptionIdRequest()
    {
    }

    public SubscriptionIdRequest(int subscriptionId)
    {
        SubscriptionId = subscriptionId;
    }
}

public class SubscribeRequest : BaseRequest
{
    public string PlanHandle { get; set; } = string.Empty;
}

public class SwitchPlanRequest : BaseRequest
{
    public int SubscriptionId { get; set; }

    public string PlanHandle { get; set; } = string.Empty;
}

public class UsageRequest : BaseRequest
{
    public int SubscriptionId { get; set; }

    public DateOnly Date { get; set; }
}

public class CreatePlanRequest : BaseRequest
{
    public int BrandId { get; set; }

    public string Name { get; set; } = string.Empty;

    public decimal MonthlyPrice { get; set; }
}

public class SetCurrencyPriceRequest : BaseRequest
{
    public int PlanId { get; set; }

    public string Currency { get; set; } = string.Empty;

    public decimal Price { get; set; }
}

public class SetNextBillingDateRequest : BaseRequest
{
    public int SubscriptionId { get; set; }

    public DateOnly Date { get; set; }
}

public class ListPlansResponse : BaseResponse
{
    public List<PlanDto> Plans { get; set; } = new();

    public bool Truncated { get; set; }
}

public class SubscriptionViewResponse : BaseResponse
{
    public SubscriptionDto Subscription { get; set; } = new();
}

public class PlanResponse : BaseResponse
{
    public PlanDto Plan { get; set; } = new();
}

public class CurrencyPriceResponse : BaseResponse
{
    public CurrencyPriceDto CurrencyPrice { get; set; } = new();
}

public class UsageDayResponse : BaseResponse
{
    public UsageDayDto Usage { get; set; } = new();
}
