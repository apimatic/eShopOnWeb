using System;
using System.Security.Claims;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.AspNetCore.Authentication.JwtBearer;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Identity;
using Microsoft.AspNetCore.Routing;
using Microsoft.eShopWeb.Infrastructure.Identity;
using Microsoft.eShopWeb.PublicApi.Billing;
using MinimalApi.Endpoint;

namespace Microsoft.eShopWeb.PublicApi.SubscriptionEndpoints;

// Keep discovery and route registration alongside the PublicApi's other IEndpoint implementations.
public sealed class SubscriptionEndpoints : IEndpoint
{
    public void AddRoute(IEndpointRouteBuilder app)
    {
        var routes = app.MapGroup("/api")
            .WithTags("Subscriptions")
            .RequireAuthorization(new AuthorizeAttribute { AuthenticationSchemes = JwtBearerDefaults.AuthenticationScheme })
            .AddEndpointFilter((context, next) =>
            {
                context.HttpContext.Response.Headers.CacheControl = "no-store";
                return next(context);
            });

        routes.MapGet("/subscription-plans", ListPlansAsync)
            .Produces<SubscriptionPlansResponse>()
            .ProducesProblem(502).ProducesProblem(503);
        routes.MapPost("/subscriptions", SubscribeAsync)
            .Produces<SubscriptionDto>().Produces<SubscriptionDto>(201).Produces<SubscriptionDto>(202)
            .ProducesProblem(400).ProducesProblem(404).ProducesProblem(422).ProducesProblem(502).ProducesProblem(503);
        routes.MapGet("/my-subscriptions", ListMineAsync)
            .Produces<MySubscriptionsResponse>()
            .ProducesProblem(502).ProducesProblem(503);
    }

    private static Task<IResult> ListPlansAsync(SubscriptionBilling billing, CancellationToken ct) =>
        BillingResultAsync(async () => Results.Ok(await billing.ListPlansAsync(ct)));

    private static async Task<IResult> SubscribeAsync(SubscribeRequest request, ClaimsPrincipal principal,
        UserManager<ApplicationUser> users, SubscriptionBilling billing, CancellationToken ct)
    {
        var user = await users.GetUserAsync(principal);
        if (user is null) return Results.Unauthorized();
        var handle = request.PlanHandle?.Trim();
        if (string.IsNullOrEmpty(handle) || handle.Length > 255)
            return Results.Problem("Supply a planHandle from the subscription plans endpoint.", statusCode: 400);

        return await BillingResultAsync(async () =>
        {
            var result = await billing.SubscribeAsync(user, handle, ct);
            if (result is null) return Results.Problem("That plan is not available for signup.", statusCode: 404);
            var (subscription, created) = result.Value;
            if (subscription.State == "pending") return Results.Accepted("/api/my-subscriptions", subscription);
            return created ? Results.Json(subscription, statusCode: 201) : Results.Ok(subscription);
        });
    }

    private static async Task<IResult> ListMineAsync(ClaimsPrincipal principal, UserManager<ApplicationUser> users,
        SubscriptionBilling billing, CancellationToken ct)
    {
        var user = await users.GetUserAsync(principal);
        if (user is null) return Results.Unauthorized();
        return await BillingResultAsync(async () => Results.Ok(await billing.ListMineAsync(user.Id, ct)));
    }

    private static async Task<IResult> BillingResultAsync(Func<Task<IResult>> execute)
    {
        try
        {
            return await execute();
        }
        catch (MaxioException ex)
        {
            return Results.Problem(ex.Message, statusCode: ex.StatusCode);
        }
    }
}
