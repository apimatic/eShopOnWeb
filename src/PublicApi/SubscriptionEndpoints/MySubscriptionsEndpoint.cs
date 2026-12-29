using System;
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

/// <summary>Lists the calling user's subscriptions.</summary>
public class MySubscriptionsEndpoint : IEndpoint<IResult, MySubscriptionsEndpoint.Request, MaxioSubscriptionService>
{
    public class Request : BaseRequest
    {
        public string UserName { get; set; } = "";
        public CancellationToken Ct { get; set; }
    }

    public void AddRoute(IEndpointRouteBuilder app)
    {
        app.MapGet("api/my-subscriptions",
            [Authorize(AuthenticationSchemes = JwtBearerDefaults.AuthenticationScheme)] async
            (ClaimsPrincipal user, MaxioSubscriptionService service, CancellationToken ct) =>
                await HandleAsync(new Request { UserName = user.Identity?.Name ?? "", Ct = ct }, service))
            .Produces<SubscriptionsResponse>()
            .WithTags("SubscriptionEndpoints");
    }

    public Task<IResult> HandleAsync(Request request, MaxioSubscriptionService service) =>
        SubscriptionResults.Run(async () =>
        {
            var subs = await service.ListMineAsync(request.UserName, request.Ct);
            return Results.Ok(new SubscriptionsResponse(request.CorrelationId()) { Subscriptions = subs });
        });
}
