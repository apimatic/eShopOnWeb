using System;
using System.Security.Claims;
using System.Threading;
using System.Threading.Tasks;
using BlazorShared.Models;
using Microsoft.AspNetCore.Authentication.JwtBearer;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Routing;
using Microsoft.eShopWeb.ApplicationCore.Interfaces;
using MinimalApi.Endpoint;

namespace Microsoft.eShopWeb.PublicApi.Subscriptions;

/// <summary>
/// Subscribes the JWT-authenticated shopper to a plan. A repeat request for the same user
/// and plan returns the existing subscription instead of enrolling them twice.
/// </summary>
public class CreateSubscriptionEndpoint : IEndpoint<IResult, CreateSubscriptionRequest>
{
    private readonly ISubscriptionBillingService _billing;

    public CreateSubscriptionEndpoint(ISubscriptionBillingService billing)
    {
        _billing = billing;
    }

    public void AddRoute(IEndpointRouteBuilder app)
    {
        app.MapPost("api/subscriptions",
            [Authorize(AuthenticationSchemes = JwtBearerDefaults.AuthenticationScheme)] async
            (CreateSubscriptionRequest request, HttpContext context, CancellationToken cancellationToken) =>
            {
                request.User = context.User;
                request.CancellationToken = cancellationToken;
                return await HandleAsync(request);
            })
            .Produces<CreateSubscriptionResponse>(StatusCodes.Status201Created)
            .Produces<CreateSubscriptionResponse>(StatusCodes.Status200OK)
            .WithTags("SubscriptionEndpoints");
    }

    public async Task<IResult> HandleAsync(CreateSubscriptionRequest request)
    {
        var response = new CreateSubscriptionResponse(request.CorrelationId());

        if (string.IsNullOrWhiteSpace(request.EffectivePlanHandle))
        {
            return Results.BadRequest(new ErrorDetails
            {
                StatusCode = StatusCodes.Status400BadRequest,
                Message = "planHandle is required. Use a handle from GET /api/subscription-plans."
            });
        }

        try
        {
            var customer = SubscriptionIdentity.FromPrincipal(request.User);
            var snapshot = await _billing.SubscribeAsync(customer, request.EffectivePlanHandle, request.CancellationToken);
            response.Subscription = ToDto(snapshot);

            return snapshot.IsExisting
                ? Results.Ok(response)
                : Results.Created("/api/my-subscriptions", response);
        }
        catch (Exception ex)
        {
            return SubscriptionErrorResult.From(ex);
        }
    }

    private static SubscriptionDto ToDto(ApplicationCore.Models.Billing.SubscriptionSnapshot snapshot) => new()
    {
        SubscriptionId = snapshot.SubscriptionId,
        Reference = snapshot.Reference,
        State = snapshot.State,
        PlanHandle = snapshot.PlanHandle,
        PlanName = snapshot.PlanName,
        PriceInCents = snapshot.PriceInCents,
        Price = snapshot.PriceInCents.HasValue ? snapshot.PriceInCents.Value / 100m : null,
        PricePointId = snapshot.PricePointId,
        NextBillingDate = snapshot.NextBillingDate,
        CurrentPeriodEndsAt = snapshot.CurrentPeriodEndsAt,
        PaymentCollectionMethod = snapshot.PaymentCollectionMethod,
        IsExisting = snapshot.IsExisting
    };
}

public class CreateSubscriptionRequest : BaseRequest
{
    /// <summary>Stable plan handle returned by GET /api/subscription-plans.</summary>
    public string? PlanHandle { get; set; }

    /// <summary>Alias for planHandle, for clients that think in Maxio product handles.</summary>
    public string? ProductHandle { get; set; }

    // Set by the route handler, never supplied by the request body.
    public ClaimsPrincipal User { get; set; } = new();
    public CancellationToken CancellationToken { get; set; }

    public string EffectivePlanHandle =>
        string.IsNullOrWhiteSpace(PlanHandle) ? ProductHandle ?? string.Empty : PlanHandle;
}
