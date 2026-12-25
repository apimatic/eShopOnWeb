using System.Threading.Tasks;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Routing;
using Microsoft.eShopWeb.ApplicationCore.Billing;
using MinimalApi.Endpoint;

namespace Microsoft.eShopWeb.PublicApi.SubscriptionEndpoints;

public class SubscribeEndpoint : IEndpoint<IResult, SubscribeRequest, HttpContext, ISubscriptionService>
{
    private const string Account = "/api/my-subscriptions";

    public void AddRoute(IEndpointRouteBuilder app) => app.MapPost("api/subscriptions", HandleAsync)
        .ForShopper().Produces<SubscribeResponse>().Produces<SubscribeResponse>(201).Produces(202).Produces(400);

    public async Task<IResult> HandleAsync(SubscribeRequest request, HttpContext context, ISubscriptionService billing)
    {
        if (string.IsNullOrWhiteSpace(request.ProductHandle) || request.ProductHandle.Length > 255)
            return Results.BadRequest(new { message = "A productHandle is required." });

        var result = await billing.SubscribeAsync(context.Shopper(), request.ProductHandle, context.RequestAborted);
        if (result.Subscription == null)
            return Results.Accepted(Account, new { pending = true, correlationId = request.CorrelationId() });

        var response = new SubscribeResponse(request.CorrelationId(), result.Subscription);
        return result.Created ? Results.Created(Account, response) : Results.Ok(response);
    }
}
