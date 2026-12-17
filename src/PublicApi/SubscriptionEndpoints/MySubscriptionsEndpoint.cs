using System.Collections.Generic;
using System.Linq;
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
/// Lists the authenticated user's Maxio subscriptions
/// </summary>
public class MySubscriptionsEndpoint : IEndpoint<IResult, ISubscriptionBillingService>
{
    public void AddRoute(IEndpointRouteBuilder app)
    {
        app.MapGet("api/my-subscriptions",
            [Authorize(AuthenticationSchemes = JwtBearerDefaults.AuthenticationScheme)] async (
                ISubscriptionBillingService service,
                ClaimsPrincipal user,
                CancellationToken cancellationToken) =>
            {
                return await HandleAsync(service, user, cancellationToken);
            })
            .Produces<List<SubscriptionDto>>()
            .WithTags("SubscriptionEndpoints");
    }

    public Task<IResult> HandleAsync(ISubscriptionBillingService service)
    {
        return HandleAsync(service, new ClaimsPrincipal(), CancellationToken.None);
    }

    public async Task<IResult> HandleAsync(
        ISubscriptionBillingService service,
        ClaimsPrincipal user,
        CancellationToken cancellationToken)
    {
        var userReference = SubscriptionIdentity.GetUserReference(user);
        if (string.IsNullOrWhiteSpace(userReference))
        {
            return Results.Unauthorized();
        }

        try
        {
            var subscriptions = await service.GetMySubscriptionsAsync(userReference, cancellationToken);
            return Results.Ok(subscriptions.ToList());
        }
        catch (MaxioApiException ex)
        {
            return SubscriptionEndpointResults.FromMaxioException(ex);
        }
    }
}
