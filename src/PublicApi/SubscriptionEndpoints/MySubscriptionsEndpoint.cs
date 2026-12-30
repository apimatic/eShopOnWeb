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

public sealed class MySubscriptionsEndpoint : IEndpoint<IResult, MySubscriptionsEndpointRequest, MaxioSubscriptionService>
{
    public void AddRoute(IEndpointRouteBuilder app)
    {
        app.MapGet("api/my-subscriptions", async (HttpContext context, MaxioSubscriptionService service) =>
                await HandleAsync(
                    new MySubscriptionsEndpointRequest(
                        context.User.FindFirstValue(ClaimTypes.NameIdentifier),
                        context.RequestAborted),
                    service))
            .RequireAuthorization(new AuthorizeAttribute { AuthenticationSchemes = JwtBearerDefaults.AuthenticationScheme })
            .Produces<MySubscriptionsResponse>()
            .Produces(StatusCodes.Status401Unauthorized)
            .ProducesProblem(StatusCodes.Status502BadGateway)
            .WithTags("SubscriptionEndpoints");
    }

    public async Task<IResult> HandleAsync(MySubscriptionsEndpointRequest request, MaxioSubscriptionService service)
    {
        try
        {
            return Results.Ok(await service.GetMySubscriptionsAsync(request.UserId, request.CancellationToken));
        }
        catch (SubscriptionFlowException exception)
        {
            return SubscriptionEndpointErrors.ToResult(exception);
        }
    }
}
