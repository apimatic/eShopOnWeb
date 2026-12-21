using System;
using System.Threading.Tasks;
using Microsoft.AspNetCore.Authentication.JwtBearer;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Routing;
using Microsoft.eShopWeb.ApplicationCore.Interfaces;
using Microsoft.eShopWeb.PublicApi.SubscriptionEndpoints;
using MinimalApi.Endpoint;

namespace Microsoft.eShopWeb.PublicApi.SubscriptionEndpoints;

/// <summary>
/// Subscribes the authenticated user to a subscription plan.
///
/// Idempotent: if the user already has a live subscription to the requested
/// plan, the existing subscription is returned (200 OK) instead of creating a
/// duplicate (201 Created).
/// </summary>
public class CreateSubscriptionEndpoint : IEndpoint<IResult, CreateSubscriptionRequest, ISubscriptionBillingService>
{
    private readonly IHttpContextAccessor _httpContextAccessor;

    public CreateSubscriptionEndpoint(IHttpContextAccessor httpContextAccessor)
    {
        _httpContextAccessor = httpContextAccessor;
    }

    public void AddRoute(IEndpointRouteBuilder app)
    {
        // The request body is optional: an empty body (or {} ) subscribes to
        // the default plan, so a bare double-click POST can never fail on
        // body binding.
        app.MapPost("api/subscriptions",
            [Authorize(AuthenticationSchemes = JwtBearerDefaults.AuthenticationScheme)] async
            (CreateSubscriptionRequest? request, ISubscriptionBillingService subscriptionBillingService) =>
            {
                return await HandleAsync(request!, subscriptionBillingService);
            })
            .Produces<CreateSubscriptionResponse>()
            .WithTags("SubscriptionEndpoints");
    }

    public async Task<IResult> HandleAsync(CreateSubscriptionRequest request, ISubscriptionBillingService subscriptionBillingService)
    {
        var username = BillingUser.GetUsername(_httpContextAccessor.HttpContext?.User);
        if (username == null)
        {
            return Results.Unauthorized();
        }

        var result = await subscriptionBillingService.SubscribeAsync(username, request?.ProductHandle);

        var response = new CreateSubscriptionResponse(request?.CorrelationId() ?? Guid.NewGuid())
        {
            Subscription = SubscriptionDto.From(result.Subscription)
        };

        return result.WasCreated
            ? Results.Created($"api/subscriptions/{result.Subscription.Id}", response)
            : Results.Ok(response);
    }
}