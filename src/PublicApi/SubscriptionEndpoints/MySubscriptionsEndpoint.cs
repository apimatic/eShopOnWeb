using System;
using System.Linq;
using System.Security.Claims;
using System.Threading.Tasks;
using Microsoft.AspNetCore.Authentication.JwtBearer;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Routing;
using Microsoft.eShopWeb.ApplicationCore.Interfaces;
using Microsoft.eShopWeb.ApplicationCore.SubscriptionBilling;
using Microsoft.eShopWeb.Infrastructure.Maxio;
using Microsoft.Extensions.Logging;
using MinimalApi.Endpoint;

namespace Microsoft.eShopWeb.PublicApi.SubscriptionEndpoints;

/// <summary>
/// List the authenticated user's subscriptions
/// </summary>
public class MySubscriptionsEndpoint : IEndpoint<IResult, MySubscriptionsRequest>
{
    private readonly ISubscriptionBillingService _billingService;
    private readonly ILogger<MySubscriptionsEndpoint> _logger;

    public MySubscriptionsEndpoint(
        ISubscriptionBillingService billingService,
        ILogger<MySubscriptionsEndpoint> logger)
    {
        _billingService = billingService;
        _logger = logger;
    }

    public void AddRoute(IEndpointRouteBuilder app)
    {
        app.MapGet("api/my-subscriptions",
            [Authorize(AuthenticationSchemes = JwtBearerDefaults.AuthenticationScheme)] async
            (ClaimsPrincipal user, HttpContext httpContext) =>
            {
                var request = new MySubscriptionsRequest
                {
                    User = user,
                    CancellationToken = httpContext.RequestAborted
                };
                return await HandleAsync(request);
            })
            .Produces<MySubscriptionsResponse>()
            .WithTags("SubscriptionEndpoints");
    }

    public async Task<IResult> HandleAsync(MySubscriptionsRequest request)
    {
        var username = SubscriptionIdentity.GetUserName(request.User);
        if (string.IsNullOrWhiteSpace(username))
        {
            return Results.Unauthorized();
        }

        try
        {
            var reference = SubscriptionIdentity.BuildCustomerReference(username);
            var subscriptions = await _billingService.GetSubscriptionsAsync(reference, request.CancellationToken);
            var response = new MySubscriptionsResponse(request.CorrelationId());
            response.Subscriptions.AddRange(subscriptions.Select(MapSubscription));
            return Results.Ok(response);
        }
        catch (Exception ex)
        {
            if (SubscriptionEndpointResults.TryMap(ex, _logger, out var result))
            {
                return result;
            }

            throw;
        }
    }

    private static SubscriptionDto MapSubscription(SubscriptionInfo subscription)
    {
        return new SubscriptionDto
        {
            Id = subscription.Id,
            ProductId = subscription.ProductId,
            PlanHandle = subscription.PlanHandle,
            PlanName = subscription.PlanName,
            PriceInCents = subscription.PriceInCents,
            Price = subscription.Price,
            Interval = subscription.Interval,
            IntervalUnit = subscription.IntervalUnit,
            State = subscription.State,
            NextBillingDate = subscription.NextBillingDate,
            CurrentPeriodEndsAt = subscription.CurrentPeriodEndsAt,
            CurrentPeriodStartedAt = subscription.CurrentPeriodStartedAt,
            CreatedAt = subscription.CreatedAt,
            ActivatedAt = subscription.ActivatedAt,
            ExpiresAt = subscription.ExpiresAt,
            CancelAtEndOfPeriod = subscription.CancelAtEndOfPeriod,
            CustomerId = subscription.CustomerId,
            CustomerReference = subscription.CustomerReference
        };
    }
}
