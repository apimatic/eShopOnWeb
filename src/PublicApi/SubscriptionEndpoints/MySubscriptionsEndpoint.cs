using System.Linq;
using System.Security.Claims;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.AspNetCore.Authentication.JwtBearer;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Routing;
using Microsoft.eShopWeb.PublicApi.Billing;
using MinimalApi.Endpoint;

namespace Microsoft.eShopWeb.PublicApi.SubscriptionEndpoints;

/// <summary>
/// Lists the authenticated user's subscriptions as Maxio reports them
/// </summary>
public class MySubscriptionsEndpoint : IEndpoint<IResult, ListMySubscriptionsRequest, ISubscriptionService>
{
    public void AddRoute(IEndpointRouteBuilder app)
    {
        app.MapGet("api/my-subscriptions",
            [Authorize(AuthenticationSchemes = JwtBearerDefaults.AuthenticationScheme)] async
            (ClaimsPrincipal caller, ISubscriptionService subscriptionService, CancellationToken requestAborted) =>
            {
                return await HandleAsync(new ListMySubscriptionsRequest { Caller = caller, RequestAborted = requestAborted }, subscriptionService);
            })
            .Produces<ListMySubscriptionsResponse>()
            .WithTags("SubscriptionEndpoints");
    }

    public async Task<IResult> HandleAsync(ListMySubscriptionsRequest request, ISubscriptionService subscriptionService)
    {
        var response = new ListMySubscriptionsResponse(request.CorrelationId());

        var user = await subscriptionService.ResolveUserAsync(request.Caller);
        var result = await subscriptionService.GetMySubscriptionsAsync(user, request.RequestAborted);

        response.Subscriptions.AddRange(result.Subscriptions.Select(SubscriptionDto.From));
        response.Pending.AddRange(result.Pending.Select(p => new PendingSubscriptionDto
        {
            Reference = p.Reference,
            PlanHandle = p.PlanHandle,
            RequestedAt = p.RequestedAt,
        }));
        return Results.Ok(response);
    }
}
