using System.Threading.Tasks;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Routing;
using MinimalApi.Endpoint;

namespace Microsoft.eShopWeb.PublicApi.Subscriptions;

public sealed class SubscriptionPlansEndpoint : IEndpoint<IResult, HttpContext, SubscriptionService>
{
    public void AddRoute(IEndpointRouteBuilder app) => app.MapGet("api/subscription-plans",
        (HttpContext context, SubscriptionService service) => HandleAsync(context, service))
        .RequireAuthorization().WithTags("Subscriptions");
    public Task<IResult> HandleAsync(HttpContext context, SubscriptionService service) => service.Plans(context.User, context.RequestAborted);
}

public sealed class SubscribeEndpoint : IEndpoint<IResult, HttpContext, SubscribeRequest, SubscriptionService>
{
    public void AddRoute(IEndpointRouteBuilder app) => app.MapPost("api/subscriptions",
        (HttpContext context, SubscribeRequest request, SubscriptionService service) => HandleAsync(context, request, service))
        .RequireAuthorization().WithTags("Subscriptions");
    public Task<IResult> HandleAsync(HttpContext context, SubscribeRequest request, SubscriptionService service) => service.Subscribe(context.User, request, context.RequestAborted);
}

public sealed class MySubscriptionsEndpoint : IEndpoint<IResult, HttpContext, SubscriptionService>
{
    public void AddRoute(IEndpointRouteBuilder app) => app.MapGet("api/my-subscriptions",
        (HttpContext context, SubscriptionService service) => HandleAsync(context, service))
        .RequireAuthorization().WithTags("Subscriptions");
    public Task<IResult> HandleAsync(HttpContext context, SubscriptionService service) => service.Mine(context.User, context.RequestAborted);
}
