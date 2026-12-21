using System;
using System.Collections.Generic;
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
/// Lists the authenticated shopper's subscriptions as recorded in Maxio.
/// </summary>
public sealed class MySubscriptionsEndpoint : IEndpoint<IResult, ISubscriptionService>
{
    private readonly ILogger<MySubscriptionsEndpoint> _logger;
    private readonly IHttpContextAccessor _httpContextAccessor;

    public MySubscriptionsEndpoint(ILogger<MySubscriptionsEndpoint> logger, IHttpContextAccessor httpContextAccessor)
    {
        _logger = logger;
        _httpContextAccessor = httpContextAccessor;
    }

    public void AddRoute(IEndpointRouteBuilder app)
    {
        app.MapGet("api/my-subscriptions",
            [Authorize(AuthenticationSchemes = JwtBearerDefaults.AuthenticationScheme)] async
            (ISubscriptionService service, CancellationToken cancellationToken) =>
            {
                return await HandleAsync(service, cancellationToken);
            })
            .Produces<ListMySubscriptionsResponse>()
            .WithTags("SubscriptionEndpoints");
    }

    public Task<IResult> HandleAsync(ISubscriptionService service) => HandleAsync(service, CancellationToken.None);

    public async Task<IResult> HandleAsync(ISubscriptionService service, CancellationToken cancellationToken)
    {
        var correlationId = Guid.NewGuid();
        var context = _httpContextAccessor.HttpContext;
        if (context is null || !SubscriptionEndpointHelpers.TryGetIdentity(context, out var identity))
        {
            return Results.Problem(title: "Unable to determine the authenticated user", statusCode: StatusCodes.Status401Unauthorized);
        }

        try
        {
            var subscriptions = await service.ListMySubscriptionsAsync(identity, cancellationToken);
            return Results.Ok(new ListMySubscriptionsResponse(correlationId)
            {
                Subscriptions = new List<SubscriptionDto>(subscriptions)
            });
        }
        catch (Exception exception)
        {
            return SubscriptionEndpointHelpers.MapException(exception, _logger, correlationId);
        }
    }
}
