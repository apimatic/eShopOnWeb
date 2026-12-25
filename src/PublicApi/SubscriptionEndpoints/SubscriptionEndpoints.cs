using System;
using System.Diagnostics;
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
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using MinimalApi.Endpoint;

namespace Microsoft.eShopWeb.PublicApi.SubscriptionEndpoints;

public sealed class SubscriptionPlansEndpoint : IEndpoint<IResult, HttpContext>
{
    public void AddRoute(IEndpointRouteBuilder app) => app.MapGet("/api/subscription-plans",
            (Delegate)([Authorize(AuthenticationSchemes = JwtBearerDefaults.AuthenticationScheme)] (HttpContext context) => HandleAsync(context)))
        .Produces<SubscriptionPlans>().WithTags("Subscriptions");

    public Task<IResult> HandleAsync(HttpContext context) => BillingHttp.RunAsync(context,
        async (billing, _, ct) => Results.Ok(await billing.GetPlansAsync(ct)));
}

public sealed class MySubscriptionsEndpoint : IEndpoint<IResult, HttpContext>
{
    public void AddRoute(IEndpointRouteBuilder app) => app.MapGet("/api/my-subscriptions",
            (Delegate)([Authorize(AuthenticationSchemes = JwtBearerDefaults.AuthenticationScheme)] (HttpContext context) => HandleAsync(context)))
        .Produces<MySubscriptions>().WithTags("Subscriptions");

    public Task<IResult> HandleAsync(HttpContext context) => BillingHttp.RunAsync(context,
        async (billing, user, ct) => Results.Ok(await billing.GetOwnSubscriptionsAsync(user.Id, ct)));
}

public sealed class SubscribeEndpoint : IEndpoint<IResult, SubscribeRequest, HttpContext>
{
    public void AddRoute(IEndpointRouteBuilder app) => app.MapPost("/api/subscriptions",
            [Authorize(AuthenticationSchemes = JwtBearerDefaults.AuthenticationScheme)]
            (SubscribeRequest request, HttpContext context) => HandleAsync(request, context))
        .Produces<SubscriptionDetails>().Produces<SubscriptionDetails>(StatusCodes.Status201Created)
        .Produces<EnrollmentPending>(StatusCodes.Status202Accepted).WithTags("Subscriptions");

    public Task<IResult> HandleAsync(SubscribeRequest request, HttpContext context) => BillingHttp.RunAsync(context,
        async (billing, user, ct) =>
        {
            var result = await billing.SubscribeAsync(user, request, ct);
            if (result.Subscription is not { } subscription)
            {
                context.Response.Headers.RetryAfter = "3";
                return Results.Accepted("/api/my-subscriptions", new EnrollmentPending(request.ProductHandle!));
            }
            return result.Created ? Results.Created("/api/my-subscriptions", subscription) : Results.Ok(subscription);
        });
}

internal static class BillingHttp
{
    public static async Task<IResult> RunAsync(HttpContext context,
        Func<SubscriptionBilling, ApplicationUser, CancellationToken, Task<IResult>> operation)
    {
        context.Response.Headers.CacheControl = "no-store";
        var userId = context.User.FindFirstValue(ClaimTypes.NameIdentifier);
        if (string.IsNullOrWhiteSpace(userId)) return Results.Unauthorized();
        var billing = context.RequestServices.GetService<SubscriptionBilling>();
        if (billing is null) return Results.Problem(statusCode: 503, title: "Subscription billing is not configured.");

        using var budget = CancellationTokenSource.CreateLinkedTokenSource(context.RequestAborted);
        budget.CancelAfter(TimeSpan.FromSeconds(20));
        var logger = context.RequestServices.GetRequiredService<ILogger<SubscriptionBilling>>();
        var started = Stopwatch.GetTimestamp();
        using var scope = logger.BeginScope("Billing request {TraceId}", context.TraceIdentifier);
        try
        {
            var users = context.RequestServices.GetRequiredService<UserManager<ApplicationUser>>();
            var user = await users.FindByIdAsync(userId).WaitAsync(budget.Token);
            if (user is null) return Results.Unauthorized();
            var result = await operation(billing, user, budget.Token);
            logger.LogInformation("Billing request completed with HTTP {Status} in {ElapsedMs} ms",
                (result as IStatusCodeHttpResult)?.StatusCode, Stopwatch.GetElapsedTime(started).TotalMilliseconds);
            return result;
        }
        catch (BillingFailure ex)
        {
            return Results.Problem(statusCode: ex.Status, title: ex.Message, type: $"urn:eshop:billing:{ex.Code}");
        }
        catch (OperationCanceledException)
        {
            return Results.Problem(statusCode: 504, title: "The billing request exceeded its time budget.");
        }
        catch (Exception ex)
        {
            logger.LogError("Billing request could not be completed ({FailureKind})", ex.GetType().Name);
            return Results.Problem(statusCode: 503, title: "The billing request could not be completed.");
        }
    }
}
