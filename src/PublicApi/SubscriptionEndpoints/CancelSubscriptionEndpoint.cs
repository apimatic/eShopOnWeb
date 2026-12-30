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

/// <summary>Cancels one of the caller's subscriptions immediately.</summary>
public class CancelSubscriptionEndpoint : IEndpoint<IResult, CancelMySubscriptionRequest, IMaxioSubscriptionService>
{
    public void AddRoute(IEndpointRouteBuilder app)
    {
        app.MapPost("api/subscriptions/{subscriptionId}/cancel",
            [Authorize(AuthenticationSchemes = JwtBearerDefaults.AuthenticationScheme)] async
            (int subscriptionId, ClaimsPrincipal user, IMaxioSubscriptionService service, CancellationToken ct) =>
            {
                return await HandleAsync(new CancelMySubscriptionRequest
                {
                    UserName = user.UserNameOf(), SubscriptionId = subscriptionId, Ct = ct
                }, service);
            })
            .Produces<SubscriptionResponse>()
            .WithTags("SubscriptionEndpoints");
    }

    public async Task<IResult> HandleAsync(CancelMySubscriptionRequest request, IMaxioSubscriptionService service)
    {
        var dto = await service.CancelAsync(request.UserName, request.SubscriptionId, request.Ct);
        return Results.Ok(new SubscriptionResponse(request.CorrelationId(), dto));
    }
}
