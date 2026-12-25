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

public sealed class CreateSubscriptionEndpoint : IEndpoint<IResult, SubscribeToPlanRequest>
{
    private readonly MaxioSubscriptionService _subscriptions;
    private readonly ILogger<CreateSubscriptionEndpoint> _logger;
    private readonly IHttpContextAccessor _httpContextAccessor;

    public CreateSubscriptionEndpoint(
        MaxioSubscriptionService subscriptions,
        ILogger<CreateSubscriptionEndpoint> logger,
        IHttpContextAccessor httpContextAccessor)
    {
        _subscriptions = subscriptions;
        _logger = logger;
        _httpContextAccessor = httpContextAccessor;
    }

    public void AddRoute(IEndpointRouteBuilder app)
    {
        app.MapPost("api/subscriptions", HandleAsync)
            .RequireAuthorization(policy => policy
                .AddAuthenticationSchemes(JwtBearerDefaults.AuthenticationScheme)
                .RequireAuthenticatedUser())
            .Produces<SubscriptionConfirmationDto>()
            .WithTags("SubscriptionEndpoints");
    }

    public async Task<IResult> HandleAsync(SubscribeToPlanRequest request)
    {
        var httpContext = _httpContextAccessor.HttpContext;
        var userName = httpContext?.User.Identity?.Name;
        if (string.IsNullOrWhiteSpace(userName))
        {
            return Results.Unauthorized();
        }

        if (!Guid.TryParse(httpContext!.Request.Headers["Idempotency-Key"], out var idempotencyKey))
        {
            return Results.BadRequest(new Microsoft.AspNetCore.Mvc.ProblemDetails
            {
                Title = "Idempotency-Key required",
                Detail = "Send a UUID in the Idempotency-Key header and reuse it for retries of this subscription request.",
                Status = StatusCodes.Status400BadRequest
            });
        }

        try
        {
            var response = await _subscriptions.SubscribeAsync(userName, request.PlanHandle, idempotencyKey, httpContext.RequestAborted);
            return Results.Ok(response);
        }
        catch (Exception exception) when (MaxioEndpointResults.CanHandle(exception))
        {
            return MaxioEndpointResults.FromException(exception, _logger, "create subscription");
        }
    }
}
