using System;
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

/// <summary>Lists the authenticated shopper's subscriptions from Maxio.</summary>
public class MySubscriptionsListEndpoint(
    IHttpContextAccessor accessor,
    SubscriptionService subscriptions) : IEndpoint<IResult, SubscriptionService>
{
    public void AddRoute(IEndpointRouteBuilder app)
    {
        app.MapGet("api/my-subscriptions",
            [Authorize(AuthenticationSchemes = JwtBearerDefaults.AuthenticationScheme)] async
            (SubscriptionService service, CancellationToken cancellationToken) =>
            {
                return await HandleAsync(service);
            })
            .Produces<MySubscriptionsListResponse>()
            .WithTags("SubscriptionEndpoints");
    }

    public async Task<IResult> HandleAsync(SubscriptionService service)
    {
        var response = new MySubscriptionsListResponse(Guid.NewGuid());
        var userName = accessor.HttpContext?.User?.Identity?.Name;
        if (string.IsNullOrWhiteSpace(userName)) return Results.Unauthorized();

        var result = await service.ListAsync(
            userName, accessor.HttpContext?.RequestAborted ?? CancellationToken.None);
        response.Subscriptions.AddRange(result.Subscriptions);
        response.Truncated = result.Truncated;
        return Results.Ok(response);
    }
}
