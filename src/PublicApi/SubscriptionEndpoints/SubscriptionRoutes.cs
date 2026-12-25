using System;
using System.Collections.Generic;
using System.ComponentModel.DataAnnotations;
using System.Data.Common;
using System.Linq;
using System.Security.Claims;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.AspNetCore.Authentication.JwtBearer;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Identity;
using Microsoft.AspNetCore.Routing;
using Microsoft.EntityFrameworkCore;
using Microsoft.eShopWeb.Infrastructure.Identity;
using Microsoft.eShopWeb.PublicApi.SubscriptionEndpoints.Maxio;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;

namespace Microsoft.eShopWeb.PublicApi.SubscriptionEndpoints;

internal static class SubscriptionRoutes
{
    public static void MapSubscriptionEndpoints(this IEndpointRouteBuilder endpoints)
    {
        var group = endpoints.MapGroup("/api").WithTags("Subscriptions")
            .RequireAuthorization(policy => policy.AddAuthenticationSchemes(JwtBearerDefaults.AuthenticationScheme)
                .RequireAuthenticatedUser())
            .AddEndpointFilter(async (context, next) =>
            {
                context.HttpContext.Response.Headers.CacheControl = "no-store";
                return await next(context);
            });

        group.MapGet("/subscription-plans", (SubscriptionBilling billing, ILogger<SubscriptionBilling> logger,
            CancellationToken ct) => ExecuteAsync(async () => Results.Ok(await billing.GetPlansAsync(ct)), logger)).BillingErrors()
            .WithName("ListSubscriptionPlans").Produces<IReadOnlyList<SubscriptionPlan>>();

        group.MapPost("/subscriptions", SubscribeAsync).BillingErrors().WithName("Subscribe")
            .Produces<SubscriptionDetails>().Produces<SubscriptionDetails>(StatusCodes.Status201Created)
            .ProducesValidationProblem().Produces(StatusCodes.Status403Forbidden)
            .ProducesProblem(StatusCodes.Status404NotFound).ProducesProblem(StatusCodes.Status409Conflict)
            .ProducesProblem(StatusCodes.Status422UnprocessableEntity);

        group.MapGet("/my-subscriptions", GetMySubscriptionsAsync).BillingErrors().WithName("GetMySubscriptions")
            .Produces<IReadOnlyList<SubscriptionDetails>>();
    }

    private static RouteHandlerBuilder BillingErrors(this RouteHandlerBuilder endpoint) => endpoint
        .Produces(StatusCodes.Status401Unauthorized)
        .ProducesProblem(StatusCodes.Status502BadGateway)
        .ProducesProblem(StatusCodes.Status503ServiceUnavailable);

    private static Task<IResult> SubscribeAsync(SubscribeRequest request, ClaimsPrincipal caller,
        UserManager<ApplicationUser> users, SubscriptionBilling billing, IHostEnvironment environment,
        ILogger<SubscriptionBilling> logger, CancellationToken ct) => ExecuteAsync(async () =>
    {
        var user = await ResolveUserAsync(caller, users);
        if (user is null) return Results.Unauthorized();

        // The reference app seeds public credentials. They are for local demos, not live enrollments.
        if (!environment.IsDevelopment() && user.NormalizedUserName is "DEMOUSER@MICROSOFT.COM" or "ADMIN@MICROSOFT.COM")
            return Results.StatusCode(StatusCodes.Status403Forbidden);

        var errors = new List<ValidationResult>();
        if (!Validator.TryValidateObject(request, new ValidationContext(request), errors, validateAllProperties: true))
            return Results.ValidationProblem(errors.SelectMany(error => error.MemberNames.Select(name => (name, error.ErrorMessage)))
                .GroupBy(error => error.name).ToDictionary(group => group.Key, group => group.Select(error => error.ErrorMessage!).ToArray()));

        var enrollment = await billing.SubscribeAsync(user, request, ct);
        return enrollment.Created
            ? Results.Json(enrollment.Subscription, statusCode: StatusCodes.Status201Created)
            : Results.Ok(enrollment.Subscription);
    }, logger);

    private static Task<IResult> GetMySubscriptionsAsync(ClaimsPrincipal caller, UserManager<ApplicationUser> users,
        SubscriptionBilling billing, ILogger<SubscriptionBilling> logger, CancellationToken ct) => ExecuteAsync(async () =>
    {
        var user = await ResolveUserAsync(caller, users);
        return user is null ? Results.Unauthorized() : Results.Ok(await billing.GetSubscriptionsAsync(user.Id, ct));
    }, logger);

    private static async Task<ApplicationUser?> ResolveUserAsync(ClaimsPrincipal caller, UserManager<ApplicationUser> users) =>
        users.GetUserId(caller) is { } id ? await users.FindByIdAsync(id) : null;

    private static async Task<IResult> ExecuteAsync(Func<Task<IResult>> action, ILogger<SubscriptionBilling> logger)
    {
        try { return await action(); }
        catch (MaxioException ex) { return Results.Problem(statusCode: ex.StatusCode, title: ex.Message); }
        catch (Exception ex) when (ex is DbException or DbUpdateException)
        {
            logger.LogError("Billing could not access the enrollment or identity store ({ErrorType}).", ex.GetType().Name);
            var error = MaxioException.Unavailable();
            return Results.Problem(statusCode: error.StatusCode, title: error.Message);
        }
    }
}
