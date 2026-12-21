using System;
using System.Collections.Generic;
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

namespace Microsoft.eShopWeb.PublicApi.SubscriptionBilling;

/// <summary>Lists the authenticated shopper's subscriptions as recorded in Maxio.</summary>
public class MySubscriptionListEndpoint : IEndpoint<IResult, ClaimsPrincipal, CancellationToken>
{
    private readonly ISubscriptionService _subscriptionService;
    private readonly ILogger<MySubscriptionListEndpoint> _logger;

    public MySubscriptionListEndpoint(ISubscriptionService subscriptionService, ILogger<MySubscriptionListEndpoint> logger)
    {
        _subscriptionService = subscriptionService;
        _logger = logger;
    }

    public void AddRoute(IEndpointRouteBuilder app)
    {
        app.MapGet("api/my-subscriptions",
            [Authorize(AuthenticationSchemes = JwtBearerDefaults.AuthenticationScheme)]
            async (ClaimsPrincipal user, CancellationToken cancellationToken) =>
                await HandleAsync(user, cancellationToken))
           .Produces<ListMySubscriptionsResponse>()
           .WithTags("SubscriptionBilling");
    }

    public async Task<IResult> HandleAsync(ClaimsPrincipal user, CancellationToken cancellationToken = default)
    {
        var correlationId = Guid.NewGuid();

        try
        {
            var subscriptions = await _subscriptionService.GetMySubscriptionsAsync(user, cancellationToken);
            var response = new ListMySubscriptionsResponse(correlationId)
            {
                Subscriptions = subscriptions as List<SubscriptionDto> ?? new List<SubscriptionDto>(subscriptions)
            };
            return Results.Ok(response);
        }
        catch (Exception exception)
        {
            return SubscriptionEndpointErrors.FromException(exception, _logger, correlationId);
        }
    }
}
