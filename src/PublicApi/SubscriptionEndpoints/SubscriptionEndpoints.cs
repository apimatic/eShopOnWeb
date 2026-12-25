using System;
using System.Security.Claims;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.AspNetCore.Authentication.JwtBearer;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Identity;
using Microsoft.AspNetCore.Mvc;
using Microsoft.AspNetCore.Routing;
using Microsoft.eShopWeb.Infrastructure.Identity;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;

namespace Microsoft.eShopWeb.PublicApi.SubscriptionEndpoints;

internal static class SubscriptionEndpoints
{
    public static void MapSubscriptionEndpoints(this IEndpointRouteBuilder routes)
    {
        var api = routes.MapGroup("/api")
            .RequireAuthorization(new AuthorizeAttribute { AuthenticationSchemes = JwtBearerDefaults.AuthenticationScheme })
            .WithTags("Subscriptions");
        api.MapGet("/subscription-plans", ListPlansAsync).Produces<SubscriptionPlans>();
        api.MapPost("/subscriptions", SubscribeAsync).Produces<SubscriptionView>(201)
            .Produces<SubscriptionView>().Produces<PendingSubscription>(202).ProducesProblem(422);
        api.MapGet("/my-subscriptions", ListMineAsync).Produces<MySubscriptions>();
    }

    private static Task<IResult> ListPlansAsync(HttpContext context, [FromServices] SubscriptionBilling? billing,
        CancellationToken ct) => ExecuteAsync(context, billing, async service => Results.Ok(await service.ListPlansAsync(ct)));

    private static Task<IResult> ListMineAsync(HttpContext context, [FromServices] SubscriptionBilling? billing,
        UserManager<ApplicationUser> users, IHostEnvironment environment, CancellationToken ct) =>
        ExecuteAsync(context, billing, async service =>
        {
            var user = await FindShopperAsync(context.User, users, environment);
            return user is null ? Results.Forbid(authenticationSchemes: [JwtBearerDefaults.AuthenticationScheme]) :
                Results.Ok(await service.ListMineAsync(user.Id, ct));
        });

    private static Task<IResult> SubscribeAsync(SubscribeRequest request, HttpContext context,
        [FromServices] SubscriptionBilling? billing, UserManager<ApplicationUser> users, IHostEnvironment environment, CancellationToken ct) =>
        ExecuteAsync(context, billing, async service =>
        {
            if (request.ProductHandle is not { Length: > 0 and <= 255 } handle || string.IsNullOrWhiteSpace(handle))
                return Results.Problem(statusCode: 400, title: "A productHandle is required.");
            var user = await FindShopperAsync(context.User, users, environment);
            if (user is null) return Results.Forbid(authenticationSchemes: [JwtBearerDefaults.AuthenticationScheme]);
            if (string.IsNullOrWhiteSpace(user.Email)) return Results.Problem(statusCode: 422, title: "The account must have an email address.");
            var result = await service.SubscribeAsync(user, handle, ct);
            if (result.Subscription is null)
            {
                context.Response.Headers.RetryAfter = "3";
                return Results.Accepted("/api/my-subscriptions", new PendingSubscription("pendingConfirmation", handle));
            }
            return result.Created ? Results.Created("/api/my-subscriptions", result.Subscription) : Results.Ok(result.Subscription);
        });

    private static async Task<ApplicationUser?> FindShopperAsync(ClaimsPrincipal principal, UserManager<ApplicationUser> users,
        IHostEnvironment environment)
    {
        var id = principal.FindFirstValue(ClaimTypes.NameIdentifier);
        if (string.IsNullOrWhiteSpace(id)) return null;
        var user = await users.FindByIdAsync(id);
        // The sample's well-known seeded accounts must not operate a live billing site.
        if (!environment.IsDevelopment() && !environment.IsEnvironment("Testing") &&
            user?.NormalizedUserName is "DEMOUSER@MICROSOFT.COM" or "ADMIN@MICROSOFT.COM") return null;
        return user;
    }

    private static async Task<IResult> ExecuteAsync(HttpContext context, SubscriptionBilling? billing,
        Func<SubscriptionBilling, Task<IResult>> action)
    {
        context.Response.Headers.CacheControl = "no-store";
        if (billing is null) return Results.Problem(statusCode: 503, title: "Subscription billing is not configured.");
        try { return await action(billing); }
        catch (BillingFailure failure)
        {
            return Results.Problem(statusCode: failure.Status, title: failure.Status == 422
                ? "That subscription plan is not available." : "Subscription billing is temporarily unavailable.");
        }
        catch (OperationCanceledException) when (context.RequestAborted.IsCancellationRequested)
        {
            return Results.Empty;
        }
        catch (Exception ex)
        {
            var logger = (ILoggerFactory)context.RequestServices.GetService(typeof(ILoggerFactory))!;
            logger.CreateLogger(nameof(SubscriptionEndpoints)).LogError("Billing request {TraceId} failed ({FailureKind}).",
                context.TraceIdentifier, ex.GetType().Name);
            return Results.Problem(statusCode: 503, title: "Subscription billing is temporarily unavailable.");
        }
    }
}
