using System;
using System.Net.Http;
using System.Security.Claims;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.AspNetCore.Authentication.JwtBearer;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Identity;
using Microsoft.AspNetCore.Routing;
using Microsoft.eShopWeb.Infrastructure.Identity;
using Microsoft.Extensions.Logging;

namespace Microsoft.eShopWeb.PublicApi.Subscriptions;

public static class SubscriptionEndpoints
{
    public static void MapSubscriptionEndpoints(this IEndpointRouteBuilder app)
    {
        var group = app.MapGroup("/api").WithTags("Subscriptions")
            .RequireAuthorization(new AuthorizeAttribute { AuthenticationSchemes = JwtBearerDefaults.AuthenticationScheme });

        group.MapGet("/subscription-plans", (SubscriptionService service, ILoggerFactory logs, CancellationToken ct) =>
            Execute(async () => Results.Ok(await service.Plans(ct)), logs));

        group.MapGet("/my-subscriptions", (ClaimsPrincipal principal, UserManager<ApplicationUser> users, SubscriptionService service, ILoggerFactory logs, CancellationToken ct) =>
            Execute(async () =>
            {
                var user = await FindUser(principal, users);
                return user == null ? Results.Unauthorized() : Results.Ok(await service.Mine(user, ct));
            }, logs));

        group.MapPost("/subscriptions", (SubscribeRequest request, ClaimsPrincipal principal, UserManager<ApplicationUser> users, SubscriptionService service, ILoggerFactory logs, CancellationToken ct) =>
            Execute(async () =>
            {
                if (string.IsNullOrWhiteSpace(request.PlanHandle) || request.PlanHandle.Length > 255 || request.PlanHandle != request.PlanHandle.Trim())
                    return Results.BadRequest(new { error = "A valid planHandle is required." });
                var user = await FindUser(principal, users);
                return user == null ? Results.Unauthorized() : Results.Ok(await service.Subscribe(user, request.PlanHandle, ct));
            }, logs));
    }

    private static Task<ApplicationUser?> FindUser(ClaimsPrincipal principal, UserManager<ApplicationUser> users) =>
        principal.Identity?.Name is string name ? users.FindByNameAsync(name) : Task.FromResult<ApplicationUser?>(null);

    private static async Task<IResult> Execute(Func<Task<IResult>> action, ILoggerFactory logs)
    {
        try { return await action(); }
        catch (PlanNotFoundException) { return Results.NotFound(new { error = "Plan not found." }); }
        catch (PaymentRequiredException) { return Results.UnprocessableEntity(new { error = "This plan requires a payment method; payment collection is not supported here." }); }
        catch (MissingEmailException) { return Results.UnprocessableEntity(new { error = "The account needs an email address to subscribe." }); }
        catch (EnrollmentPendingException) { return Results.Conflict(new { error = "This enrollment is pending reconciliation; retry later or contact support." }); }
        catch (MaxioException ex)
        {
            logs.CreateLogger("Maxio").LogWarning("Maxio request failed with status {StatusCode}", ex.StatusCode);
            return Results.Problem("The billing service could not complete the request. If enrollment was attempted, retry to check its status.", statusCode: 502);
        }
        catch (HttpRequestException)
        {
            logs.CreateLogger("Maxio").LogWarning("Maxio request failed due to a network error.");
            return Results.Problem("The billing service is unavailable. If enrollment was attempted, retry to check its status.", statusCode: 502);
        }
        catch (TaskCanceledException)
        {
            return Results.Problem("The billing service timed out. If enrollment was attempted, retry to check its status.", statusCode: 504);
        }
    }
}
