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
using Microsoft.eShopWeb.ApplicationCore.Entities.SubscriptionAggregate;
using Microsoft.eShopWeb.ApplicationCore.Exceptions;
using Microsoft.eShopWeb.ApplicationCore.Interfaces;
using Microsoft.eShopWeb.Infrastructure.Billing.Maxio;
using Microsoft.eShopWeb.Infrastructure.Identity;
using Microsoft.Extensions.Options;
using MinimalApi.Endpoint;

namespace Microsoft.eShopWeb.PublicApi.SubscriptionEndpoints;

/// <summary>
/// Subscribe the authenticated shopper to a plan
/// </summary>
public class SubscribeEndpoint : IEndpoint<IResult, SubscribeRequest, Subscriber, ISubscriptionService>
{
    private readonly IOptionsMonitor<MaxioOptions> _options;

    public SubscribeEndpoint(IOptionsMonitor<MaxioOptions> options)
    {
        _options = options;
    }

    public void AddRoute(IEndpointRouteBuilder app)
    {
        app.MapPost("api/subscriptions",
            [Authorize(AuthenticationSchemes = JwtBearerDefaults.AuthenticationScheme)] async
            (SubscribeRequest? request, ClaimsPrincipal user, UserManager<ApplicationUser> userManager, ISubscriptionService subscriptionService) =>
            {
                request ??= new SubscribeRequest();

                var subscriber = await SubscriberResolver.ResolveAsync(user, userManager, request.FirstName, request.LastName);
                if (subscriber is null)
                {
                    return Results.Unauthorized();
                }

                return await HandleAsync(request, subscriber, subscriptionService);
            })
            .Accepts<SubscribeRequest>("application/json")
            .Produces<SubscribeResponse>(StatusCodes.Status201Created)
            .Produces<SubscribeResponse>(StatusCodes.Status200OK)
            .Produces<ErrorDetails>(StatusCodes.Status400BadRequest)
            .Produces(StatusCodes.Status401Unauthorized)
            .Produces<ErrorDetails>(StatusCodes.Status404NotFound)
            .Produces<ErrorDetails>(StatusCodes.Status409Conflict)
            .Produces<ErrorDetails>(StatusCodes.Status422UnprocessableEntity)
            .Produces<ErrorDetails>(StatusCodes.Status503ServiceUnavailable)
            .WithTags("SubscriptionEndpoints");
    }

    public async Task<IResult> HandleAsync(SubscribeRequest request, Subscriber subscriber, ISubscriptionService subscriptionService)
    {
        var response = new SubscribeResponse(request.CorrelationId());

        var planHandle = FirstNonBlank(request.PlanHandle, request.ProductHandle, _options.CurrentValue.DefaultPlanHandle)
            ?? throw new BillingException(BillingErrorKind.InvalidRequest,
                "planHandle is required. Choose a plan handle from GET /api/subscription-plans.");

        // Deliberately not tied to the request's cancellation: once a signup has been handed to the billing
        // system it is seen through, so a client that disconnects (or double-clicks) still gets a consistent result.
        var result = await subscriptionService.SubscribeAsync(subscriber, planHandle, CancellationToken.None);

        response.Subscription = SubscriptionDto.From(result.Subscription);
        response.Created = result.Created;

        return result.Created
            ? Results.Created("api/my-subscriptions", response)
            : Results.Ok(response);
    }

    private static string? FirstNonBlank(params string?[] values)
    {
        foreach (var value in values)
        {
            if (!string.IsNullOrWhiteSpace(value))
            {
                return value.Trim();
            }
        }

        return null;
    }
}
