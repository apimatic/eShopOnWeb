using System.Threading.Tasks;
using Microsoft.AspNetCore.Authentication.JwtBearer;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Mvc;
using Microsoft.AspNetCore.Routing;
using Microsoft.eShopWeb.ApplicationCore.Interfaces;
using MinimalApi.Endpoint;

namespace Microsoft.eShopWeb.PublicApi.SubscriptionEndpoints;

/// <summary>
/// Subscribes the authenticated shopper to a plan. Safe to retry: the Maxio
/// subscription reference is derived from the user and plan handles.
/// </summary>
public class SubscriptionCreateEndpoint : IEndpoint<IResult, CreateSubscriptionRequest, IMaxioBillingService>
{
    private readonly SubscriptionOwnerResolver _ownerResolver;

    public SubscriptionCreateEndpoint(SubscriptionOwnerResolver ownerResolver)
    {
        _ownerResolver = ownerResolver;
    }

    public void AddRoute(IEndpointRouteBuilder app)
    {
        app.MapPost("api/subscriptions",
            [Authorize(AuthenticationSchemes = JwtBearerDefaults.AuthenticationScheme)] async
            ([FromBody] CreateSubscriptionRequest request, IMaxioBillingService billingService) =>
                await HandleAsync(request, billingService))
            .Produces<CreateSubscriptionResponse>()
            .WithTags("SubscriptionEndpoints");
    }

    public async Task<IResult> HandleAsync(CreateSubscriptionRequest request, IMaxioBillingService billingService)
    {
        if (string.IsNullOrWhiteSpace(request.PlanHandle))
        {
            return Results.BadRequest(new { error = "PlanHandle is required." });
        }

        var owner = await _ownerResolver.ResolveAsync();
        var subscription = await billingService.SubscribeAsync(owner, request.PlanHandle.Trim());

        return Results.Ok(new CreateSubscriptionResponse(request.CorrelationId())
        {
            Subscription = Map(subscription)
        });
    }

    private static SubscriptionDto Map(ApplicationCore.Models.Subscriptions.SubscriptionDetails subscription) => new()
    {
        Id = subscription.Id,
        Reference = subscription.Reference,
        State = subscription.State,
        PlanHandle = subscription.PlanHandle,
        PlanName = subscription.PlanName,
        Price = subscription.Price,
        Interval = subscription.Interval,
        IntervalUnit = subscription.IntervalUnit,
        PricePointName = subscription.PricePointName,
        NextBillingDate = subscription.NextBillingDate,
        CurrentPeriodEndsAt = subscription.CurrentPeriodEndsAt,
        ActivatedAt = subscription.ActivatedAt,
        CustomerId = subscription.CustomerId
    };
}
