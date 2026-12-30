using System.Threading.Tasks;
using Microsoft.AspNetCore.Authentication.JwtBearer;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Routing;
using Microsoft.eShopWeb.PublicApi.MaxioBilling;
using MinimalApi.Endpoint;

namespace Microsoft.eShopWeb.PublicApi.SubscriptionEndpoints;

public sealed class SubscriptionPlansListEndpoint : IEndpoint<IResult, SubscriptionPlansEndpointRequest, MaxioSubscriptionService>
{
    public void AddRoute(IEndpointRouteBuilder app)
    {
        app.MapGet("api/subscription-plans", async (HttpContext context, MaxioSubscriptionService service) =>
                await HandleAsync(new SubscriptionPlansEndpointRequest(context.RequestAborted), service))
            .RequireAuthorization(new AuthorizeAttribute { AuthenticationSchemes = JwtBearerDefaults.AuthenticationScheme })
            .Produces<SubscriptionPlansResponse>()
            .Produces(StatusCodes.Status401Unauthorized)
            .ProducesProblem(StatusCodes.Status502BadGateway)
            .WithTags("SubscriptionEndpoints");
    }

    public async Task<IResult> HandleAsync(SubscriptionPlansEndpointRequest request, MaxioSubscriptionService service)
    {
        try
        {
            return Results.Ok(await service.GetPlansAsync(request.CancellationToken));
        }
        catch (SubscriptionFlowException exception)
        {
            return SubscriptionEndpointErrors.ToResult(exception);
        }
    }
}
