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

namespace Microsoft.eShopWeb.PublicApi.SubscriptionBilling;

/// <summary>Enrolls the authenticated shopper in a Maxio subscription plan (idempotently).</summary>
public class SubscriptionCreateEndpoint : IEndpoint<IResult, CreateSubscriptionRequest, ClaimsPrincipal, CancellationToken>
{
    private readonly ISubscriptionService _subscriptionService;
    private readonly ILogger<SubscriptionCreateEndpoint> _logger;

    public SubscriptionCreateEndpoint(ISubscriptionService subscriptionService, ILogger<SubscriptionCreateEndpoint> logger)
    {
        _subscriptionService = subscriptionService;
        _logger = logger;
    }

    public void AddRoute(IEndpointRouteBuilder app)
    {
        app.MapPost("api/subscriptions",
            [Authorize(AuthenticationSchemes = JwtBearerDefaults.AuthenticationScheme)]
            async (CreateSubscriptionRequest request, ClaimsPrincipal user, CancellationToken cancellationToken) =>
                await HandleAsync(request, user, cancellationToken))
           .Produces<CreateSubscriptionResponse>()
           .WithTags("SubscriptionBilling");
    }

    public async Task<IResult> HandleAsync(
        CreateSubscriptionRequest request, ClaimsPrincipal user, CancellationToken cancellationToken = default)
    {
        var response = new CreateSubscriptionResponse(request.CorrelationId());

        if (string.IsNullOrWhiteSpace(request.PlanHandle))
        {
            return Results.BadRequest(new
            {
                errors = new[] { "PlanHandle is required." },
                correlationId = request.CorrelationId()
            });
        }

        try
        {
            response.Subscription = await _subscriptionService.SubscribeAsync(user, request.PlanHandle, cancellationToken);
            return Results.Ok(response);
        }
        catch (Exception exception)
        {
            return SubscriptionEndpointErrors.FromException(exception, _logger, request.CorrelationId());
        }
    }
}
