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
using MinimalApi.Endpoint;

namespace Microsoft.eShopWeb.PublicApi.Subscriptions;

/// <summary>
/// Returns the authenticated eShop user's Maxio subscriptions.
/// </summary>
public sealed class MySubscriptionsEndpoint : IEndpoint<IResult, ClaimsPrincipal, SubscriptionService>
{
    private static readonly AuthorizeAttribute JwtBearerAuthorization = new()
    {
        AuthenticationSchemes = JwtBearerDefaults.AuthenticationScheme
    };

    private readonly ILogger<MySubscriptionsEndpoint> _logger;

    public MySubscriptionsEndpoint(ILogger<MySubscriptionsEndpoint> logger)
    {
        _logger = logger;
    }

    public void AddRoute(IEndpointRouteBuilder app)
    {
        app.MapGet("api/my-subscriptions", async (
                ClaimsPrincipal principal,
                SubscriptionService service,
                CancellationToken cancellationToken) => await HandleAsync(principal, service, cancellationToken))
            .RequireAuthorization(JwtBearerAuthorization)
            .Produces<MySubscriptionsResponse>()
            .WithTags("SubscriptionEndpoints");
    }

    public Task<IResult> HandleAsync(ClaimsPrincipal principal, SubscriptionService service) =>
        HandleAsync(principal, service, CancellationToken.None);

    private async Task<IResult> HandleAsync(
        ClaimsPrincipal principal,
        SubscriptionService service,
        CancellationToken cancellationToken)
    {
        try
        {
            return Results.Ok(await service.GetMySubscriptionsAsync(principal, cancellationToken));
        }
        catch (Exception exception) when (SubscriptionEndpointErrors.IsExpected(exception))
        {
            return SubscriptionEndpointErrors.ToProblem(exception, _logger);
        }
    }
}
