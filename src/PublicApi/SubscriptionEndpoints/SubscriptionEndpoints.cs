using System;
using System.Net;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.AspNetCore.Authentication.JwtBearer;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Identity;
using Microsoft.AspNetCore.Routing;
using Microsoft.EntityFrameworkCore;
using Microsoft.eShopWeb.Infrastructure.Identity;
using Microsoft.eShopWeb.PublicApi.Billing;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using MinimalApi.Endpoint;

namespace Microsoft.eShopWeb.PublicApi.SubscriptionEndpoints;

public sealed class SubscriptionEndpoints : IEndpoint
{
    public void AddRoute(IEndpointRouteBuilder app)
    {
        var group = app.MapGroup("/api").WithTags("SubscriptionEndpoints")
            .RequireAuthorization(new AuthorizeAttribute { AuthenticationSchemes = JwtBearerDefaults.AuthenticationScheme });

        group.MapGet("/subscription-plans", (HttpContext context, CancellationToken ct) =>
            ForShopperAsync(context, async (billing, _) => Results.Ok(await billing.ListPlansAsync(ct))))
            .Produces<SubscriptionPlan[]>();

        group.MapPost("/subscriptions", (SubscribeRequest request, HttpContext context, CancellationToken ct) =>
            ForShopperAsync(context, async (billing, user) =>
            {
                var (details, created) = await billing.SubscribeAsync(user, request.PlanHandle, ct);
                return created ? Results.Json(details, statusCode: StatusCodes.Status201Created) : Results.Ok(details);
            }))
            .Produces<SubscriptionDetails>(StatusCodes.Status201Created)
            .Produces<SubscriptionDetails>()
            .ProducesProblem(StatusCodes.Status400BadRequest)
            .ProducesProblem(StatusCodes.Status404NotFound)
            .ProducesProblem(StatusCodes.Status409Conflict)
            .ProducesProblem(StatusCodes.Status422UnprocessableEntity);

        group.MapGet("/my-subscriptions", (HttpContext context, CancellationToken ct) =>
            ForShopperAsync(context, async (billing, user) => Results.Ok(await billing.ListSubscriptionsAsync(user, ct))))
            .Produces<SubscriptionDetails[]>();
    }

    private static async Task<IResult> ForShopperAsync(HttpContext context,
        Func<SubscriptionBilling, ApplicationUser, Task<IResult>> action)
    {
        context.Response.Headers.CacheControl = "no-store";
        var services = context.RequestServices;
        var billing = services.GetRequiredService<SubscriptionBilling>();
        if (!billing.IsEnabled)
        {
            return Results.Problem(statusCode: StatusCodes.Status503ServiceUnavailable, title: "Subscription billing is not configured.");
        }

        var users = services.GetRequiredService<UserManager<ApplicationUser>>();
        var user = await users.GetUserAsync(context.User);
        if (user is null)
        {
            return Results.Unauthorized();
        }

        try
        {
            return await action(billing, user);
        }
        catch (BillingRequestException ex)
        {
            return Results.Problem(statusCode: ex.Status, title: ex.Message);
        }
        catch (MaxioException ex)
        {
            services.GetRequiredService<ILogger<SubscriptionEndpoints>>().LogWarning(
                "Maxio operation {Operation} failed (HTTP status {Status}).", ex.Operation, (int?)ex.Status);
            return ex.Status switch
            {
                HttpStatusCode.UnprocessableEntity => Results.Problem(statusCode: StatusCodes.Status422UnprocessableEntity,
                    title: "The billing provider rejected the enrollment details."),
                HttpStatusCode.TooManyRequests or HttpStatusCode.ServiceUnavailable =>
                    Results.Problem(statusCode: StatusCodes.Status503ServiceUnavailable, title: "The billing provider is temporarily unavailable."),
                _ => Results.Problem(statusCode: StatusCodes.Status502BadGateway, title: "Could not read or confirm billing details.")
            };
        }
        catch (DbUpdateException)
        {
            services.GetRequiredService<ILogger<SubscriptionEndpoints>>().LogError("Could not save a billing enrollment reservation.");
            return Results.Problem(statusCode: StatusCodes.Status503ServiceUnavailable, title: "Could not save the enrollment request.");
        }
    }
}
