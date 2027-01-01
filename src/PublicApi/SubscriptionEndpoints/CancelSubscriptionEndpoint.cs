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

/// <summary>
/// Cancels one of the authenticated user's subscriptions
/// </summary>
public class CancelSubscriptionEndpoint : IEndpoint<IResult, int, ClaimsPrincipal, ISubscriptionBillingService>
{
    public void AddRoute(IEndpointRouteBuilder app)
    {
        app.MapPost("api/subscriptions/{subscriptionId}/cancel",
            [Authorize(AuthenticationSchemes = JwtBearerDefaults.AuthenticationScheme)] async
            (int subscriptionId, ClaimsPrincipal user, ISubscriptionBillingService service) =>
                await HandleAsync(subscriptionId, user, service))
            .Produces<SubscriptionResponse>()
            .WithTags("SubscriptionEndpoints");
    }

    public async Task<IResult> HandleAsync(int subscriptionId, ClaimsPrincipal user, ISubscriptionBillingService service)
    {
        var response = new SubscriptionResponse(System.Guid.NewGuid());
        var name = SubscriptionEndpointHelpers.UserName(user);
        if (name is null) return SubscriptionEndpointHelpers.Unauthorized(response);
        try
        {
            response.Subscription = await service.CancelAsync(name, subscriptionId, CancellationToken.None);
            return Results.Ok(response);
        }
        catch (SubscriptionBillingException ex)
        {
            return SubscriptionEndpointHelpers.Failure(ex, response);
        }
    }
}
