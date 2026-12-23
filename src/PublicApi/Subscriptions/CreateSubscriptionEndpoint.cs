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

namespace Microsoft.eShopWeb.PublicApi.Subscriptions;

/// <summary>
/// Enrolls the authenticated eShop user in a Maxio plan.
/// </summary>
public sealed class CreateSubscriptionEndpoint : IEndpoint<IResult, CreateSubscriptionRequest, ClaimsPrincipal, SubscriptionService>
{
    private static readonly AuthorizeAttribute JwtBearerAuthorization = new()
    {
        AuthenticationSchemes = JwtBearerDefaults.AuthenticationScheme
    };

    private readonly ILogger<CreateSubscriptionEndpoint> _logger;

    public CreateSubscriptionEndpoint(ILogger<CreateSubscriptionEndpoint> logger)
    {
        _logger = logger;
    }

    public void AddRoute(IEndpointRouteBuilder app)
    {
        app.MapPost("api/subscriptions", async (
                CreateSubscriptionRequest request,
                ClaimsPrincipal principal,
                SubscriptionService service,
                CancellationToken cancellationToken) => await HandleAsync(request, principal, service, cancellationToken))
            .RequireAuthorization(JwtBearerAuthorization)
            .Produces<MySubscriptionDto>()
            .ProducesValidationProblem()
            .WithTags("SubscriptionEndpoints");
    }

    public Task<IResult> HandleAsync(
        CreateSubscriptionRequest request,
        ClaimsPrincipal principal,
        SubscriptionService service) => HandleAsync(request, principal, service, CancellationToken.None);

    private async Task<IResult> HandleAsync(
        CreateSubscriptionRequest request,
        ClaimsPrincipal principal,
        SubscriptionService service,
        CancellationToken cancellationToken)
    {
        if (string.IsNullOrWhiteSpace(request?.ProductHandle))
        {
            return Results.ValidationProblem(new System.Collections.Generic.Dictionary<string, string[]>
            {
                ["productHandle"] = new[] { "A product handle from /api/subscription-plans is required." }
            });
        }

        try
        {
            var subscription = await service.SubscribeAsync(principal, request.ProductHandle, cancellationToken);
            return Results.Ok(subscription);
        }
        catch (Exception exception) when (SubscriptionEndpointErrors.IsExpected(exception))
        {
            return SubscriptionEndpointErrors.ToProblem(exception, _logger);
        }
    }
}
