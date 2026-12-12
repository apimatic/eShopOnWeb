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
/// Subscribes the authenticated shopper to a plan. Idempotent per (shopper, plan): repeating the call
/// returns the existing subscription instead of creating another one.
/// </summary>
public class CreateSubscriptionEndpoint : IEndpoint<IResult, CreateSubscriptionRequest, SubscriptionCallerContext>
{
    public void AddRoute(IEndpointRouteBuilder app)
    {
        app.MapPost("api/subscriptions",
            [Authorize(AuthenticationSchemes = JwtBearerDefaults.AuthenticationScheme)] async
            (CreateSubscriptionRequest request, [AsParameters] SubscriptionCallerContext caller) =>
            {
                return await HandleAsync(request, caller);
            })
            .Produces<CreateSubscriptionResponse>(StatusCodes.Status201Created)
            .Produces<CreateSubscriptionResponse>(StatusCodes.Status200OK)
            .Produces<CreateSubscriptionResponse>(StatusCodes.Status202Accepted)
            .Produces<ErrorDetails>(StatusCodes.Status400BadRequest)
            .Produces<ErrorDetails>(StatusCodes.Status409Conflict)
            .Produces<ErrorDetails>(StatusCodes.Status422UnprocessableEntity)
            .Produces<ErrorDetails>(StatusCodes.Status502BadGateway)
            .Produces<ErrorDetails>(StatusCodes.Status503ServiceUnavailable)
            .WithTags("SubscriptionEndpoints");
    }

    public async Task<IResult> HandleAsync(CreateSubscriptionRequest request, SubscriptionCallerContext caller)
    {
        if (string.IsNullOrWhiteSpace(request.ProductHandle))
        {
            return Results.BadRequest(new ErrorDetails
            {
                StatusCode = StatusCodes.Status400BadRequest,
                Message = "productHandle is required. Choose one from GET api/subscription-plans.",
            });
        }

        var customer = await BillingCustomerResolver.ResolveAsync(caller.User, caller.UserManager);
        if (customer is null)
        {
            return Results.Unauthorized();
        }

        var result = await caller.Billing.SubscribeAsync(customer, request.ProductHandle, caller.CancellationToken);

        var response = new CreateSubscriptionResponse(request.CorrelationId())
        {
            Outcome = result.Outcome.ToString(),
            PlanHandle = result.ProductHandle,
            Subscription = result.Subscription is null ? null : SubscriptionDto.From(result.Subscription),
        };

        switch (result.Outcome)
        {
            case SubscribeOutcome.Created:
                response.Message = "Subscription created.";
                return Results.Created("api/my-subscriptions", response);
            case SubscribeOutcome.AlreadySubscribed:
                response.Message = "You already have this subscription.";
                return Results.Ok(response);
            default:
                response.Message = "Your subscription is being confirmed by the billing system. Check api/my-subscriptions shortly; retrying is safe.";
                return Results.Accepted("api/my-subscriptions", response);
        }
    }
}
