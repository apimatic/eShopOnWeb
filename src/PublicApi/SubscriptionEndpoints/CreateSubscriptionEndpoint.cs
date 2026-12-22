using System;
using System.Security.Claims;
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
/// Subscribes the authenticated user to a plan.
///
/// Idempotent: the Maxio customer is provisioned (looked up first) from the caller's
/// identity, and an existing live subscription to the same plan is returned instead of
/// creating a duplicate — so a double-click never creates two customers or subscriptions.
/// </summary>
public class CreateSubscriptionEndpoint : IEndpoint<IResult, CreateSubscriptionRequest, IMaxioSubscriptionService>
{
    public void AddRoute(IEndpointRouteBuilder app)
    {
        app.MapPost("api/subscriptions",
            [Authorize(AuthenticationSchemes = JwtBearerDefaults.AuthenticationScheme)] async (CreateSubscriptionRequest request, IMaxioSubscriptionService subscriptionService, ClaimsPrincipal user) =>
            {
                // The caller's identity always comes from the verified token, never from the body.
                request.UserReference = AuthenticatedUser.GetReference(user) ?? string.Empty;
                request.Email = AuthenticatedUser.GetEmail(user);

                return await HandleAsync(request, subscriptionService);
            })
           .Produces<CreateSubscriptionResponse>()
           .RequireAuthorization()
           .WithTags("SubscriptionEndpoints");
    }

    public async Task<IResult> HandleAsync(CreateSubscriptionRequest request, IMaxioSubscriptionService subscriptionService)
    {
        if (string.IsNullOrWhiteSpace(request.UserReference))
        {
            return Results.Unauthorized();
        }

        if (string.IsNullOrWhiteSpace(request.PlanHandle) && request.PlanId is null)
        {
            return MaxioErrorResults.Problem(
                StatusCodes.Status400BadRequest,
                "Invalid subscription request",
                "Either 'planHandle' or 'planId' must be provided.");
        }

        try
        {
            var result = await subscriptionService.SubscribeAsync(new MaxioSubscribeRequest
            {
                UserReference = request.UserReference,
                PlanHandle = request.PlanHandle,
                PlanId = request.PlanId,
                Email = request.Email
            });

            var response = new CreateSubscriptionResponse(request.CorrelationId())
            {
                Subscription = SubscriptionMapper.ToDto(result.Subscription),
                CustomerId = result.Customer.Id,
                CreatedNew = result.CreatedNew
            };

            return Results.Ok(response);
        }
        catch (SubscriptionPlanNotFoundException)
        {
            return MaxioErrorResults.Problem(
                StatusCodes.Status404NotFound,
                "Subscription plan not found",
                $"No plan matches '{request.PlanHandle ?? request.PlanId?.ToString()}' in the configured Maxio product family.");
        }
        catch (MaxioApiException ex)
        {
            return MaxioErrorResults.From(ex);
        }
    }
}