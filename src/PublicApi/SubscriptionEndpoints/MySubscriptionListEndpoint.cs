using System.Collections.Generic;
using System.Security.Claims;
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
/// Lists the subscriptions of the authenticated user, read live from Maxio.
/// Users without a Maxio customer yet receive an empty list.
/// </summary>
public class MySubscriptionListEndpoint : IEndpoint<IResult, MaxioBillingService, ClaimsPrincipal>
{
    public void AddRoute(IEndpointRouteBuilder app)
    {
        app.MapGet("api/my-subscriptions",
            [Authorize(AuthenticationSchemes = JwtBearerDefaults.AuthenticationScheme)]
            async (MaxioBillingService maxioBillingService, ClaimsPrincipal user) =>
            {
                return await HandleAsync(maxioBillingService, user);
            })
           .Produces<ListMySubscriptionsResponse>()
           .WithTags("SubscriptionEndpoints");
    }

    public async Task<IResult> HandleAsync(MaxioBillingService maxioBillingService, ClaimsPrincipal user)
    {
        var userName = AuthenticatedUser.GetUserName(user);
        if (string.IsNullOrWhiteSpace(userName))
        {
            return Results.Unauthorized();
        }

        var response = new ListMySubscriptionsResponse();
        response.Subscriptions = new List<SubscriptionDto>(
            await maxioBillingService.GetMySubscriptionsAsync(userName, default));

        return Results.Ok(response);
    }
}