using System.Collections.Generic;

namespace Microsoft.eShopWeb.PublicApi.SubscriptionEndpoints;

/// <summary>Body of subscribe and switch: the handle of the plan. Common aliases are accepted.</summary>
public class PlanHandleRequest
{
    public string? PlanHandle { get; set; }
    public string? ProductHandle { get; set; }
    public string? Handle { get; set; }

    public string? Resolve() => FirstNonBlank(PlanHandle, ProductHandle, Handle);

    private static string? FirstNonBlank(params string?[] values)
    {
        foreach (var v in values)
            if (!string.IsNullOrWhiteSpace(v)) return v.Trim();
        return null;
    }
}

public class SubscriptionPlanListResponse : BaseResponse
{
    public SubscriptionPlanListResponse(System.Guid correlationId) : base(correlationId) { }
    public SubscriptionPlanListResponse() { }

    public IReadOnlyList<Maxio.PlanDto> Plans { get; set; } = new List<Maxio.PlanDto>();
    public bool Truncated { get; set; }
}

public class SubscriptionResponse : BaseResponse
{
    public SubscriptionResponse(System.Guid correlationId) : base(correlationId) { }
    public SubscriptionResponse() { }

    public Maxio.SubscriptionDto? Subscription { get; set; }
}

public class SubscriptionListResponse : BaseResponse
{
    public SubscriptionListResponse(System.Guid correlationId) : base(correlationId) { }
    public SubscriptionListResponse() { }

    public IReadOnlyList<Maxio.SubscriptionDto> Subscriptions { get; set; } = new List<Maxio.SubscriptionDto>();
}
