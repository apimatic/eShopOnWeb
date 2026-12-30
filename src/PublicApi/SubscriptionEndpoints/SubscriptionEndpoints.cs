using System;
using System.Net;
using System.Threading;
using System.Threading.Tasks;
using MaxioAdvancedBilling.Core.Exceptions;
using Microsoft.AspNetCore.Authentication.JwtBearer;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Routing;
using Microsoft.eShopWeb.Infrastructure.Identity;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using MinimalApi.Endpoint;

namespace Microsoft.eShopWeb.PublicApi.SubscriptionEndpoints;

public sealed class ListPlansEndpoint : IEndpoint<IResult, HttpContext, SubscriptionService>
{
    public void AddRoute(IEndpointRouteBuilder app) =>
        app.MapGet("api/subscription-plans", HandleAsync)
            .Produces<PlansResponse>().ForShopper();

    public Task<IResult> HandleAsync(HttpContext context, SubscriptionService service) =>
        BillingEndpoint.ExecuteAsync(context, service, async (_, ct) =>
            Results.Ok(new PlansResponse(await service.PlansAsync(ct))));
}

public sealed class MySubscriptionsEndpoint : IEndpoint<IResult, HttpContext, SubscriptionService>
{
    public void AddRoute(IEndpointRouteBuilder app) =>
        app.MapGet("api/my-subscriptions", HandleAsync)
            .Produces<SubscriptionsResponse>().ForShopper();

    public Task<IResult> HandleAsync(HttpContext context, SubscriptionService service) =>
        BillingEndpoint.ExecuteAsync(context, service, async (user, ct) =>
            Results.Ok(new SubscriptionsResponse(await service.MineAsync(user, ct))));
}

public sealed class SubscribeEndpoint : IEndpoint<IResult, SubscribeRequest, HttpContext, SubscriptionService>
{
    public void AddRoute(IEndpointRouteBuilder app) =>
        app.MapPost("api/subscriptions", HandleAsync)
            .Produces<ShopperSubscription>(201).Produces<ShopperSubscription>()
            .Produces(202).ProducesProblem(400).ProducesProblem(422).ForShopper();

    public Task<IResult> HandleAsync(SubscribeRequest request, HttpContext context, SubscriptionService service) =>
        BillingEndpoint.ExecuteAsync(context, service, async (user, ct) =>
        {
            if (string.IsNullOrWhiteSpace(request.ProductHandle))
                return Results.Problem(statusCode: 400, title: "Choose a productHandle from subscription-plans.");
            if (string.IsNullOrWhiteSpace(user.Email))
                return Results.Problem(statusCode: 422, title: "An account email is required to subscribe.");

            var (subscription, created) = await service.SubscribeAsync(user, request.ProductHandle, ct);
            return created ? Results.Created("/api/my-subscriptions", subscription) : Results.Ok(subscription);
        });
}

internal static class BillingEndpoint
{
    internal static RouteHandlerBuilder ForShopper(this RouteHandlerBuilder route) =>
        route.RequireAuthorization(new AuthorizeAttribute { AuthenticationSchemes = JwtBearerDefaults.AuthenticationScheme })
            .WithTags("SubscriptionEndpoints").Produces(401).ProducesProblem(502).ProducesProblem(503)
            .ProducesProblem(504);

    internal static async Task<IResult> ExecuteAsync(HttpContext context, SubscriptionService service,
        Func<ApplicationUser, CancellationToken, Task<IResult>> action)
    {
        context.Response.Headers.CacheControl = "no-store";
        using var budget = CancellationTokenSource.CreateLinkedTokenSource(context.RequestAborted);
        budget.CancelAfter(TimeSpan.FromSeconds(30));
        try
        {
            var user = await service.ResolveAsync(context.User);
            return user == null ? Results.Unauthorized() : await action(user, budget.Token);
        }
        catch (PlanUnavailableException)
        {
            return Results.Problem(statusCode: 400, title: "That plan is unavailable.");
        }
        catch (BillingPendingException)
        {
            return Results.Accepted("/api/my-subscriptions", new { status = "pending" });
        }
        catch (Exception ex)
        {
            var logger = context.RequestServices.GetRequiredService<ILogger<SubscriptionService>>();
            var status = (ex as ApiException)?.StatusCode;
            logger.LogWarning("Billing request {TraceId} failed with {Failure} and provider status {Status}",
                context.TraceIdentifier, ex.GetType().Name, status);

            return ex switch
            {
                OperationCanceledException or SdkTimeoutException =>
                    Results.Problem(statusCode: 504, title: "Billing request timed out."),
                ApiException when status is HttpStatusCode.BadRequest or HttpStatusCode.UnprocessableEntity =>
                    Results.Problem(statusCode: 422, title: "Billing could not accept the request."),
                SdkConnectionException or ApiException { StatusCode: HttpStatusCode.TooManyRequests } =>
                    Results.Problem(statusCode: 503, title: "Billing is temporarily unavailable."),
                SdkException or BillingResponseException =>
                    Results.Problem(statusCode: 502, title: "Could not confirm the billing response."),
                _ => Results.Problem(statusCode: 500, title: "Could not process this billing request.")
            };
        }
    }
}
