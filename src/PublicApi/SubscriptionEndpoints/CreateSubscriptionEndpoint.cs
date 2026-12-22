using System;
using System.Linq;
using System.Security.Claims;
using System.Threading.Tasks;
using Microsoft.AspNetCore.Authentication.JwtBearer;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Routing;
using Microsoft.eShopWeb.ApplicationCore;
using Microsoft.eShopWeb.ApplicationCore.Exceptions;
using Microsoft.eShopWeb.ApplicationCore.Interfaces;
using MinimalApi.Endpoint;

namespace Microsoft.eShopWeb.PublicApi.SubscriptionEndpoints;

/// <summary>
/// Subscribes the authenticated caller to a plan (optionally with add-on components).
/// Idempotent per user and plan: a double-click returns the existing subscription instead
/// of creating a second one. The caller's identity is the JWT name claim; the Maxio customer
/// is keyed by an app-generated reference derived from it.
/// </summary>
public class CreateSubscriptionEndpoint : IEndpoint<IResult, CreateSubscriptionRequest, IMaxioSubscriptionService>
{
    public void AddRoute(IEndpointRouteBuilder app)
    {
        app.MapPost("api/subscriptions",
            [Authorize(AuthenticationSchemes = JwtBearerDefaults.AuthenticationScheme)]
            async (CreateSubscriptionRequest request, IMaxioSubscriptionService subscriptionService, HttpContext http) =>
            {
                // The caller's identity comes from the JWT, never from the request body.
                var username = http.User.FindFirst(ClaimTypes.Name)?.Value ?? http.User.Identity?.Name;
                return await HandleCreateSubscriptionAsync(request, subscriptionService, username);
            })
            .Produces<CreateSubscriptionResponse>()
            .WithTags("SubscriptionEndpoints");
    }

    /// <summary>
    /// Interface-convention entry point; the routed overload above supplies the caller's
    /// identity from the JWT, so this one resolves to no identity (401).
    /// </summary>
    public Task<IResult> HandleAsync(CreateSubscriptionRequest request, IMaxioSubscriptionService subscriptionService) =>
        HandleCreateSubscriptionAsync(request, subscriptionService, username: null);

    private async Task<IResult> HandleCreateSubscriptionAsync(CreateSubscriptionRequest request, IMaxioSubscriptionService subscriptionService, string? username)
    {
        if (string.IsNullOrWhiteSpace(username))
        {
            return Results.Unauthorized();
        }

        var response = new CreateSubscriptionResponse(request.CorrelationId());

        var components = request.Components?
            .Select(c => new MaxioComponentSelection { Handle = c.Handle, Quantity = c.Quantity })
            .ToList();

        try
        {
            var subscription = await subscriptionService.SubscribeAsync(username, request.PlanHandle, components);
            response.Subscription = SubscriptionDto.From(subscription);
        }
        catch (MaxioBillingException ex)
        {
            return MaxioErrorResults.From(ex);
        }

        return Results.Ok(response);
    }
}