using System;
using System.Collections.Generic;
using System.Threading;
using System.Threading.Tasks;
using MaxioAdvancedBilling.Core.Exceptions;
using MaxioAdvancedBilling.Errors;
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

public sealed class SubscriptionPlansEndpoint : IEndpoint<IResult, HttpContext>
{
    public void AddRoute(IEndpointRouteBuilder app) =>
        app.MapGet("api/subscription-plans", (Func<HttpContext, Task<IResult>>)HandleAsync)
            .Produces<PlansResponse>().ForShopper();

    public Task<IResult> HandleAsync(HttpContext context) =>
        SubscriptionEndpoint.RunAsync(context, async (billing, _, ct) =>
            Results.Ok(new PlansResponse(await billing.PlansAsync(ct))));
}

public sealed class MySubscriptionsEndpoint : IEndpoint<IResult, HttpContext>
{
    public void AddRoute(IEndpointRouteBuilder app) =>
        app.MapGet("api/my-subscriptions", (Func<HttpContext, Task<IResult>>)HandleAsync)
            .Produces<SubscriptionsResponse>().ForShopper();

    public Task<IResult> HandleAsync(HttpContext context) =>
        SubscriptionEndpoint.RunAsync(context, async (billing, user, ct) =>
            Results.Ok(new SubscriptionsResponse(await billing.MineAsync(user, ct))));
}

public sealed class SubscribeEndpoint : IEndpoint<IResult, SubscribeRequest, HttpContext>
{
    public void AddRoute(IEndpointRouteBuilder app) =>
        app.MapPost("api/subscriptions", (SubscribeRequest request, HttpContext context) => HandleAsync(request, context))
            .Produces<SubscribeResponse>(201).Produces<SubscribeResponse>()
            .ProducesProblem(400).ProducesProblem(409).ProducesProblem(422).ForShopper();

    public Task<IResult> HandleAsync(SubscribeRequest request, HttpContext context) =>
        SubscriptionEndpoint.RunAsync(context, async (billing, user, ct) =>
        {
            var (subscription, created) = await billing.SubscribeAsync(user, request.ProductHandle, ct);
            var response = new SubscribeResponse(subscription);
            return created ? Results.Created("/api/my-subscriptions", response) : Results.Ok(response);
        });
}

public sealed record PlansResponse(List<SubscriptionPlan> Plans);
public sealed record SubscriptionsResponse(List<SubscriptionDetails> Subscriptions);
public sealed record SubscribeResponse(SubscriptionDetails Subscription);

internal static class SubscriptionEndpoint
{
    public static void ForShopper(this RouteHandlerBuilder route) =>
        route.RequireAuthorization(new AuthorizeAttribute { AuthenticationSchemes = JwtBearerDefaults.AuthenticationScheme })
            .WithTags("SubscriptionEndpoints")
            .Produces(401).ProducesProblem(502).ProducesProblem(503).ProducesProblem(504);

    public static async Task<IResult> RunAsync(HttpContext context,
        Func<MaxioSubscriptions, ApplicationUser, CancellationToken, Task<IResult>> action)
    {
        context.Response.Headers.CacheControl = "no-store";
        var logger = context.RequestServices.GetRequiredService<ILogger<MaxioSubscriptions>>();
        using var deadline = CancellationTokenSource.CreateLinkedTokenSource(context.RequestAborted);
        deadline.CancelAfter(TimeSpan.FromSeconds(30));
        try
        {
            var users = context.RequestServices.GetRequiredService<UserManager<ApplicationUser>>();
            var user = await users.GetUserAsync(context.User);
            if (user == null)
                return Results.Unauthorized();

            return await action(context.RequestServices.GetRequiredService<MaxioSubscriptions>(), user, deadline.Token);
        }
        catch (BillingException ex)
        {
            if (ex.Status >= 500)
                logger.LogWarning("Billing request {Path} failed ({Reason}), trace {TraceId}",
                    context.Request.Path, ex.Message, context.TraceIdentifier);
            return Results.Problem(statusCode: ex.Status, title: ex.Message);
        }
        catch (Exception ex)
        {
            // Never send SDK exception messages, request URLs, or provider bodies to the caller or logs.
            var (status, message) = ex switch
            {
                OperationCanceledException or SdkTimeoutException => (504, "Billing timed out."),
                SdkConnectionException or ApiException { StatusCode: System.Net.HttpStatusCode.TooManyRequests }
                    => (503, "Billing is temporarily unavailable."),
                ApiException<CreateCustomerError> e when e.Error.TryGetCustomerErrorResponseModel(out _)
                    => (422, "Billing rejected the customer details."),
                ApiException<CreateSubscriptionError> e when e.Error.TryGetErrorListResponseModel(out _)
                    => (422, "Billing rejected this enrollment."),
                SdkException => (502, "Billing could not process the request."),
                _ => (500, "The subscription request could not be completed.")
            };
            logger.Log(status == 500 ? LogLevel.Error : LogLevel.Warning,
                "Billing request {Path} failed ({Failure}, HTTP {Status}), trace {TraceId}",
                context.Request.Path, ex.GetType().Name, (int?)(ex as ApiException)?.StatusCode, context.TraceIdentifier);
            return Results.Problem(statusCode: status, title: message);
        }
    }
}
