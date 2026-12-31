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
using MinimalApi.Endpoint;

namespace Microsoft.eShopWeb.PublicApi.SubscriptionEndpoints;

public sealed class SubscriptionEndpoints : IEndpoint
{
    public void AddRoute(IEndpointRouteBuilder app)
    {
        var group = app.MapGroup("/api")
            .WithTags("SubscriptionEndpoints")
            .RequireAuthorization(new AuthorizeAttribute { AuthenticationSchemes = JwtBearerDefaults.AuthenticationScheme })
            .AddEndpointFilter(HandleBillingErrorsAsync);

        var plans = group.MapGet("/subscription-plans", ListPlansAsync).Produces<ListPlansResponse>();
        var account = group.MapGet("/my-subscriptions", ListSubscriptionsAsync).Produces<ListSubscriptionsResponse>();
        var subscribe = group.MapPost("/subscriptions", SubscribeAsync)
            .Produces<SubscribeResponse>(StatusCodes.Status201Created)
            .Produces<SubscribeResponse>()
            .ProducesValidationProblem()
            .ProducesProblem(StatusCodes.Status404NotFound)
            .ProducesProblem(StatusCodes.Status409Conflict)
            .ProducesProblem(StatusCodes.Status422UnprocessableEntity);

        foreach (var route in new[] { plans, account, subscribe })
        {
            route.Produces(StatusCodes.Status401Unauthorized)
                .ProducesProblem(StatusCodes.Status502BadGateway)
                .ProducesProblem(StatusCodes.Status503ServiceUnavailable)
                .ProducesProblem(StatusCodes.Status504GatewayTimeout);
        }
    }

    private static async Task<IResult> ListPlansAsync(ISubscriptionBilling billing, CancellationToken ct) =>
        Results.Ok(new ListPlansResponse(await billing.ListPlansAsync(ct)));

    private static async Task<IResult> ListSubscriptionsAsync(ClaimsPrincipal principal, UserManager<ApplicationUser> users,
        ISubscriptionBilling billing, CancellationToken ct)
    {
        var user = await users.GetUserAsync(principal);
        if (user == null) return Results.Unauthorized();

        return Results.Ok(new ListSubscriptionsResponse(await billing.ListSubscriptionsAsync(user.Id, ct)));
    }

    private static async Task<IResult> SubscribeAsync(SubscribeRequest request, ClaimsPrincipal principal,
        UserManager<ApplicationUser> users, ISubscriptionBilling billing, CancellationToken ct)
    {
        if (string.IsNullOrWhiteSpace(request.ProductHandle) || request.ProductHandle.Length > 255)
            return Results.ValidationProblem(new Dictionary<string, string[]>
            {
                ["productHandle"] = ["Choose a product handle from the available subscription plans."]
            });

        var user = await users.GetUserAsync(principal);
        if (user == null) return Results.Unauthorized();
        if (string.IsNullOrWhiteSpace(user.Email))
            return Results.Problem(statusCode: 422, title: "An account email is required to subscribe.");

        var enrollment = await billing.SubscribeAsync(user.Id, user.Email, request.ProductHandle, ct);
        var response = new SubscribeResponse(request, enrollment.Subscription);
        return enrollment.Created ? Results.Created("/api/my-subscriptions", response) : Results.Ok(response);
    }

    private static async ValueTask<object?> HandleBillingErrorsAsync(EndpointFilterInvocationContext context,
        EndpointFilterDelegate next)
    {
        context.HttpContext.Response.Headers.CacheControl = "no-store";
        try
        {
            return await next(context);
        }
        catch (BillingException ex)
        {
            var (status, title) = ex.Failure switch
            {
                BillingFailure.PlanUnavailable => (404, "This plan is unavailable."),
                BillingFailure.Rejected => (422, "Billing could not accept the enrollment."),
                BillingFailure.Pending => (409, "A previous request is unconfirmed. Check your subscriptions before retrying."),
                BillingFailure.Timeout => (504, "Billing timed out. Check your subscriptions before retrying."),
                BillingFailure.Unavailable => (503, "Billing is temporarily unavailable."),
                _ => (502, "Billing returned an unexpected response.")
            };
            return Results.Problem(statusCode: status, title: title);
        }
    }
}
