using System;
using System.Net.Http;
using System.Threading.Tasks;
using Microsoft.AspNetCore.Authentication.JwtBearer;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Identity;
using Microsoft.AspNetCore.Routing;
using Microsoft.eShopWeb.Infrastructure.Identity;
using Microsoft.eShopWeb.PublicApi.Maxio;
using MinimalApi.Endpoint;

namespace Microsoft.eShopWeb.PublicApi.SubscriptionEndpoints;

/// <summary>
/// Subscribes the signed-in shopper to a Maxio plan. Safe to retry: Maxio references
/// prevent duplicate customers and subscriptions.
/// </summary>
public class SubscriptionCreateEndpoint : IEndpoint<IResult, CreateSubscriptionRequest, ISubscriptionService, HttpContext>
{
    private readonly UserManager<ApplicationUser> _userManager;

    public SubscriptionCreateEndpoint(UserManager<ApplicationUser> userManager)
    {
        _userManager = userManager;
    }

    public void AddRoute(IEndpointRouteBuilder app)
    {
        app.MapPost("api/subscriptions",
            [Authorize(AuthenticationSchemes = JwtBearerDefaults.AuthenticationScheme)] async
            (CreateSubscriptionRequest request, ISubscriptionService subscriptionService, HttpContext context) =>
                await HandleAsync(request, subscriptionService, context))
            .Produces<CreateSubscriptionResponse>(StatusCodes.Status200OK)
            .Produces<CreateSubscriptionResponse>(StatusCodes.Status201Created)
            .ProducesValidationProblem()
            .WithTags("SubscriptionEndpoints");
    }

    public async Task<IResult> HandleAsync(
        CreateSubscriptionRequest request,
        ISubscriptionService subscriptionService,
        HttpContext context)
    {
        var userName = context.User.Identity?.Name;
        if (string.IsNullOrWhiteSpace(userName))
        {
            return Results.Unauthorized();
        }

        if (string.IsNullOrWhiteSpace(request.PlanHandle))
        {
            return Results.BadRequest(new { error = "A planHandle is required. Choose one from GET /api/subscription-plans." });
        }

        var response = new CreateSubscriptionResponse(request.CorrelationId());

        try
        {
            var user = await _userManager.FindByNameAsync(userName);
            var email = string.IsNullOrWhiteSpace(user?.Email) ? userName : user.Email;

            var result = await subscriptionService.SubscribeAsync(userName, email, request.PlanHandle, context.RequestAborted);
            response.Subscription = result.Subscription;
            response.Created = result.Created;

            return result.Created
                ? Results.Created("api/my-subscriptions", response)
                : Results.Ok(response);
        }
        catch (SubscriptionPlanNotFoundException ex)
        {
            return Results.BadRequest(new { error = ex.Message });
        }
        catch (Exception ex) when (ex is MaxioApiException or MaxioCatalogException or HttpRequestException)
        {
            return Results.Problem(
                title: "Maxio billing error",
                detail: ex.Message,
                statusCode: StatusCodes.Status502BadGateway);
        }
    }
}
