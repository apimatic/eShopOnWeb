using System.Collections.Generic;
using System.Security.Claims;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Routing;
using MinimalApi.Endpoint;

namespace Microsoft.eShopWeb.PublicApi.SubscriptionEndpoints;

/// <summary>Lists Maxio subscriptions belonging to the authenticated account.</summary>
public sealed class MySubscriptionsEndpoint : IEndpoint<IResult>
{
    private readonly ISubscriptionBillingService _billingService;
    private readonly IHttpContextAccessor _httpContextAccessor;

    public MySubscriptionsEndpoint(ISubscriptionBillingService billingService, IHttpContextAccessor httpContextAccessor)
    {
        _billingService = billingService;
        _httpContextAccessor = httpContextAccessor;
    }

    public void AddRoute(IEndpointRouteBuilder app)
    {
        app.MapGet("api/my-subscriptions", async (ClaimsPrincipal principal, CancellationToken cancellationToken) =>
                await HandleAsync(principal, cancellationToken))
            .RequireAuthorization()
            .Produces<IReadOnlyList<MySubscriptionDto>>()
            .WithTags("SubscriptionEndpoints");
    }

    public async Task<IResult> HandleAsync(ClaimsPrincipal principal, CancellationToken cancellationToken)
    {
        var userId = principal.FindFirstValue(ClaimTypes.NameIdentifier);
        if (string.IsNullOrWhiteSpace(userId))
        {
            return Results.Unauthorized();
        }

        try
        {
            var subscriptions = await _billingService.ListMySubscriptionsAsync(userId, cancellationToken);
            return Results.Ok(subscriptions);
        }
        catch (SubscriptionAccountNotFoundException)
        {
            return Results.Unauthorized();
        }
    }

    public Task<IResult> HandleAsync() => HandleAsync(
        _httpContextAccessor.HttpContext?.User ?? new ClaimsPrincipal(),
        _httpContextAccessor.HttpContext?.RequestAborted ?? CancellationToken.None);
}
