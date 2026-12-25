using System;
using System.Data.Common;
using System.Security.Claims;
using System.Text.RegularExpressions;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Identity;
using Microsoft.AspNetCore.Routing;
using Microsoft.EntityFrameworkCore;
using Microsoft.eShopWeb.Infrastructure.Identity;
using Microsoft.eShopWeb.PublicApi.Subscriptions;
using Microsoft.Extensions.Logging;
using MinimalApi.Endpoint;

namespace Microsoft.eShopWeb.PublicApi.SubscriptionEndpoints;

public sealed class SubscriptionEndpoints : IEndpoint
{
    internal const string Policy = "SubscriptionShopper";

    public void AddRoute(IEndpointRouteBuilder app)
    {
        var routes = app.MapGroup("/api").WithTags("Subscriptions").RequireAuthorization(Policy);

        routes.MapGet("/subscription-plans", (SubscriptionBilling billing, ILogger<SubscriptionEndpoints> log, HttpContext context) =>
                ExecuteAsync(context, log, () => billing.ListPlansAsync(context.RequestAborted)))
            .Produces<SubscriptionPlansResponse>().ProducesProblem(502).ProducesProblem(503);

        routes.MapPost("/subscriptions", (SubscribeRequest request, ClaimsPrincipal principal, UserManager<ApplicationUser> users,
                SubscriptionBilling billing, ILogger<SubscriptionEndpoints> log, HttpContext context) =>
                ExecuteForUserAsync(context, log, users, principal, async (user, ct) =>
                {
                    if (request.PlanHandle is not { Length: > 0 and <= 255 } handle || !Regex.IsMatch(handle, @"\A[A-Za-z0-9_-]+\z"))
                        throw new MaxioBillingException(400, "Provide a valid planHandle.");
                    return await billing.SubscribeAsync(user, handle, ct);
                }, subscription => subscription.State == "pending"
                    ? Results.Json(subscription, statusCode: StatusCodes.Status202Accepted) : Results.Ok(subscription)))
            .Produces<ShopperSubscription>().Produces<ShopperSubscription>(StatusCodes.Status202Accepted)
            .ProducesProblem(400).ProducesProblem(404).ProducesProblem(409)
            .ProducesProblem(422).ProducesProblem(502).ProducesProblem(503);

        routes.MapGet("/my-subscriptions", (ClaimsPrincipal principal, UserManager<ApplicationUser> users,
                SubscriptionBilling billing, ILogger<SubscriptionEndpoints> log, HttpContext context) =>
                ExecuteForUserAsync(context, log, users, principal, billing.ListMineAsync))
            .Produces<MySubscriptionsResponse>().ProducesProblem(502).ProducesProblem(503);
    }

    private static Task<IResult> ExecuteAsync<T>(HttpContext context, ILogger log, Func<Task<T>> handler) =>
        ExecuteAsync(context, log, async () => Results.Ok(await handler()));

    private static Task<IResult> ExecuteForUserAsync<T>(HttpContext context, ILogger log, UserManager<ApplicationUser> users,
        ClaimsPrincipal principal, Func<ApplicationUser, CancellationToken, Task<T>> handler, Func<T, IResult>? respond = null) =>
        ExecuteAsync(context, log, async () =>
        {
            var user = await users.GetUserAsync(principal);
            if (user is null)
                return Results.Unauthorized();
            var response = await handler(user, context.RequestAborted);
            return respond is null ? Results.Ok(response) : respond(response);
        });

    private static async Task<IResult> ExecuteAsync(HttpContext context, ILogger log, Func<Task<IResult>> handler)
    {
        context.Response.Headers.CacheControl = "no-store";
        try
        {
            return await handler();
        }
        catch (MaxioBillingException ex)
        {
            if (ex.StatusCode >= 500)
                log.LogWarning("Subscription billing failed with status {StatusCode}; Maxio status {UpstreamStatus}", ex.StatusCode, ex.UpstreamStatus);
            return Results.Problem(statusCode: ex.StatusCode, detail: ex.Message);
        }
        catch (Exception ex) when (ex is DbException or DbUpdateException)
        {
            log.LogError("The subscription endpoints could not access the Identity database.");
            return Results.Problem(statusCode: 503, detail: "The subscription enrollment store is temporarily unavailable.");
        }
    }
}
