using System;
using System.Diagnostics;
using System.Linq;
using System.Security.Claims;
using System.Threading.Tasks;
using Microsoft.AspNetCore.Authentication.JwtBearer;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Identity;
using Microsoft.AspNetCore.Routing;
using Microsoft.eShopWeb.ApplicationCore.Interfaces;
using Microsoft.eShopWeb.Infrastructure.Identity;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using MinimalApi.Endpoint;

namespace Microsoft.eShopWeb.PublicApi.SubscriptionEndpoints;

public class SubscribeRequest : BaseRequest
{
    public string? ProductHandle { get; init; }
}

public class PlanListEndpoint : IEndpoint<IResult, HttpContext, ISubscriptionBilling>
{
    public void AddRoute(IEndpointRouteBuilder app) => app.MapGet("api/subscription-plans", HandleAsync)
        .ForShopper().Produces<PlanListResponse>();

    public Task<IResult> HandleAsync(HttpContext context, ISubscriptionBilling billing) =>
        BillingCaller.RunAsync(context, async _ => Results.Ok(await billing.ListPlansAsync(context.RequestAborted)));
}

public class MySubscriptionsEndpoint : IEndpoint<IResult, HttpContext, ISubscriptionBilling>
{
    public void AddRoute(IEndpointRouteBuilder app) => app.MapGet("api/my-subscriptions", HandleAsync)
        .ForShopper().Produces<SubscriptionListResponse>();

    public Task<IResult> HandleAsync(HttpContext context, ISubscriptionBilling billing) =>
        BillingCaller.RunAsync(context, async shopper => Results.Ok(await billing.ListMineAsync(shopper, context.RequestAborted)));
}

public class SubscribeEndpoint : IEndpoint<IResult, SubscribeRequest, HttpContext, ISubscriptionBilling>
{
    public void AddRoute(IEndpointRouteBuilder app) => app.MapPost("api/subscriptions", HandleAsync)
        .ForShopper().Produces<Enrollment>(201).Produces<Enrollment>().Produces(202)
        .ProducesProblem(400).ProducesProblem(409).ProducesProblem(422);

    public Task<IResult> HandleAsync(SubscribeRequest request, HttpContext context, ISubscriptionBilling billing) =>
        BillingCaller.RunAsync(context, async shopper =>
        {
            if (string.IsNullOrWhiteSpace(request.ProductHandle) || request.ProductHandle.Length > 255)
                return Results.Problem(statusCode: 400, title: "A productHandle is required.");
            var result = await billing.SubscribeAsync(shopper, request.ProductHandle, context.RequestAborted);
            return result.Created ? Results.Created("/api/my-subscriptions", result) : Results.Ok(result);
        });
}

internal static class BillingCaller
{
    public static RouteHandlerBuilder ForShopper(this RouteHandlerBuilder route) => route
        .RequireAuthorization(new AuthorizeAttribute { AuthenticationSchemes = JwtBearerDefaults.AuthenticationScheme })
        .WithTags("SubscriptionEndpoints").Produces(401).ProducesProblem(502).ProducesProblem(503).ProducesProblem(504);

    public static async Task<IResult> RunAsync(HttpContext context, Func<BillingShopper, Task<IResult>> handle)
    {
        var logger = context.RequestServices.GetRequiredService<ILogger<SubscribeEndpoint>>();
        var start = Stopwatch.GetTimestamp();
        context.Response.Headers.CacheControl = "no-store";
        try
        {
            var names = context.User.FindAll(ClaimTypes.Name).ToArray();
            var ids = context.User.FindAll(ClaimTypes.NameIdentifier).ToArray();
            if (names.Length != 1 || ids.Length > 1) return Results.Unauthorized();
            var users = context.RequestServices.GetRequiredService<UserManager<ApplicationUser>>();
            var user = await users.FindByNameAsync(names[0].Value);
            if (user == null || ids.Length == 1 && user.Id != ids[0].Value) return Results.Unauthorized();
            var result = await handle(new(user.Id, user.Email));
            logger.LogInformation("Billing {Path} {Status} in {Duration} ms, trace {TraceId}", context.Request.Path,
                (result as IStatusCodeHttpResult)?.StatusCode, Stopwatch.GetElapsedTime(start).TotalMilliseconds, context.TraceIdentifier);
            return result;
        }
        catch (BillingException e)
        {
            logger.LogWarning("Billing {Path} {Outcome}, trace {TraceId}", context.Request.Path, e.Failure, context.TraceIdentifier);
            if (e.Failure == BillingFailure.Pending)
            {
                context.Response.Headers.RetryAfter = "2";
                return Results.Accepted("/api/my-subscriptions", new { pending = true });
            }
            var status = e.Failure switch
            {
                BillingFailure.PlanNotOffered or BillingFailure.InvalidContact or BillingFailure.Rejected => 422,
                BillingFailure.Conflict => 409,
                BillingFailure.Timeout => 504,
                BillingFailure.InvalidResponse => 502,
                _ => 503
            };
            return Results.Problem(statusCode: status, title: e.Failure.ToString(),
                extensions: new System.Collections.Generic.Dictionary<string, object?>() { ["traceId"] = context.TraceIdentifier });
        }
        catch (Exception e)
        {
            // The legacy global middleware exposes exception messages. Keep billing details private.
            logger.LogError("Unexpected billing error {Type}, trace {TraceId}", e.GetType().Name, context.TraceIdentifier);
            return Results.Problem(statusCode: 500, title: "Unable to complete the billing request.");
        }
    }
}
