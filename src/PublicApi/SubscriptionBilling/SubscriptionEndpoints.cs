using System;
using System.Collections.Generic;
using System.Security.Claims;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.AspNetCore.Authentication.JwtBearer;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Routing;
using MinimalApi.Endpoint;
using Swashbuckle.AspNetCore.Annotations;

namespace Microsoft.eShopWeb.PublicApi.SubscriptionBilling;

/// <summary>Lists the plans in the configured Maxio product family.</summary>
public class SubscriptionPlansEndpoint : IEndpoint<IResult, ISubscriptionService>
{
    public void AddRoute(IEndpointRouteBuilder app)
    {
        app.MapGet("api/subscription-plans",
            [Authorize(AuthenticationSchemes = JwtBearerDefaults.AuthenticationScheme)] async
            (ISubscriptionService subscriptionService) =>
            {
                return await HandleAsync(subscriptionService);
            })
            .Produces<SubscriptionPlansResponse>()
            .WithTags("SubscriptionBilling")
            .WithMetadata(new SwaggerOperationAttribute(
                "List subscription plans",
                "Retrieves the subscribe plans from the configured Maxio product family."));
    }

    public async Task<IResult> HandleAsync(ISubscriptionService subscriptionService)
    {
        var plans = await subscriptionService.GetPlansAsync(CancellationToken.None);
        var response = new SubscriptionPlansResponse { Plans = plans };
        return Results.Ok(response);
    }
}

/// <summary>Subscribes the authenticated shopper to a plan, idempotently.</summary>
public class SubscribeEndpoint : IEndpoint<IResult, SubscribeRequest, ISubscriptionService, ClaimsPrincipal>
{
    public void AddRoute(IEndpointRouteBuilder app)
    {
        app.MapPost("api/subscriptions",
            [Authorize(AuthenticationSchemes = JwtBearerDefaults.AuthenticationScheme)] async
            (SubscribeRequest request, ISubscriptionService subscriptionService, ClaimsPrincipal user) =>
            {
                return await HandleAsync(request, subscriptionService, user);
            })
            .Produces<SubscribeResponse>()
            .WithTags("SubscriptionBilling")
            .WithMetadata(new SwaggerOperationAttribute(
                "Subscribe to a plan",
                "Ensures a Maxio customer exists for the caller and enrolls them in the requested plan."));
    }

    public async Task<IResult> HandleAsync(
        SubscribeRequest request,
        ISubscriptionService subscriptionService,
        ClaimsPrincipal user)
    {
        if (string.IsNullOrWhiteSpace(request?.PlanHandle))
        {
            return Results.BadRequest(new { error = "planHandle is required." });
        }

        ShopperIdentity shopper;
        try
        {
            shopper = ShopperIdentity.FromPrincipal(user);
        }
        catch (InvalidOperationException)
        {
            return Results.Unauthorized();
        }

        var result = await subscriptionService.SubscribeAsync(shopper, request.PlanHandle.Trim(), CancellationToken.None);

        var response = new SubscribeResponse(request.CorrelationId())
        {
            Created = result.Created,
            Subscription = result.Subscription
        };

        return result.Outcome switch
        {
            SubscribeOutcome.PlanNotFound => Results.NotFound(new { error = "Subscription plan not found." }),
            SubscribeOutcome.RequiresPaymentMethod => Results.BadRequest(new { error = "This plan requires a payment method; this flow does not collect one." }),
            _ => result.Created
                ? Results.Created("api/my-subscriptions", response)
                : Results.Ok(response)
        };
    }
}

/// <summary>Lists the authenticated shopper's Maxio subscriptions.</summary>
public class MySubscriptionsEndpoint : IEndpoint<IResult, ISubscriptionService, ClaimsPrincipal>
{
    public void AddRoute(IEndpointRouteBuilder app)
    {
        app.MapGet("api/my-subscriptions",
            [Authorize(AuthenticationSchemes = JwtBearerDefaults.AuthenticationScheme)] async
            (ISubscriptionService subscriptionService, ClaimsPrincipal user) =>
            {
                return await HandleAsync(subscriptionService, user);
            })
            .Produces<MySubscriptionsResponse>()
            .WithTags("SubscriptionBilling")
            .WithMetadata(new SwaggerOperationAttribute(
                "List my subscriptions",
                "Retrieves the subscriptions attached to the caller's Maxio customer record."));
    }

    public async Task<IResult> HandleAsync(
        ISubscriptionService subscriptionService,
        ClaimsPrincipal user)
    {
        ShopperIdentity shopper;
        try
        {
            shopper = ShopperIdentity.FromPrincipal(user);
        }
        catch (InvalidOperationException)
        {
            return Results.Unauthorized();
        }

        var subscriptions = await subscriptionService.GetMySubscriptionsAsync(shopper, CancellationToken.None);
        return Results.Ok(new MySubscriptionsResponse { Subscriptions = subscriptions });
    }
}
