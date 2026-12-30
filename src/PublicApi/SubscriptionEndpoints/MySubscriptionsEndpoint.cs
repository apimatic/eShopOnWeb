using System;
using System.Linq;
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

/// <summary>Lists the caller's own subscriptions.</summary>
public class MySubscriptionsEndpoint : IEndpoint<IResult, CallerRequest, IMaxioSubscriptionService>
{
    public void AddRoute(IEndpointRouteBuilder app)
    {
        app.MapGet("api/my-subscriptions",
            [Authorize(AuthenticationSchemes = JwtBearerDefaults.AuthenticationScheme)] async
            (ClaimsPrincipal user, IMaxioSubscriptionService service, CancellationToken ct) =>
            {
                return await HandleAsync(new CallerRequest { UserName = user.UserNameOf(), Ct = ct }, service);
            })
            .Produces<ListSubscriptionsResponse>()
            .WithTags("SubscriptionEndpoints");
    }

    public async Task<IResult> HandleAsync(CallerRequest request, IMaxioSubscriptionService service)
    {
        var subs = await service.ListMySubscriptionsAsync(request.UserName, request.Ct);
        return Results.Ok(new ListSubscriptionsResponse(request.CorrelationId()) { Subscriptions = subs });
    }
}
