using System.Security.Claims;
using System.Threading.Tasks;
using Microsoft.AspNetCore.Authentication.JwtBearer;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Identity;
using Microsoft.AspNetCore.Routing;
using Microsoft.eShopWeb.Infrastructure.Identity;
using Microsoft.eShopWeb.PublicApi.Billing;
using MinimalApi.Endpoint;

namespace Microsoft.eShopWeb.PublicApi.SubscriptionEndpoints;

/// <summary>
/// Subscription billing endpoints (Maxio is the system of record). The caller is always the JWT's user.
/// </summary>
public class SubscriptionEndpoints : IEndpoint
{
    private const string TAG = "SubscriptionEndpoints";

    public void AddRoute(IEndpointRouteBuilder app)
    {
        app.MapGet("api/subscription-plans",
            [Authorize(AuthenticationSchemes = JwtBearerDefaults.AuthenticationScheme)] async (ISubscriptionService service, HttpContext http) =>
                await Guard(async () => Results.Ok(await service.ListPlansAsync(http.RequestAborted))))
            .Produces<SubscriptionPlanDtoList>().WithTags(TAG);

        app.MapPost("api/subscriptions",
            [Authorize(AuthenticationSchemes = JwtBearerDefaults.AuthenticationScheme)] async (SubscribeRequest? request, ClaimsPrincipal principal,
                ISubscriptionService service, UserManager<ApplicationUser> users, HttpContext http) =>
            {
                var name = SubscriptionResults.UserName(principal);
                if (string.IsNullOrWhiteSpace(name)) return Results.Unauthorized();
                var email = (await users.FindByNameAsync(name))?.Email;
                if (string.IsNullOrWhiteSpace(email)) email = $"{name}@users.eshoponweb.invalid";
                return await Guard(async () =>
                    Results.Ok(await service.SubscribeAsync(name, email, request?.EffectiveHandle, http.RequestAborted)));
            })
            .Produces<SubscriptionDto>().WithTags(TAG);

        app.MapGet("api/my-subscriptions",
            [Authorize(AuthenticationSchemes = JwtBearerDefaults.AuthenticationScheme)] async (ClaimsPrincipal principal, ISubscriptionService service, HttpContext http) =>
            {
                var name = SubscriptionResults.UserName(principal);
                if (string.IsNullOrWhiteSpace(name)) return Results.Unauthorized();
                return await Guard(async () => Results.Ok(await service.ListMineAsync(name, http.RequestAborted)));
            })
            .Produces<SubscriptionDto[]>().WithTags(TAG);

        app.MapPost("api/subscriptions/{subscriptionId}/switch",
            [Authorize(AuthenticationSchemes = JwtBearerDefaults.AuthenticationScheme)] async (int subscriptionId, SwitchPlanRequest? request,
                ClaimsPrincipal principal, ISubscriptionService service, HttpContext http) =>
            {
                var name = SubscriptionResults.UserName(principal);
                if (string.IsNullOrWhiteSpace(name)) return Results.Unauthorized();
                var handle = request?.EffectiveHandle;
                if (handle == null) return Results.BadRequest(new { message = "planHandle is required." });
                return await Guard(async () =>
                    Results.Ok(await service.SwitchAsync(name, subscriptionId, handle, http.RequestAborted)));
            })
            .Produces<SubscriptionDto>().WithTags(TAG);

        app.MapPost("api/subscriptions/{subscriptionId}/cancel",
            [Authorize(AuthenticationSchemes = JwtBearerDefaults.AuthenticationScheme)] async (int subscriptionId, ClaimsPrincipal principal,
                ISubscriptionService service, HttpContext http) =>
            {
                var name = SubscriptionResults.UserName(principal);
                if (string.IsNullOrWhiteSpace(name)) return Results.Unauthorized();
                return await Guard(async () => Results.Ok(await service.CancelAsync(name, subscriptionId, http.RequestAborted)));
            })
            .Produces<SubscriptionDto>().WithTags(TAG);
    }

    private static async Task<IResult> Guard(System.Func<Task<IResult>> action)
    {
        try
        {
            return await action();
        }
        catch (BillingException ex)
        {
            return SubscriptionResults.From(ex);
        }
    }
}


public class SubscriptionPlanDtoList : System.Collections.Generic.List<SubscriptionPlanDto> { }
