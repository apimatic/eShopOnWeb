using System;
using System.Collections.Generic;
using System.Threading;
using System.Threading.Tasks;
using MaxioAdvancedBilling.Core.Exceptions;
using Microsoft.AspNetCore.Authentication.JwtBearer;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Routing;
using Microsoft.eShopWeb.PublicApi.Billing;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using MinimalApi.Endpoint;

namespace Microsoft.eShopWeb.PublicApi.SubscriptionEndpoints;

public sealed record SubscriptionPlansResponse(IReadOnlyList<Plan> Plans);
public sealed record SubscribeRequest(string? ProductHandle);
public sealed record SubscribeResponse(Enrollment Subscription);
public sealed record MySubscriptionsResponse(IReadOnlyList<Enrollment> Subscriptions);

public sealed class SubscriptionPlansEndpoint : IEndpoint<IResult, HttpContext>
{
    public void AddRoute(IEndpointRouteBuilder app) =>
        app.MapGet("api/subscription-plans", (Delegate)HandleAsync).BillingRoute<SubscriptionPlansResponse>();

    public Task<IResult> HandleAsync(HttpContext context) => BillingEndpoint.RunAsync(context,
        async (billing, ct) => new SubscriptionPlansResponse(await billing.PlansAsync(ct)));
}

public sealed class SubscribeEndpoint : IEndpoint<IResult, SubscribeRequest, HttpContext>
{
    public void AddRoute(IEndpointRouteBuilder app) =>
        app.MapPost("api/subscriptions", (Delegate)HandleAsync).BillingRoute<SubscribeResponse>()
            .ProducesProblem(400).ProducesProblem(422);

    public Task<IResult> HandleAsync(SubscribeRequest request, HttpContext context) => BillingEndpoint.RunAsync(context,
        async (billing, ct) => new SubscribeResponse(await billing.SubscribeAsync(context.User, request.ProductHandle, ct)));
}

public sealed class MySubscriptionsEndpoint : IEndpoint<IResult, HttpContext>
{
    public void AddRoute(IEndpointRouteBuilder app) =>
        app.MapGet("api/my-subscriptions", (Delegate)HandleAsync).BillingRoute<MySubscriptionsResponse>();

    public Task<IResult> HandleAsync(HttpContext context) => BillingEndpoint.RunAsync(context,
        async (billing, ct) => new MySubscriptionsResponse(await billing.MineAsync(context.User, ct)));
}

internal static class BillingEndpoint
{
    public static RouteHandlerBuilder BillingRoute<T>(this RouteHandlerBuilder route) => route
        .RequireAuthorization(new AuthorizeAttribute { AuthenticationSchemes = JwtBearerDefaults.AuthenticationScheme })
        .WithTags("SubscriptionEndpoints").Produces<T>().Produces(401)
        .ProducesProblem(502).ProducesProblem(503).ProducesProblem(504);

    public static async Task<IResult> RunAsync<T>(HttpContext context, Func<BillingService, CancellationToken, Task<T>> action)
    {
        context.Response.Headers.CacheControl = "no-store";
        using var deadline = CancellationTokenSource.CreateLinkedTokenSource(context.RequestAborted);
        deadline.CancelAfter(TimeSpan.FromSeconds(30));
        try
        {
            var service = context.RequestServices.GetRequiredService<BillingService>();
            return Results.Ok(await action(service, deadline.Token));
        }
        catch (OperationCanceledException) when (context.RequestAborted.IsCancellationRequested)
        {
            return Results.StatusCode(499);
        }
        catch (Exception ex)
        {
            var (status, title) = ex switch
            {
                BillingProblem problem => (problem.Status, problem.Message),
                OperationCanceledException or SdkTimeoutException => (504, "Billing confirmation timed out."),
                ApiException api when (int)api.StatusCode is 400 or 422 => (422, "Billing could not accept the enrollment details."),
                ApiException api when (int)api.StatusCode == 429 => (503, "Billing is temporarily busy."),
                SdkConnectionException => (503, "Billing is temporarily unavailable."),
                SdkException => (502, "Billing could not process this request."),
                _ => (500, "Could not complete the billing request.")
            };
            var logger = context.RequestServices.GetRequiredService<ILogger<BillingService>>();
            logger.Log(status >= 500 ? LogLevel.Error : LogLevel.Warning,
                "Billing {Path} {TraceId}: {Failure}, upstream {Upstream}, returning {Status}",
                context.Request.Path, context.TraceIdentifier, ex.GetType().Name, (ex as ApiException)?.StatusCode, status);
            return Results.Problem(statusCode: status, title: title);
        }
    }
}
