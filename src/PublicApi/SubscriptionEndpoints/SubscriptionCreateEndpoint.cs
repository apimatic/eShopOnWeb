using System;
using System.Threading.Tasks;
using Microsoft.AspNetCore.Authentication.JwtBearer;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Identity;
using Microsoft.AspNetCore.Routing;
using Microsoft.eShopWeb.ApplicationCore.Interfaces;
using Microsoft.eShopWeb.Infrastructure.Identity;
using MinimalApi.Endpoint;

namespace Microsoft.eShopWeb.PublicApi.SubscriptionEndpoints;

/// <summary>
/// Subscribes the authenticated user to a plan. Ensures a Maxio customer exists for the
/// user (idempotent) and enrolls them; returns the resulting subscription including
/// plan, price, state and next billing date. Repeated calls return the existing live
/// subscription instead of creating duplicates.
/// </summary>
public class SubscriptionCreateEndpoint : IEndpoint<IResult, CreateSubscriptionRequest, IMaxioBillingService>
{
    public void AddRoute(IEndpointRouteBuilder app)
    {
        app.MapPost("api/subscriptions",
            [Authorize(AuthenticationSchemes = JwtBearerDefaults.AuthenticationScheme)]
            async (CreateSubscriptionRequest request, HttpContext httpContext,
                   UserManager<ApplicationUser> userManager, IMaxioBillingService maxioBillingService) =>
            {
                var subscriber = await SubscriptionUserResolver.ResolveAsync(httpContext.User, userManager);
                if (subscriber is null)
                {
                    return Results.Unauthorized();
                }

                if (string.IsNullOrWhiteSpace(request.ProductHandle))
                {
                    return Results.BadRequest(new { errors = new[] { "productHandle is required." } });
                }

                // Server-set only ([JsonIgnore] on the property) — body cannot spoof it.
                request.Subscriber = subscriber;

                return await HandleAsync(request, maxioBillingService);
            })
            .Produces<CreateSubscriptionResponse>()
            .WithTags("SubscriptionEndpoints");
    }

    public async Task<IResult> HandleAsync(CreateSubscriptionRequest request, IMaxioBillingService maxioBillingService)
    {
        var response = new CreateSubscriptionResponse(request.CorrelationId());

        var subscription = await maxioBillingService.SubscribeAsync(
            request.Subscriber!, request.ProductHandle.Trim());

        response.Subscription = new SubscriptionDto
        {
            Id = subscription.Id,
            State = subscription.State,
            IsLive = subscription.IsLive,
            Reference = subscription.Reference,
            PlanHandle = subscription.PlanHandle,
            PlanName = subscription.PlanName,
            PriceInCents = subscription.PriceInCents,
            Interval = subscription.Interval,
            IntervalUnit = subscription.IntervalUnit,
            NextBillingAt = subscription.NextBillingAt,
            CurrentPeriodStartedAt = subscription.CurrentPeriodStartedAt,
            ActivatedAt = subscription.ActivatedAt,
            CreatedAt = subscription.CreatedAt,
            BalanceInCents = subscription.BalanceInCents
        };

        return Results.Ok(response);
    }
}