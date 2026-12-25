using System;
using System.Security.Claims;
using System.Diagnostics;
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

namespace Microsoft.eShopWeb.PublicApi.Subscriptions;

public sealed record SubscriptionPageRequest(HttpContext Context, int Page);
public sealed record SubscribeHttpRequest(HttpContext Context, SubscribeRequest Body);

public sealed class SubscriptionPlansEndpoint : IEndpoint<IResult, SubscriptionPageRequest, SubscriptionService>
{
    public void AddRoute(IEndpointRouteBuilder app) => app.MapGet("api/subscription-plans",
        [Authorize(AuthenticationSchemes = JwtBearerDefaults.AuthenticationScheme)] async
        (HttpContext context, int? page, SubscriptionService service) =>
            await HandleAsync(new SubscriptionPageRequest(context, page ?? 1), service))
        .WithTags("Subscriptions");

    public Task<IResult> HandleAsync(SubscriptionPageRequest request, SubscriptionService service) =>
        SubscriptionHttp.ExecuteAsync(request.Context, async ct => Results.Ok(await service.ListPlansAsync(request.Page, ct)));
}

public sealed class MySubscriptionsEndpoint : IEndpoint<IResult, SubscriptionPageRequest, SubscriptionService>
{
    public void AddRoute(IEndpointRouteBuilder app) => app.MapGet("api/my-subscriptions",
        [Authorize(AuthenticationSchemes = JwtBearerDefaults.AuthenticationScheme)] async
        (HttpContext context, int? page, SubscriptionService service) =>
            await HandleAsync(new SubscriptionPageRequest(context, page ?? 1), service))
        .WithTags("Subscriptions");

    public Task<IResult> HandleAsync(SubscriptionPageRequest request, SubscriptionService service) =>
        SubscriptionHttp.ExecuteAsync(request.Context, async ct =>
        {
            var user = await SubscriptionHttp.GetUserAsync(request.Context);
            if (user is null) return Results.Unauthorized();
            var result = await service.ListMineAsync(user.Id, request.Page, ct);
            return result.Status == "pending" ? Results.Json(result, statusCode: StatusCodes.Status202Accepted) : Results.Ok(result);
        });
}

public sealed class CreateSubscriptionEndpoint : IEndpoint<IResult, SubscribeHttpRequest, SubscriptionService>
{
    public void AddRoute(IEndpointRouteBuilder app) => app.MapPost("api/subscriptions",
        [Authorize(AuthenticationSchemes = JwtBearerDefaults.AuthenticationScheme)] async
        (HttpContext context, SubscribeRequest body, SubscriptionService service) =>
            await HandleAsync(new SubscribeHttpRequest(context, body), service))
        .WithTags("Subscriptions");

    public Task<IResult> HandleAsync(SubscribeHttpRequest request, SubscriptionService service) =>
        SubscriptionHttp.ExecuteAsync(request.Context, async ct =>
        {
            var user = await SubscriptionHttp.GetUserAsync(request.Context);
            if (user is null) return Results.Unauthorized();
            var result = await service.SubscribeAsync(user, request.Body, ct);
            return result.Status == "pending" ? Results.Json(result, statusCode: StatusCodes.Status202Accepted) : Results.Ok(result);
        });
}

internal static class SubscriptionHttp
{
    internal static async Task<ApplicationUser?> GetUserAsync(HttpContext context)
    {
        var id = context.User.FindFirstValue(ClaimTypes.NameIdentifier);
        if (string.IsNullOrWhiteSpace(id)) return null;
        return await context.RequestServices.GetRequiredService<UserManager<ApplicationUser>>().FindByIdAsync(id);
    }

    internal static async Task<IResult> ExecuteAsync(HttpContext context, Func<CancellationToken, Task<IResult>> action)
    {
        using var deadline = CancellationTokenSource.CreateLinkedTokenSource(context.RequestAborted);
        deadline.CancelAfter(TimeSpan.FromSeconds(20));
        var watch = Stopwatch.StartNew();
        var logger = context.RequestServices.GetRequiredService<ILoggerFactory>().CreateLogger("SubscriptionEndpoints");
        try
        {
            var result = await action(deadline.Token);
            logger.LogInformation("Billing request {CorrelationId} completed with HTTP {StatusCode} in {ElapsedMs}ms.",
                context.TraceIdentifier, (result as IStatusCodeHttpResult)?.StatusCode, watch.ElapsedMilliseconds);
            return result;
        }
        catch (SubscriptionInputException ex) { return Results.BadRequest(new { error = ex.Message }); }
        catch (BillingProviderException ex)
        {
            logger.LogWarning("Billing request {CorrelationId} returned provider status {ProviderStatus}.", context.TraceIdentifier, ex.StatusCode);
            int code = ex.OutcomeUnknown ? 503 : ex.StatusCode switch
            {
                400 or 404 or 409 or 422 => ex.StatusCode.Value,
                429 => 503,
                _ => 502
            };
            return Results.Json(new { error = "The billing provider could not complete the request." }, statusCode: code);
        }
        catch (OperationCanceledException) when (context.RequestAborted.IsCancellationRequested)
        {
            return Results.StatusCode(499);
        }
        catch (OperationCanceledException)
        {
            return Results.Json(new { error = "The billing request timed out." }, statusCode: 504);
        }
        catch (Exception ex)
        {
            // Existing generic middleware exposes exception messages. Never pass provider errors to it.
            context.RequestServices.GetRequiredService<ILoggerFactory>().CreateLogger("SubscriptionEndpoints")
                .LogWarning("Subscription request could not be completed ({ErrorType}).", ex.GetType().Name);
            return Results.Json(new { error = "The billing request could not be completed." }, statusCode: 503);
        }
    }
}
