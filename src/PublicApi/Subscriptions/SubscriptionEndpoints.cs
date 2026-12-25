using System;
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
using MinimalApi.Endpoint;

namespace Microsoft.eShopWeb.PublicApi.Subscriptions;

internal static class BillingEndpointHelpers
{
    public static async Task<ApplicationUser?> User(ClaimsPrincipal principal, UserManager<ApplicationUser> users)
    {
        var id = principal.FindFirstValue(ClaimTypes.NameIdentifier);
        return id != null ? await users.FindByIdAsync(id) :
            principal.Identity?.Name is string name ? await users.FindByNameAsync(name) : null;
    }
    public static async Task<IResult> Execute(Func<Task<IResult>> action)
    {
        try { return await action(); }
        catch (BillingPendingException) { return Results.Conflict(new { error = "Billing request is pending reconciliation. Try again later or contact support." }); }
        catch (PlanNotFoundException) { return Results.BadRequest(new { error = "Plan is not available." }); }
        catch (PlanRequiresPaymentException) { return Results.BadRequest(new { error = "This plan requires a payment method; card collection is not available." }); }
        catch (MaxioException ex) when (ex.Status == System.Net.HttpStatusCode.UnprocessableEntity)
        { return Results.UnprocessableEntity(new { error = "The billing service rejected the request; check the plan's payment requirements." }); }
        catch (MaxioException) { return Results.Problem("Billing service is unavailable or returned an unexpected response.", statusCode: 502); }
    }
}

public sealed class SubscriptionPlansEndpoint : IEndpoint<IResult, SubscriptionService>
{
    public void AddRoute(IEndpointRouteBuilder app) => app.MapGet("api/subscription-plans",
        [Authorize(AuthenticationSchemes = JwtBearerDefaults.AuthenticationScheme)] async (SubscriptionService service, CancellationToken ct) =>
            await BillingEndpointHelpers.Execute(async () => Results.Ok(await service.Plans(ct))))
        .WithTags("Subscriptions").Produces<SubscriptionPlan[]>();
    public async Task<IResult> HandleAsync(SubscriptionService service) => Results.Ok(await service.Plans(CancellationToken.None));
}

public sealed class SubscribeEndpoint : IEndpoint<IResult, SubscribeRequest, SubscriptionService>
{
    public void AddRoute(IEndpointRouteBuilder app) => app.MapPost("api/subscriptions",
        [Authorize(AuthenticationSchemes = JwtBearerDefaults.AuthenticationScheme)] async (SubscribeRequest request, ClaimsPrincipal principal, UserManager<ApplicationUser> users, SubscriptionService service, CancellationToken ct) =>
        await BillingEndpointHelpers.Execute(async () =>
        {
            if (string.IsNullOrWhiteSpace(request.ProductHandle) || request.ProductHandle.Length > 128)
                return Results.BadRequest(new { error = "A productHandle of at most 128 characters is required." });
            var user = await BillingEndpointHelpers.User(principal, users);
            return user == null ? Results.Unauthorized() : Results.Ok(await service.Subscribe(user, request.ProductHandle, ct));
        })).WithTags("Subscriptions").Produces<SubscriptionView>();
    public Task<IResult> HandleAsync(SubscribeRequest request, SubscriptionService service) => throw new NotSupportedException();
}

public sealed class MySubscriptionsEndpoint : IEndpoint<IResult, SubscriptionService>
{
    public void AddRoute(IEndpointRouteBuilder app) => app.MapGet("api/my-subscriptions",
        [Authorize(AuthenticationSchemes = JwtBearerDefaults.AuthenticationScheme)] async (ClaimsPrincipal principal, UserManager<ApplicationUser> users, SubscriptionService service, CancellationToken ct) =>
        await BillingEndpointHelpers.Execute(async () =>
        {
            var user = await BillingEndpointHelpers.User(principal, users);
            return user == null ? Results.Unauthorized() : Results.Ok(await service.Mine(user, ct));
        })).WithTags("Subscriptions").Produces<SubscriptionView[]>();
    public Task<IResult> HandleAsync(SubscriptionService service) => throw new NotSupportedException();
}
