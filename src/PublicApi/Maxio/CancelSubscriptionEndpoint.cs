using System.Security.Claims;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.AspNetCore.Authentication.JwtBearer;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Routing;
using MinimalApi.Endpoint;

namespace Microsoft.eShopWeb.PublicApi.Maxio;

/// <summary>
/// Cancels one of the signed-in shopper subscriptions
/// </summary>
public class CancelSubscriptionEndpoint : IEndpoint
{
    public void AddRoute(IEndpointRouteBuilder app)
    {
        app.MapPost("api/subscriptions/{subscriptionId}/cancel",
            [Authorize(AuthenticationSchemes = JwtBearerDefaults.AuthenticationScheme)] async
            (int subscriptionId, ClaimsPrincipal user, IMaxioBillingService billing, CancellationToken ct) =>
                await MaxioEndpointSupport.RunAsync(async () =>
                {
                    var name = MaxioEndpointSupport.CallerName(user);
                    if (string.IsNullOrEmpty(name))
                        return MaxioEndpointSupport.Fail(401, "The token does not identify a user.");
                    return Results.Ok(await billing.CancelAsync(name, subscriptionId, ct));
                }))
            .Produces<SubscriptionDto>()
            .WithTags(MaxioEndpointSupport.Tag);
    }
}
