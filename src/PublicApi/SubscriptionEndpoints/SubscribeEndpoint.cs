using System.Security.Claims;
using System.Threading.Tasks;
using BlazorShared.Models;
using Microsoft.AspNetCore.Authentication.JwtBearer;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Routing;
using Microsoft.eShopWeb.ApplicationCore.Billing;
using MinimalApi.Endpoint;

namespace Microsoft.eShopWeb.PublicApi.SubscriptionEndpoints;

/// <summary>
/// Subscribes the authenticated user to a plan. Ensures a Maxio customer exists for the
/// user, enrolls them in the plan, and is safe to repeat: an existing enrollment is
/// returned instead of creating a second subscription.
/// </summary>
public class SubscribeEndpoint : IEndpoint<IResult, SubscribeRequest, SubscriptionRequestContext>
{
    public void AddRoute(IEndpointRouteBuilder app)
    {
        app.MapPost("api/subscriptions",
            [Authorize(AuthenticationSchemes = JwtBearerDefaults.AuthenticationScheme)]
            async (SubscribeRequest request, ClaimsPrincipal user, IMaxioBillingService billingService) =>
            {
                return await HandleAsync(request, new SubscriptionRequestContext(user, billingService));
            })
           .Produces<SubscribeResponse>()
           .WithTags("SubscriptionEndpoints");
    }

    public async Task<IResult> HandleAsync(SubscribeRequest request, SubscriptionRequestContext context)
    {
        if (string.IsNullOrWhiteSpace(request.ProductHandle))
        {
            return Results.BadRequest(new ErrorDetails
            {
                StatusCode = StatusCodes.Status400BadRequest,
                Message = "ProductHandle is required."
            });
        }

        var identity = context.Identity;
        if (identity == null)
        {
            return Results.Challenge();
        }

        var outcome = await context.BillingService.SubscribeAsync(identity, request.ProductHandle);

        var response = new SubscribeResponse(request.CorrelationId())
        {
            Subscription = SubscriptionMappings.MapSubscription(outcome.Subscription),
            AlreadySubscribed = !outcome.Created
        };

        return outcome.Created
            ? Results.Created($"api/subscriptions/{outcome.Subscription.Id}", response)
            : Results.Ok(response);
    }
}