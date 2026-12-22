using System.Security.Claims;
using System.Threading.Tasks;
using Microsoft.AspNetCore.Authentication.JwtBearer;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Identity;
using Microsoft.AspNetCore.Mvc;
using Microsoft.AspNetCore.Routing;
using Microsoft.eShopWeb.ApplicationCore.Interfaces;
using Microsoft.eShopWeb.ApplicationCore.SubscriptionBilling;
using Microsoft.eShopWeb.Infrastructure.Identity;
using MinimalApi.Endpoint;

namespace Microsoft.eShopWeb.PublicApi.SubscriptionEndpoints;

/// <summary>
/// Subscribes the authenticated caller to a plan: ensures a Maxio customer exists for the user
/// (idempotently — a repeated request never creates a second customer or subscription) and enrolls
/// them in the plan. The caller's identity comes from the JWT; the request body carries no customer.
/// </summary>
public class CreateSubscriptionEndpoint : IEndpoint<IResult, CreateSubscriptionRequest, ISubscriptionBillingService>
{
    public void AddRoute(IEndpointRouteBuilder app)
    {
        app.MapPost("api/subscriptions",
            [Authorize(AuthenticationSchemes = JwtBearerDefaults.AuthenticationScheme)]
            async (CreateSubscriptionRequest request, ClaimsPrincipal user, UserManager<ApplicationUser> userManager, ISubscriptionBillingService service) =>
            {
                var username = user.Identity?.Name;
                if (string.IsNullOrEmpty(username) || await userManager.FindByNameAsync(username) is null)
                    return Results.Unauthorized();

                // The identity comes from the token only; any body-supplied username is overwritten.
                request.Username = username;
                return await HandleAsync(request, service);
            })
            .Produces<CreateSubscriptionResponse>(StatusCodes.Status201Created)
            .Produces<CreateSubscriptionResponse>(StatusCodes.Status200OK)
            .WithTags("SubscriptionEndpoints");
    }

    public async Task<IResult> HandleAsync(CreateSubscriptionRequest request, ISubscriptionBillingService service)
    {
        var response = new CreateSubscriptionResponse(request.CorrelationId());

        var result = await service.SubscribeAsync(request.Username, request.ProductHandle, request.ProductPricePointHandle);

        switch (result.Status)
        {
            case SubscriptionEnrollmentStatus.Created:
                if (result.Subscription is null)
                    return Results.Problem(detail: "The subscription was created but the provider returned no details.", statusCode: StatusCodes.Status502BadGateway, title: "Subscription failed");
                response.Subscription = SubscriptionEndpointMappings.ToDto(result.Subscription);
                return Results.Created("api/my-subscriptions", response);

            case SubscriptionEnrollmentStatus.AlreadyEnrolled:
                if (result.Subscription is null)
                    return Results.Problem(detail: "You are already enrolled, but the provider returned no details.", statusCode: StatusCodes.Status502BadGateway, title: "Subscription failed");
                response.Subscription = SubscriptionEndpointMappings.ToDto(result.Subscription);
                return Results.Ok(response);

            case SubscriptionEnrollmentStatus.InvalidPlan:
                return Results.Problem(detail: result.Message, statusCode: StatusCodes.Status400BadRequest, title: "Invalid subscription plan");

            case SubscriptionEnrollmentStatus.InProgress:
                return Results.Problem(detail: result.Message, statusCode: StatusCodes.Status409Conflict, title: "Subscription in progress");

            case SubscriptionEnrollmentStatus.Failed:
            default:
                return SubscriptionEndpointMappings.ToProblem("Subscription failed", result);
        }
    }
}