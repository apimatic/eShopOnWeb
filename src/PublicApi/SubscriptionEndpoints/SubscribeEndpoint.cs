using System;
using System.Security.Claims;
using System.Threading.Tasks;
using BlazorShared.Models;
using Microsoft.AspNetCore.Authentication.JwtBearer;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Mvc;
using Microsoft.AspNetCore.Routing;
using Microsoft.eShopWeb.Infrastructure.Identity;
using Microsoft.eShopWeb.PublicApi.Maxio;
using MinimalApi.Endpoint;

namespace Microsoft.eShopWeb.PublicApi.SubscriptionEndpoints;

/// <summary>
/// Subscribes the authenticated user to a plan. Ensures a Maxio customer exists for
/// the user (idempotently) and creates the subscription in Maxio, or returns the
/// user's existing live subscription to the same plan.
/// </summary>
public class SubscribeEndpoint : IEndpoint<IResult, SubscribeRequest, ISubscriptionBillingService>
{
    public void AddRoute(IEndpointRouteBuilder app)
    {
        app.MapPost("api/subscriptions",
            [Authorize(AuthenticationSchemes = JwtBearerDefaults.AuthenticationScheme)]
            async ([FromBody] SubscribeRequest request, ISubscriptionBillingService subscriptionBillingService, ClaimsPrincipal user) =>
            {
                request.UserName = UserIdentityResolver.ResolveUserName(user);
                return await HandleAsync(request, subscriptionBillingService);
            })
            .Produces<SubscribeResponse>()
            .WithTags("SubscriptionEndpoints");
    }

    public async Task<IResult> HandleAsync(SubscribeRequest request, ISubscriptionBillingService subscriptionBillingService)
    {
        try
        {
            if (string.IsNullOrWhiteSpace(request.UserName))
            {
                return Results.Unauthorized();
            }

            var outcome = await subscriptionBillingService.SubscribeAsync(request.UserName, request.PlanHandle, request.PlanId);

            var response = new SubscribeResponse(request.CorrelationId())
            {
                Subscription = outcome.Subscription,
                AlreadySubscribed = outcome.AlreadySubscribed
            };

            return Results.Ok(response);
        }
        catch (ArgumentException ex)
        {
            return Results.BadRequest(new ErrorDetails
            {
                StatusCode = StatusCodes.Status400BadRequest,
                Message = ex.Message
            });
        }
        catch (SubscriptionPlanNotFoundException ex)
        {
            return Results.NotFound(new ErrorDetails
            {
                StatusCode = StatusCodes.Status404NotFound,
                Message = ex.Message
            });
        }
        catch (UserNotFoundException)
        {
            // The token is valid but the account no longer exists (e.g. in-memory store was reset).
            return Results.Unauthorized();
        }
        catch (MaxioApiException ex)
        {
            return MaxioErrorResults.FromMaxioException(ex);
        }
    }
}