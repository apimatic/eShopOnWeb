using System;
using System.Collections.Generic;
using System.Text.Json.Serialization;
using System.Threading.Tasks;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Routing;
using Microsoft.eShopWeb.PublicApi.Billing;
using MinimalApi.Endpoint;

namespace Microsoft.eShopWeb.PublicApi.SubscriptionEndpoints;

[JsonUnmappedMemberHandling(JsonUnmappedMemberHandling.Disallow)]
public sealed class SubscribeRequest : BaseRequest
{
    public string? ProductHandle { get; init; }
}

public sealed class PlansResponse(List<Plan> plans) : BaseResponse
{
    public List<Plan> Plans { get; } = plans;
}

public sealed class MySubscriptionsResponse(List<Enrollment> subscriptions) : BaseResponse
{
    public List<Enrollment> Subscriptions { get; } = subscriptions;
}

public sealed class SubscribeResponse(Guid correlationId, Enrollment subscription) : BaseResponse(correlationId)
{
    public Enrollment Subscription { get; } = subscription;
}

public sealed class SubscriptionPlansEndpoint : IEndpoint<IResult, HttpContext>
{
    public void AddRoute(IEndpointRouteBuilder app) => app.MapGet("api/subscription-plans", (Delegate)HandleAsync)
        .ForShopper().Produces<PlansResponse>();

    public Task<IResult> HandleAsync(HttpContext context) => BillingHttp.RunAsync(context,
        async (service, _, ct) => Results.Ok(new PlansResponse(await service.PlansAsync(ct))));
}

public sealed class MySubscriptionsEndpoint : IEndpoint<IResult, HttpContext>
{
    public void AddRoute(IEndpointRouteBuilder app) => app.MapGet("api/my-subscriptions", (Delegate)HandleAsync)
        .ForShopper().Produces<MySubscriptionsResponse>();

    public Task<IResult> HandleAsync(HttpContext context) => BillingHttp.RunAsync(context,
        async (service, user, ct) => Results.Ok(new MySubscriptionsResponse(await service.MineAsync(user.Id, ct))));
}

public sealed class SubscribeEndpoint : IEndpoint<IResult, SubscribeRequest, HttpContext>
{
    public void AddRoute(IEndpointRouteBuilder app) => app.MapPost("api/subscriptions", HandleAsync)
        .ForShopper().Produces<SubscribeResponse>(201).Produces<SubscribeResponse>()
        .ProducesProblem(400).ProducesProblem(409).ProducesProblem(422);

    public Task<IResult> HandleAsync(SubscribeRequest request, HttpContext context) =>
        BillingHttp.RunAsync(context, async (service, user, ct) =>
        {
            if (string.IsNullOrWhiteSpace(request.ProductHandle))
                return Results.Problem("A productHandle is required.", statusCode: 400);
            if (string.IsNullOrWhiteSpace(user.Email))
                return Results.Problem("An account email is required for billing.", statusCode: 422);

            if (await service.SubscribeAsync(user, request.ProductHandle, ct) is not { } result)
                return Results.Problem("Choose a plan from /api/subscription-plans.", statusCode: 400);

            var response = new SubscribeResponse(request.CorrelationId(), result.Value);
            return result.Created ? Results.Created("/api/my-subscriptions", response) : Results.Ok(response);
        });
}
