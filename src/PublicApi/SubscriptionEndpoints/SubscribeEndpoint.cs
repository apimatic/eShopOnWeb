using System.Collections.Generic;
using System.Threading.Tasks;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Identity;
using Microsoft.AspNetCore.Routing;
using Microsoft.eShopWeb.Infrastructure.Identity;
using Microsoft.eShopWeb.PublicApi.Billing;
using MinimalApi.Endpoint;

namespace Microsoft.eShopWeb.PublicApi.SubscriptionEndpoints;

internal sealed class SubscribeEndpoint : IEndpoint
{
    public void AddRoute(IEndpointRouteBuilder app)
    {
        app.MapPost("api/subscriptions", HandleAsync)
            .RequireAuthorization(BillingService.PolicyName)
            .Produces<SubscriptionDetails>(StatusCodes.Status201Created)
            .Produces<SubscriptionDetails>()
            .ProducesValidationProblem()
            .Produces(StatusCodes.Status401Unauthorized)
            .ProducesProblem(StatusCodes.Status404NotFound)
            .ProducesProblem(StatusCodes.Status422UnprocessableEntity)
            .WithTags("SubscriptionEndpoints");
    }

    private static async Task<IResult> HandleAsync(SubscribeRequest request, HttpContext context, BillingService billing,
        UserManager<ApplicationUser> users)
    {
        var user = await users.GetUserAsync(context.User);
        if (user is null)
        {
            return Results.Unauthorized();
        }

        if (string.IsNullOrWhiteSpace(request.ProductHandle))
        {
            return Results.ValidationProblem(new Dictionary<string, string[]>
            {
                ["productHandle"] = new[] { "Provide a product handle from the subscription plans endpoint." }
            });
        }

        if (string.IsNullOrWhiteSpace(user.Email))
        {
            return Results.Problem("The shopper account needs an email address to subscribe.", statusCode: StatusCodes.Status422UnprocessableEntity);
        }

        var result = await billing.SubscribeAsync(user.Id, user.Email, request.ProductHandle, context.RequestAborted);
        if (result is not { } enrollment)
        {
            return Results.Problem("The requested plan is unavailable for signup.", statusCode: StatusCodes.Status404NotFound);
        }

        return enrollment.Created
            ? Results.Json(enrollment.Details, statusCode: StatusCodes.Status201Created)
            : Results.Ok(enrollment.Details);
    }
}
