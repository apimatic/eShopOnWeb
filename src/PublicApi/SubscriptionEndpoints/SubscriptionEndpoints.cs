using System;
using System.Security.Claims;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Identity;
using Microsoft.AspNetCore.Routing;
using Microsoft.eShopWeb.Infrastructure.Billing;
using Microsoft.eShopWeb.Infrastructure.Identity;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;
using MinimalApi.Endpoint;

namespace Microsoft.eShopWeb.PublicApi.SubscriptionEndpoints;

public sealed record SubscribeRequest(string? PlanHandle);

public sealed class SubscriptionPlansEndpoint : IEndpoint<IResult, HttpContext>
{
    public void AddRoute(IEndpointRouteBuilder app) => app.MapGet("/api/subscription-plans", (Delegate)HandleAsync)
        .RequireAuthorization(new AuthorizeAttribute { AuthenticationSchemes = BillingSetup.Scheme })
        .Produces<SubscriptionPlans>().WithTags("Subscriptions");

    public Task<IResult> HandleAsync(HttpContext context) => BillingRequest.RunAsync(context,
        async (billing, _, sandbox, ct) => Results.Ok(await billing.GetPlansAsync(sandbox, ct)));
}

public sealed class MySubscriptionsEndpoint : IEndpoint<IResult, HttpContext>
{
    public void AddRoute(IEndpointRouteBuilder app) => app.MapGet("/api/my-subscriptions", (Delegate)HandleAsync)
        .RequireAuthorization(new AuthorizeAttribute { AuthenticationSchemes = BillingSetup.Scheme })
        .Produces<SubscriptionAccount>().WithTags("Subscriptions");

    public Task<IResult> HandleAsync(HttpContext context) => BillingRequest.RunAsync(context,
        async (billing, user, sandbox, ct) => Results.Ok(await billing.GetAccountAsync(user.Id, sandbox, ct)));
}

public sealed class SubscribeEndpoint : IEndpoint<IResult, SubscribeRequest, HttpContext>
{
    public void AddRoute(IEndpointRouteBuilder app) => app.MapPost("/api/subscriptions", HandleAsync)
        .RequireAuthorization(new AuthorizeAttribute { AuthenticationSchemes = BillingSetup.Scheme })
        .Produces<SubscriptionDetails>(StatusCodes.Status201Created)
        .Produces<SubscriptionDetails>().Produces(StatusCodes.Status202Accepted).WithTags("Subscriptions");

    public Task<IResult> HandleAsync(SubscribeRequest request, HttpContext context) => BillingRequest.RunAsync(context,
        async (billing, user, sandbox, ct) =>
        {
            var handle = request.PlanHandle;
            if (string.IsNullOrWhiteSpace(handle) || handle.Length > 255 || handle != handle.Trim())
                return BillingRequest.Problem(400, "invalid_plan_handle", "Provide a valid plan handle.");
            var result = await billing.SubscribeAsync(user.Id, user.Email, handle, sandbox, ct);
            if (result.Subscription != null)
                return result.Created ? Results.Created("/api/my-subscriptions", result.Subscription) : Results.Ok(result.Subscription);
            context.Response.Headers.RetryAfter = "5";
            return Results.Accepted("/api/my-subscriptions", new { status = "pending", planHandle = handle });
        });
}

internal static class BillingRequest
{
    public static async Task<IResult> RunAsync(HttpContext context,
        Func<SubscriptionBilling, ApplicationUser, bool, CancellationToken, Task<IResult>> action)
    {
        context.Response.Headers.CacheControl = "no-store";
        var services = context.RequestServices;
        var environment = services.GetRequiredService<IHostEnvironment>();
        var userId = context.User.FindFirstValue(ClaimTypes.NameIdentifier);
        if (string.IsNullOrWhiteSpace(userId)) return Results.Unauthorized();
        var user = await services.GetRequiredService<UserManager<ApplicationUser>>().FindByIdAsync(userId);
        if (user == null) return Results.Unauthorized();
        if (environment.IsProduction() && (string.Equals(user.UserName, "demouser@microsoft.com", StringComparison.OrdinalIgnoreCase)
            || string.Equals(user.UserName, "admin@microsoft.com", StringComparison.OrdinalIgnoreCase)))
            return Results.StatusCode(403);
        var billing = services.GetService<SubscriptionBilling>();
        if (billing == null) return Problem(503, "billing_disabled", "Subscription billing is not configured.");

        using var deadline = CancellationTokenSource.CreateLinkedTokenSource(context.RequestAborted);
        deadline.CancelAfter(TimeSpan.FromSeconds(13));
        try { return await action(billing, user, !environment.IsProduction(), deadline.Token); }
        catch (BillingException ex) { return Problem(ex.Status, ex.Code, ex.Message); }
        catch (OperationCanceledException) when (deadline.IsCancellationRequested)
        { return Problem(504, "billing_timeout", "Billing did not respond in time."); }
        catch (Exception ex)
        {
            services.GetRequiredService<ILogger<SubscribeEndpoint>>().LogError(
                "Billing request {TraceId} failed ({FailureKind}).", context.TraceIdentifier, ex.GetType().Name);
            return Problem(500, "billing_error", "Billing could not complete the request.");
        }
    }

    internal static IResult Problem(int status, string code, string message) =>
        Results.Problem(title: message, statusCode: status,
            extensions: new System.Collections.Generic.Dictionary<string, object?> { ["code"] = code });
}
