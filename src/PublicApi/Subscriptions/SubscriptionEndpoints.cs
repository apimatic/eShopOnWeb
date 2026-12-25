using System;
using System.Net.Http;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.AspNetCore.Authentication.JwtBearer;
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
        var group = app.MapGroup("/api").RequireAuthorization(policy => policy.AddAuthenticationSchemes(JwtBearerDefaults.AuthenticationScheme).RequireAuthenticatedUser()).WithTags("Subscriptions");
        group.MapGet("/subscription-plans", async (SubscriptionService service, HttpContext context, ILoggerFactory logs, CancellationToken ct) =>
            await Execute(async () => Results.Ok(await service.Plans(ct)), logs, ct));
        group.MapGet("/my-subscriptions", async (SubscriptionService service, UserManager<ApplicationUser> users, HttpContext context, ILoggerFactory logs, CancellationToken ct) =>
            await Execute(async () => {
                var user = await CurrentUser(context, users);
                return user == null ? Results.Unauthorized() : Results.Ok(await service.Mine(user, ct));
            }, logs, ct));
        group.MapPost("/subscriptions", async (SubscribeRequest request, SubscriptionService service, UserManager<ApplicationUser> users, HttpContext context, ILoggerFactory logs, CancellationToken ct) =>
            await Execute(async () => {
                var user = await CurrentUser(context, users);
                if (user == null) return Results.Unauthorized();
                if (string.IsNullOrWhiteSpace(request.ProductHandle) || request.ProductHandle.Length > 128 || request.ProductHandle != request.ProductHandle.Trim())
                    return Results.BadRequest(new { error = "A valid productHandle is required." });
                var (subscription, rejected) = await service.Subscribe(user, request.ProductHandle, ct);
                if (rejected) return Results.UnprocessableEntity(new { error = "Maxio rejected this enrollment. Contact support before trying again." });
                return subscription == null
                    ? Results.Accepted(value: new { status = "pending", message = "Enrollment is being reconciled; retry this request to check its status." })
                    : Results.Ok(subscription);
            }, logs, ct));
    }
    private static Task<ApplicationUser?> CurrentUser(HttpContext context, UserManager<ApplicationUser> users) =>
        string.IsNullOrEmpty(context.User.Identity?.Name) ? Task.FromResult<ApplicationUser?>(null) : users.FindByNameAsync(context.User.Identity.Name);
    private static async Task<IResult> Execute(Func<Task<IResult>> operation, ILoggerFactory logs, CancellationToken ct)
    {
        try { return await operation(); }
        catch (PlanNotFoundException) { return Results.NotFound(new { error = "Plan is not available in the configured product family." }); }
        catch (PaymentMethodRequiredException) { return Results.UnprocessableEntity(new { error = "This plan requires a payment profile, which this signup flow does not collect." }); }
        catch (Exception ex) when (ex is MaxioException or HttpRequestException or TaskCanceledException or InvalidOperationException)
        {
            logs.CreateLogger("Subscriptions").LogWarning("Subscription operation failed ({ErrorType}).", ex.GetType().Name);
            return Results.Problem(statusCode: StatusCodes.Status502BadGateway, title: "Billing service is unavailable or could not complete the request.");
        }
    }
}
