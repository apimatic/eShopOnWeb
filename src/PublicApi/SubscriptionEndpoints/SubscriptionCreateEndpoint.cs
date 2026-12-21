using System;
using System.Security.Claims;
using System.Threading.Tasks;
using Microsoft.AspNetCore.Authentication.JwtBearer;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Routing;
using Microsoft.eShopWeb.PublicApi.Maxio;
using MinimalApi.Endpoint;

namespace Microsoft.eShopWeb.PublicApi.SubscriptionEndpoints;

/// <summary>
/// Subscribes the authenticated user to a plan.
/// <para>
/// Ensures a Maxio customer exists for the caller (idempotently, keyed by the user's identity from the JWT),
/// then creates the subscription — or returns the caller's existing open subscription for the plan instead of
/// creating a duplicate. Responds 201 Created when a new subscription was created, 200 OK when an existing
/// one was reused.
/// </para>
/// </summary>
public class SubscriptionCreateEndpoint : IEndpoint<IResult, CreateSubscriptionRequest, MaxioBillingService, ClaimsPrincipal>
{
    public void AddRoute(IEndpointRouteBuilder app)
    {
        app.MapPost("api/subscriptions",
            [Authorize(AuthenticationSchemes = JwtBearerDefaults.AuthenticationScheme)]
            async (CreateSubscriptionRequest? request, MaxioBillingService maxioBillingService, ClaimsPrincipal user) =>
            {
                return await HandleAsync(request, maxioBillingService, user);
            })
           .Produces<CreateSubscriptionResponse>(StatusCodes.Status201Created)
           .Produces<CreateSubscriptionResponse>(StatusCodes.Status200OK)
           .WithTags("SubscriptionEndpoints");
    }

    public async Task<IResult> HandleAsync(CreateSubscriptionRequest? request, MaxioBillingService maxioBillingService, ClaimsPrincipal user)
    {
        var userName = AuthenticatedUser.GetUserName(user);
        if (string.IsNullOrWhiteSpace(userName))
        {
            return Results.Unauthorized();
        }

        var outcome = await maxioBillingService.SubscribeAsync(userName, request?.PlanHandle, default);

        var response = new CreateSubscriptionResponse(request?.CorrelationId() ?? Guid.NewGuid())
        {
            Subscription = Map(outcome.Subscription),
            NewlyCreated = outcome.NewlyCreated,
            Message = outcome.NewlyCreated
                ? $"Subscription created. Next billing date: {outcome.Subscription.NextAssessmentAt:yyyy-MM-dd}."
                : "You are already subscribed to this plan; your existing subscription is returned."
        };

        return outcome.NewlyCreated
            ? Results.Created($"api/subscriptions/{outcome.Subscription.Id}", response)
            : Results.Ok(response);
    }

    private static SubscriptionDto Map(MaxioSubscription subscription) => new()
    {
        Id = subscription.Id,
        State = subscription.State,
        PreviousState = subscription.PreviousState,
        PlanId = subscription.Product?.Id,
        PlanHandle = subscription.Product?.Handle,
        PlanName = subscription.Product?.Name,
        PriceInCents = subscription.Product?.PriceInCents ?? subscription.ProductPriceInCents,
        IntervalUnit = subscription.Product?.IntervalUnit,
        CurrentPeriodStart = subscription.CurrentPeriodStartedAt,
        CurrentPeriodEnd = subscription.CurrentPeriodEndsAt,
        NextBillingDate = subscription.NextAssessmentAt ?? subscription.CurrentPeriodEndsAt,
        CreatedAt = subscription.CreatedAt,
        ActivatedAt = subscription.ActivatedAt,
        ExpiresAt = subscription.ExpiresAt,
        CanceledAt = subscription.CanceledAt,
        CancelAtEndOfPeriod = subscription.CancelAtEndOfPeriod ?? false,
        CancellationMessage = subscription.CancellationMessage,
        ReasonCode = subscription.ReasonCode,
        PaymentCollectionMethod = subscription.PaymentCollectionMethod,
        BalanceInCents = subscription.BalanceInCents,
        CustomerId = subscription.Customer?.Id,
        CustomerReference = subscription.Customer?.Reference
    };
}