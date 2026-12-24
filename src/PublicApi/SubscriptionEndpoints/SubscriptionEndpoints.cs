using System;
using System.Security.Claims;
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
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using MinimalApi.Endpoint;

namespace Microsoft.eShopWeb.PublicApi.SubscriptionEndpoints;

public sealed class SubscriptionPlansEndpoint : IEndpoint<IResult, HttpContext, ISubscriptionService>
{
    public void AddRoute(IEndpointRouteBuilder app) => app.MapGet("api/subscription-plans", HandleAsync)
        .ForShopper().Produces<SubscriptionPlans>();

    public async Task<IResult> HandleAsync(HttpContext context, ISubscriptionService billing) =>
        Results.Ok(await billing.ListPlansAsync(context.RequestAborted));
}

public sealed class MySubscriptionsEndpoint : IEndpoint<IResult, HttpContext, ISubscriptionService>
{
    public void AddRoute(IEndpointRouteBuilder app) => app.MapGet("api/my-subscriptions", HandleAsync)
        .ForShopper().Produces<MySubscriptions>();

    public async Task<IResult> HandleAsync(HttpContext context, ISubscriptionService billing) =>
        Results.Ok(await billing.ListMineAsync(context.Shopper(), context.RequestAborted));
}

public sealed class SubscribeRequest : BaseRequest
{
    public string? ProductHandle { get; init; }
}

public sealed class SubscribeEndpoint : IEndpoint<IResult, SubscribeRequest, HttpContext, ISubscriptionService>
{
    public void AddRoute(IEndpointRouteBuilder app) => app.MapPost("api/subscriptions", HandleAsync)
        .ForShopper().Produces<Enrollment>(201).Produces<Enrollment>().Produces<Enrollment>(202)
        .ProducesProblem(400).ProducesProblem(422);

    public async Task<IResult> HandleAsync(SubscribeRequest request, HttpContext context, ISubscriptionService billing)
    {
        if (string.IsNullOrWhiteSpace(request.ProductHandle) || request.ProductHandle.Length > 255)
            return Results.Problem(statusCode: 400, title: "A valid productHandle is required.");
        var result = await billing.SubscribeAsync(context.Shopper(), request.ProductHandle, context.RequestAborted);
        if (result.IsPending) return Results.Accepted("/api/my-subscriptions", result);
        return result.Created ? Results.Created("/api/my-subscriptions", result) : Results.Ok(result);
    }
}

internal static class SubscriptionRoutes
{
    internal static Shopper Shopper(this HttpContext context) => (Shopper)context.Items[typeof(Shopper)]!;

    internal static RouteHandlerBuilder ForShopper(this RouteHandlerBuilder route) => route
        .WithTags("SubscriptionEndpoints")
        .RequireAuthorization(new AuthorizeAttribute { AuthenticationSchemes = JwtBearerDefaults.AuthenticationScheme })
        .Produces(401).ProducesProblem(502).ProducesProblem(503).ProducesProblem(504)
        .AddEndpointFilter<ShopperFilter>();
}

internal sealed class ShopperFilter(ILogger<ShopperFilter> logger) : IEndpointFilter
{
    public async ValueTask<object?> InvokeAsync(EndpointFilterInvocationContext invocation, EndpointFilterDelegate next)
    {
        var context = invocation.HttpContext;
        context.Response.Headers.CacheControl = "no-store";
        try
        {
            var name = context.User.Identity?.Name;
            if (string.IsNullOrWhiteSpace(name)) return Results.Unauthorized();
            var user = await context.RequestServices.GetRequiredService<UserManager<ApplicationUser>>().FindByNameAsync(name);
            var id = context.User.FindFirstValue(ClaimTypes.NameIdentifier);
            var email = context.User.FindFirstValue(ClaimTypes.Email);
            // The two in-memory hosts seed separate copies of the demo accounts.
            // Prefer PublicApi's canonical copy; Web-only registrations have signed ID/email.
            bool inMemory = context.RequestServices.GetRequiredService<IConfiguration>().GetValue<bool>("UseOnlyInMemoryDatabase");
            if (!inMemory && (user == null || (id != null && id != user.Id))) return Results.Unauthorized();
            if (user != null)
            {
                id = user.Id;
                email = user.Email;
            }
            if (string.IsNullOrWhiteSpace(id) || string.IsNullOrWhiteSpace(email)) return Results.Unauthorized();
            context.Items[typeof(Shopper)] = new Shopper(id, email);
            return await next(invocation);
        }
        catch (BillingException e)
        {
            var (status, title) = e.Failure switch
            {
                BillingFailure.InvalidPlan => (400, "Choose an available subscription plan."),
                BillingFailure.IncompleteCatalog => (503, "The plan list is incomplete. Enrollment is unavailable."),
                BillingFailure.Rejected => (422, "Billing could not accept this enrollment."),
                BillingFailure.Unavailable => (503, "Billing is temporarily unavailable."),
                BillingFailure.Timeout => (504, "Billing did not respond in time."),
                _ => (502, "Billing returned an unexpected response.")
            };
            logger.Log(status >= 500 ? LogLevel.Error : LogLevel.Warning,
                "Subscription request: {Reason} {Status}", e.Failure, status);
            return Results.Problem(statusCode: status, title: title);
        }
        catch (Exception e) when (!context.RequestAborted.IsCancellationRequested)
        {
            logger.LogError("Subscription request failed: {Kind}, trace {Trace}", e.GetType().Name, context.TraceIdentifier);
            return Results.Problem(statusCode: 500, title: "Unable to process subscription request.");
        }
    }
}
