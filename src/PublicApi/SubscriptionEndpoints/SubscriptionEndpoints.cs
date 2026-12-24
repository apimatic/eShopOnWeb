using System;
using System.Diagnostics;
using System.Text.Json.Serialization;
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

public class ListPlansEndpoint : IEndpoint<IResult, HttpContext, ISubscriptionService>
{
    public void AddRoute(IEndpointRouteBuilder app) => app.MapGet("api/subscription-plans", HandleAsync)
        .Produces<PlanCatalog>().AsBillingEndpoint();

    public async Task<IResult> HandleAsync(HttpContext context, ISubscriptionService service) =>
        Results.Ok(await service.ListPlansAsync(context.RequestAborted));
}

public class MySubscriptionsEndpoint : IEndpoint<IResult, HttpContext, ISubscriptionService>
{
    public void AddRoute(IEndpointRouteBuilder app) => app.MapGet("api/my-subscriptions", HandleAsync)
        .Produces<SubscriptionAccount>().AsBillingEndpoint();

    public async Task<IResult> HandleAsync(HttpContext context, ISubscriptionService service) =>
        Results.Ok(await service.GetAccountAsync(BillingEndpoint.User(context).Id, context.RequestAborted));
}

[JsonUnmappedMemberHandling(JsonUnmappedMemberHandling.Disallow)]
public record SubscribeRequest(string ProductHandle, string? FirstName, string? LastName);

public class SubscribeEndpoint : IEndpoint<IResult, SubscribeRequest, HttpContext, ISubscriptionService>
{
    public void AddRoute(IEndpointRouteBuilder app) => app.MapPost("api/subscriptions", HandleAsync)
        .Produces<SubscriptionDetails>(201).Produces<SubscriptionDetails>().Produces(202).AsBillingEndpoint();

    public async Task<IResult> HandleAsync(SubscribeRequest request, HttpContext context, ISubscriptionService service)
    {
        if (string.IsNullOrWhiteSpace(request.ProductHandle) || request.ProductHandle.Length > 255)
            return Results.Problem("Select a productHandle from the available plans.", statusCode: 400);
        if (request.FirstName is { Length: > 100 } || request.LastName is { Length: > 100 } ||
            (request.FirstName == null) != (request.LastName == null))
            return Results.Problem("Provide both billing names, at most 100 characters each.", statusCode: 400);

        var user = BillingEndpoint.User(context);
        var shopper = new Shopper(user.Id, user.Email!, request.FirstName?.Trim(), request.LastName?.Trim());
        var result = await service.SubscribeAsync(shopper, request.ProductHandle, context.RequestAborted);
        const string account = "/api/my-subscriptions";
        if (result.Subscription == null) return Results.Accepted(account, new { pending = true });
        return result.Created ? Results.Created(account, result.Subscription) : Results.Ok(result.Subscription);
    }
}

internal static class BillingEndpoint
{
    public static ApplicationUser User(HttpContext context) => (ApplicationUser)context.Items[typeof(ApplicationUser)]!;

    public static RouteHandlerBuilder AsBillingEndpoint(this RouteHandlerBuilder route) => route
        .RequireAuthorization(new AuthorizeAttribute { AuthenticationSchemes = JwtBearerDefaults.AuthenticationScheme })
        .WithTags("SubscriptionEndpoints").Produces(401).ProducesProblem(400).ProducesProblem(409)
        .ProducesProblem(422).ProducesProblem(502).ProducesProblem(503).ProducesProblem(504)
        .AddEndpointFilter(async (invocation, next) =>
        {
            var context = invocation.HttpContext;
            context.Response.Headers.CacheControl = "no-store";
            var log = context.RequestServices.GetRequiredService<ILogger<SubscribeEndpoint>>();
            var start = Stopwatch.GetTimestamp();
            try
            {
                var users = context.RequestServices.GetRequiredService<UserManager<ApplicationUser>>();
                var user = await users.GetUserAsync(context.User);
                if (user == null || string.IsNullOrWhiteSpace(user.Email)) return Results.Unauthorized();
                context.Items[typeof(ApplicationUser)] = user;
                var result = await next(invocation);
                log.LogInformation("Billing {Path} {TraceId}: {Status} in {Duration}ms", context.Request.Path,
                    context.TraceIdentifier, (result as IStatusCodeHttpResult)?.StatusCode, Stopwatch.GetElapsedTime(start).TotalMilliseconds);
                return result;
            }
            catch (BillingException ex)
            {
                var (status, message) = ex.Failure switch
                {
                    BillingFailure.InvalidPlan => (400, "Select a currently available plan."),
                    BillingFailure.MissingNames => (400, "First-time subscribers must supply firstName and lastName."),
                    BillingFailure.OwnershipConflict => (409, "Billing account could not be verified."),
                    BillingFailure.Rejected => (422, "Billing details or enrollment were rejected."),
                    BillingFailure.IncompleteCatalog => (503, "The plan catalog is incomplete."),
                    BillingFailure.Unavailable => (503, "Billing is temporarily unavailable."),
                    BillingFailure.Timeout => (504, "Billing request timed out."),
                    _ => (502, "Could not verify the billing provider response.")
                };
                log.LogWarning("Billing request {TraceId}: {Failure}", context.TraceIdentifier, ex.Failure);
                return Results.Problem(message, statusCode: status);
            }
            catch (Exception ex)
            {
                log.LogError("Billing request {TraceId} failed ({Type})", context.TraceIdentifier, ex.GetType().Name);
                return Results.Problem("Unable to process the billing request.", statusCode: 500);
            }
        });
}
