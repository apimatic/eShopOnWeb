using System;
using System.Security.Claims;
using System.Threading.Tasks;
using Microsoft.AspNetCore.Authentication.JwtBearer;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Routing;
using Microsoft.eShopWeb.ApplicationCore.Billing;
using Microsoft.eShopWeb.ApplicationCore.Interfaces;
using MinimalApi.Endpoint;

namespace Microsoft.eShopWeb.PublicApi.SubscriptionEndpoints;

/// <summary>
/// Subscribes the authenticated user to a plan. Idempotent: repeated calls for the same user
/// and product return the existing subscription instead of creating another one.
/// </summary>
public class CreateSubscriptionEndpoint : IEndpoint<IResult, CreateSubscriptionRequest, ISubscriptionSignupService>
{
    public void AddRoute(IEndpointRouteBuilder app)
    {
        app.MapPost("api/subscriptions",
            [Authorize(AuthenticationSchemes = JwtBearerDefaults.AuthenticationScheme)]
            async (ClaimsPrincipal user, CreateSubscriptionRequest request, ISubscriptionSignupService subscriptionSignupService) =>
            {
                return await HandleAsync(user, request, subscriptionSignupService);
            })
           .Produces<CreateSubscriptionResponse>()
           .WithTags("SubscriptionEndpoints");
    }

    /// <summary>
    /// Interface contract member. The identity-aware overload below is what the routed handler
    /// invokes; without an authenticated principal the request cannot be attributed to a user.
    /// </summary>
    public Task<IResult> HandleAsync(CreateSubscriptionRequest request, ISubscriptionSignupService subscriptionSignupService) =>
        Task.FromResult(Results.Unauthorized());

    public async Task<IResult> HandleAsync(ClaimsPrincipal user, CreateSubscriptionRequest request, ISubscriptionSignupService subscriptionSignupService)
    {
        if (!SubscriptionUserContext.TryResolve(user, out var caller, out var error))
        {
            return Results.Problem(
                statusCode: StatusCodes.Status400BadRequest,
                title: "Invalid subscription request",
                detail: error ?? "The request could not be associated with a user identity.");
        }

        MaxioSubscription subscription;
        try
        {
            subscription = await subscriptionSignupService.SubscribeAsync(
                caller.UserId,
                caller.Email ?? string.Empty,
                caller.UserName,
                request.ProductHandle);
        }
        catch (ArgumentException argumentException)
        {
            // Bad request payload (e.g. a malformed product handle), not a server fault.
            return Results.Problem(
                statusCode: StatusCodes.Status400BadRequest,
                title: "Invalid subscription request",
                detail: argumentException.Message);
        }

        var response = new CreateSubscriptionResponse(request.CorrelationId())
        {
            Subscription = SubscriptionDto.FromModel(subscription)
        };

        return Results.Created($"/api/my-subscriptions/{subscription.Id}", response);
    }
}