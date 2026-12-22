using System.Threading;
using System.Threading.Tasks;
using BlazorShared.Models;
using Microsoft.AspNetCore.Authentication.JwtBearer;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Routing;
using Microsoft.eShopWeb.PublicApi.SubscriptionBilling;
using MinimalApi.Endpoint;

namespace Microsoft.eShopWeb.PublicApi.SubscriptionEndpoints;

/// <summary>
/// The hero flow: subscribes the authenticated user to a plan. Idempotent per (user, plan) —
/// a double-click never creates two Maxio customers or two subscriptions; the confirmed
/// subscription (plan, price, state, next billing date) comes back in the response.
/// </summary>
public class SubscribeEndpoint : IEndpoint<IResult, SubscribeRequest, MaxioSubscriptionService>
{
    public void AddRoute(IEndpointRouteBuilder app)
    {
        app.MapPost("api/subscriptions",
            [Authorize(AuthenticationSchemes = JwtBearerDefaults.AuthenticationScheme)] async
            (SubscribeRequest request, MaxioSubscriptionService subscriptionService, CancellationToken cancellationToken) =>
            {
                return await HandleAsync(request, subscriptionService, cancellationToken);
            })
           .Produces<SubscribeResponse>()
           .WithTags("SubscriptionEndpoints");
    }

    /// <summary>IEndpoint member — the route lambda calls the overload below with request cancellation.</summary>
    public Task<IResult> HandleAsync(SubscribeRequest request, MaxioSubscriptionService subscriptionService) =>
        HandleAsync(request, subscriptionService, CancellationToken.None);

    public async Task<IResult> HandleAsync(SubscribeRequest request, MaxioSubscriptionService subscriptionService, CancellationToken cancellationToken)
    {
        var response = new SubscribeResponse(request.CorrelationId());

        if (string.IsNullOrWhiteSpace(request.ProductHandle))
        {
            return Results.Json(
                new ErrorDetails
                {
                    StatusCode = StatusCodes.Status400BadRequest,
                    Message = "productHandle is required — see GET /api/subscription-plans for the offered plans."
                },
                statusCode: StatusCodes.Status400BadRequest);
        }

        var subscription = await subscriptionService.SubscribeAsync(request.ProductHandle, request.CorrelationId(), cancellationToken);

        response.Subscription = subscription;

        return Results.Created($"api/subscriptions/{subscription.Id}", response);
    }
}