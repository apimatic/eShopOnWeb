using System.Security.Claims;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.AspNetCore.Authentication.JwtBearer;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Mvc;
using Microsoft.AspNetCore.Routing;
using Microsoft.eShopWeb.PublicApi.Billing;
using MinimalApi.Endpoint;

namespace Microsoft.eShopWeb.PublicApi.SubscriptionEndpoints;

/// <summary>
/// Lists the signed-in shopper's subscriptions
/// </summary>
public class ListMySubscriptionsEndpoint : IEndpoint<IResult, ClaimsPrincipal, ISubscriptionBilling, CancellationToken>
{
    public void AddRoute(IEndpointRouteBuilder app)
    {
        app.MapGet("api/my-subscriptions",
            [Authorize(AuthenticationSchemes = JwtBearerDefaults.AuthenticationScheme)] async
            (ClaimsPrincipal user, ISubscriptionBilling billing, CancellationToken ct) => await HandleAsync(user, billing, ct))
            .Produces<ListSubscriptionsResponse>()
            .WithTags("SubscriptionEndpoints");
    }

    public async Task<IResult> HandleAsync(ClaimsPrincipal user, ISubscriptionBilling billing, CancellationToken ct)
    {
        var userKey = SubscriptionEndpointSupport.UserKey(user);
        if (userKey is null) return Results.Unauthorized();

        var response = new ListSubscriptionsResponse(System.Guid.NewGuid());
        try
        {
            response.Subscriptions.AddRange(await billing.ListSubscriptionsAsync(userKey, ct));
            return Results.Ok(response);
        }
        catch (BillingException ex)
        {
            return SubscriptionEndpointSupport.Failure(ex, response.CorrelationId());
        }
    }
}
