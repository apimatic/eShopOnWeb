using System.Collections.Generic;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Identity;
using Microsoft.AspNetCore.Routing;
using Microsoft.eShopWeb.ApplicationCore.Interfaces;
using Microsoft.eShopWeb.Infrastructure.Identity;
using MinimalApi.Endpoint;

namespace Microsoft.eShopWeb.PublicApi.SubscriptionEndpoints;

public record SubscriptionPlansResponse(IReadOnlyList<SubscriptionPlan> Plans);
public record MySubscriptionsResponse(IReadOnlyList<Subscription> Subscriptions);
public record SubscribeRequest(string? ProductHandle);

public sealed class SubscriptionPlansEndpoint : IEndpoint<IResult, ISubscriptionBilling, CancellationToken>
{
    public void AddRoute(IEndpointRouteBuilder app) =>
        app.MapGet("api/subscription-plans", HandleAsync)
            .WithBillingDefaults()
            .Produces<SubscriptionPlansResponse>();

    public async Task<IResult> HandleAsync(ISubscriptionBilling billing, CancellationToken cancellationToken)
    {
        var plans = await billing.GetPlansAsync(cancellationToken);
        return Results.Ok(new SubscriptionPlansResponse(plans));
    }
}

public sealed class SubscribeEndpoint : IEndpoint<IResult, SubscribeRequest, SubscriptionAccount>
{
    public void AddRoute(IEndpointRouteBuilder app) =>
        app.MapPost("api/subscriptions", HandleAsync)
            .WithBillingDefaults()
            .Produces<Enrollment>(StatusCodes.Status201Created)
            .Produces<Enrollment>()
            .ProducesProblem(400)
            .ProducesProblem(404)
            .ProducesProblem(422);

    public async Task<IResult> HandleAsync(SubscribeRequest request, [AsParameters] SubscriptionAccount account)
    {
        if (string.IsNullOrWhiteSpace(request.ProductHandle))
        {
            return Results.Problem(statusCode: 400, title: "Choose a productHandle from the available plans.");
        }

        var user = await account.FindUserAsync();
        if (user == null)
        {
            return Results.Unauthorized();
        }
        if (string.IsNullOrWhiteSpace(user.Email))
        {
            return Results.Problem(statusCode: 422, title: "An account email is required to subscribe.");
        }

        var enrollment = await account.Billing.SubscribeAsync(user.Id, user.Email, request.ProductHandle.Trim(),
            account.Http.RequestAborted);
        if (enrollment == null)
        {
            return Results.Problem(statusCode: 404, title: "This plan is unavailable.");
        }

        return enrollment.Created ? Results.Created("/api/my-subscriptions", enrollment) : Results.Ok(enrollment);
    }
}

public sealed class MySubscriptionsEndpoint : IEndpoint<IResult, SubscriptionAccount>
{
    public void AddRoute(IEndpointRouteBuilder app) =>
        app.MapGet("api/my-subscriptions", HandleAsync)
            .WithBillingDefaults()
            .Produces<MySubscriptionsResponse>();

    public async Task<IResult> HandleAsync([AsParameters] SubscriptionAccount account)
    {
        var user = await account.FindUserAsync();
        if (user == null)
        {
            return Results.Unauthorized();
        }

        var subscriptions = await account.Billing.GetSubscriptionsAsync(user.Id, account.Http.RequestAborted);
        return Results.Ok(new MySubscriptionsResponse(subscriptions));
    }
}

public sealed record SubscriptionAccount(HttpContext Http, UserManager<ApplicationUser> Users, ISubscriptionBilling Billing)
{
    public Task<ApplicationUser?> FindUserAsync()
    {
        if (Users.GetUserId(Http.User) != null)
        {
            return Users.GetUserAsync(Http.User);
        }
        // Previously issued PublicApi tokens only carry the Identity username.
        return Http.User.Identity?.Name is string name
            ? Users.FindByNameAsync(name) : Task.FromResult<ApplicationUser?>(null);
    }
}
