using System;
using System.Security.Claims;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.AspNetCore.Authentication.JwtBearer;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Routing;
using Microsoft.Extensions.Logging;
using Microsoft.eShopWeb.PublicApi.Subscriptions;
using Microsoft.eShopWeb.PublicApi.Subscriptions.Maxio;
using MinimalApi.Endpoint;

namespace Microsoft.eShopWeb.PublicApi.SubscriptionEndpoints;

/// <summary>Lists the authenticated shopper's subscriptions as recorded in Maxio.</summary>
public class ListMySubscriptionsEndpoint : IEndpoint<IResult, ISubscriptionService>
{
    private readonly ILogger<ListMySubscriptionsEndpoint> _logger;

    public ListMySubscriptionsEndpoint(ILogger<ListMySubscriptionsEndpoint> logger)
    {
        _logger = logger;
    }

    public void AddRoute(IEndpointRouteBuilder app)
    {
        app.MapGet("api/my-subscriptions",
            [Authorize(AuthenticationSchemes = JwtBearerDefaults.AuthenticationScheme)]
            async (ClaimsPrincipal user, ISubscriptionService subscriptionService, CancellationToken cancellationToken) =>
                await HandleAsync(user, subscriptionService, cancellationToken))
            .Produces<ListMySubscriptionsResponse>()
            .WithTags("SubscriptionEndpoints");
    }

    // Interface member used by endpoint discovery; the route delegate supplies the caller below.
    public Task<IResult> HandleAsync(ISubscriptionService subscriptionService)
        => HandleAsync(new ClaimsPrincipal(new ClaimsIdentity()), subscriptionService, CancellationToken.None);

    public async Task<IResult> HandleAsync(
        ClaimsPrincipal user,
        ISubscriptionService subscriptionService,
        CancellationToken cancellationToken)
    {
        try
        {
            var customer = CustomerIdentity.FromPrincipal(user);
            var subscriptions = await subscriptionService.GetMySubscriptionsAsync(customer, cancellationToken);
            return Results.Ok(new ListMySubscriptionsResponse { Subscriptions = subscriptions });
        }
        catch (MaxioApiException ex)
        {
            _logger.LogError(ex, "Maxio could not list subscriptions for the authenticated shopper.");
            return Results.Json(new
            {
                error = "The billing provider could not retrieve subscriptions.",
                details = ex.Errors
            }, statusCode: StatusCodes.Status502BadGateway);
        }
    }
}
