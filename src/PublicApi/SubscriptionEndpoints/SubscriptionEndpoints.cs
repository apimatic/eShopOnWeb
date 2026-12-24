using System;
using System.Collections.Generic;
using System.Net;
using System.Net.Http;
using System.Security.Claims;
using System.Text.Json;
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
using Microsoft.eShopWeb.Infrastructure.Maxio;
using Microsoft.Extensions.Logging;
using MinimalApi.Endpoint;

namespace Microsoft.eShopWeb.PublicApi.SubscriptionEndpoints;

public class SubscriptionEndpoints : IEndpoint
{
    public void AddRoute(IEndpointRouteBuilder app)
    {
        var routes = app.MapGroup("api")
            .RequireAuthorization(new AuthorizeAttribute { AuthenticationSchemes = JwtBearerDefaults.AuthenticationScheme })
            .WithTags("SubscriptionEndpoints")
            .AddEndpointFilter<BillingErrorFilter>();

        var plans = routes.MapGet("subscription-plans", ListPlansAsync).Produces<ListPlansResponse>();
        var mine = routes.MapGet("my-subscriptions", ListMineAsync).Produces<ListSubscriptionsResponse>();
        var subscribe = routes.MapPost("subscriptions", SubscribeAsync)
            .Produces<SubscribeResponse>(StatusCodes.Status201Created)
            .Produces<SubscribeResponse>()
            .ProducesProblem(StatusCodes.Status400BadRequest)
            .ProducesProblem(StatusCodes.Status404NotFound)
            .ProducesProblem(StatusCodes.Status422UnprocessableEntity);

        foreach (var route in new[] { plans, mine, subscribe })
        {
            route.Produces(StatusCodes.Status401Unauthorized)
                .ProducesProblem(StatusCodes.Status502BadGateway)
                .ProducesProblem(StatusCodes.Status503ServiceUnavailable)
                .ProducesProblem(StatusCodes.Status504GatewayTimeout);
        }
    }

    private static async Task<IResult> ListPlansAsync(ISubscriptionBilling billing, CancellationToken token) =>
        Results.Ok(new ListPlansResponse(await billing.ListPlansAsync(token)));

    private static async Task<IResult> ListMineAsync(ClaimsPrincipal principal, UserManager<ApplicationUser> users,
        ISubscriptionBilling billing, CancellationToken token)
    {
        var user = await GetUserAsync(principal, users);
        if (user == null) return Results.Unauthorized();

        return Results.Ok(new ListSubscriptionsResponse(await billing.ListSubscriptionsAsync(user.Id, token)));
    }

    private static async Task<IResult> SubscribeAsync(SubscribeRequest request, ClaimsPrincipal principal,
        UserManager<ApplicationUser> users, ISubscriptionBilling billing, CancellationToken token)
    {
        if (string.IsNullOrWhiteSpace(request.ProductHandle))
        {
            return Results.Problem(statusCode: 400, title: "A productHandle is required.");
        }

        var user = await GetUserAsync(principal, users);
        if (user == null) return Results.Unauthorized();
        if (string.IsNullOrWhiteSpace(user.Email))
        {
            return Results.Problem(statusCode: 422, title: "Your account must have an email address to subscribe.");
        }

        var enrollment = await billing.SubscribeAsync(user.Id, user.Email, request.ProductHandle, token);
        if (enrollment == null) return Results.Problem(statusCode: 404, title: "Subscription plan not found.");

        var response = new SubscribeResponse(request, enrollment.Subscription);
        return enrollment.Created ? Results.Created("/api/my-subscriptions", response) : Results.Ok(response);
    }

    private static Task<ApplicationUser?> GetUserAsync(ClaimsPrincipal principal, UserManager<ApplicationUser> users)
    {
        // Pre-existing eShop JWTs only carry the username.
        if (users.GetUserId(principal) != null) return users.GetUserAsync(principal);
        return principal.Identity?.Name is string name ? users.FindByNameAsync(name) : Task.FromResult<ApplicationUser?>(null);
    }
}

public class SubscribeRequest : BaseRequest
{
    public string? ProductHandle { get; init; }
}

public class SubscribeResponse(SubscribeRequest request, Subscription subscription) : BaseResponse(request.CorrelationId())
{
    public Subscription Subscription { get; } = subscription;
}

public class ListPlansResponse(IReadOnlyList<SubscriptionPlan> plans) : BaseResponse
{
    public IReadOnlyList<SubscriptionPlan> Plans { get; } = plans;
}

public class ListSubscriptionsResponse(IReadOnlyList<Subscription> subscriptions) : BaseResponse
{
    public IReadOnlyList<Subscription> Subscriptions { get; } = subscriptions;
}

internal sealed class BillingErrorFilter(ILogger<BillingErrorFilter> logger) : IEndpointFilter
{
    public async ValueTask<object?> InvokeAsync(EndpointFilterInvocationContext context, EndpointFilterDelegate next)
    {
        context.HttpContext.Response.Headers.CacheControl = "no-store";
        try
        {
            return await next(context);
        }
        catch (MaxioConfigurationException)
        {
            logger.LogError("Missing or invalid Maxio configuration");
            return Results.Problem(statusCode: 503, title: "Subscription billing is not configured.");
        }
        catch (HttpRequestException ex)
        {
            logger.LogWarning("Billing provider request failed with status {StatusCode}", ex.StatusCode);
            return ex.StatusCode switch
            {
                HttpStatusCode.UnprocessableEntity => Results.Problem(statusCode: 422, title: "The billing provider rejected the enrollment."),
                HttpStatusCode.TooManyRequests or HttpStatusCode.ServiceUnavailable => Results.Problem(statusCode: 503, title: "Billing is temporarily unavailable."),
                _ => Results.Problem(statusCode: 502, title: "The billing provider request failed.")
            };
        }
        catch (JsonException)
        {
            logger.LogWarning("Invalid response from billing provider");
            return Results.Problem(statusCode: 502, title: "Invalid response from the billing provider.");
        }
        catch (OperationCanceledException) when (!context.HttpContext.RequestAborted.IsCancellationRequested)
        {
            return Results.Problem(statusCode: 504, title: "The billing provider timed out.");
        }
    }
}
