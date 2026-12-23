using System.Security.Claims;
using System.Threading;
using System.Threading.Tasks;
using BlazorShared.Models;
using Microsoft.AspNetCore.Authentication.JwtBearer;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Identity;
using Microsoft.AspNetCore.Routing;
using Microsoft.eShopWeb.ApplicationCore.Interfaces;
using Microsoft.eShopWeb.ApplicationCore.Subscriptions;
using Microsoft.eShopWeb.Infrastructure.Identity;
using MinimalApi.Endpoint;

namespace Microsoft.eShopWeb.PublicApi.SubscriptionEndpoints;

/// <summary>
/// Subscribes the authenticated shopper to a plan
/// </summary>
/// <remarks>
/// Idempotent per shopper and plan: repeating the request returns the existing subscription with
/// 200 instead of creating a second one, so clients may retry (and users may double-click) safely.
/// </remarks>
public class CreateSubscriptionEndpoint : IEndpoint<IResult, CreateSubscriptionRequest, SubscriptionBuyer, ISubscriptionService>
{
    private const int MaxPlanHandleLength = 255;
    private const int MaxNameLength = 100;

    public void AddRoute(IEndpointRouteBuilder app)
    {
        app.MapPost("api/subscriptions",
            [Authorize(AuthenticationSchemes = JwtBearerDefaults.AuthenticationScheme)] async
            (CreateSubscriptionRequest request, ClaimsPrincipal user, UserManager<ApplicationUser> userManager, ISubscriptionService subscriptionService) =>
            {
                var buyer = await SubscriptionBuyerResolver.ResolveAsync(user, userManager, request.FirstName, request.LastName);
                if (buyer is null)
                {
                    return Results.Unauthorized();
                }

                return await HandleAsync(request, buyer, subscriptionService);
            })
            .Produces<CreateSubscriptionResponse>(StatusCodes.Status201Created)
            .Produces<CreateSubscriptionResponse>(StatusCodes.Status200OK)
            .Produces<ErrorDetails>(StatusCodes.Status400BadRequest)
            .Produces(StatusCodes.Status401Unauthorized)
            .Produces<ErrorDetails>(StatusCodes.Status404NotFound)
            .Produces<ErrorDetails>(StatusCodes.Status422UnprocessableEntity)
            .Produces<ErrorDetails>(StatusCodes.Status503ServiceUnavailable)
            .WithTags("SubscriptionEndpoints");
    }

    public async Task<IResult> HandleAsync(CreateSubscriptionRequest request, SubscriptionBuyer buyer, ISubscriptionService subscriptionService)
    {
        var validationError = Validate(request);
        if (validationError is not null)
        {
            // Same body shape as the errors written by ExceptionMiddleware.
            return Results.Text(new ErrorDetails { StatusCode = StatusCodes.Status400BadRequest, Message = validationError }.ToString(),
                "application/json", statusCode: StatusCodes.Status400BadRequest);
        }

        var response = new CreateSubscriptionResponse(request.CorrelationId());

        // Deliberately not tied to the request's cancellation token: once enrolment has started it
        // runs to completion even if the caller disconnects, rather than being abandoned half-way.
        var result = await subscriptionService.SubscribeAsync(buyer, request.PlanHandle, CancellationToken.None);

        response.Subscription = SubscriptionDto.From(result.Subscription);
        response.Created = result.Created;

        return result.Created
            ? Results.Created("api/my-subscriptions", response)
            : Results.Ok(response);
    }

    private static string? Validate(CreateSubscriptionRequest request)
    {
        if (string.IsNullOrWhiteSpace(request.PlanHandle))
        {
            return "planHandle is required.";
        }

        if (request.PlanHandle.Length > MaxPlanHandleLength)
        {
            return $"planHandle must be at most {MaxPlanHandleLength} characters.";
        }

        if (request.FirstName?.Length > MaxNameLength || request.LastName?.Length > MaxNameLength)
        {
            return $"firstName and lastName must be at most {MaxNameLength} characters.";
        }

        return null;
    }
}
