using System.Threading.Tasks;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Routing;
using Microsoft.eShopWeb.ApplicationCore.Interfaces;
using MinimalApi.Endpoint;

namespace Microsoft.eShopWeb.PublicApi.SubscriptionEndpoints;

public record SubscribeRequest(string? ProductHandle);

public class SubscribeEndpoint : IEndpoint<IResult, SubscribeRequest, SubscriptionServices, HttpContext>
{
    public void AddRoute(IEndpointRouteBuilder app)
    {
        app.MapPost("api/subscriptions", HandleAsync)
            .Produces<Enrollment>(StatusCodes.Status201Created)
            .Produces<Enrollment>()
            .ProducesProblem(StatusCodes.Status400BadRequest)
            .ProducesProblem(StatusCodes.Status422UnprocessableEntity)
            .WithSubscriptionDefaults();
    }

    public async Task<IResult> HandleAsync(SubscribeRequest request, [AsParameters] SubscriptionServices services, HttpContext context)
    {
        if (string.IsNullOrWhiteSpace(request.ProductHandle))
        {
            return Results.Problem(statusCode: 400, title: "A product handle is required.");
        }
        var user = await services.Users.GetUserAsync(context.User);
        if (user is null || string.IsNullOrWhiteSpace(user.Email))
        {
            return Results.Unauthorized();
        }

        var result = await services.Billing.SubscribeAsync(user.Id, user.Email, request.ProductHandle, context.RequestAborted);
        return result.Created ? Results.Created("/api/my-subscriptions", result) : Results.Ok(result);
    }
}
