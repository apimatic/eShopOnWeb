using System.Collections.Generic;
using System.Security.Claims;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.AspNetCore.Authentication.JwtBearer;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Identity;
using Microsoft.AspNetCore.Routing;
using Microsoft.eShopWeb.ApplicationCore.Exceptions;
using Microsoft.eShopWeb.ApplicationCore.Interfaces;
using Microsoft.eShopWeb.Infrastructure.Identity;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using MinimalApi.Endpoint;

namespace Microsoft.eShopWeb.PublicApi.SubscriptionEndpoints;

public class SubscriptionEndpoints : IEndpoint
{
    public void AddRoute(IEndpointRouteBuilder app)
    {
        var group = app.MapGroup("api")
            .WithTags("SubscriptionEndpoints")
            .RequireAuthorization(new AuthorizeAttribute { AuthenticationSchemes = JwtBearerDefaults.AuthenticationScheme })
            .AddEndpointFilter(HandleBillingErrors);

        group.MapGet("subscription-plans", ListPlansAsync).Produces<PlansResponse>();
        group.MapPost("subscriptions", SubscribeAsync)
            .Produces<SubscribeResponse>(201).Produces<SubscribeResponse>().ProducesProblem(400)
            .ProducesProblem(404).ProducesProblem(409).ProducesProblem(422);
        group.MapGet("my-subscriptions", ListMineAsync).Produces<SubscriptionsResponse>();
    }

    private static async Task<IResult> ListPlansAsync(ISubscriptionBilling billing, CancellationToken ct) =>
        Results.Ok(new PlansResponse(await billing.ListPlansAsync(ct)));

    private static async Task<IResult> SubscribeAsync(SubscribeRequest request, ClaimsPrincipal principal,
        UserManager<ApplicationUser> users, ISubscriptionBilling billing, CancellationToken ct)
    {
        if (string.IsNullOrWhiteSpace(request.ProductHandle))
            return Results.Problem(statusCode: 400, title: "A productHandle is required.");

        var user = await ResolveUserAsync(principal, users);
        if (user == null) return Results.Unauthorized();
        if (string.IsNullOrWhiteSpace(user.Email))
            return Results.Problem(statusCode: 422, title: "Your account needs a billing email address.");

        var enrollment = await billing.SubscribeAsync(user.Id, user.Email, request.ProductHandle.Trim(), ct);
        if (enrollment == null) return Results.Problem(statusCode: 404, title: "Plan not available.");

        var response = new SubscribeResponse(enrollment.Subscription);
        return enrollment.Created ? Results.Created("/api/my-subscriptions", response) : Results.Ok(response);
    }

    private static async Task<IResult> ListMineAsync(ClaimsPrincipal principal, UserManager<ApplicationUser> users,
        ISubscriptionBilling billing, CancellationToken ct)
    {
        var user = await ResolveUserAsync(principal, users);
        if (user == null) return Results.Unauthorized();
        return Results.Ok(new SubscriptionsResponse(await billing.ListSubscriptionsAsync(user.Id, ct)));
    }

    private static Task<ApplicationUser?> ResolveUserAsync(ClaimsPrincipal principal, UserManager<ApplicationUser> users)
    {
        // Tokens issued before the ID claim was added contain only the login name.
        if (users.GetUserId(principal) != null) return users.GetUserAsync(principal);
        return principal.Identity?.Name is string name ? users.FindByNameAsync(name) : Task.FromResult<ApplicationUser?>(null);
    }

    private static async ValueTask<object?> HandleBillingErrors(EndpointFilterInvocationContext context, EndpointFilterDelegate next)
    {
        context.HttpContext.Response.Headers.CacheControl = "no-store";
        try
        {
            return await next(context);
        }
        catch (BillingException ex)
        {
            var log = context.HttpContext.RequestServices.GetRequiredService<ILogger<SubscriptionEndpoints>>();
            log.LogWarning("Subscription billing failed: {Failure}", ex.Failure);
            return ex.Failure switch
            {
                BillingFailure.Unavailable => Results.Problem(statusCode: 503, title: "Billing is temporarily unavailable."),
                BillingFailure.Conflict => Results.Problem(statusCode: 409, title: "The existing subscription does not match this plan."),
                BillingFailure.Rejected => Results.Problem(statusCode: 422, title: "Enrollment was declined by the billing provider."),
                _ => Results.Problem(statusCode: 502, title: "Unexpected billing provider response.")
            };
        }
    }
}

public record SubscribeRequest(string? ProductHandle);
public record PlansResponse(IReadOnlyList<SubscriptionPlan> Plans);
public record SubscribeResponse(Subscription Subscription);
public record SubscriptionsResponse(IReadOnlyList<Subscription> Subscriptions);
