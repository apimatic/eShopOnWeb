using System;
using System.Security.Claims;
using System.Threading;
using System.Threading.Tasks;
using MaxioAdvancedBilling.Core.Exceptions;
using Microsoft.AspNetCore.Authentication.JwtBearer;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Identity;
using Microsoft.AspNetCore.Routing;
using Microsoft.eShopWeb.Infrastructure.Identity;
using Microsoft.Extensions.Logging;

namespace Microsoft.eShopWeb.PublicApi.Subscriptions;

public static class SubscriptionEndpoints
{
    public static IEndpointRouteBuilder MapSubscriptionEndpoints(this IEndpointRouteBuilder app)
    {
        var auth = new AuthorizeAttribute { AuthenticationSchemes = JwtBearerDefaults.AuthenticationScheme };
        app.MapGet("/api/subscription-plans", async (HttpContext context, SubscriptionService service, ILoggerFactory logs, int? page) =>
            await ExecuteAsync(context, logs, async ct => Results.Ok(await service.PlansAsync(ct, page ?? 1))))
            .RequireAuthorization(auth).WithTags("Subscriptions");

        app.MapGet("/api/my-subscriptions", async (HttpContext context, SubscriptionService service,
            UserManager<ApplicationUser> users, ILoggerFactory logs, int? page) =>
            await ExecuteAsync(context, logs, async ct =>
            {
                var user = await ResolveUserAsync(context.User, users);
                return user == null ? Results.Unauthorized() : Results.Ok(await service.MySubscriptionsAsync(user, ct, page ?? 1));
            })).RequireAuthorization(auth).WithTags("Subscriptions");

        app.MapPost("/api/subscriptions", async (SubscribeRequest request, HttpContext context, SubscriptionService service,
            UserManager<ApplicationUser> users, ILoggerFactory logs) =>
            await ExecuteAsync(context, logs, async ct =>
            {
                var user = await ResolveUserAsync(context.User, users);
                if (user == null) return Results.Unauthorized();
                var result = await service.SubscribeAsync(user, request, ct);
                if (result.Pending) return Results.Json(new
                {
                    status = "pending",
                    stage = result.PendingStage ?? "subscription",
                    message = result.PendingStage == "customer"
                        ? "Customer creation is being reconciled. No subscription was submitted; retry this signup after reconciliation."
                        : "The subscription is being reconciled; no duplicate signup will be sent."
                }, statusCode: StatusCodes.Status202Accepted);
                return result.Created ? Results.Json(result.Subscription, statusCode: StatusCodes.Status201Created) : Results.Ok(result.Subscription);
            })).RequireAuthorization(auth).WithTags("Subscriptions");
        return app;
    }

    private static Task<ApplicationUser?> ResolveUserAsync(ClaimsPrincipal principal, UserManager<ApplicationUser> users) =>
        principal.FindFirstValue(ClaimTypes.NameIdentifier) is string id ? users.FindByIdAsync(id) : Task.FromResult<ApplicationUser?>(null);

    private static async Task<IResult> ExecuteAsync(HttpContext context, ILoggerFactory loggerFactory, Func<CancellationToken, Task<IResult>> operation)
    {
        using var budget = CancellationTokenSource.CreateLinkedTokenSource(context.RequestAborted);
        budget.CancelAfter(TimeSpan.FromSeconds(20));
        try { return await operation(budget.Token); }
        catch (SubscriptionInputException ex) { return Results.BadRequest(new { error = ex.Message }); }
        catch (SubscriptionTermsChangedException) { return Results.Conflict(new { error = "Plan terms changed. Review the latest price and interval before subscribing." }); }
        catch (BillingUnavailableException ex) { return Results.Json(new { error = ex.Message }, statusCode: 503); }
        catch (OperationCanceledException) { return Results.Json(new { error = "The billing request timed out or was cancelled." }, statusCode: 504); }
        catch (ApiException ex)
        {
            loggerFactory.CreateLogger("SubscriptionBilling").LogWarning("Billing provider returned HTTP {Status}.", (int)ex.StatusCode);
            return Results.Json(new { error = "The billing provider could not complete the request." }, statusCode: (int)ex.StatusCode == 429 ? 503 : 502);
        }
        catch (Exception ex)
        {
            loggerFactory.CreateLogger("SubscriptionBilling").LogWarning("Billing request failed ({Kind}).", ex.GetType().Name);
            return Results.Json(new { error = "The billing request could not be completed." }, statusCode: 502);
        }
    }
}
