using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Threading;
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

public sealed class SubscribeRequest : BaseRequest
{
    public string? ProductHandle { get; init; }
}

public record PlansResponse(IReadOnlyList<SubscriptionPlan> Plans);
public record SubscribeResponse(SubscriptionSummary Subscription);

public sealed class SubscriptionPlansEndpoint : IEndpoint<IResult, HttpContext, ISubscriptionService>
{
    public void AddRoute(IEndpointRouteBuilder app) => app.MapGet("api/subscription-plans", HandleAsync)
        .ForShopper().Produces<PlansResponse>();

    public Task<IResult> HandleAsync(HttpContext context, ISubscriptionService billing) =>
        ShopperEndpoint.RunAsync(context, async (_, ct) => Results.Ok(new PlansResponse(await billing.ListPlansAsync(ct))));
}

public sealed class MySubscriptionsEndpoint : IEndpoint<IResult, HttpContext, ISubscriptionService>
{
    public void AddRoute(IEndpointRouteBuilder app) => app.MapGet("api/my-subscriptions", HandleAsync)
        .ForShopper().Produces<SubscriptionAccount>();

    public Task<IResult> HandleAsync(HttpContext context, ISubscriptionService billing) =>
        ShopperEndpoint.RunAsync(context, async (user, ct) => Results.Ok(await billing.GetAccountAsync(user.Id, ct)));
}

public sealed class SubscribeEndpoint : IEndpoint<IResult, SubscribeRequest, HttpContext, ISubscriptionService>
{
    public void AddRoute(IEndpointRouteBuilder app) => app.MapPost("api/subscriptions", HandleAsync)
        .ForShopper().Produces<SubscribeResponse>(201).Produces<SubscribeResponse>().Produces(202)
        .ProducesProblem(400).ProducesProblem(422).ProducesProblem(409);

    public Task<IResult> HandleAsync(SubscribeRequest request, HttpContext context, ISubscriptionService billing) =>
        ShopperEndpoint.RunAsync(context, async (user, ct) =>
        {
            if (string.IsNullOrWhiteSpace(request.ProductHandle) || request.ProductHandle.Length > 256)
                return Results.Problem(statusCode: 400, title: "Select a productHandle from subscription-plans.");
            var enrollment = await billing.SubscribeAsync(user.Id, user.Email!, request.ProductHandle, ct);
            var response = new SubscribeResponse(enrollment.Subscription);
            return enrollment.Created ? Results.Created(ShopperEndpoint.Account, response) : Results.Ok(response);
        });
}

internal static class ShopperEndpoint
{
    internal const string Account = "/api/my-subscriptions";

    internal static RouteHandlerBuilder ForShopper(this RouteHandlerBuilder route) => route
        .RequireAuthorization(new AuthorizeAttribute { AuthenticationSchemes = JwtBearerDefaults.AuthenticationScheme })
        .WithTags("SubscriptionEndpoints").Produces(401).ProducesProblem(502).ProducesProblem(503).ProducesProblem(504);

    internal static async Task<IResult> RunAsync(HttpContext context, Func<ApplicationUser, CancellationToken, Task<IResult>> action)
    {
        var logger = context.RequestServices.GetRequiredService<ILogger<SubscribeEndpoint>>();
        var start = Stopwatch.GetTimestamp();
        using var budget = CancellationTokenSource.CreateLinkedTokenSource(context.RequestAborted);
        budget.CancelAfter(TimeSpan.FromSeconds(20));
        context.Response.Headers.CacheControl = "no-store";
        try
        {
            var name = context.User.Identity?.Name;
            if (string.IsNullOrWhiteSpace(name)) return Results.Unauthorized();
            var users = context.RequestServices.GetRequiredService<UserManager<ApplicationUser>>();
            // Older PublicApi tokens only contain the name. New tokens bind to the
            // immutable user ID even if the login is changed or reassigned.
            var id = users.GetUserId(context.User);
            var shopper = await (id == null ? users.FindByNameAsync(name) : users.FindByIdAsync(id)).WaitAsync(budget.Token);
            if (string.IsNullOrWhiteSpace(shopper?.Email)) return Results.Unauthorized();
            return await action(shopper, budget.Token);
        }
        catch (BillingException ex)
        {
            logger.Log(ex.Error is BillingError.Conflict or BillingError.InvalidResponse ? LogLevel.Error : LogLevel.Warning,
                "Billing outcome {Error}", ex.Error);
            return ex.Error switch
            {
                BillingError.Pending => Results.Accepted(Account, new { pending = true }),
                BillingError.PlanUnavailable => Results.Problem(statusCode: 422, title: "The selected plan is not available."),
                BillingError.Rejected => Results.Problem(statusCode: 422, title: "Billing rejected the signup details."),
                BillingError.Conflict => Results.Problem(statusCode: 409, title: "Conflicting enrollment details."),
                BillingError.CatalogIncomplete => Results.Problem(statusCode: 503, title: "Plan list is incomplete.",
                    extensions: new Dictionary<string, object?> { ["code"] = "catalog_incomplete" }),
                BillingError.Unavailable => Results.Problem(statusCode: 503, title: "Billing temporarily unavailable."),
                BillingError.Timeout => Results.Problem(statusCode: 504, title: "Billing request timed out."),
                _ => Results.Problem(statusCode: 502, title: "Unable to verify billing details.")
            };
        }
        catch (OperationCanceledException)
        {
            return Results.Problem(statusCode: 504, title: "Billing request timed out.");
        }
        catch (Exception ex)
        {
            logger.LogError("Unexpected billing error: {Failure}", ex.GetType().Name);
            return Results.Problem(statusCode: 500, title: "Could not process billing request.");
        }
        finally
        {
            logger.LogInformation("Billing {Endpoint} took {Elapsed} ms, trace {Trace}", context.Request.Path,
                Stopwatch.GetElapsedTime(start).TotalMilliseconds, context.TraceIdentifier);
        }
    }
}
