using System.Security.Claims;
using Microsoft.AspNetCore.Authentication.JwtBearer;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Routing;
using MinimalApi.Endpoint;

namespace Microsoft.eShopWeb.PublicApi.Maxio.Endpoints;

public class SubscribeEndpoint : IEndpoint
{
    public void AddRoute(IEndpointRouteBuilder app)
    {
        app.MapPost("api/subscriptions",
            [Authorize(AuthenticationSchemes = JwtBearerDefaults.AuthenticationScheme)] async
            (SubscribeRequest request, ClaimsPrincipal user, MaxioBillingService billing, CancellationToken ct) =>
                await MaxioEndpointResults.ExecuteAsync(ct, async token =>
                {
                    var username = MaxioEndpointResults.RequireUsername(user);
                    var planHandle = string.IsNullOrWhiteSpace(request.PlanHandle) ? request.Handle : request.PlanHandle;
                    if (string.IsNullOrWhiteSpace(planHandle))
                    {
                        throw new MaxioOperationException(400, "planHandle is required.");
                    }

                    var subscription = await billing.SubscribeAsync(username, planHandle, null, token);
                    return Results.Ok(subscription);
                }))
            .Produces<SubscriptionDto>()
            .WithTags("SubscriptionEndpoints");
    }
}
