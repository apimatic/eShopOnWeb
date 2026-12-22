using System;
using System.Security.Claims;
using System.Threading.Tasks;
using BlazorShared.Models;
using Microsoft.AspNetCore.Authentication.JwtBearer;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Routing;
using Microsoft.eShopWeb.ApplicationCore.Exceptions;
using Microsoft.eShopWeb.ApplicationCore.Interfaces;
using Microsoft.eShopWeb.Infrastructure.Maxio;
using MinimalApi.Endpoint;

namespace Microsoft.eShopWeb.PublicApi.SubscriptionEndpoints;

/// <summary>
/// Subscribes the authenticated user to a plan. Idempotent: subscribing twice
/// to the same plan returns the existing live subscription instead of creating
/// a second one (and never creates a second Maxio customer for the user).
/// </summary>
public class SubscribeEndpoint : IEndpoint<IResult, SubscribeRequest, ClaimsPrincipal, ISubscriptionBillingService>
{
    public void AddRoute(IEndpointRouteBuilder app)
    {
        app.MapPost("api/subscriptions",
            [Authorize(AuthenticationSchemes = JwtBearerDefaults.AuthenticationScheme)]
            async (SubscribeRequest request, ClaimsPrincipal user, ISubscriptionBillingService subscriptionBillingService) =>
            {
                return await HandleAsync(request, user, subscriptionBillingService);
            })
           .Produces<SubscribeResponse>()
           .WithTags("SubscriptionEndpoints");
    }

    public async Task<IResult> HandleAsync(SubscribeRequest request, ClaimsPrincipal user, ISubscriptionBillingService subscriptionBillingService)
    {
        var response = new SubscribeResponse(request.CorrelationId());

        var userName = SubscriptionEndpointIdentity.GetUserName(user);
        if (string.IsNullOrEmpty(userName))
        {
            // Authenticated, but the token carries no user identity to bill against.
            return Results.StatusCode(StatusCodes.Status401Unauthorized);
        }

        try
        {
            var result = await subscriptionBillingService.SubscribeAsync(userName, request.ProductHandle);

            response.Subscription = SubscriptionDtoMapper.Map(result.Subscription);
            response.WasCreated = result.WasCreated;

            return Results.Ok(response);
        }
        catch (SubscriptionPlanNotFoundException)
        {
            return Results.NotFound();
        }
        catch (MaxioApiException maxioException) when (maxioException.StatusCode == StatusCodes.Status422UnprocessableEntity)
        {
            // The billing system rejected the enrollment (e.g. validation or payment requirements).
            var message = maxioException.Errors.Count > 0
                ? string.Join("; ", maxioException.Errors)
                : maxioException.Message;

            return Results.Json(
                new ErrorDetails { StatusCode = StatusCodes.Status422UnprocessableEntity, Message = message },
                statusCode: StatusCodes.Status422UnprocessableEntity);
        }
    }
}