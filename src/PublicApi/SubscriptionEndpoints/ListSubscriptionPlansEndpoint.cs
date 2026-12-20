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
/// Lists the subscription plans in the configured Maxio product family.
/// </summary>
public class ListSubscriptionPlansEndpoint : IEndpoint<IResult>
{
    private readonly ISubscriptionService _subscriptions;
    private readonly ShopperResolver _shopperResolver;
    private readonly IHttpContextAccessor _httpContextAccessor;
    private readonly ILogger<ListSubscriptionPlansEndpoint> _logger;

    public ListSubscriptionPlansEndpoint(ISubscriptionService subscriptions, ShopperResolver shopperResolver,
        IHttpContextAccessor httpContextAccessor, ILogger<ListSubscriptionPlansEndpoint> logger)
    {
        _subscriptions = subscriptions;
        _shopperResolver = shopperResolver;
        _httpContextAccessor = httpContextAccessor;
        _logger = logger;
    }

    public void AddRoute(IEndpointRouteBuilder app)
    {
        app.MapGet("api/subscription-plans",
            [Authorize(AuthenticationSchemes = JwtBearerDefaults.AuthenticationScheme)] async
            () => await HandleAsync())
            .Produces<ListSubscriptionPlansResponse>()
            .WithTags("SubscriptionEndpoints");
    }

    public async Task<IResult> HandleAsync()
    {
        try
        {
            var cancellationToken = RequestAborted;
            // Confirm the token identifies a shopper before calling Maxio.
            await _shopperResolver.ResolveAsync(CurrentUser);

            var plans = await _subscriptions.ListPlansAsync(cancellationToken);
            return Results.Ok(new ListSubscriptionPlansResponse(Guid.NewGuid())
            {
                Plans = plans.ToList()
            });
        }
        catch (Exception ex)
        {
            return SubscriptionEndpointErrors.ToResult(ex, _logger, nameof(ListSubscriptionPlansEndpoint));
        }
    }

    private ClaimsPrincipal CurrentUser =>
        _httpContextAccessor.HttpContext?.User ?? new ClaimsPrincipal(new ClaimsIdentity());

    private CancellationToken RequestAborted =>
        _httpContextAccessor.HttpContext?.RequestAborted ?? CancellationToken.None;
}
