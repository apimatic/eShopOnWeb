using System.Threading.Tasks;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Routing;
using MinimalApi.Endpoint;

namespace Microsoft.eShopWeb.PublicApi.SubscriptionEndpoints;

public sealed class SubscriptionPlansEndpoint : IEndpoint<IResult, HttpContext, ISubscriptionService>
{
    public void AddRoute(IEndpointRouteBuilder app) =>
        app.MapGet("api/subscription-plans", (HttpContext context, ISubscriptionService service) => HandleAsync(context, service))
            .ForShopper().Produces<SubscriptionPlansResponse>();

    public Task<IResult> HandleAsync(HttpContext context, ISubscriptionService service) =>
        service.ListPlansAsync(context.RequestAborted);
}

public sealed class SubscribeEndpoint : IEndpoint<IResult, SubscribeRequest, HttpContext, ISubscriptionService>
{
    public void AddRoute(IEndpointRouteBuilder app) =>
        app.MapPost("api/subscriptions", (SubscribeRequest request, HttpContext context, ISubscriptionService service) => HandleAsync(request, context, service))
            .ForShopper().Produces<SubscribeResponse>().ProducesValidationProblem()
            .ProducesProblem(409).ProducesProblem(422);

    public Task<IResult> HandleAsync(SubscribeRequest request, HttpContext context, ISubscriptionService service) =>
        service.SubscribeAsync(context.User, request, context.RequestAborted);
}

public sealed class MySubscriptionsEndpoint : IEndpoint<IResult, HttpContext, ISubscriptionService>
{
    public void AddRoute(IEndpointRouteBuilder app) =>
        app.MapGet("api/my-subscriptions", (HttpContext context, ISubscriptionService service) => HandleAsync(context, service))
            .ForShopper().Produces<MySubscriptionsResponse>();

    public Task<IResult> HandleAsync(HttpContext context, ISubscriptionService service) =>
        service.ListMineAsync(context.User, context.RequestAborted);
}
