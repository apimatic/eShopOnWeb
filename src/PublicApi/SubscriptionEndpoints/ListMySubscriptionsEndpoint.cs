using System;
using System.Security.Claims;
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

/// <summary>
/// Lists the authenticated user's subscriptions (plan, price, state, next billing date).
/// </summary>
public class ListMySubscriptionsEndpoint : IEndpoint<IResult, ISubscriptionService>
{
    public void AddRoute(IEndpointRouteBuilder app)
    {
        app.MapGet("api/my-subscriptions",
            [Authorize(AuthenticationSchemes = JwtBearerDefaults.AuthenticationScheme)] async
            (ClaimsPrincipal user, ISubscriptionService service, CancellationToken ct) =>
                await HandleAsync(user.Identity?.Name, service, ct))
            .Produces<ListMySubscriptionsResponse>()
            .WithTags("SubscriptionEndpoints");
    }

    public Task<IResult> HandleAsync(ISubscriptionService service) => HandleAsync(null, service, CancellationToken.None);

    public async Task<IResult> HandleAsync(string? username, ISubscriptionService service, CancellationToken ct)
    {
        if (string.IsNullOrWhiteSpace(username))
            return Results.Unauthorized();
        try
        {
            var subs = await service.GetMySubscriptionsAsync(username, ct);
            return Results.Ok(new ListMySubscriptionsResponse(Guid.NewGuid()) { Subscriptions = new(subs) });
        }
        catch (SubscriptionException ex)
        {
            return SubscriptionProblems.From(ex);
        }
    }
}
