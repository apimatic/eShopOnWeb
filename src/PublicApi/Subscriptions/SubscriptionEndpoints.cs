using System;
using System.Net.Http;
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
using Microsoft.Extensions.Logging;
using MinimalApi.Endpoint;

namespace Microsoft.eShopWeb.PublicApi.Subscriptions;

public sealed record SubscribeRequest(string? ProductHandle);
public sealed record SubscriptionEndpointContext(ClaimsPrincipal Principal, UserManager<ApplicationUser> Users, SubscriptionService Service, CancellationToken CancellationToken);

internal static class SubscriptionEndpointHelpers
{
    public static readonly AuthorizeAttribute Jwt = new() { AuthenticationSchemes = JwtBearerDefaults.AuthenticationScheme };

    public static async Task<IResult> GuardAsync(HttpContext context, ILogger logger, Func<Task<IResult>> action)
    {
        context.Response.Headers.CacheControl = "no-store";
        try { return await action(); }
        catch (OperationCanceledException) when (context.RequestAborted.IsCancellationRequested) { throw; }
        catch (Exception ex)
        {
            // Do not return Maxio response bodies, identifiers, or credentials.
            if (ex is MaxioException maxioError)
                logger.LogError("Subscription billing request failed: {Message} (HTTP {StatusCode})", maxioError.Message, maxioError.StatusCode);
            else
                logger.LogError("Subscription operation failed ({ExceptionType})", ex.GetType().Name);
            var upstream = ex is MaxioException or HttpRequestException or OperationCanceledException;
            return Results.Problem(statusCode: upstream ? StatusCodes.Status502BadGateway : StatusCodes.Status500InternalServerError,
                title: upstream ? "Billing service unavailable" : "Subscription operation failed");
        }
    }
}

public sealed record PlanEndpointContext(IMaxioClient Client, CancellationToken CancellationToken);
public sealed class SubscriptionPlansEndpoint : IEndpoint<IResult, PlanEndpointContext>
{
    public void AddRoute(IEndpointRouteBuilder app) => app.MapGet("api/subscription-plans",
        (HttpContext context, IMaxioClient client, ILogger<SubscriptionPlansEndpoint> logger) =>
            SubscriptionEndpointHelpers.GuardAsync(context, logger, () => HandleAsync(new(client, context.RequestAborted))))
        .RequireAuthorization(SubscriptionEndpointHelpers.Jwt)
        .Produces<System.Collections.Generic.IReadOnlyList<SubscriptionPlan>>()
        .WithTags("Subscriptions");

    public async Task<IResult> HandleAsync(PlanEndpointContext context) => Results.Ok(await context.Client.GetPlansAsync(context.CancellationToken));
}

public sealed class SubscribeEndpoint : IEndpoint<IResult, SubscribeRequest, SubscriptionEndpointContext>
{
    public void AddRoute(IEndpointRouteBuilder app) => app.MapPost("api/subscriptions",
        (SubscribeRequest request, HttpContext http, UserManager<ApplicationUser> users, SubscriptionService service, ILogger<SubscribeEndpoint> logger) =>
            SubscriptionEndpointHelpers.GuardAsync(http, logger, () => HandleAsync(request, new(http.User, users, service, http.RequestAborted))))
        .RequireAuthorization(SubscriptionEndpointHelpers.Jwt)
        .Produces<MaxioSubscription>(StatusCodes.Status200OK)
        .Produces(StatusCodes.Status202Accepted)
        .Produces(StatusCodes.Status409Conflict)
        .Produces(StatusCodes.Status400BadRequest)
        .WithTags("Subscriptions");

    public async Task<IResult> HandleAsync(SubscribeRequest request, SubscriptionEndpointContext context)
    {
        if (string.IsNullOrWhiteSpace(request.ProductHandle) || request.ProductHandle.Length > 255)
            return Results.BadRequest(new { error = "A valid productHandle is required." });
        var user = await context.Users.GetUserAsync(context.Principal);
        if (user is null) return Results.Unauthorized();
        if (string.IsNullOrWhiteSpace(user.Email)) return Results.BadRequest(new { error = "The account must have an email address." });
        var result = await context.Service.SubscribeAsync(user, request.ProductHandle, context.CancellationToken);
        return result.Status switch
        {
            EnrollmentStatus.Completed => Results.Ok(result.Subscription),
            EnrollmentStatus.Pending => Results.Json(new { status = "pending", message = "Enrollment is being processed or requires reconciliation; do not create another subscription." }, statusCode: StatusCodes.Status202Accepted),
            EnrollmentStatus.Conflict => Results.Conflict(new { error = "The plan identity changed and requires reconciliation." }),
            _ => Results.BadRequest(new { error = "The selected plan is not available." })
        };
    }
}

public sealed class MySubscriptionsEndpoint : IEndpoint<IResult, SubscriptionEndpointContext>
{
    public void AddRoute(IEndpointRouteBuilder app) => app.MapGet("api/my-subscriptions",
        (HttpContext http, UserManager<ApplicationUser> users, SubscriptionService service, ILogger<MySubscriptionsEndpoint> logger) =>
            SubscriptionEndpointHelpers.GuardAsync(http, logger, () => HandleAsync(new(http.User, users, service, http.RequestAborted))))
        .RequireAuthorization(SubscriptionEndpointHelpers.Jwt)
        .Produces<System.Collections.Generic.IReadOnlyList<MaxioSubscription>>()
        .WithTags("Subscriptions");

    public async Task<IResult> HandleAsync(SubscriptionEndpointContext context)
    {
        var user = await context.Users.GetUserAsync(context.Principal);
        if (user is null) return Results.Unauthorized();
        return Results.Ok(await context.Service.GetMineAsync(user, context.CancellationToken));
    }
}
