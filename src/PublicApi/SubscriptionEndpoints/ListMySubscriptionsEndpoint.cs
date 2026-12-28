using System.Security.Claims;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.AspNetCore.Authentication.JwtBearer;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Routing;
using Microsoft.eShopWeb.PublicApi.Maxio;
using MinimalApi.Endpoint;

namespace Microsoft.eShopWeb.PublicApi.SubscriptionEndpoints;

/// <summary>
/// Lists the calling user's subscriptions
/// </summary>
public class ListMySubscriptionsEndpoint : IEndpoint
{
    public void AddRoute(IEndpointRouteBuilder app)
    {
        app.MapGet("api/my-subscriptions",
            [Authorize(AuthenticationSchemes = JwtBearerDefaults.AuthenticationScheme)] async
            (ClaimsPrincipal user, ISubscriptionBilling billing, CancellationToken ct) => await HandleAsync(user, billing, ct))
            .Produces<ListMySubscriptionsResponse>()
            .WithTags("SubscriptionEndpoints");
    }

    public async Task<IResult> HandleAsync(ClaimsPrincipal user, ISubscriptionBilling billing, CancellationToken ct)
    {
        var response = new ListMySubscriptionsResponse(System.Guid.NewGuid());
        try
        {
            var list = await billing.ListMySubscriptionsAsync(user, ct);
            response.Subscriptions.AddRange(list.Subscriptions);
            response.Truncated = list.Truncated;
            return Results.Ok(response);
        }
        catch (BillingException ex) { return BillingResults.Failure(ex); }
    }
}
