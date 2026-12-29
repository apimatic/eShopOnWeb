using System.Security.Claims;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.AspNetCore.Authentication.JwtBearer;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Routing;
using Microsoft.eShopWeb.PublicApi.Maxio;
using MinimalApi.Endpoint;

namespace Microsoft.eShopWeb.PublicApi.SubscriptionEndpoints;

/// <summary>
/// Moves one of the caller's subscriptions to another plan
/// </summary>
public class SwitchSubscriptionEndpoint : IEndpoint<IResult, SwitchSubscriptionRequest, HttpContext, MaxioSubscriptionService>
{
    public void AddRoute(IEndpointRouteBuilder app)
    {
        app.MapPost("api/subscriptions/{subscriptionId:int}/switch",
            [Authorize(AuthenticationSchemes = JwtBearerDefaults.AuthenticationScheme)] async
            (int subscriptionId, SwitchSubscriptionRequest request, HttpContext ctx, MaxioSubscriptionService service) =>
                await HandleAsync(WithId(request, subscriptionId), ctx, service))
            .Produces<SubscriptionResponse>()
            .WithTags("SubscriptionEndpoints");
    }

    private static SwitchSubscriptionRequest WithId(SwitchSubscriptionRequest request, int id)
    {
        request.SubscriptionId = id;
        return request;
    }

    public async Task<IResult> HandleAsync(SwitchSubscriptionRequest request, HttpContext ctx,
        MaxioSubscriptionService service)
    {
        var dto = await service.SwitchAsync(ctx.User.GetBillingUser(), request.SubscriptionId, request.PlanHandle, ctx.RequestAborted);
        return Results.Ok(new SubscriptionResponse(request.CorrelationId()) { Subscription = dto });
    }
}
