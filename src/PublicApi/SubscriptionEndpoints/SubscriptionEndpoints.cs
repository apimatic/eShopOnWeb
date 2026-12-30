using System.Threading.Tasks;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Routing;
using MinimalApi.Endpoint;

namespace Microsoft.eShopWeb.PublicApi.SubscriptionEndpoints;

public sealed class SubscriptionPlansEndpoint : IEndpoint<IResult, HttpContext>
{
    public void AddRoute(IEndpointRouteBuilder app) =>
        app.MapGet("api/subscription-plans", (System.Func<HttpContext, Task<IResult>>)HandleAsync)
            .AsBillingEndpoint().Produces<SubscriptionPlansResponse>();

    public Task<IResult> HandleAsync(HttpContext context) =>
        BillingEndpoint.RunAsync(context, async (_, service, ct) =>
            Results.Ok(new SubscriptionPlansResponse(await service.GetPlansAsync(ct))));
}

public sealed class SubscribeEndpoint : IEndpoint<IResult, SubscribeRequest, HttpContext>
{
    public void AddRoute(IEndpointRouteBuilder app) =>
        app.MapPost("api/subscriptions", HandleAsync)
            .AsBillingEndpoint().Produces<SubscriptionDetails>(201).Produces<SubscriptionDetails>()
            .ProducesProblem(400).ProducesProblem(409).ProducesProblem(422);

    public Task<IResult> HandleAsync(SubscribeRequest request, HttpContext context) =>
        BillingEndpoint.RunAsync(context, async (user, service, ct) =>
        {
            if (string.IsNullOrWhiteSpace(request.ProductHandle))
                return Results.Problem("Choose a productHandle from the available plans.", statusCode: 400);
            if (string.IsNullOrWhiteSpace(user.Email))
                return Results.Problem("Your account needs a billing email address.", statusCode: 422);

            var (subscription, created) = await service.SubscribeAsync(user, request.ProductHandle, ct);
            if (subscription == null)
                return Results.Problem("This plan is unavailable.", statusCode: 400);

            return created ? Results.Created("/api/my-subscriptions", subscription) : Results.Ok(subscription);
        });
}

public sealed class MySubscriptionsEndpoint : IEndpoint<IResult, HttpContext>
{
    public void AddRoute(IEndpointRouteBuilder app) =>
        app.MapGet("api/my-subscriptions", (System.Func<HttpContext, Task<IResult>>)HandleAsync)
            .AsBillingEndpoint().Produces<MySubscriptionsResponse>();

    public Task<IResult> HandleAsync(HttpContext context) =>
        BillingEndpoint.RunAsync(context, async (user, service, ct) =>
            Results.Ok(new MySubscriptionsResponse(await service.GetSubscriptionsAsync(user.Id, ct))));
}
