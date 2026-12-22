using System;
using System.Linq;
using System.Threading.Tasks;
using Microsoft.AspNetCore.Authentication.JwtBearer;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Routing;
using Microsoft.eShopWeb.ApplicationCore.Interfaces;
using MinimalApi.Endpoint;

namespace Microsoft.eShopWeb.PublicApi.SubscriptionEndpoints;

/// <summary>
/// Subscribes the authenticated user to a plan. The operation is idempotent:
/// subscribing twice to the same plan returns the existing subscription
/// instead of creating a duplicate.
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
        app.MapPost("api/subscriptions",
            [Authorize(AuthenticationSchemes = JwtBearerDefaults.AuthenticationScheme)]
            async (CreateSubscriptionRequest request, ISubscriptionBillingService billingService) =>
            {
                return await HandleAsync(request, billingService);
            })
            .Produces<CreateSubscriptionResponse>()
            .Produces(StatusCodes.Status400BadRequest)
            .Produces(StatusCodes.Status401Unauthorized)
            .Produces(StatusCodes.Status404NotFound)
            .WithTags("SubscriptionEndpoints");
    }

    public async Task<IResult> HandleAsync(CreateSubscriptionRequest request, ISubscriptionBillingService billingService)
    {
        var userKey = CurrentUser.GetName(_httpContextAccessor.HttpContext?.User);
        if (string.IsNullOrEmpty(userKey))
        {
            return Results.Unauthorized();
        }

        if (request.PlanId is null && string.IsNullOrWhiteSpace(request.PlanHandle))
        {
            return Results.BadRequest(new { message = "Either 'planId' or 'planHandle' must be provided." });
        }

        // An unknown plan surfaces as SubscriptionPlanNotFoundException, which the
        // exception middleware maps to 404 Not Found.
        var subscription = await billingService.SubscribeAsync(userKey, request.PlanId, request.PlanHandle);

        var response = new CreateSubscriptionResponse(request.CorrelationId())
        {
            Subscription = MapToDto(subscription)
        };

        return Results.Created($"api/subscriptions/{subscription.Id}", response);
    }

    private static SubscriptionDto MapToDto(ApplicationCore.Billing.SubscriptionInfo subscription) => new SubscriptionDto
    {
        Id = subscription.Id,
        State = subscription.State,
        CustomerId = subscription.CustomerId,
        PlanId = subscription.PlanId,
        PlanHandle = subscription.PlanHandle,
        PlanName = subscription.PlanName,
        Price = subscription.Price,
        CurrencyCode = subscription.CurrencyCode,
        IntervalUnit = subscription.IntervalUnit,
        CreatedAt = subscription.CreatedAt,
        NextBillingDate = subscription.NextBillingDate
    };
}