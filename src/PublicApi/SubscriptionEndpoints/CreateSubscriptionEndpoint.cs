using System;
using System.Security.Claims;
using System.Threading.Tasks;
using Microsoft.AspNetCore.Authentication.JwtBearer;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Mvc;
using Microsoft.AspNetCore.Routing;
using Microsoft.Extensions.Logging;
using MinimalApi.Endpoint;

namespace Microsoft.eShopWeb.PublicApi.SubscriptionEndpoints;

/// <summary>
/// Subscribe the authenticated caller to a plan. The billing customer for the caller is
/// created on demand (idempotently), and repeated subscriptions to the same plan return
/// the existing live subscription instead of creating a duplicate.
/// </summary>
public class CreateSubscriptionEndpoint : IEndpoint
{
    private readonly ILogger<CreateSubscriptionEndpoint> _logger;

    public CreateSubscriptionEndpoint(ILogger<CreateSubscriptionEndpoint> logger)
    {
        _logger = logger;
    }

    public void AddRoute(IEndpointRouteBuilder app)
    {
        app.MapPost("api/subscriptions",
            [Authorize(AuthenticationSchemes = JwtBearerDefaults.AuthenticationScheme)] async
            (CreateSubscriptionRequest? request, ClaimsPrincipal user, SubscriptionService subscriptionService) =>
            {
                try
                {
                    return await HandleAsync(request, user, subscriptionService);
                }
                catch (Exception ex)
                {
                    var errorResult = SubscriptionErrorMapper.Map(ex, _logger);
                    if (errorResult is not null)
                    {
                        return errorResult;
                    }

                    throw;
                }
            })
           .Produces<CreateSubscriptionResponse>(StatusCodes.Status201Created)
           .Produces<CreateSubscriptionResponse>(StatusCodes.Status200OK)
           .Produces<ProblemDetails>(StatusCodes.Status400BadRequest)
           .Produces<ProblemDetails>(StatusCodes.Status401Unauthorized)
           .Produces<ProblemDetails>(StatusCodes.Status502BadGateway)
           .WithTags("SubscriptionEndpoints");
    }

    public async Task<IResult> HandleAsync(CreateSubscriptionRequest? request, ClaimsPrincipal user, SubscriptionService subscriptionService)
    {
        var response = new CreateSubscriptionResponse(request?.CorrelationId() ?? Guid.NewGuid());

        var result = await subscriptionService.SubscribeAsync(user, request?.ProductHandle);

        response.Subscription = result.Subscription.ToDto();

        return result.Created
            ? Results.Created($"api/subscriptions/{result.Subscription.Id}", response)
            : Results.Ok(response);
    }
}