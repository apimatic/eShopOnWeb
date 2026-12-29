using System.Threading.Tasks;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Routing;
using Microsoft.eShopWeb.PublicApi.Billing;
using MinimalApi.Endpoint;

namespace Microsoft.eShopWeb.PublicApi.SubscriptionEndpoints;

public sealed record SubscribeRequest(string? ProductHandle);

public sealed class SubscribeEndpoint : IEndpoint<IResult, SubscribeRequest, ISubscriptionService, HttpContext>
{
    public void AddRoute(IEndpointRouteBuilder app)
    {
        app.MapPost("api/subscriptions", HandleAsync)
            .Produces<SubscriptionDetails>().ProducesProblem(409).ProducesProblem(422)
            .ForShopper();
    }

    public async Task<IResult> HandleAsync(SubscribeRequest request, ISubscriptionService service, HttpContext context)
    {
        return Results.Ok(await service.SubscribeAsync(context.User, request.ProductHandle, context.RequestAborted));
    }
}
