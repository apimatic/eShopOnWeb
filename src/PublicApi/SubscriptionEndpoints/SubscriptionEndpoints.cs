using System;
using System.Data.Common;
using System.Net;
using System.Threading;
using System.Threading.Tasks;
using MaxioAdvancedBilling.Core.Exceptions;
using Microsoft.AspNetCore.Authentication.JwtBearer;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Identity;
using Microsoft.AspNetCore.Routing;
using Microsoft.EntityFrameworkCore;
using Microsoft.eShopWeb.Infrastructure.Identity;
using Microsoft.eShopWeb.PublicApi.Billing;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using MinimalApi.Endpoint;

namespace Microsoft.eShopWeb.PublicApi.SubscriptionEndpoints;

public sealed class ListSubscriptionPlansEndpoint : IEndpoint<IResult, HttpContext>
{
    public void AddRoute(IEndpointRouteBuilder app) =>
        app.MapGet("api/subscription-plans", (Delegate)HandleAsync)
            .RequireAuthorization(BillingRequest.Authorization)
            .Produces<SubscriptionPlansResponse>()
            .WithTags("Subscriptions");

    public Task<IResult> HandleAsync(HttpContext context) =>
        BillingRequest.RunAsync(context, async (billing, token) =>
            Results.Ok(await billing.ListPlansAsync(token)));
}

public sealed class CreateSubscriptionEndpoint : IEndpoint<IResult, SubscribeRequest, HttpContext>
{
    public void AddRoute(IEndpointRouteBuilder app) =>
        app.MapPost("api/subscriptions", HandleAsync)
            .RequireAuthorization(BillingRequest.Authorization)
            .Produces<SubscriptionDetails>()
            .Produces<SubscriptionDetails>(StatusCodes.Status201Created)
            .WithTags("Subscriptions");

    public Task<IResult> HandleAsync(SubscribeRequest request, HttpContext context) =>
        BillingRequest.RunAsync(context, async (billing, token) =>
        {
            var user = await BillingRequest.GetAccountAsync(context);
            if (user is null)
            {
                return Results.Unauthorized();
            }

            var (subscription, created) = await billing.SubscribeAsync(user, request.PlanHandle, token);
            return created ? Results.Created("/api/my-subscriptions", subscription) : Results.Ok(subscription);
        });
}

public sealed class ListMySubscriptionsEndpoint : IEndpoint<IResult, HttpContext>
{
    public void AddRoute(IEndpointRouteBuilder app) =>
        app.MapGet("api/my-subscriptions", (Delegate)HandleAsync)
            .RequireAuthorization(BillingRequest.Authorization)
            .Produces<MySubscriptionsResponse>()
            .WithTags("Subscriptions");

    public Task<IResult> HandleAsync(HttpContext context) =>
        BillingRequest.RunAsync(context, async (billing, token) =>
        {
            var user = await BillingRequest.GetAccountAsync(context);
            return user is null
                ? Results.Unauthorized()
                : Results.Ok(await billing.ListForAccountAsync(user.Id, token));
        });
}

internal static class BillingRequest
{
    public static readonly AuthorizationPolicy Authorization =
        new AuthorizationPolicyBuilder(JwtBearerDefaults.AuthenticationScheme)
            .RequireAuthenticatedUser()
            .Build();

    public static Task<ApplicationUser?> GetAccountAsync(HttpContext context) =>
        context.RequestServices.GetRequiredService<UserManager<ApplicationUser>>().GetUserAsync(context.User);

    public static async Task<IResult> RunAsync(HttpContext context,
        Func<SubscriptionBilling, CancellationToken, Task<IResult>> handle)
    {
        context.Response.Headers.CacheControl = "no-store";
        using var deadline = CancellationTokenSource.CreateLinkedTokenSource(context.RequestAborted);
        deadline.CancelAfter(TimeSpan.FromSeconds(40));
        try
        {
            var billing = context.RequestServices.GetRequiredService<SubscriptionBilling>();
            return await handle(billing, deadline.Token);
        }
        catch (BillingFailure ex)
        {
            return Results.Problem(statusCode: ex.StatusCode, title: ex.Message);
        }
        catch (OperationCanceledException) when (context.RequestAborted.IsCancellationRequested)
        {
            return Results.Empty;
        }
        catch (OperationCanceledException) when (deadline.IsCancellationRequested)
        {
            return Results.Problem(statusCode: StatusCodes.Status503ServiceUnavailable,
                title: "Subscription billing timed out.");
        }
        catch (ApiException ex) when (ex is not ResponseDeserializationException &&
                                      ex.StatusCode == HttpStatusCode.UnprocessableEntity)
        {
            LogFailure(context, ex, (int)ex.StatusCode);
            return Results.Problem(statusCode: StatusCodes.Status422UnprocessableEntity,
                title: "Maxio could not accept this subscription signup.");
        }
        catch (SdkException ex)
        {
            var status = (ex as ApiException)?.StatusCode;
            LogFailure(context, ex, (int?)status);
            var temporary = ex is SdkTimeoutException or SdkConnectionException
                || status is HttpStatusCode.TooManyRequests or HttpStatusCode.RequestTimeout
                || (int?)status >= 500;
            return Results.Problem(statusCode: temporary ? StatusCodes.Status503ServiceUnavailable
                : StatusCodes.Status502BadGateway, title: "Maxio billing is unavailable.");
        }
        catch (Exception ex) when (ex is DbUpdateException or DbException)
        {
            LogFailure(context, ex, null);
            return Results.Problem(statusCode: StatusCodes.Status503ServiceUnavailable,
                title: "Subscription billing storage is unavailable.");
        }
    }

    private static void LogFailure(HttpContext context, Exception error, int? status)
    {
        var logger = context.RequestServices.GetRequiredService<ILoggerFactory>().CreateLogger("SubscriptionEndpoints");
        logger.LogWarning("Billing request {TraceId} failed with {ErrorKind}, upstream HTTP {UpstreamStatus}.",
            context.TraceIdentifier, error.GetType().Name, status);
    }
}
