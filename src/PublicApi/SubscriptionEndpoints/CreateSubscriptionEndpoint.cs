using System;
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
/// Subscribes the authenticated user (identity from the JWT) to a plan. Ensures a
/// Maxio customer exists for the user (idempotently, keyed on the customer
/// reference), enrolls them via POST /subscriptions.json, and confirms plan, price,
/// state and next billing date. Repeating the call for a plan the user is already
/// enrolled in returns the existing subscription instead of creating a duplicate.
/// The request body is optional; when no plan is given, the first plan in the
/// configured Maxio product family is used.
/// </summary>
public class CreateSubscriptionEndpoint : IEndpoint<IResult, CreateSubscriptionRequest, MaxioSubscriptionService>
{
    public void AddRoute(IEndpointRouteBuilder app)
    {
        app.MapPost("api/subscriptions",
            [Authorize(AuthenticationSchemes = JwtBearerDefaults.AuthenticationScheme)]
            async (CreateSubscriptionRequest? request, MaxioSubscriptionService subscriptionService) =>
            {
                return await HandleAsync(request ?? new CreateSubscriptionRequest(), subscriptionService);
            })

           .Produces<CreateSubscriptionResponse>(StatusCodes.Status201Created)
           .Produces<CreateSubscriptionResponse>(StatusCodes.Status200OK)
           .WithTags("SubscriptionEndpoints");
    }

    public async Task<IResult> HandleAsync(CreateSubscriptionRequest request, MaxioSubscriptionService subscriptionService)
    {
        try
        {
            var result = await subscriptionService.SubscribeAsync(request.ProductHandle, request.ProductId);

            var response = new CreateSubscriptionResponse(request.CorrelationId())
            {
                Subscription = result.Subscription,
                Created = result.Created
            };

            // 201 when this call created the subscription; 200 when an existing
            // live subscription was returned (idempotent replay / double-click).
            return result.Created
                ? Results.Created($"api/subscriptions/{response.Subscription.Id}", response)
                : Results.Ok(response);
        }
        catch (Exception ex)
        {
            var mapped = SubscriptionEndpointResults.MapException(ex);
            if (mapped is not null)
            {
                return mapped;
            }

            throw;
        }
    }
}