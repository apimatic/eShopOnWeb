using System;
using System.Collections.Generic;
using System.Text.Json.Serialization;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.AspNetCore.Authentication.JwtBearer;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Identity;
using Microsoft.AspNetCore.Routing;
using Microsoft.eShopWeb.ApplicationCore.Exceptions;
using Microsoft.eShopWeb.ApplicationCore.Interfaces;
using Microsoft.eShopWeb.Infrastructure.Identity;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using MinimalApi.Endpoint;

namespace Microsoft.eShopWeb.PublicApi.SubscriptionEndpoints;

[JsonUnmappedMemberHandling(JsonUnmappedMemberHandling.Disallow)]
public sealed class SubscribeRequest : BaseRequest
{
    public string? ProductHandle { get; init; }
}

public sealed class PlansResponse(IReadOnlyList<SubscriptionPlan> plans) : BaseResponse
{
    public IReadOnlyList<SubscriptionPlan> Plans { get; } = plans;
}

public sealed class SubscribeResponse(SubscribeRequest request, SubscriptionDetails subscription) : BaseResponse(request.CorrelationId())
{
    public SubscriptionDetails Subscription { get; } = subscription;
}

public sealed class MySubscriptionsResponse(IReadOnlyList<SubscriptionDetails> subscriptions) : BaseResponse
{
    public IReadOnlyList<SubscriptionDetails> Subscriptions { get; } = subscriptions;
}

public sealed class SubscriptionPlansEndpoint : IEndpoint<IResult, HttpContext, ISubscriptionService>
{
    public void AddRoute(IEndpointRouteBuilder app) => app.MapGet("api/subscription-plans", HandleAsync)
        .Produces<PlansResponse>().WithBillingPolicy();

    public async Task<IResult> HandleAsync(HttpContext context, ISubscriptionService service) =>
        Results.Ok(new PlansResponse(await service.GetAvailablePlansAsync(context.RequestAborted)));
}

public sealed class SubscribeEndpoint : IEndpoint<IResult, SubscribeRequest, HttpContext, ISubscriptionService>
{
    public void AddRoute(IEndpointRouteBuilder app) => app.MapPost("api/subscriptions", HandleAsync)
        .Produces<SubscribeResponse>().Produces(202).ProducesProblem(400).ProducesProblem(422).WithBillingPolicy();

    public async Task<IResult> HandleAsync(SubscribeRequest request, HttpContext context, ISubscriptionService service)
    {
        if (string.IsNullOrWhiteSpace(request.ProductHandle)) return Results.Problem("Select a productHandle.", statusCode: 400);
        var user = await BillingPolicy.CurrentUserAsync(context);
        if (user == null) return Results.Unauthorized();
        if (string.IsNullOrWhiteSpace(user.Email)) return Results.Problem("Account email required.", statusCode: 422);
        var subscription = await service.SubscribeAsync(user.Id, user.Email, request.ProductHandle, context.RequestAborted);
        return Results.Ok(new SubscribeResponse(request, subscription));
    }
}

public sealed class MySubscriptionsEndpoint : IEndpoint<IResult, HttpContext, ISubscriptionService>
{
    public void AddRoute(IEndpointRouteBuilder app) => app.MapGet("api/my-subscriptions", HandleAsync)
        .Produces<MySubscriptionsResponse>().Produces(202).WithBillingPolicy();

    public async Task<IResult> HandleAsync(HttpContext context, ISubscriptionService service)
    {
        var user = await BillingPolicy.CurrentUserAsync(context);
        if (user == null) return Results.Unauthorized();
        return Results.Ok(new MySubscriptionsResponse(await service.GetSubscriptionsAsync(user.Id, context.RequestAborted)));
    }
}

internal static class BillingPolicy
{
    public static Task<ApplicationUser?> CurrentUserAsync(HttpContext context) =>
        context.RequestServices.GetRequiredService<UserManager<ApplicationUser>>().GetUserAsync(context.User);

    public static void WithBillingPolicy(this RouteHandlerBuilder route) => route
        .RequireAuthorization(new AuthorizeAttribute { AuthenticationSchemes = JwtBearerDefaults.AuthenticationScheme })
        .WithTags("SubscriptionEndpoints").Produces(401).ProducesProblem(502).ProducesProblem(503).ProducesProblem(504)
        .AddEndpointFilter<BillingFilter>();
}

internal sealed class BillingFilter(ILogger<BillingFilter> logger) : IEndpointFilter
{
    public async ValueTask<object?> InvokeAsync(EndpointFilterInvocationContext invocation, EndpointFilterDelegate next)
    {
        var context = invocation.HttpContext;
        context.Response.Headers.CacheControl = "no-store";
        var aborted = context.RequestAborted;
        using var work = CancellationTokenSource.CreateLinkedTokenSource(aborted);
        work.CancelAfter(TimeSpan.FromSeconds(25)); // reserve five seconds for reconciliation after dispatch
        context.RequestAborted = work.Token;
        try
        {
            return await next(invocation);
        }
        catch (OperationCanceledException) when (work.IsCancellationRequested)
        {
            return Results.Problem(statusCode: 504, title: "Billing request timed out.");
        }
        catch (BillingException e)
        {
            logger.LogWarning("Billing outcome {Failure}; trace {Trace}", e.Failure, context.TraceIdentifier);
            return e.Failure switch
            {
                BillingFailure.Pending => Results.Accepted("/api/my-subscriptions", new { status = "pending" }),
                BillingFailure.PlanUnavailable => Results.Problem(statusCode: 400, title: "Select an available plan."),
                BillingFailure.CatalogIncomplete => Results.Problem(statusCode: 503, title: "Plan catalog incomplete.",
                    extensions: new Dictionary<string, object?> { ["code"] = "subscription_catalog_incomplete" }),
                BillingFailure.Rejected => Results.Problem(statusCode: 422, title: "Billing request rejected."),
                BillingFailure.Conflict => Results.Problem(statusCode: 409, title: "Billing conflict."),
                BillingFailure.Timeout => Results.Problem(statusCode: 504, title: "Billing request timed out."),
                BillingFailure.Unavailable => Results.Problem(statusCode: 503, title: "Billing temporarily unavailable."),
                _ => Results.Problem(statusCode: 502, title: "Cannot confirm billing information.")
            };
        }
        catch (Exception e)
        {
            logger.LogError("Billing error {ErrorType}; trace {Trace}", e.GetType().Name, context.TraceIdentifier);
            return Results.Problem(statusCode: 500, title: "Unable to process billing request.");
        }
        finally { context.RequestAborted = aborted; }
    }
}
