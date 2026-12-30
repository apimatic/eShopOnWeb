using System.Security.Claims;
using System.Threading.Tasks;
using Microsoft.AspNetCore.Authentication.JwtBearer;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Routing;
using Microsoft.eShopWeb.PublicApi.MaxioBilling;
using MinimalApi.Endpoint;

namespace Microsoft.eShopWeb.PublicApi.SubscriptionEndpoints;

public sealed class CreateSubscriptionEndpoint : IEndpoint<IResult, CreateSubscriptionEndpointRequest, MaxioSubscriptionService>
{
    public void AddRoute(IEndpointRouteBuilder app)
    {
        app.MapPost("api/subscriptions", async (CreateSubscriptionBody body, HttpContext context, MaxioSubscriptionService service) =>
                await HandleAsync(
                    new CreateSubscriptionEndpointRequest(
                        body.PlanHandle,
                        context.User.FindFirstValue(ClaimTypes.NameIdentifier),
                        context.RequestAborted),
                    service))
            .RequireAuthorization(new AuthorizeAttribute { AuthenticationSchemes = JwtBearerDefaults.AuthenticationScheme })
            .Produces<MySubscriptionDto>(StatusCodes.Status200OK)
            .Produces<MySubscriptionDto>(StatusCodes.Status201Created)
            .Produces(StatusCodes.Status202Accepted)
            .Produces(StatusCodes.Status400BadRequest)
            .Produces(StatusCodes.Status401Unauthorized)
            .Produces(StatusCodes.Status422UnprocessableEntity)
            .ProducesProblem(StatusCodes.Status502BadGateway)
            .WithTags("SubscriptionEndpoints");
    }

    public async Task<IResult> HandleAsync(CreateSubscriptionEndpointRequest request, MaxioSubscriptionService service)
    {
        try
        {
            var result = await service.SubscribeAsync(request.UserId, request.PlanHandle, request.CancellationToken);
            return result.WasCreated
                ? Results.Created("/api/my-subscriptions", result.Subscription)
                : Results.Ok(result.Subscription);
        }
        catch (SubscriptionFlowException exception)
        {
            return SubscriptionEndpointErrors.ToResult(exception);
        }
    }
}
