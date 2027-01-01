using System;
using System.Security.Claims;
using System.Threading;
using System.Threading.Tasks;
using System.Net.Http;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Mvc;
using Microsoft.AspNetCore.Routing;
using Microsoft.AspNetCore.Identity;
using Microsoft.eShopWeb.Infrastructure.Identity;
using Microsoft.eShopWeb.PublicApi.Maxio;
using MinimalApi.Endpoint;

namespace Microsoft.eShopWeb.PublicApi.SubscriptionEndpoints;

public sealed class CreateSubscriptionEndpoint : IEndpoint
{
    public void AddRoute(IEndpointRouteBuilder app)
    {
        app.MapPost("api/subscriptions", HandleAsync)
            .RequireAuthorization()
            .Produces<SubscriptionDto>(StatusCodes.Status201Created)
            .Produces<SubscriptionDto>(StatusCodes.Status200OK)
            .Produces(StatusCodes.Status202Accepted)
            .Produces(StatusCodes.Status400BadRequest)
            .WithTags("Subscriptions");
    }

    private static async Task<IResult> HandleAsync(
        [FromBody] CreateSubscriptionRequest request,
        ClaimsPrincipal principal,
        UserManager<ApplicationUser> userManager,
        SubscriptionBillingService service,
        CancellationToken cancellationToken)
    {
        var planHandle = request.PlanHandle?.Trim();
        var firstName = request.FirstName?.Trim();
        var lastName = request.LastName?.Trim();
        if (string.IsNullOrWhiteSpace(planHandle) ||
            string.IsNullOrWhiteSpace(firstName) ||
            string.IsNullOrWhiteSpace(lastName) ||
            planHandle.Length > 255 || firstName.Length > 100 || lastName.Length > 100)
        {
            return Results.BadRequest(new { error = "planHandle, firstName, and lastName are required within their supported lengths." });
        }

        var userId = principal.FindFirst(ClaimTypes.NameIdentifier)?.Value;
        var user = string.IsNullOrWhiteSpace(userId)
            ? null
            : await userManager.FindByIdAsync(userId);

        user ??= principal.Identity?.Name is string userName
            ? await userManager.FindByNameAsync(userName)
            : null;

        if (user?.Email is null)
        {
            return Results.Unauthorized();
        }

        try
        {
            var result = await service.SubscribeAsync(user, planHandle, firstName, lastName, cancellationToken);
            if (result.InProgress)
            {
                return Results.Accepted("/api/my-subscriptions", new { status = "provisioning" });
            }

            return result.Created
                ? Results.Created("/api/my-subscriptions", result.Subscription)
                : Results.Ok(result.Subscription);
        }
        catch (SubscriptionPlanNotFoundException)
        {
            return Results.NotFound(new { error = "The selected subscription plan is unavailable." });
        }
        catch (MaxioApiException)
        {
            return Results.Problem(statusCode: StatusCodes.Status502BadGateway, title: "Maxio could not complete the subscription request.");
        }
        catch (HttpRequestException)
        {
            return Results.Problem(statusCode: StatusCodes.Status503ServiceUnavailable, title: "The billing service is temporarily unavailable.");
        }
        catch (OperationCanceledException) when (!cancellationToken.IsCancellationRequested)
        {
            return Results.Problem(statusCode: StatusCodes.Status503ServiceUnavailable, title: "The billing service timed out.");
        }
    }
}
