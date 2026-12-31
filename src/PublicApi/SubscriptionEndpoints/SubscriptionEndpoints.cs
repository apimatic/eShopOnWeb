using System;
using System.IO;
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

namespace Microsoft.eShopWeb.PublicApi.SubscriptionEndpoints;

public class SubscriptionPlansEndpoint : IEndpoint<IResult, HttpContext>
{
    public void AddRoute(IEndpointRouteBuilder app) =>
        app.MapGet("api/subscription-plans", (Func<HttpContext, Task<IResult>>)HandleAsync)
            .Produces<SubscriptionPlansResponse>()
            .ForShoppers();

    public Task<IResult> HandleAsync(HttpContext context) =>
        BillingEndpoint.RunAsync(context, async (service, _, ct) => Results.Ok(await service.ListPlansAsync(ct)));
}

public class SubscribeEndpoint : IEndpoint<IResult, SubscribeRequest, HttpContext>
{
    public void AddRoute(IEndpointRouteBuilder app) =>
        app.MapPost("api/subscriptions", (SubscribeRequest request, HttpContext context) => HandleAsync(request, context))
            .Produces<SubscribeResponse>(201)
            .Produces<SubscribeResponse>()
            .ProducesProblem(400)
            .ProducesProblem(409)
            .ProducesProblem(422)
            .ForShoppers();

    public Task<IResult> HandleAsync(SubscribeRequest request, HttpContext context) =>
        BillingEndpoint.RunAsync(context, async (service, user, ct) =>
        {
            if (string.IsNullOrWhiteSpace(request.ProductHandle))
                return Results.Problem(statusCode: 400, title: "A productHandle is required.");

            var result = await service.SubscribeAsync(user, request.ProductHandle, ct);
            return result.Created ? Results.Created("/api/my-subscriptions", result) : Results.Ok(result);
        });
}

public class MySubscriptionsEndpoint : IEndpoint<IResult, HttpContext>
{
    public void AddRoute(IEndpointRouteBuilder app) =>
        app.MapGet("api/my-subscriptions", (Func<HttpContext, Task<IResult>>)HandleAsync)
            .Produces<MySubscriptionsResponse>()
            .ForShoppers();

    public Task<IResult> HandleAsync(HttpContext context) =>
        BillingEndpoint.RunAsync(context, async (service, user, ct) => Results.Ok(await service.ListMineAsync(user, ct)));
}

internal sealed class BillingProblem(int status, string title) : Exception(title)
{
    public int Status { get; } = status;
}

internal static class BillingEndpoint
{
    public static void ForShoppers(this RouteHandlerBuilder route) =>
        route.RequireAuthorization(new AuthorizeAttribute { AuthenticationSchemes = JwtBearerDefaults.AuthenticationScheme })
            .Produces(401)
            .ProducesProblem(502)
            .ProducesProblem(503)
            .ProducesProblem(504)
            .WithTags("SubscriptionEndpoints");

    public static async Task<IResult> RunAsync(HttpContext context,
        Func<SubscriptionService, ApplicationUser, CancellationToken, Task<IResult>> action)
    {
        context.Response.Headers.CacheControl = "no-store";
        using var deadline = CancellationTokenSource.CreateLinkedTokenSource(context.RequestAborted);
        deadline.CancelAfter(TimeSpan.FromSeconds(30));
        var services = context.RequestServices;
        try
        {
            var users = services.GetRequiredService<UserManager<ApplicationUser>>();
            var user = await users.GetUserAsync(context.User);
            if (user == null)
                return Results.Unauthorized();

            return await action(services.GetRequiredService<SubscriptionService>(), user, deadline.Token);
        }
        catch (Exception ex)
        {
            var (status, title) = ex switch
            {
                BillingProblem problem => (problem.Status, problem.Message),
                OperationCanceledException or SdkTimeoutException => (504, "Billing request timed out."),
                SdkConnectionException => (503, "Billing is temporarily unavailable."),
                ApiException api when (int)api.StatusCode == 429 => (503, "Billing is temporarily busy."),
                ApiException api when (int)api.StatusCode == 422 => (422, "Billing rejected the enrollment."),
                ApiException api when (int)api.StatusCode >= 500 => (503, "Billing is temporarily unavailable."),
                SdkException or InvalidDataException => (502, "Unexpected billing provider response."),
                _ => (500, "Could not process the billing request.")
            };
            var log = services.GetRequiredService<ILogger<SubscriptionService>>();
            log.Log(status == 500 ? LogLevel.Error : LogLevel.Warning,
                "Billing request {TraceId} returned {Status} ({Reason}, provider status {ProviderStatus})",
                context.TraceIdentifier, status, ex.GetType().Name, (int?)(ex as ApiException)?.StatusCode);
            return Results.Problem(statusCode: status, title: title);
        }
    }
}
