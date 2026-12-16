using System.Security.Claims;
using Microsoft.AspNetCore.Authentication.JwtBearer;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Routing;
using MinimalApi.Endpoint;

namespace Microsoft.eShopWeb.PublicApi.Maxio.Endpoints;

public class ResumeSubscriptionEndpoint : IEndpoint
{
    public void AddRoute(IEndpointRouteBuilder app)
    {
        app.MapPost("api/subscriptions/{subscriptionId}/resume",
            [Authorize(AuthenticationSchemes = JwtBearerDefaults.AuthenticationScheme)] async
            (int subscriptionId, ClaimsPrincipal user, MaxioBillingService billing, CancellationToken ct) =>
                await MaxioEndpointResults.ExecuteAsync(ct, async token =>
                {
                    var username = MaxioEndpointResults.RequireUsername(user);
                    var subscription = await billing.ResumeAsync(username, subscriptionId, token);
                    return Results.Ok(subscription);
                }))
            .Produces<SubscriptionDto>()
            .WithTags("SubscriptionEndpoints");
    }
}
