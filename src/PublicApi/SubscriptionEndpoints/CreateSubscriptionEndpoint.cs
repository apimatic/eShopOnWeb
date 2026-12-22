using System;
using System.Net;
using System.Threading.Tasks;
using BlazorShared.Models;
using Microsoft.AspNetCore.Authentication.JwtBearer;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Routing;
using Microsoft.eShopWeb.Infrastructure.Identity;
using Microsoft.eShopWeb.Infrastructure.Maxio;
using MinimalApi.Endpoint;

namespace Microsoft.eShopWeb.PublicApi.SubscriptionEndpoints;

/// <summary>
/// Subscribes the authenticated user to a plan.
/// Ensures a Maxio customer exists for the user (idempotently), enrolls them in the plan,
/// and returns the resulting subscription (plan, price, state, next billing date).
/// Repeating the call for the same user and plan returns the existing subscription.
/// </summary>
public class CreateSubscriptionEndpoint : IEndpoint<IResult, CreateSubscriptionRequest, IHttpContextAccessor, ISubscriptionProvisioningService>
{
    public void AddRoute(IEndpointRouteBuilder app)
    {
        app.MapPost("api/subscriptions",
            [Authorize(AuthenticationSchemes = JwtBearerDefaults.AuthenticationScheme)]
            async (CreateSubscriptionRequest request, IHttpContextAccessor httpContextAccessor, ISubscriptionProvisioningService provisioningService) =>
            {
                return await HandleAsync(request, httpContextAccessor, provisioningService);
            })
            .Produces<CreateSubscriptionResponse>()
            .WithTags("SubscriptionEndpoints");
    }

    public async Task<IResult> HandleAsync(CreateSubscriptionRequest request, IHttpContextAccessor httpContextAccessor, ISubscriptionProvisioningService provisioningService)
    {
        var response = new CreateSubscriptionResponse(request.CorrelationId());

        var userName = httpContextAccessor.HttpContext?.User.GetUserName();
        if (string.IsNullOrWhiteSpace(userName))
        {
            return Results.Unauthorized();
        }

        if (string.IsNullOrWhiteSpace(request.PlanHandle))
        {
            return Results.Problem(
                title: "A plan handle is required.",
                detail: "Provide the handle of the plan to subscribe to (see GET /api/subscription-plans).",
                statusCode: (int)HttpStatusCode.BadRequest);
        }

        try
        {
            var subscription = await provisioningService.SubscribeAsync(userName, request.PlanHandle);

            response.Subscription = SubscriptionDto.FromSubscription(subscription);
            return Results.Ok(response);
        }
        catch (UserNotFoundException)
        {
            return Results.Unauthorized();
        }
        catch (MaxioPlanNotFoundException ex)
        {
            return Results.Json(
                new ErrorDetails { StatusCode = (int)HttpStatusCode.NotFound, Message = ex.Message },
                statusCode: (int)HttpStatusCode.NotFound);
        }
        catch (MaxioApiException ex)
        {
            // Surface upstream Billing API rejections (e.g. a plan that requires a payment method) as client errors.
            var statusCode = ex.StatusCode is HttpStatusCode.BadRequest or HttpStatusCode.UnprocessableEntity
                ? (int)ex.StatusCode
                : (int)HttpStatusCode.BadGateway;

            return Results.Problem(
                title: "The Maxio Billing API rejected the request.",
                detail: ex.Message,
                statusCode: statusCode);
        }
    }
}