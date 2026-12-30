using System;
using System.Collections.Generic;
using System.Text.Json.Serialization;
using System.Threading;
using System.Threading.Tasks;
using MaxioAdvancedBilling.Core.Exceptions;
using Microsoft.AspNetCore.Authentication.JwtBearer;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Routing;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using MinimalApi.Endpoint;

namespace Microsoft.eShopWeb.PublicApi.SubscriptionEndpoints;

[JsonUnmappedMemberHandling(JsonUnmappedMemberHandling.Disallow)]
public sealed class SubscribeRequest : BaseRequest
{
    public string? PlanHandle { get; init; }
}

public sealed record PlanDto(string Handle, string Name, long PriceInCents, int Interval, string IntervalUnit);
public sealed record SubscriptionDto(int Id, PlanDto Plan, string? Currency, string State, DateTimeOffset? NextBillingDate);
public sealed record PlansResponse(IReadOnlyList<PlanDto> Plans);
public sealed record SubscriptionsResponse(IReadOnlyList<SubscriptionDto> Subscriptions);

public sealed class SubscriptionPlansEndpoint : IEndpoint<IResult, SubscriptionService, HttpContext>
{
    public void AddRoute(IEndpointRouteBuilder app) =>
        app.MapGet("api/subscription-plans", HandleAsync).ForShopper().Produces<PlansResponse>();

    public async Task<IResult> HandleAsync(SubscriptionService service, HttpContext context) =>
        Results.Ok(new PlansResponse(await service.ListPlansAsync(context.RequestAborted)));
}

public sealed class SubscribeEndpoint : IEndpoint<IResult, SubscribeRequest, SubscriptionService, HttpContext>
{
    public void AddRoute(IEndpointRouteBuilder app) =>
        app.MapPost("api/subscriptions", HandleAsync).ForShopper()
            .Produces<SubscriptionDto>().ProducesProblem(400).ProducesProblem(409).ProducesProblem(422);

    public async Task<IResult> HandleAsync(SubscribeRequest request, SubscriptionService service, HttpContext context)
    {
        if (string.IsNullOrWhiteSpace(request.PlanHandle))
            return Results.Problem("Select a plan by its handle.", statusCode: 400);

        return Results.Ok(await service.SubscribeAsync(context.User, request.PlanHandle, context.RequestAborted));
    }
}

public sealed class MySubscriptionsEndpoint : IEndpoint<IResult, SubscriptionService, HttpContext>
{
    public void AddRoute(IEndpointRouteBuilder app) =>
        app.MapGet("api/my-subscriptions", HandleAsync).ForShopper().Produces<SubscriptionsResponse>();

    public async Task<IResult> HandleAsync(SubscriptionService service, HttpContext context) =>
        Results.Ok(new SubscriptionsResponse(await service.ListMineAsync(context.User, context.RequestAborted)));
}

internal sealed class BillingProblem(int status, string detail) : Exception(detail)
{
    public int Status { get; } = status;
    public static BillingProblem InvalidResponse() => new(502, "Billing returned incomplete or inconsistent data.");
    public static BillingProblem Pending() => new(409, "Enrollment is being confirmed. Check your subscriptions shortly.");
}

internal static class ShopperRoutes
{
    public static RouteHandlerBuilder ForShopper(this RouteHandlerBuilder route) =>
        route.WithTags("SubscriptionEndpoints")
            .RequireAuthorization(policy => policy.AddAuthenticationSchemes(JwtBearerDefaults.AuthenticationScheme)
                .RequireAuthenticatedUser())
            .Produces(401).ProducesProblem(502).ProducesProblem(503).ProducesProblem(504)
            .AddEndpointFilter(ExecuteAsync);

    private static async ValueTask<object?> ExecuteAsync(EndpointFilterInvocationContext invocation, EndpointFilterDelegate next)
    {
        var context = invocation.HttpContext;
        context.Response.Headers.CacheControl = "no-store";
        var aborted = context.RequestAborted;
        using var budget = CancellationTokenSource.CreateLinkedTokenSource(aborted);
        budget.CancelAfter(TimeSpan.FromSeconds(30));
        context.RequestAborted = budget.Token;
        try
        {
            return await next(invocation);
        }
        catch (Exception ex)
        {
            // Neither SDK exception text nor raw provider bodies are safe to expose.
            var logger = context.RequestServices.GetRequiredService<ILogger<SubscriptionService>>();
            logger.LogWarning("Billing request {Trace} {Path} failed with {Type}, provider status {Status}",
                context.TraceIdentifier, context.Request.Path, ex.GetType().Name, (ex as ApiException)?.StatusCode);
            return ex switch
            {
                BillingProblem problem => Results.Problem(problem.Message, statusCode: problem.Status),
                OperationCanceledException when aborted.IsCancellationRequested => Results.StatusCode(499),
                OperationCanceledException or SdkTimeoutException => Results.Problem("Billing timed out.", statusCode: 504),
                SdkConnectionException or ApiException { StatusCode: (System.Net.HttpStatusCode)429 } =>
                    Results.Problem("Billing is temporarily unavailable.", statusCode: 503),
                SdkException => Results.Problem("Billing could not process the request.", statusCode: 502),
                _ => Results.Problem("Could not process the billing request.", statusCode: 500)
            };
        }
        finally
        {
            context.RequestAborted = aborted;
        }
    }
}
