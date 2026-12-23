using System;
using System.IO;
using System.Net;
using System.Threading;
using System.Threading.Tasks;
using MaxioAdvancedBilling.Core.Exceptions;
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

public sealed class SubscriptionPlansEndpoint : IEndpoint<IResult, HttpContext>
{
    public void AddRoute(IEndpointRouteBuilder app) =>
        app.MapGet("api/subscription-plans", (Func<HttpContext, Task<IResult>>)HandleAsync)
            .Produces<SubscriptionPlansResponse>()
            .ForShopper();

    public Task<IResult> HandleAsync(HttpContext context) =>
        context.WithBillingAsync(async (service, _, token) =>
            Results.Ok(new SubscriptionPlansResponse(await service.PlansAsync(token))));
}

public sealed class MySubscriptionsEndpoint : IEndpoint<IResult, HttpContext>
{
    public void AddRoute(IEndpointRouteBuilder app) =>
        app.MapGet("api/my-subscriptions", (Func<HttpContext, Task<IResult>>)HandleAsync)
            .Produces<MySubscriptionsResponse>()
            .ForShopper();

    public Task<IResult> HandleAsync(HttpContext context) =>
        context.WithBillingAsync(async (service, user, token) =>
            Results.Ok(new MySubscriptionsResponse(await service.MineAsync(user, token))));
}

public sealed class SubscribeEndpoint : IEndpoint<IResult, SubscribeRequest, HttpContext>
{
    public void AddRoute(IEndpointRouteBuilder app) =>
        app.MapPost("api/subscriptions", HandleAsync)
            .Produces<SubscribeResponse>(201)
            .Produces<SubscribeResponse>()
            .Produces(202)
            .ProducesProblem(400)
            .ProducesProblem(422)
            .ForShopper();

    public Task<IResult> HandleAsync(SubscribeRequest request, HttpContext context) =>
        context.WithBillingAsync(async (service, user, token) =>
        {
            if (string.IsNullOrWhiteSpace(request.ProductHandle))
                return Results.Problem(statusCode: 400, title: "A productHandle is required.");

            var (subscription, created) = await service.SubscribeAsync(user, request.ProductHandle, token);
            var response = new SubscribeResponse(request.CorrelationId(), subscription);
            return created ? Results.Created("/api/my-subscriptions", response) : Results.Ok(response);
        });
}

internal static class SubscriptionEndpoints
{
    public static void ForShopper(this RouteHandlerBuilder route) =>
        route.WithTags("SubscriptionEndpoints")
            .RequireAuthorization(new AuthorizeAttribute { AuthenticationSchemes = JwtBearerDefaults.AuthenticationScheme })
            .Produces(401)
            .ProducesProblem(502)
            .ProducesProblem(503)
            .ProducesProblem(504);

    public static async Task<IResult> WithBillingAsync(this HttpContext context,
        Func<SubscriptionService, ApplicationUser, CancellationToken, Task<IResult>> action)
    {
        context.Response.Headers.CacheControl = "no-store";
        using var budget = CancellationTokenSource.CreateLinkedTokenSource(context.RequestAborted);
        budget.CancelAfter(TimeSpan.FromSeconds(25));
        var services = context.RequestServices;
        try
        {
            var name = context.User.Identity?.Name;
            if (string.IsNullOrWhiteSpace(name))
                return Results.Unauthorized();
            var users = services.GetRequiredService<UserManager<ApplicationUser>>();
            // Tokens minted before the account ID claim was added only have a name.
            var user = users.GetUserId(context.User) == null
                ? await users.FindByNameAsync(name)
                : await users.GetUserAsync(context.User);
            if (user == null || string.IsNullOrWhiteSpace(user.Email))
                return Results.Unauthorized();

            return await action(services.GetRequiredService<SubscriptionService>(), user, budget.Token);
        }
        catch (PlanUnavailableException)
        {
            return Results.Problem(statusCode: 400, title: "Select an available subscription plan.");
        }
        catch (BillingPendingException)
        {
            context.Response.Headers.RetryAfter = "3";
            return Results.Accepted("/api/my-subscriptions", new { status = "pending" });
        }
        catch (Exception ex)
        {
            var status = (ex as ApiException)?.StatusCode;
            services.GetRequiredService<ILogger<SubscriptionService>>()
                .LogWarning("Billing request {TraceId} encountered {Failure} with upstream status {Status}",
                    context.TraceIdentifier, ex.GetType().Name, (int?)status);

            var (code, title) = ex switch
            {
                SdkTimeoutException or OperationCanceledException => (504, "Billing request timed out."),
                SdkConnectionException => (503, "Billing is temporarily unavailable."),
                IncompleteCatalogException => (502, "The available plan list is incomplete."),
                ApiException when status is HttpStatusCode.TooManyRequests or HttpStatusCode.ServiceUnavailable
                    => (503, "Billing is temporarily unavailable."),
                ApiException when status is HttpStatusCode.UnprocessableEntity or HttpStatusCode.BadRequest
                    => (422, "Billing could not accept this request."),
                ApiException when status == HttpStatusCode.Conflict => (409, "Billing request conflicts with an existing record."),
                SdkException or InvalidDataException => (502, "Unable to confirm the billing details."),
                _ => (500, "Unable to process the billing request.")
            };
            return Results.Problem(statusCode: code, title: title);
        }
    }
}
