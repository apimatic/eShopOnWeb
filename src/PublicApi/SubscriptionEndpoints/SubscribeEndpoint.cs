using System.Security.Claims;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Identity;
using Microsoft.AspNetCore.Routing;
using Microsoft.eShopWeb.Infrastructure.Billing;
using Microsoft.eShopWeb.Infrastructure.Identity;
using MinimalApi.Endpoint;

namespace Microsoft.eShopWeb.PublicApi.SubscriptionEndpoints;

public sealed record SubscribeRequest(string? PlanHandle);

public sealed class SubscribeEndpoint : IEndpoint
{
    public void AddRoute(IEndpointRouteBuilder app)
    {
        app.MapPost("api/subscriptions", HandleAsync)
            .Produces<SubscriptionSummary>(StatusCodes.Status201Created)
            .Produces<SubscriptionSummary>()
            .ProducesProblem(StatusCodes.Status400BadRequest)
            .ProducesProblem(StatusCodes.Status404NotFound)
            .ProducesProblem(StatusCodes.Status422UnprocessableEntity)
            .WithSubscriptionBilling();
    }

    private static async Task<IResult> HandleAsync(SubscribeRequest request, ClaimsPrincipal principal,
        UserManager<ApplicationUser> users, MaxioSubscriptionService billing, CancellationToken cancellationToken)
    {
        var user = await users.GetUserAsync(principal);
        if (user is null)
        {
            return Results.Unauthorized();
        }

        if (string.IsNullOrWhiteSpace(request.PlanHandle))
        {
            return Results.Problem(statusCode: StatusCodes.Status400BadRequest, title: "A plan handle is required.");
        }

        if (string.IsNullOrWhiteSpace(user.Email))
        {
            return Results.Problem(statusCode: StatusCodes.Status422UnprocessableEntity,
                title: "An account email address is required to subscribe.");
        }

        var enrollment = await billing.SubscribeAsync(user.Id, user.Email, request.PlanHandle, cancellationToken);
        if (enrollment is null)
        {
            return Results.Problem(statusCode: StatusCodes.Status404NotFound,
                title: "The requested plan is unavailable.");
        }

        return enrollment.Created
            ? Results.Created((string?)null, enrollment.Subscription)
            : Results.Ok(enrollment.Subscription);
    }
}
