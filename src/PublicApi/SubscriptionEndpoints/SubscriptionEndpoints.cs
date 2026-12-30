using System;
using System.Collections.Generic;
using System.Text.Json.Serialization;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.AspNetCore.Authentication.JwtBearer;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Identity;
using Microsoft.AspNetCore.Routing;
using Microsoft.eShopWeb.Infrastructure.Identity;
using Microsoft.eShopWeb.PublicApi.Subscriptions;
using MinimalApi.Endpoint;

namespace Microsoft.eShopWeb.PublicApi.SubscriptionEndpoints;

[JsonUnmappedMemberHandling(JsonUnmappedMemberHandling.Disallow)]
public sealed record SubscribeRequest(string ProductHandle);
public sealed record PlansResponse(IReadOnlyList<SubscriptionPlan> Plans);
public sealed record MySubscriptionsResponse(IReadOnlyList<SubscriptionDto> Subscriptions);
public sealed record SubscribeResponse(SubscriptionDto Subscription);

internal sealed class ListPlansEndpoint : IEndpoint<IResult, SubscriptionService, HttpContext>
{
    public void AddRoute(IEndpointRouteBuilder app) =>
        app.MapGet("api/subscription-plans", HandleAsync)
            .ForShoppers().Produces<PlansResponse>();

    public async Task<IResult> HandleAsync(SubscriptionService billing, HttpContext context) =>
        Results.Ok(new PlansResponse(await billing.ListPlansAsync(context.RequestAborted)));
}

internal sealed class MySubscriptionsEndpoint : IEndpoint<IResult, SubscriptionService, ApplicationUser, CancellationToken>
{
    public void AddRoute(IEndpointRouteBuilder app) =>
        app.MapGet("api/my-subscriptions", async (SubscriptionService billing, UserManager<ApplicationUser> users,
            HttpContext context) =>
        {
            var user = await users.GetUserAsync(context.User);
            return user == null ? Results.Unauthorized() : await HandleAsync(billing, user, context.RequestAborted);
        }).ForShoppers().Produces<MySubscriptionsResponse>();

    public async Task<IResult> HandleAsync(SubscriptionService billing, ApplicationUser user, CancellationToken ct) =>
        Results.Ok(new MySubscriptionsResponse(await billing.MySubscriptionsAsync(user, ct)));
}

internal sealed record Enrollment(SubscribeRequest Request, ApplicationUser User);

internal sealed class SubscribeEndpoint : IEndpoint<IResult, Enrollment, SubscriptionService, CancellationToken>
{
    public void AddRoute(IEndpointRouteBuilder app) =>
        app.MapPost("api/subscriptions", async (SubscribeRequest request, SubscriptionService billing,
            UserManager<ApplicationUser> users, HttpContext context) =>
        {
            var user = await users.GetUserAsync(context.User);
            return user == null ? Results.Unauthorized() : await HandleAsync(new Enrollment(request, user), billing, context.RequestAborted);
        }).ForShoppers().Produces<SubscribeResponse>().ProducesProblem(400).ProducesProblem(409).ProducesProblem(422);

    public async Task<IResult> HandleAsync(Enrollment enrollment, SubscriptionService billing, CancellationToken ct)
    {
        var (request, user) = enrollment;
        if (string.IsNullOrWhiteSpace(request.ProductHandle))
            return Results.Problem(statusCode: 400, title: "A productHandle is required.");
        if (string.IsNullOrWhiteSpace(user.Email))
            return Results.Problem(statusCode: 422, title: "An account email address is required.");

        var subscription = await billing.SubscribeAsync(user, request.ProductHandle, ct);
        return subscription == null
            ? Results.Problem(statusCode: 400, title: "Select an available subscription plan.")
            : Results.Ok(new SubscribeResponse(subscription));
    }
}

internal static class SubscriptionRoutes
{
    public static RouteHandlerBuilder ForShoppers(this RouteHandlerBuilder route) =>
        route.WithTags("SubscriptionEndpoints")
            .RequireAuthorization(new AuthorizeAttribute { AuthenticationSchemes = JwtBearerDefaults.AuthenticationScheme })
            .AddEndpointFilter<BillingFilter>()
            .Produces(401).ProducesProblem(502).ProducesProblem(503).ProducesProblem(504);
}
