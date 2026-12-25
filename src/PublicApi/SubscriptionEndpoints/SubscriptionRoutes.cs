using System;
using System.Security.Claims;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.AspNetCore.Authentication.JwtBearer;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Identity;
using Microsoft.AspNetCore.Routing;
using Microsoft.eShopWeb.Infrastructure.Identity;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;

namespace Microsoft.eShopWeb.PublicApi.SubscriptionEndpoints;

public sealed record SubscribeRequest(string? PlanHandle);

internal static class SubscriptionRoutes
{
    public static void MapSubscriptionBilling(this IEndpointRouteBuilder app)
    {
        var billing = app.MapGroup("/api").WithTags("Subscriptions")
            .RequireAuthorization(policy => policy.AddAuthenticationSchemes(JwtBearerDefaults.AuthenticationScheme)
                .RequireAuthenticatedUser().RequireClaim(ClaimTypes.NameIdentifier));
        billing.AddEndpointFilter(async (invocation, next) =>
        {
            var http = invocation.HttpContext;
            http.Response.Headers.CacheControl = "no-store";
            var log = http.RequestServices.GetRequiredService<ILoggerFactory>().CreateLogger("SubscriptionBilling");
            using var scope = log.BeginScope("Billing trace {TraceId}", http.TraceIdentifier);
            try { return await next(invocation); }
            catch (BillingFailure ex) { return Results.Problem(statusCode: ex.Status, detail: ex.Message); }
            catch (OperationCanceledException) when (http.RequestAborted.IsCancellationRequested)
            {
                return Results.StatusCode(499);
            }
            catch (Exception ex)
            {
                log.LogError("Billing request {TraceId} ended unexpectedly ({ErrorType})", http.TraceIdentifier, ex.GetType().Name);
                return Results.Problem(statusCode: 500, detail: "The billing request could not be completed. Check your account before trying again.");
            }
        });

        billing.MapGet("/subscription-plans", (SubscriptionBilling service, CancellationToken ct) =>
            BoundedAsync(async token => Results.Ok(await service.GetPlansAsync(token)), ct))
            .WithName("ListSubscriptionPlans").Produces<BillingList<SubscriptionPlan>>();

        billing.MapPost("/subscriptions", (SubscribeRequest request, ClaimsPrincipal caller, UserManager<ApplicationUser> users,
            SubscriptionBilling service, HttpContext http, CancellationToken ct) => BoundedAsync(async token =>
        {
            if (string.IsNullOrWhiteSpace(request.PlanHandle) || request.PlanHandle.Length > 255)
                return Results.ValidationProblem(new System.Collections.Generic.Dictionary<string, string[]>
                    { ["planHandle"] = ["Select an available subscription plan."] });
            var user = await users.GetUserAsync(caller);
            if (user is null) return Results.Forbid(authenticationSchemes: [JwtBearerDefaults.AuthenticationScheme]);
            var result = await service.EnrollAsync(user, request.PlanHandle, token);
            if (result.Subscription is null)
            {
                http.Response.Headers.RetryAfter = "5";
                return Results.Accepted("/api/my-subscriptions", new { Status = "pending" });
            }
            return result.IsNew ? Results.Created("/api/my-subscriptions", result.Subscription) : Results.Ok(result.Subscription);
        }, ct, isEnrollment: true))
            .WithName("Subscribe").Produces<ShopperSubscription>(201).Produces<ShopperSubscription>().Produces(202).ProducesProblem(400);

        billing.MapGet("/my-subscriptions", (ClaimsPrincipal caller, UserManager<ApplicationUser> users, SubscriptionBilling service,
            CancellationToken ct) => BoundedAsync(async token =>
        {
            var user = await users.GetUserAsync(caller);
            if (user is null) return Results.Forbid(authenticationSchemes: [JwtBearerDefaults.AuthenticationScheme]);
            return Results.Ok(await service.GetAccountAsync(user.Id, token));
        }, ct)).WithName("ListMySubscriptions").Produces<BillingList<ShopperSubscription>>();
    }

    private static async Task<IResult> BoundedAsync(Func<CancellationToken, Task<IResult>> action, CancellationToken ct, bool isEnrollment = false)
    {
        using var deadline = CancellationTokenSource.CreateLinkedTokenSource(ct);
        deadline.CancelAfter(TimeSpan.FromSeconds(15));
        try { return await action(deadline.Token); }
        catch (OperationCanceledException) when (!ct.IsCancellationRequested && deadline.IsCancellationRequested)
        {
            return Results.Problem(statusCode: 504, detail: isEnrollment
                ? "The billing request timed out. Check your subscriptions before trying again."
                : "The billing request timed out.");
        }
    }
}
