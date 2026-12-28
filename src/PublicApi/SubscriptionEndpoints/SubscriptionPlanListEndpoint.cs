using System;
using System.Collections.Generic;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.AspNetCore.Authentication.JwtBearer;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Routing;
using Microsoft.eShopWeb.PublicApi.Subscriptions;
using MinimalApi.Endpoint;

namespace Microsoft.eShopWeb.PublicApi.SubscriptionEndpoints;

public class SubscriptionPlanListRequest : BaseRequest
{
    [System.Text.Json.Serialization.JsonIgnore]
    public CancellationToken Cancellation { get; set; }
}

public class SubscriptionPlanListResponse : BaseResponse
{
    public SubscriptionPlanListResponse(Guid correlationId) : base(correlationId) { }
    public IReadOnlyList<PlanDto> Plans { get; set; } = Array.Empty<PlanDto>();

    /// <summary>True when the plan list hit its page cap and may be incomplete.</summary>
    public bool Truncated { get; set; }
}

/// <summary>
/// Lists the subscription plans offered in the configured Maxio product family
/// </summary>
public class SubscriptionPlanListEndpoint : IEndpoint<IResult, SubscriptionPlanListRequest, ISubscriptionService>
{
    public void AddRoute(IEndpointRouteBuilder app)
    {
        app.MapGet("api/subscription-plans",
            [Authorize(AuthenticationSchemes = JwtBearerDefaults.AuthenticationScheme)] async
            (ISubscriptionService service, CancellationToken ct) =>
            {
                return await HandleAsync(new SubscriptionPlanListRequest { Cancellation = ct }, service);
            })
            .Produces<SubscriptionPlanListResponse>()
            .WithTags(SubscriptionEndpointSupport.Tag);
    }

    public Task<IResult> HandleAsync(SubscriptionPlanListRequest request, ISubscriptionService service) =>
        SubscriptionEndpointSupport.Run(async () =>
        {
            var list = await service.ListPlansAsync(request.Cancellation);
            return Results.Ok(new SubscriptionPlanListResponse(request.CorrelationId())
            {
                Plans = list.Plans,
                Truncated = list.Truncated
            });
        });
}
