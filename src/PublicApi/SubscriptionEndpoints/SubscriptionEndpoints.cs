using System.Collections.Generic;
using System.Text.Json.Serialization;
using System.Threading.Tasks;
using Microsoft.AspNetCore.Authentication.JwtBearer;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Routing;
using Microsoft.eShopWeb.PublicApi.Subscriptions;
using MinimalApi.Endpoint;

namespace Microsoft.eShopWeb.PublicApi.SubscriptionEndpoints;

[JsonUnmappedMemberHandling(JsonUnmappedMemberHandling.Disallow)]
public sealed class SubscribeRequest : BaseRequest
{
    public string PlanHandle { get; init; } = "";
}

public sealed class PlansResponse(IReadOnlyList<SubscriptionPlan> plans) : BaseResponse
{
    public IReadOnlyList<SubscriptionPlan> Plans { get; } = plans;
}

public sealed class SubscribeResponse(SubscribeRequest request, SubscriptionDetails subscription) : BaseResponse(request.CorrelationId())
{
    public SubscriptionDetails Subscription { get; } = subscription;
}

public sealed class MySubscriptionsResponse(IReadOnlyList<SubscriptionDetails> subscriptions) : BaseResponse
{
    public IReadOnlyList<SubscriptionDetails> Subscriptions { get; } = subscriptions;
}

internal sealed class SubscriptionPlansEndpoint : IEndpoint<IResult, HttpContext, BillingRequest>
{
    public void AddRoute(IEndpointRouteBuilder app) => app.MapGet("api/subscription-plans", HandleAsync)
        .RequireAuthorization(new AuthorizeAttribute { AuthenticationSchemes = JwtBearerDefaults.AuthenticationScheme })
        .Produces<PlansResponse>().WithTags("Subscriptions");

    public Task<IResult> HandleAsync(HttpContext context, BillingRequest billing) =>
        billing.RunAsync(context, async (service, _, ct) => Results.Ok(new PlansResponse(await service.PlansAsync(ct))));
}

internal sealed class SubscribeEndpoint : IEndpoint<IResult, SubscribeRequest, HttpContext, BillingRequest>
{
    public void AddRoute(IEndpointRouteBuilder app) => app.MapPost("api/subscriptions", HandleAsync)
        .RequireAuthorization(new AuthorizeAttribute { AuthenticationSchemes = JwtBearerDefaults.AuthenticationScheme })
        .Produces<SubscribeResponse>(201).Produces<SubscribeResponse>().ProducesProblem(400).ProducesProblem(409)
        .WithTags("Subscriptions");

    public Task<IResult> HandleAsync(SubscribeRequest request, HttpContext context, BillingRequest billing) =>
        billing.RunAsync(context, async (service, user, ct) =>
        {
            var (subscription, created) = await service.SubscribeAsync(user, request.PlanHandle, ct);
            var response = new SubscribeResponse(request, subscription);
            return created ? Results.Created("/api/my-subscriptions", response) : Results.Ok(response);
        });
}

internal sealed class MySubscriptionsEndpoint : IEndpoint<IResult, HttpContext, BillingRequest>
{
    public void AddRoute(IEndpointRouteBuilder app) => app.MapGet("api/my-subscriptions", HandleAsync)
        .RequireAuthorization(new AuthorizeAttribute { AuthenticationSchemes = JwtBearerDefaults.AuthenticationScheme })
        .Produces<MySubscriptionsResponse>().WithTags("Subscriptions");

    public Task<IResult> HandleAsync(HttpContext context, BillingRequest billing) =>
        billing.RunAsync(context, async (service, user, ct) =>
            Results.Ok(new MySubscriptionsResponse(await service.MineAsync(user, ct))));
}
