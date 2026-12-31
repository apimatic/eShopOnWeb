using System.Threading.Tasks;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Routing;
using MinimalApi.Endpoint;

namespace Microsoft.eShopWeb.PublicApi.SubscriptionEndpoints;

public sealed class ListPlansEndpoint : IEndpoint<IResult, HttpContext, SubscriptionService>
{
    public void AddRoute(IEndpointRouteBuilder app) =>
        app.MapGet("api/subscription-plans", HandleAsync)
            .ForShopper().Produces<ListPlansResponse>();

    public async Task<IResult> HandleAsync(HttpContext context, SubscriptionService billing) =>
        Results.Ok(await billing.PlansAsync(context.RequestAborted));
}

public sealed class SubscribeEndpoint : IEndpoint<IResult, SubscribeRequest, HttpContext, SubscriptionService>
{
    public void AddRoute(IEndpointRouteBuilder app) =>
        app.MapPost("api/subscriptions", HandleAsync)
            .ForShopper().Produces<SubscribeResponse>(201).Produces<SubscribeResponse>()
            .Produces(202).ProducesProblem(400).ProducesProblem(422);

    public async Task<IResult> HandleAsync(SubscribeRequest request, HttpContext context, SubscriptionService billing)
    {
        var (subscription, created) = await billing.SubscribeAsync(context.User, request.ProductHandle,
            context.RequestAborted);
        var response = new SubscribeResponse(subscription);
        return created ? Results.Created("/api/my-subscriptions", response) : Results.Ok(response);
    }
}

public sealed class MySubscriptionsEndpoint : IEndpoint<IResult, HttpContext, SubscriptionService>
{
    public void AddRoute(IEndpointRouteBuilder app) =>
        app.MapGet("api/my-subscriptions", HandleAsync)
            .ForShopper().Produces<MySubscriptionsResponse>();

    public async Task<IResult> HandleAsync(HttpContext context, SubscriptionService billing) =>
        Results.Ok(await billing.MineAsync(context.User, context.RequestAborted));
}
