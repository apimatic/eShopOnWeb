using System;
using System.Linq;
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
using MinimalApi.Endpoint;

namespace Microsoft.eShopWeb.PublicApi.SubscriptionEndpoints;

/// <summary>
/// Lists the Maxio subscriptions belonging to the signed-in shopper.
/// </summary>
public class ListMySubscriptionsEndpoint : IEndpoint<IResult>
{
    private readonly ISubscriptionService _subscriptions;
    private readonly ShopperResolver _shopperResolver;
    private readonly IHttpContextAccessor _httpContextAccessor;
    private readonly ILogger<ListMySubscriptionsEndpoint> _logger;

    public ListMySubscriptionsEndpoint(ISubscriptionService subscriptions, ShopperResolver shopperResolver,
        IHttpContextAccessor httpContextAccessor, ILogger<ListMySubscriptionsEndpoint> logger)
    {
        _subscriptions = subscriptions;
        _shopperResolver = shopperResolver;
        _httpContextAccessor = httpContextAccessor;
        _logger = logger;
    }

    public void AddRoute(IEndpointRouteBuilder app)
    {
        app.MapGet("api/my-subscriptions",
            [Authorize(AuthenticationSchemes = JwtBearerDefaults.AuthenticationScheme)] async
            () => await HandleAsync())
            .Produces<ListMySubscriptionsResponse>()
            .WithTags("SubscriptionEndpoints");
    }

    public async Task<IResult> HandleAsync()
    {
        try
        {
            var cancellationToken = RequestAborted;
            var shopper = await _shopperResolver.ResolveAsync(CurrentUser);
            var subscriptions = await _subscriptions.ListMySubscriptionsAsync(shopper, cancellationToken);
            return Results.Ok(new ListMySubscriptionsResponse(Guid.NewGuid())
            {
                Subscriptions = subscriptions.ToList()
            });
        }
        catch (Exception ex)
        {
            return SubscriptionEndpointErrors.ToResult(ex, _logger, nameof(ListMySubscriptionsEndpoint));
        }
    }

    private ClaimsPrincipal CurrentUser =>
        _httpContextAccessor.HttpContext?.User ?? new ClaimsPrincipal(new ClaimsIdentity());

    private CancellationToken RequestAborted =>
        _httpContextAccessor.HttpContext?.RequestAborted ?? CancellationToken.None;
}
