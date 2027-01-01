using System;
using System.Threading.Tasks;
using Microsoft.AspNetCore.Http;
using Microsoft.eShopWeb.PublicApi.Subscriptions;

namespace Microsoft.eShopWeb.PublicApi.SubscriptionEndpoints;

internal static class SubscriptionEndpointSupport
{
    public const string Tag = "SubscriptionEndpoints";

    /// <summary>Translates caller-safe subscription failures into HTTP results.</summary>
    public static async Task<IResult> Run(Func<Task<IResult>> handle)
    {
        try { return await handle(); }
        catch (SubscriptionException ex)
        {
            var status = ex.Failure switch
            {
                SubscriptionFailure.Invalid => StatusCodes.Status400BadRequest,
                SubscriptionFailure.NotOffered => StatusCodes.Status400BadRequest,
                SubscriptionFailure.NotFound => StatusCodes.Status404NotFound,
                SubscriptionFailure.Conflict => StatusCodes.Status409Conflict,
                SubscriptionFailure.Rejected => StatusCodes.Status422UnprocessableEntity,
                SubscriptionFailure.Timeout => StatusCodes.Status504GatewayTimeout,
                _ => StatusCodes.Status502BadGateway,
            };
            return Results.Json(new { statusCode = status, message = ex.Message }, statusCode: status);
        }
    }
}

public class ListPlansRequest : BaseRequest { }

public class ListPlansResponse : BaseResponse
{
    public ListPlansResponse(Guid correlationId) : base(correlationId) { }
    public System.Collections.Generic.IReadOnlyList<PlanDto> Plans { get; set; } = Array.Empty<PlanDto>();
    public bool IsTruncated { get; set; }
}

public class SubscribeBody
{
    public string? PlanHandle { get; set; }
}

public class SubscribeRequest : BaseRequest
{
    public System.Security.Claims.ClaimsPrincipal User { get; init; } = default!;
    public string? PlanHandle { get; init; }
}

public class SubscriptionRequest : BaseRequest
{
    public System.Security.Claims.ClaimsPrincipal User { get; init; } = default!;
    public int SubscriptionId { get; init; }
    public string? PlanHandle { get; init; }
}

public class MySubscriptionsRequest : BaseRequest
{
    public System.Security.Claims.ClaimsPrincipal User { get; init; } = default!;
}

public class SubscriptionResponse : BaseResponse
{
    public SubscriptionResponse(Guid correlationId) : base(correlationId) { }
    public SubscriptionDto Subscription { get; set; } = default!;
}

public class MySubscriptionsResponse : BaseResponse
{
    public MySubscriptionsResponse(Guid correlationId) : base(correlationId) { }
    public System.Collections.Generic.IReadOnlyList<SubscriptionDto> Subscriptions { get; set; } = Array.Empty<SubscriptionDto>();
}
