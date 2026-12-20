using System.Threading.Tasks;
using Microsoft.AspNetCore.Authentication.JwtBearer;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Routing;
using Microsoft.eShopWeb.ApplicationCore.Interfaces;
using Microsoft.eShopWeb.ApplicationCore.Models;
using MinimalApi.Endpoint;
using Swashbuckle.AspNetCore.Annotations;

namespace Microsoft.eShopWeb.PublicApi.SubscriptionEndpoints;

/// <summary>
/// Subscribes the authenticated shopper to a plan. Repeated submissions for the same
/// shopper and plan return the existing subscription rather than enrolling twice.
/// </summary>
public class SubscriptionCreateEndpoint : IEndpoint<IResult, SubscriptionCreateRequest>
{
    private readonly ISubscriptionBillingService _billingService;
    private readonly CurrentSubscriberResolver _subscriberResolver;

    public SubscriptionCreateEndpoint(
        ISubscriptionBillingService billingService,
        CurrentSubscriberResolver subscriberResolver)
    {
        _billingService = billingService;
        _subscriberResolver = subscriberResolver;
    }

    public void AddRoute(IEndpointRouteBuilder app)
    {
        app.MapPost("api/subscriptions",
            [Authorize(AuthenticationSchemes = JwtBearerDefaults.AuthenticationScheme)] async
            (SubscriptionCreateRequest request) => await HandleAsync(request))
            .Produces<SubscriptionCreateResponse>()
            .Produces(StatusCodes.Status400BadRequest)
            .Produces(StatusCodes.Status401Unauthorized)
            .WithTags("SubscriptionEndpoints");
    }

    [SwaggerOperation(
        Summary = "Subscribes the current user to a plan",
        Description = "Creates or returns the current user's subscription for the requested plan.",
        OperationId = "subscriptions.create",
        Tags = new[] { "SubscriptionEndpoints" })]
    public async Task<IResult> HandleAsync(SubscriptionCreateRequest request)
    {
        var response = new SubscriptionCreateResponse(request.CorrelationId());

        if (string.IsNullOrWhiteSpace(request.PlanHandle))
        {
            return Results.BadRequest(new { error = "PlanHandle is required." });
        }

        var subscriber = await _subscriberResolver.ResolveAsync();
        if (subscriber is null)
        {
            return Results.Unauthorized();
        }

        var subscription = await _billingService.SubscribeAsync(subscriber, request.PlanHandle);
        response.Subscription = ToDto(subscription);
        return Results.Ok(response);
    }

    internal static SubscriptionDto ToDto(SubscriptionDetails source) => new()
    {
        Id = source.Id,
        State = source.State,
        Reference = source.Reference,
        PlanHandle = source.PlanHandle,
        PlanName = source.PlanName,
        PriceInCents = source.PriceInCents,
        Interval = source.Interval,
        IntervalUnit = source.IntervalUnit,
        NextBillingDate = source.NextBillingDate,
        CurrentPeriodEndsAt = source.CurrentPeriodEndsAt,
        CustomerId = source.CustomerId,
        CustomerReference = source.CustomerReference,
        ActivatedAt = source.ActivatedAt
    };
}
