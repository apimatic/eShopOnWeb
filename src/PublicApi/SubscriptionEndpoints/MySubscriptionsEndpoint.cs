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

public sealed class MySubscriptionsEndpoint : IEndpoint<IResult>
{
    private readonly MaxioSubscriptionService _subscriptions;
    private readonly ILogger<MySubscriptionsEndpoint> _logger;
    private readonly IHttpContextAccessor _httpContextAccessor;

    public MySubscriptionsEndpoint(
        MaxioSubscriptionService subscriptions,
        ILogger<MySubscriptionsEndpoint> logger,
        IHttpContextAccessor httpContextAccessor)
    {
        _subscriptions = subscriptions;
        _logger = logger;
        _httpContextAccessor = httpContextAccessor;
    }

    public void AddRoute(IEndpointRouteBuilder app)
    {
        app.MapGet("api/my-subscriptions", HandleAsync)
            .RequireAuthorization(policy => policy
                .AddAuthenticationSchemes(JwtBearerDefaults.AuthenticationScheme)
                .RequireAuthenticatedUser())
            .Produces<MySubscriptionsResponse>()
            .WithTags("SubscriptionEndpoints");
    }

    public async Task<IResult> HandleAsync()
    {
        var httpContext = _httpContextAccessor.HttpContext;
        if (httpContext is null)
        {
            return Results.Unauthorized();
        }

        var userName = httpContext.User.Identity?.Name;
        if (string.IsNullOrWhiteSpace(userName))
        {
            return Results.Unauthorized();
        }

        try
        {
            var cancellationToken = httpContext.RequestAborted;
            return Results.Ok(await _subscriptions.GetMySubscriptionsAsync(userName, cancellationToken));
        }
        catch (Exception exception) when (MaxioEndpointResults.CanHandle(exception))
        {
            return MaxioEndpointResults.FromException(exception, _logger, "list my subscriptions");
        }
    }
}
