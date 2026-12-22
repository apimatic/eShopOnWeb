using System.Collections.Generic;
using System.Threading.Tasks;
using Microsoft.AspNetCore.Authentication.JwtBearer;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Routing;
using Microsoft.eShopWeb.ApplicationCore.SubscriptionBilling;
using Microsoft.eShopWeb.Infrastructure.Maxio;
using MinimalApi.Endpoint;

namespace Microsoft.eShopWeb.PublicApi.SubscriptionEndpoints;

/// <summary>
/// Subscribes the authenticated shopper to a plan. Ensures a Maxio customer exists for
/// the shopper (idempotent) and enrolls them in the plan; a repeated call with the same
/// plan returns the existing subscription instead of creating a duplicate.
/// </summary>
public class CreateSubscriptionEndpoint : IEndpoint<IResult, CreateSubscriptionRequest, ISubscriptionBillingService, ICurrentShopperAccessor>
{
    public void AddRoute(IEndpointRouteBuilder app)
    {
        app.MapPost("api/subscriptions",
            [Authorize(AuthenticationSchemes = JwtBearerDefaults.AuthenticationScheme)] async (
                CreateSubscriptionRequest request,
                ISubscriptionBillingService subscriptionBillingService,
                ICurrentShopperAccessor currentShopperAccessor) =>
            {
                return await HandleAsync(request, subscriptionBillingService, currentShopperAccessor);
            })
            .Produces<CreateSubscriptionResponse>()
            .RequireAuthorization()
            .WithTags("SubscriptionEndpoints");
    }

    public async Task<IResult> HandleAsync(
        CreateSubscriptionRequest request,
        ISubscriptionBillingService subscriptionBillingService,
        ICurrentShopperAccessor currentShopperAccessor)
    {
        var shopper = await currentShopperAccessor.GetAsync();
        if (shopper is null)
        {
            return Results.Unauthorized();
        }

        if (string.IsNullOrWhiteSpace(request.ProductHandle))
        {
            return Results.BadRequest(new { message = "productHandle is required. See GET /api/subscription-plans for available plans." });
        }

        try
        {
            var (subscription, wasCreated) = await subscriptionBillingService.SubscribeAsync(
                shopper, request.ProductHandle);

            var response = new CreateSubscriptionResponse(request.CorrelationId())
            {
                Subscription = SubscriptionDto.From(subscription),
            };

            // 201 when this call created the subscription, 200 when an existing one was
            // returned (idempotent retry / double click).
            return wasCreated
                ? Results.Created($"api/subscriptions/{subscription.Id}", response)
                : Results.Ok(response);
        }
        catch (MaxioApiException ex)
        {
            return SubscriptionErrorResults.From(ex);
        }
        catch (KeyNotFoundException)
        {
            return Results.NotFound(new
            {
                message = $"Plan '{request.ProductHandle}' was not found in the configured product family."
            });
        }
    }
}