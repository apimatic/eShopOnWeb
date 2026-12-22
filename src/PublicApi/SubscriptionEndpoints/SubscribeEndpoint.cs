using System;
using System.Linq;
using System.Security.Claims;
using System.Text.Json;
using System.Threading.Tasks;
using Microsoft.AspNetCore.Authentication.JwtBearer;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Routing;
using Microsoft.eShopWeb.Infrastructure.Maxio;
using Microsoft.eShopWeb.Infrastructure.Subscriptions;
using MinimalApi.Endpoint;

namespace Microsoft.eShopWeb.PublicApi.SubscriptionEndpoints;

/// <summary>
/// Subscribes the authenticated shopper to a plan. Ensures a Maxio customer exists for the
/// shopper (idempotently) and enrolls them, returning the plan, price, state and next
/// billing date. Repeating the call never creates a second customer or subscription: the
/// existing enrollment is returned with <c>created = false</c> (HTTP 200); a fresh
/// enrollment returns HTTP 201 with <c>created = true</c>.
/// </summary>
public class SubscribeEndpoint : IEndpoint<IResult, SubscribeRequest, ISubscriptionService, ClaimsPrincipal>
{
    public void AddRoute(IEndpointRouteBuilder app)
    {
        app.MapPost("api/subscriptions",
            [Authorize(AuthenticationSchemes = JwtBearerDefaults.AuthenticationScheme)]
            async (HttpContext httpContext, ISubscriptionService subscriptionService) =>
            {
                // The body is optional (an empty POST subscribes to the default plan), so it
                // is read manually instead of via model binding.
                SubscribeRequest request;
                try
                {
                    request = httpContext.Request.ContentLength > 0
                        ? await httpContext.Request.ReadFromJsonAsync<SubscribeRequest>() ?? new SubscribeRequest()
                        : new SubscribeRequest();
                }
                catch (JsonException)
                {
                    return Results.Json(
                        new { errors = new[] { "The request body must be valid JSON." } },
                        statusCode: StatusCodes.Status400BadRequest);
                }

                return await HandleAsync(request, subscriptionService, httpContext.User);
            })
            .RequireAuthorization()
            .Produces<SubscribeResponse>(StatusCodes.Status201Created)
            .Produces<SubscribeResponse>(StatusCodes.Status200OK)
            .WithTags("SubscriptionEndpoints");
    }

    public async Task<IResult> HandleAsync(SubscribeRequest request, ISubscriptionService subscriptionService, ClaimsPrincipal caller)
    {
        try
        {
            var components = request.Components?
                .Select(component => new SubscriptionComponentSelection
                {
                    Handle = component.Handle ?? string.Empty,
                    Quantity = component.Quantity,
                })
                .ToList();

            var outcome = await subscriptionService.SubscribeAsync(
                SubscriptionCaller.GetUserName(caller) ?? string.Empty,
                request.PlanHandle,
                components);

            var response = new SubscribeResponse
            {
                Subscription = SubscriptionDto.FromSubscription(outcome.Subscription),
                Created = outcome.Created,
            };

            return outcome.Created
                ? Results.Created($"api/subscriptions/{outcome.Subscription.Id}", response)
                : Results.Ok(response);
        }
        catch (Exception ex) when (ex is MaxioApiException or SubscriptionValidationException or SubscriptionUserNotFoundException)
        {
            return SubscriptionEndpointResults.FromException(ex);
        }
    }
}