using System.Threading.Tasks;
using Microsoft.AspNetCore.Authentication.JwtBearer;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Identity;
using Microsoft.AspNetCore.Routing;
using Microsoft.eShopWeb.ApplicationCore.Interfaces;
using Microsoft.eShopWeb.Infrastructure.Identity;
using MinimalApi.Endpoint;

namespace Microsoft.eShopWeb.PublicApi.SubscriptionEndpoints;

public record ShopperContext(HttpContext HttpContext, UserManager<ApplicationUser> Users)
{
    public Task<ApplicationUser?> GetUserAsync() => Users.GetUserAsync(HttpContext.User);
}

public class SubscribeEndpoint : IEndpoint<IResult, SubscribeRequest, ShopperContext, ISubscriptionBilling>
{
    public void AddRoute(IEndpointRouteBuilder app)
    {
        app.MapPost("api/subscriptions", HandleAsync)
            .RequireAuthorization(new AuthorizeAttribute { AuthenticationSchemes = JwtBearerDefaults.AuthenticationScheme })
            .Produces<SubscribeResponse>(StatusCodes.Status201Created)
            .Produces<SubscribeResponse>()
            .ProducesProblem(StatusCodes.Status400BadRequest)
            .ProducesProblem(StatusCodes.Status409Conflict)
            .ProducesProblem(StatusCodes.Status422UnprocessableEntity)
            .WithTags("SubscriptionEndpoints");
    }

    public async Task<IResult> HandleAsync(SubscribeRequest request, [AsParameters] ShopperContext shopper, ISubscriptionBilling billing)
    {
        if (string.IsNullOrWhiteSpace(request.ProductHandle))
            return Results.Problem(statusCode: 400, title: "A product handle is required.");

        var user = await shopper.GetUserAsync();
        if (user == null) return Results.Unauthorized();
        if (string.IsNullOrWhiteSpace(user.Email))
            return Results.Problem(statusCode: 422, title: "Your account needs a billing email address.");

        var enrollment = await billing.SubscribeAsync(user.Id, user.Email, request.ProductHandle, shopper.HttpContext.RequestAborted);
        var response = new SubscribeResponse(request.CorrelationId(), enrollment.Subscription);
        return enrollment.Created ? Results.Created("/api/my-subscriptions", response) : Results.Ok(response);
    }
}
