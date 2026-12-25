using System;
using System.Threading.Tasks;
using Microsoft.AspNetCore.Authentication.JwtBearer;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Routing;
using Microsoft.eShopWeb.ApplicationCore.Interfaces;
using MinimalApi.Endpoint;

namespace Microsoft.eShopWeb.PublicApi.SubscriptionEndpoints;

public sealed class ListSubscriptionPlansEndpoint : IEndpoint<IResult, ShopperBilling>
{
    public void AddRoute(IEndpointRouteBuilder app) => app.MapGet("api/subscription-plans",
        [Authorize(AuthenticationSchemes = JwtBearerDefaults.AuthenticationScheme)] (ShopperBilling billing) => HandleAsync(billing))
        .Produces<PlanCatalog>().WithTags("SubscriptionEndpoints");

    public Task<IResult> HandleAsync(ShopperBilling billing) => billing.ExecuteAsync(async (_, service, ct) =>
        Results.Ok(await service.ListPlansAsync(ct)));
}

public sealed class MySubscriptionsEndpoint : IEndpoint<IResult, ShopperBilling>
{
    public void AddRoute(IEndpointRouteBuilder app) => app.MapGet("api/my-subscriptions",
        [Authorize(AuthenticationSchemes = JwtBearerDefaults.AuthenticationScheme)] (ShopperBilling billing) => HandleAsync(billing))
        .Produces<SubscriptionAccount>().WithTags("SubscriptionEndpoints");

    public Task<IResult> HandleAsync(ShopperBilling billing) => billing.ExecuteAsync(async (user, service, ct) =>
        Results.Ok(await service.GetAccountAsync(user.Id, ct)));
}

public sealed class SubscribeRequest : BaseRequest
{
    public string? ProductHandle { get; init; }
}

public sealed class SubscribeEndpoint : IEndpoint<IResult, SubscribeRequest, ShopperBilling>
{
    public void AddRoute(IEndpointRouteBuilder app) => app.MapPost("api/subscriptions",
        [Authorize(AuthenticationSchemes = JwtBearerDefaults.AuthenticationScheme)] (SubscribeRequest request, ShopperBilling billing) =>
            HandleAsync(request, billing))
        .Produces<Enrollment>(201).Produces<Enrollment>().Produces(202).ProducesProblem(400).ProducesProblem(422)
        .WithTags("SubscriptionEndpoints");

    public Task<IResult> HandleAsync(SubscribeRequest request, ShopperBilling billing) => billing.ExecuteAsync(async (user, service, ct) =>
    {
        if (string.IsNullOrWhiteSpace(request.ProductHandle)) return Results.Problem(statusCode: 400, title: "product_handle_required");
        if (string.IsNullOrWhiteSpace(user.Email)) return Results.Problem(statusCode: 422, title: "account_email_required");
        var result = await service.SubscribeAsync(user.Id, user.Email, request.ProductHandle, ct);
        if (result.Pending) return Results.Accepted("/api/my-subscriptions", new { pending = true, correlationId = request.CorrelationId() });
        return result.Created ? Results.Created("/api/my-subscriptions", result) : Results.Ok(result);
    });
}
