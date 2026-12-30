using System;
using System.Net;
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
using Microsoft.eShopWeb.PublicApi.Subscriptions;
using Microsoft.Extensions.Logging;
using MinimalApi.Endpoint;

namespace Microsoft.eShopWeb.PublicApi.SubscriptionEndpoints;

public sealed class ListPlansEndpoint : IEndpoint<IResult, SubscriptionHandler>
{
    public void AddRoute(IEndpointRouteBuilder app) =>
        app.MapGet("api/subscription-plans", HandleAsync).ForShopper<PlansResponse>();

    public Task<IResult> HandleAsync(SubscriptionHandler handler) =>
        handler.ExecuteAsync((service, _, ct) => service.PlansAsync(ct));
}

public sealed class SubscribeEndpoint : IEndpoint<IResult, SubscribeRequest, SubscriptionHandler>
{
    public void AddRoute(IEndpointRouteBuilder app) =>
        app.MapPost("api/subscriptions", HandleAsync).ForShopper<SubscribeResponse>()
            .ProducesProblem(400).ProducesProblem(409).ProducesProblem(422);

    public Task<IResult> HandleAsync(SubscribeRequest request, SubscriptionHandler handler) =>
        handler.ExecuteAsync((service, user, ct) => service.SubscribeAsync(user, request, ct));
}

public sealed class MySubscriptionsEndpoint : IEndpoint<IResult, SubscriptionHandler>
{
    public void AddRoute(IEndpointRouteBuilder app) =>
        app.MapGet("api/my-subscriptions", HandleAsync).ForShopper<MySubscriptionsResponse>();

    public Task<IResult> HandleAsync(SubscriptionHandler handler) =>
        handler.ExecuteAsync((service, user, ct) => service.MineAsync(user, ct));
}

internal static class SubscriptionRoute
{
    public static RouteHandlerBuilder ForShopper<T>(this RouteHandlerBuilder route) =>
        route.RequireAuthorization(new AuthorizeAttribute { AuthenticationSchemes = JwtBearerDefaults.AuthenticationScheme })
            .WithTags("SubscriptionEndpoints")
            .Produces<T>().Produces(401).ProducesProblem(502).ProducesProblem(503).ProducesProblem(504);
}

public sealed class SubscriptionHandler(IHttpContextAccessor accessor, UserManager<ApplicationUser> users,
    SubscriptionService service, ILogger<SubscriptionHandler> logger)
{
    public async Task<IResult> ExecuteAsync<T>(Func<SubscriptionService, ApplicationUser, CancellationToken, Task<T>> action)
    {
        var context = accessor.HttpContext!;
        context.Response.Headers.CacheControl = "no-store";
        using var deadline = CancellationTokenSource.CreateLinkedTokenSource(context.RequestAborted);
        deadline.CancelAfter(TimeSpan.FromSeconds(30));

        try
        {
            var name = context.User.Identity?.Name;
            var user = name == null ? null : await users.FindByNameAsync(name);
            if (user == null || string.IsNullOrWhiteSpace(user.Email))
                return Results.Unauthorized();

            return Results.Ok(await action(service, user, deadline.Token));
        }
        catch (PlanUnavailableException)
        {
            return Results.Problem(statusCode: 400, title: "Choose a productHandle from the available plans.");
        }
        catch (BillingPendingException)
        {
            context.Response.Headers.RetryAfter = "5";
            return Results.Problem(statusCode: 409, title: "Enrollment is being confirmed. Check your subscriptions shortly.");
        }
        catch (Exception ex)
        {
            // Provider errors can include account details and request URLs.
            logger.LogWarning("Billing request {TraceId} failed with {Reason}, upstream status {Status}",
                context.TraceIdentifier, ex.GetType().Name, (ex as ApiException)?.StatusCode);

            return ex switch
            {
                ApiException<CreateCustomerError> e when e.Error.TryGetCustomerErrorResponseModel(out _) =>
                    Results.Problem(statusCode: 422, title: "Billing rejected the customer details."),
                ApiException<CreateSubscriptionError> e when e.Error.TryGetErrorListResponseModel(out _) =>
                    Results.Problem(statusCode: 422, title: "Billing rejected this enrollment."),
                SdkTimeoutException or OperationCanceledException =>
                    Results.Problem(statusCode: 504, title: "Billing timed out. Check your subscriptions before retrying."),
                SdkConnectionException or IncompleteCatalogException or
                    ApiException { StatusCode: HttpStatusCode.TooManyRequests or HttpStatusCode.ServiceUnavailable } =>
                    Results.Problem(statusCode: 503, title: "Billing is temporarily unavailable."),
                SdkException or System.IO.InvalidDataException =>
                    Results.Problem(statusCode: 502, title: "Billing returned an unexpected response."),
                _ => Results.Problem(statusCode: 500, title: "Unable to complete the subscription request.")
            };
        }
    }
}
