using System;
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
/// Subscribes the authenticated shopper to a Maxio plan. Repeating the request returns the
/// existing subscription instead of creating a duplicate.
/// </summary>
public sealed class CreateSubscriptionEndpoint : IEndpoint<IResult, CreateSubscriptionRequest, ISubscriptionService>
{
    private readonly ILogger<CreateSubscriptionEndpoint> _logger;
    private readonly IHttpContextAccessor _httpContextAccessor;

    public CreateSubscriptionEndpoint(ILogger<CreateSubscriptionEndpoint> logger, IHttpContextAccessor httpContextAccessor)
    {
        _logger = logger;
        _httpContextAccessor = httpContextAccessor;
    }

    public void AddRoute(IEndpointRouteBuilder app)
    {
        app.MapPost("api/subscriptions",
            [Authorize(AuthenticationSchemes = JwtBearerDefaults.AuthenticationScheme)] async
            (CreateSubscriptionRequest request, ISubscriptionService service, CancellationToken cancellationToken) =>
            {
                return await HandleAsync(request, service, cancellationToken);
            })
            .Produces<CreateSubscriptionResponse>(StatusCodes.Status201Created)
            .Produces<CreateSubscriptionResponse>()
            .WithTags("SubscriptionEndpoints");
    }

    public Task<IResult> HandleAsync(CreateSubscriptionRequest request, ISubscriptionService service) =>
        HandleAsync(request, service, CancellationToken.None);

    public async Task<IResult> HandleAsync(
        CreateSubscriptionRequest request,
        ISubscriptionService service,
        CancellationToken cancellationToken)
    {
        var correlationId = request.CorrelationId();
        var context = _httpContextAccessor.HttpContext;
        if (context is null || !SubscriptionEndpointHelpers.TryGetIdentity(context, out var identity))
        {
            return Results.Problem(title: "Unable to determine the authenticated user", statusCode: StatusCodes.Status401Unauthorized);
        }

        try
        {
            var result = await service.SubscribeAsync(identity, request.PlanHandle ?? string.Empty, cancellationToken);
            var response = new CreateSubscriptionResponse(correlationId)
            {
                Subscription = result.Subscription,
                AlreadySubscribed = result.AlreadySubscribed
            };

            return result.AlreadySubscribed
                ? Results.Ok(response)
                : Results.Created("/api/my-subscriptions", response);
        }
        catch (Exception exception)
        {
            return SubscriptionEndpointHelpers.MapException(exception, _logger, correlationId);
        }
    }
}
