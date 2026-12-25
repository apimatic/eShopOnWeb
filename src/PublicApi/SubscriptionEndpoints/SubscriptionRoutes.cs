using System;
using System.Data.Common;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.AspNetCore.Authentication.JwtBearer;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Identity;
using Microsoft.AspNetCore.Routing;
using Microsoft.EntityFrameworkCore;
using Microsoft.eShopWeb.Infrastructure.Identity;
using Microsoft.Extensions.Logging;

namespace Microsoft.eShopWeb.PublicApi.SubscriptionEndpoints;

public sealed record SubscribeRequest(string? PlanHandle);

internal static class SubscriptionRoutes
{
    private const string AccountRoute = "/api/my-subscriptions";
    private const string Tag = "SubscriptionEndpoints";
    private static readonly AuthorizeAttribute Bearer = new() { AuthenticationSchemes = JwtBearerDefaults.AuthenticationScheme };

    internal static void MapSubscriptionEndpoints(this IEndpointRouteBuilder app)
    {
        app.MapGet("/api/subscription-plans", (HttpContext context, UserManager<ApplicationUser> users, SubscriptionBilling billing,
            ILogger<SubscriptionBilling> logger, CancellationToken ct) => RunAsync(context, users, logger, ct,
                async (_, token) => Results.Ok(await billing.ListPlansAsync(token))))
            .RequireAuthorization(Bearer).WithTags(Tag).Produces<SubscriptionPlanList>();

        app.MapPost("/api/subscriptions", (SubscribeRequest request, HttpContext context, UserManager<ApplicationUser> users,
            SubscriptionBilling billing, ILogger<SubscriptionBilling> logger, CancellationToken ct) => RunAsync(context, users, logger, ct,
                async (user, token) =>
                {
                    if (!MaxioSettings.IsHandle(request.PlanHandle)) return Results.Problem("A valid planHandle is required.", statusCode: 400);
                    var enrollment = await billing.SubscribeAsync(user, request.PlanHandle!, token);
                    if (enrollment.Subscription is null)
                    {
                        context.Response.Headers.RetryAfter = "5";
                        return Results.Accepted(AccountRoute, new { reconciliationPending = true });
                    }
                    return enrollment.Created ? Results.Created(AccountRoute, enrollment.Subscription) : Results.Ok(enrollment.Subscription);
                }))
            .RequireAuthorization(Bearer).WithTags(Tag).Produces<ShopperSubscription>(201).Produces<ShopperSubscription>();

        app.MapGet(AccountRoute, (HttpContext context, UserManager<ApplicationUser> users, SubscriptionBilling billing,
            ILogger<SubscriptionBilling> logger, CancellationToken ct) => RunAsync(context, users, logger, ct,
                async (user, token) => Results.Ok(await billing.GetAccountAsync(user.Id, token))))
            .RequireAuthorization(Bearer).WithTags(Tag).Produces<ShopperSubscriptionList>();
    }

    private static async Task<IResult> RunAsync(HttpContext context, UserManager<ApplicationUser> users,
        ILogger<SubscriptionBilling> logger, CancellationToken ct, Func<ApplicationUser, CancellationToken, Task<IResult>> run)
    {
        context.Response.Headers.CacheControl = "no-store";
        using var deadline = BillingDeadline.Start(ct);
        try
        {
            var user = await users.GetUserAsync(context.User);
            return user is null ? Results.Forbid(authenticationSchemes: [JwtBearerDefaults.AuthenticationScheme]) : await run(user, deadline.Token);
        }
        catch (BillingUnavailable ex)
        {
            return Results.Problem(ex.Message, statusCode: ex.Status);
        }
        catch (OperationCanceledException) when (!ct.IsCancellationRequested)
        {
            return Results.Problem("Subscription billing timed out.", statusCode: 503);
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested) { return Results.Empty; }
        catch (Exception ex) when (ex is DbException or DbUpdateException)
        {
            logger.LogError("Subscription billing storage failed ({ErrorType})", ex.GetType().Name);
            return Results.Problem("Subscription billing storage is temporarily unavailable.", statusCode: 503);
        }
    }
}
