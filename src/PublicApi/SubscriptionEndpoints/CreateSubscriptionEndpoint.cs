using System;
using System.Text.Json;
using System.Threading.Tasks;
using Microsoft.AspNetCore.Authentication.JwtBearer;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Identity;
using Microsoft.AspNetCore.Routing;
using Microsoft.eShopWeb.Infrastructure.Identity;
using Microsoft.eShopWeb.PublicApi.Subscriptions;
using Microsoft.Extensions.Logging;
using MinimalApi.Endpoint;

namespace Microsoft.eShopWeb.PublicApi.SubscriptionEndpoints;

/// <summary>
/// Ensures a Maxio customer exists for the JWT caller and enrols them in a plan.
/// </summary>
public class CreateSubscriptionEndpoint : IEndpoint<IResult, CreateSubscriptionRequest, ISubscriptionBillingService>
{
    private readonly ILogger<CreateSubscriptionEndpoint> _logger;

    public CreateSubscriptionEndpoint(ILogger<CreateSubscriptionEndpoint> logger) => _logger = logger;

    public void AddRoute(IEndpointRouteBuilder app)
    {
        app.MapPost("api/subscriptions",
            [Authorize(AuthenticationSchemes = JwtBearerDefaults.AuthenticationScheme)] async
            (HttpContext context,
             ISubscriptionBillingService billing,
             UserManager<ApplicationUser> userManager) =>
            {
                // The body is optional: an empty request selects the catalog-driven
                // default plan. Minimal-API binding cannot express that on its own.
                CreateSubscriptionRequest request;
                if (context.Request.ContentLength is null or 0)
                {
                    request = new CreateSubscriptionRequest();
                }
                else
                {
                    try
                    {
                        request = await context.Request.ReadFromJsonAsync<CreateSubscriptionRequest>(
                            cancellationToken: context.RequestAborted) ?? new CreateSubscriptionRequest();
                    }
                    catch (JsonException)
                    {
                        return Results.BadRequest("Invalid JSON request body.");
                    }
                }

                // Identity comes only from the validated JWT, never from the body.
                var userName = context.User.Identity?.Name;
                if (string.IsNullOrWhiteSpace(userName))
                {
                    return Results.Unauthorized();
                }

                var user = await userManager.FindByNameAsync(userName);
                if (user is null)
                {
                    return Results.Unauthorized();
                }

                request.UserId = user.Id;
                request.UserEmail = user.Email ?? userName;
                request.Cancellation = context.RequestAborted;
                return await HandleAsync(request, billing);
            })
            .Produces<CreateSubscriptionResponse>(StatusCodes.Status201Created)
            .WithTags("SubscriptionEndpoints");
    }

    public async Task<IResult> HandleAsync(
        CreateSubscriptionRequest request,
        ISubscriptionBillingService billing)
    {
        using (_logger.BeginScope("CorrelationId={CorrelationId}", request.CorrelationId()))
        {
            var subscription = await billing.SubscribeAsync(
                request.UserId, request.UserEmail, request.PlanHandle, request.Cancellation);

            var response = new CreateSubscriptionResponse(request.CorrelationId())
            {
                Subscription = subscription
            };
            return Results.Created("/api/my-subscriptions", response);
        }
    }
}
