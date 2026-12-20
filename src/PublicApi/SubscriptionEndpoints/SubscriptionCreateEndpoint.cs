using BlazorShared.Models;
using Microsoft.AspNetCore.Authentication.JwtBearer;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Identity;
using Microsoft.AspNetCore.Routing;
using Microsoft.eShopWeb.ApplicationCore.Exceptions;
using Microsoft.eShopWeb.ApplicationCore.Interfaces;
using Microsoft.eShopWeb.Infrastructure.Identity;
using Microsoft.eShopWeb.PublicApi.SubscriptionPlanEndpoints;
using MinimalApi.Endpoint;

namespace Microsoft.eShopWeb.PublicApi.SubscriptionEndpoints;

/// <summary>
/// Subscribes the authenticated user to a plan. Safe to retry: the user identity comes
/// from the JWT, and enrollment is idempotent by user + plan.
/// </summary>
public class SubscriptionCreateEndpoint : IEndpoint<IResult, CreateSubscriptionRequest, SubscriptionCreateEndpoint.EndpointContext>
{
    public sealed record EndpointContext(ApplicationUser User, ISubscriptionService Service);

    public void AddRoute(IEndpointRouteBuilder app)
    {
        app.MapPost("api/subscriptions",
            [Authorize(AuthenticationSchemes = JwtBearerDefaults.AuthenticationScheme)]
            async (CreateSubscriptionRequest request, HttpContext httpContext,
                UserManager<ApplicationUser> userManager, ISubscriptionService subscriptionService) =>
            {
                // eShopOnWeb tokens carry the username (ClaimTypes.Name), not a nameid claim.
                var userName = httpContext.User.Identity?.Name;
                var user = string.IsNullOrWhiteSpace(userName)
                    ? null
                    : await userManager.FindByNameAsync(userName);
                if (user is null)
                {
                    return Results.Unauthorized();
                }

                return await HandleAsync(request, new EndpointContext(user, subscriptionService));
            })
            .Produces<CreateSubscriptionResponse>(StatusCodes.Status201Created)
            .ProducesValidationProblem()
            .WithTags("SubscriptionEndpoints")
            .WithSummary("Subscribes the current user to a plan");
    }

    public async Task<IResult> HandleAsync(CreateSubscriptionRequest request, EndpointContext context)
    {
        if (string.IsNullOrWhiteSpace(request.PlanHandle))
        {
            return Results.Json(new ErrorDetails
            {
                StatusCode = StatusCodes.Status400BadRequest,
                Message = "PlanHandle is required."
            }, statusCode: StatusCodes.Status400BadRequest);
        }

        try
        {
            var email = context.User.Email ?? $"user-{context.User.Id}@eshop.local";
            var view = await context.Service.SubscribeAsync(context.User.Id, email, request.PlanHandle.Trim());
            var response = new CreateSubscriptionResponse(request.CorrelationId())
            {
                Subscription = SubscriptionDto.FromModel(view)
            };

            return Results.Created("/api/my-subscriptions", response);
        }
        catch (SubscriptionPlanNotFoundException ex)
        {
            return Results.Json(new ErrorDetails
            {
                StatusCode = StatusCodes.Status404NotFound,
                Message = ex.Message
            }, statusCode: StatusCodes.Status404NotFound);
        }
        catch (MaxioApiException ex)
        {
            return SubscriptionPlanListEndpoint.UpstreamError(ex);
        }
    }
}
