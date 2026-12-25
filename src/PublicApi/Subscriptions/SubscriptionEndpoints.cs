using System;
using System.Collections.Generic;
using System.Data.Common;
using System.Net;
using System.Net.Http;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.AspNetCore.Authentication.JwtBearer;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Identity;
using Microsoft.AspNetCore.Mvc;
using Microsoft.AspNetCore.Routing;
using Microsoft.EntityFrameworkCore;
using Microsoft.eShopWeb.Infrastructure.Identity;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;

namespace Microsoft.eShopWeb.PublicApi.Subscriptions;

internal static class SubscriptionEndpoints
{
    public static void AddSubscriptions(this IServiceCollection services, IConfiguration configuration)
    {
        services.Configure<MaxioOptions>(configuration.GetSection("Maxio"));
        services.AddHttpClient<MaxioClient>(client => client.Timeout = TimeSpan.FromSeconds(15))
            .ConfigurePrimaryHttpMessageHandler(() => new HttpClientHandler { AllowAutoRedirect = false, UseCookies = false })
            .RemoveAllLoggers();
        services.AddSingleton<EnrollmentLocks>();
        services.AddScoped<SubscriptionService>();
    }

    public static void MapSubscriptions(this IEndpointRouteBuilder app)
    {
        var routes = app.MapGroup("/api")
            .WithTags("Subscriptions")
            .RequireAuthorization(new AuthorizeAttribute { AuthenticationSchemes = JwtBearerDefaults.AuthenticationScheme })
            .AddEndpointFilter(HandleBillingErrorsAsync);

        routes.MapGet("/subscription-plans", GetPlansAsync)
            .WithName("ListSubscriptionPlans")
            .Produces<IReadOnlyList<SubscriptionPlanDto>>();
        routes.MapPost("/subscriptions", SubscribeAsync)
            .WithName("Subscribe")
            .Produces<SubscriptionDto>(StatusCodes.Status201Created)
            .Produces<SubscriptionDto>()
            .ProducesProblem(StatusCodes.Status400BadRequest)
            .ProducesProblem(StatusCodes.Status404NotFound)
            .ProducesProblem(StatusCodes.Status422UnprocessableEntity);
        routes.MapGet("/my-subscriptions", GetMySubscriptionsAsync)
            .WithName("ListMySubscriptions")
            .Produces<IReadOnlyList<SubscriptionDto>>();
    }

    private static async Task<IResult> GetPlansAsync(SubscriptionService billing, CancellationToken ct) =>
        Results.Ok(await billing.GetPlansAsync(ct));

    private static async Task<IResult> SubscribeAsync([FromBody] SubscribeRequest request, HttpContext context,
        UserManager<ApplicationUser> users, SubscriptionService billing, CancellationToken ct)
    {
        var user = await users.GetUserAsync(context.User);
        if (user is null) return Results.Unauthorized();
        if (string.IsNullOrWhiteSpace(request.PlanHandle) || request.PlanHandle.Length > 200)
            return Results.Problem(statusCode: StatusCodes.Status400BadRequest, title: "A valid planHandle is required.");

        var (subscription, created) = await billing.SubscribeAsync(user, request.PlanHandle, ct);
        return created ? Results.Json(subscription, statusCode: StatusCodes.Status201Created) : Results.Ok(subscription);
    }

    private static async Task<IResult> GetMySubscriptionsAsync(HttpContext context, UserManager<ApplicationUser> users,
        SubscriptionService billing, CancellationToken ct)
    {
        var user = await users.GetUserAsync(context.User);
        return user is null ? Results.Unauthorized() : Results.Ok(await billing.GetSubscriptionsAsync(user.Id, ct));
    }

    private static async ValueTask<object?> HandleBillingErrorsAsync(EndpointFilterInvocationContext context,
        EndpointFilterDelegate next)
    {
        context.HttpContext.Response.Headers.CacheControl = "no-store";
        var logger = context.HttpContext.RequestServices.GetRequiredService<ILogger<SubscriptionService>>();
        try
        {
            return await next(context);
        }
        catch (PlanUnavailableException)
        {
            return Results.Problem(statusCode: StatusCodes.Status404NotFound, title: "The plan is not available for signup.");
        }
        catch (BillingEmailRequiredException)
        {
            return Results.Problem(statusCode: StatusCodes.Status422UnprocessableEntity, title: "An account email is required to subscribe.");
        }
        catch (EnrollmentPendingException)
        {
            context.HttpContext.Response.Headers.RetryAfter = "5";
            return Results.Problem(statusCode: StatusCodes.Status503ServiceUnavailable,
                title: "The enrollment outcome is not confirmed. Check your subscriptions or retry this same request later.");
        }
        catch (BillingUnavailableException ex)
        {
            logger.LogWarning("Billing is unavailable: {Reason}", ex.Message);
            return Results.Problem(statusCode: StatusCodes.Status503ServiceUnavailable, title: "Subscription billing is not configured.");
        }
        catch (Exception ex) when (ex is DbException or DbUpdateException)
        {
            logger.LogError(ex, "The subscription endpoint could not access the identity database.");
            return Results.Problem(statusCode: StatusCodes.Status503ServiceUnavailable, title: "Subscription billing is temporarily unavailable.");
        }
        catch (MaxioException ex)
        {
            logger.LogWarning("Maxio operation {Operation} did not complete successfully (HTTP {StatusCode}).", ex.Operation, (int?)ex.Status);
            return ex.ValidationError
                ? Results.Problem(statusCode: StatusCodes.Status422UnprocessableEntity, title: "Maxio could not accept the enrollment.")
                : ex.Status is HttpStatusCode.TooManyRequests or HttpStatusCode.ServiceUnavailable
                    ? Results.Problem(statusCode: StatusCodes.Status503ServiceUnavailable, title: "The billing service is temporarily unavailable.")
                    : Results.Problem(statusCode: StatusCodes.Status502BadGateway, title: "The billing service did not return a usable response.");
        }
    }}
