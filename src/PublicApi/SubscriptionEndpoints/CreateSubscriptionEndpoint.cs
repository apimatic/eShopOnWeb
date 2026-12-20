using System;
using System.Collections.Generic;
using System.Security.Claims;
using System.Threading.Tasks;
using Microsoft.AspNetCore.Authentication.JwtBearer;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Routing;
using Microsoft.eShopWeb.ApplicationCore.Exceptions;
using Microsoft.eShopWeb.ApplicationCore.Interfaces;
using MinimalApi.Endpoint;

namespace Microsoft.eShopWeb.PublicApi.SubscriptionEndpoints;

/// <summary>
/// Subscribes the authenticated shopper to a plan. Repeated calls for the same shopper
/// and plan return the existing subscription rather than creating another.
/// </summary>
public class CreateSubscriptionEndpoint : IEndpoint<IResult, CreateSubscriptionEndpoint.SubscribeRequest, ISubscriptionService>
{
    public void AddRoute(IEndpointRouteBuilder app)
    {
        app.MapPost("api/subscriptions",
            [Authorize(AuthenticationSchemes = JwtBearerDefaults.AuthenticationScheme)] async
            (SubscribeRequest request, ClaimsPrincipal user, ISubscriptionService subscriptionService) =>
            {
                var userEmail = user.FindFirstValue(ClaimTypes.Name) ?? user.Identity?.Name;
                if (string.IsNullOrWhiteSpace(userEmail))
                {
                    return Results.Unauthorized();
                }

                return await HandleAsync(new SubscribeRequest(userEmail, request.PlanHandle, request.CorrelationId()), subscriptionService);
            })
            .Produces<SubscribeResponse>(StatusCodes.Status200OK)
            .Produces<SubscribeResponse>(StatusCodes.Status201Created)
            .ProducesValidationProblem()
            .ProducesProblem(StatusCodes.Status404NotFound)
            .ProducesProblem(StatusCodes.Status502BadGateway)
            .WithTags("SubscriptionEndpoints")
            .WithName("CreateSubscription");
    }

    public async Task<IResult> HandleAsync(SubscribeRequest request, ISubscriptionService subscriptionService)
    {
        if (string.IsNullOrWhiteSpace(request.PlanHandle))
        {
            return Results.ValidationProblem(new Dictionary<string, string[]>
            {
                [nameof(request.PlanHandle)] = new[] { "A plan handle is required." }
            });
        }

        try
        {
            var result = await subscriptionService.SubscribeAsync(request.UserEmail, request.PlanHandle.Trim());
            var response = new SubscribeResponse(request.CorrelationId())
            {
                Created = result.Created,
                Subscription = ToDto(result.Subscription)
            };
            return result.Created
                ? Results.Created("/api/my-subscriptions", response)
                : Results.Ok(response);
        }
        catch (SubscriptionPlanNotFoundException ex)
        {
            return Results.Problem(title: "Plan not found", detail: ex.Message, statusCode: StatusCodes.Status404NotFound);
        }
        catch (MaxioApiException ex)
        {
            return Results.Problem(title: "Billing provider error", detail: ex.Message, statusCode: StatusCodes.Status502BadGateway);
        }
    }

    internal static SubscriptionDto ToDto(SubscriptionDetails subscription) => new()
    {
        Id = subscription.Id,
        State = subscription.State,
        PlanHandle = subscription.PlanHandle,
        PlanName = subscription.PlanName,
        PricePointHandle = subscription.PricePointHandle,
        Price = subscription.Price,
        Currency = subscription.Currency,
        Interval = subscription.Interval,
        IntervalUnit = subscription.IntervalUnit,
        NextBillingDate = subscription.NextBillingDate,
        CreatedAt = subscription.CreatedAt
    };

    public class SubscribeRequest : BaseRequest
    {
        public string PlanHandle { get; set; } = string.Empty;

        // Populated from the JWT's Name claim in the route delegate; never from the body.
        [System.Text.Json.Serialization.JsonIgnore]
        public string UserEmail { get; set; } = string.Empty;

        public SubscribeRequest()
        {
        }

        public SubscribeRequest(string userEmail, string? planHandle, Guid correlationId)
            : this()
        {
            _correlationId = correlationId;
            UserEmail = userEmail;
            PlanHandle = planHandle ?? string.Empty;
        }
    }
}
