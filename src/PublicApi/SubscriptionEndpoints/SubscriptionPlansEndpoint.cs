using System;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Authentication.JwtBearer;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Routing;
using Microsoft.eShopWeb.PublicApi.Maxio;
using Microsoft.Extensions.Logging;
using MinimalApi.Endpoint;

namespace Microsoft.eShopWeb.PublicApi.SubscriptionEndpoints;

public sealed class SubscriptionPlansEndpoint : IEndpoint<IResult>
{
    private readonly MaxioSubscriptionService _subscriptions;
    private readonly ILogger<SubscriptionPlansEndpoint> _logger;
    private readonly IHttpContextAccessor _httpContextAccessor;

    public SubscriptionPlansEndpoint(
        MaxioSubscriptionService subscriptions,
        ILogger<SubscriptionPlansEndpoint> logger,
        IHttpContextAccessor httpContextAccessor)
    {
        _subscriptions = subscriptions;
        _logger = logger;
        _httpContextAccessor = httpContextAccessor;
    }

    public void AddRoute(IEndpointRouteBuilder app)
    {
        app.MapGet("api/subscription-plans", HandleAsync)
            .RequireAuthorization(policy => policy
                .AddAuthenticationSchemes(JwtBearerDefaults.AuthenticationScheme)
                .RequireAuthenticatedUser())
            .Produces<SubscriptionPlansResponse>()
            .WithTags("SubscriptionEndpoints");
    }

    public async Task<IResult> HandleAsync()
    {
        try
        {
            var cancellationToken = _httpContextAccessor.HttpContext?.RequestAborted ?? CancellationToken.None;
            return Results.Ok(await _subscriptions.GetPlansAsync(cancellationToken));
        }
        catch (Exception exception) when (MaxioEndpointResults.CanHandle(exception))
        {
            return MaxioEndpointResults.FromException(exception, _logger, "list plans");
        }
    }
}
