using System;
using System.Threading.Tasks;
using System.Security.Claims;
using System.Net;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Identity;
using Microsoft.AspNetCore.Routing;
using Microsoft.eShopWeb.Infrastructure.Identity;
using Microsoft.Extensions.DependencyInjection;
using MinimalApi.Endpoint;

namespace Microsoft.eShopWeb.PublicApi.Subscriptions;

public sealed record SubscribeRequest(string? ProductHandle);

public sealed class SubscriptionEndpoints : IEndpoint<IResult, SubscriptionService>
{
    public void AddRoute(IEndpointRouteBuilder app)
    {
        app.MapGet("api/subscription-plans", async (SubscriptionService service, HttpContext context) =>
            await Execute(async () => Results.Ok(await service.Plans(context.RequestAborted))))
            .RequireAuthorization().WithTags("Subscriptions");
        app.MapPost("api/subscriptions", async (SubscribeRequest request, UserManager<ApplicationUser> users, HttpContext context) =>
            await Execute(async () =>
            {
                var user = await CurrentUser(users, context);
                if (user == null) return Results.Unauthorized();
                if (string.IsNullOrWhiteSpace(user.Email)) return Results.BadRequest(new { error = "Your account needs an email address." });
                return Results.Ok(await context.RequestServices.GetRequiredService<SubscriptionService>().Subscribe(user, request.ProductHandle ?? "", context.RequestAborted));
            }))
            .RequireAuthorization().WithTags("Subscriptions");
        app.MapGet("api/my-subscriptions", async (UserManager<ApplicationUser> users, HttpContext context) =>
            await Execute(async () =>
            {
                var user = await CurrentUser(users, context);
                return user == null ? Results.Unauthorized() : Results.Ok(await context.RequestServices.GetRequiredService<SubscriptionService>().MySubscriptions(user, context.RequestAborted));
            }))
            .RequireAuthorization().WithTags("Subscriptions");
    }

    public async Task<IResult> HandleAsync(SubscriptionService service) => await Execute(async () => Results.Ok(await service.Plans(default)));

    private static Task<ApplicationUser?> CurrentUser(UserManager<ApplicationUser> users, HttpContext context)
        => context.User.FindFirstValue(ClaimTypes.NameIdentifier) is string id ? users.FindByIdAsync(id) : Task.FromResult<ApplicationUser?>(null);

    private static async Task<IResult> Execute(Func<Task<IResult>> action)
    {
        try { return await action(); }
        catch (PlanUnavailableException) { return Results.BadRequest(new { error = "The selected plan is unavailable." }); }
        catch (EnrollmentPendingException) { return Results.Conflict(new { error = "The enrollment is being reconciled. Contact support if it does not appear in your account." }); }
        catch (MaxioException ex) when (ex.Status == HttpStatusCode.UnprocessableEntity) { return Results.UnprocessableEntity(new { error = "The billing service rejected this enrollment. Check the plan and billing configuration." }); }
        catch (MaxioException) { return Results.Json(new { error = "The billing service is temporarily unavailable." }, statusCode: StatusCodes.Status503ServiceUnavailable); }
    }
}
