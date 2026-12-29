using System;
using System.Collections.Generic;
using System.Security.Claims;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.AspNetCore.Authentication.JwtBearer;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Routing;
using MinimalApi.Endpoint;

namespace Microsoft.eShopWeb.PublicApi.SubscriptionEndpoints;

/// <summary>Lists the signed-in shopper's subscriptions.</summary>
public class MySubscriptionsEndpoint : IEndpoint<IResult, SubscriptionRequest, ISubscriptionService>
{
    public void AddRoute(IEndpointRouteBuilder app)
    {
        app.MapGet("api/my-subscriptions",
            [Authorize(AuthenticationSchemes = JwtBearerDefaults.AuthenticationScheme)] async
            (ClaimsPrincipal user, ISubscriptionService service, CancellationToken ct) =>
            {
                var name = SubscriptionEndpointHelpers.UserName(user);
                if (string.IsNullOrWhiteSpace(name)) return SubscriptionEndpointHelpers.Unauthenticated();
                return await HandleAsync(new SubscriptionRequest { UserName = name }, service, ct);
            })
            .Produces<ListSubscriptionsResponse>()
            .WithTags("SubscriptionEndpoints");
    }

    public Task<IResult> HandleAsync(SubscriptionRequest request, ISubscriptionService service) =>
        HandleAsync(request, service, CancellationToken.None);

    public async Task<IResult> HandleAsync(SubscriptionRequest request, ISubscriptionService service, CancellationToken ct)
    {
        var subs = await service.ListMineAsync(request.UserName, ct);
        return Results.Ok(new ListSubscriptionsResponse(request.CorrelationId()) { Subscriptions = new List<SubscriptionDto>(subs) });
    }
}
