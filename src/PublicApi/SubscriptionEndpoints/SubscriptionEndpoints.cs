using System;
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

namespace Microsoft.eShopWeb.PublicApi.SubscriptionEndpoints;

public sealed class SubscriptionEndpoints : IEndpoint
{
    private const string AccountRoute = "/api/my-subscriptions";

    public void AddRoute(IEndpointRouteBuilder app)
    {
        var routes = app.MapGroup("/api").WithTags("Subscription billing").RequireAuthorization(
            new AuthorizeAttribute { AuthenticationSchemes = JwtBearerDefaults.AuthenticationScheme });

        routes.MapGet("/subscription-plans", (SubscriptionBilling billing, HttpContext context) =>
            ExecuteAsync(context, async ct => Results.Ok(await billing.ListPlansAsync(ct))))
            .Produces<SubscriptionPlansResponse>();

        routes.MapPost("/subscriptions", (SubscribeRequest request, SubscriptionBilling billing,
            UserManager<ApplicationUser> users, HttpContext context) => ExecuteAsync(context, async ct =>
        {
            var user = await users.GetUserAsync(context.User);
            if (user is null)
                return Results.Unauthorized();
            var result = await billing.EnrollAsync(user, request.PlanHandle, ct);
            if (result.Status is "pending" or "customerPending")
                context.Response.Headers.RetryAfter = "5";
            return result.Status switch
            {
                "created" => Results.Created(AccountRoute, result),
                "pending" or "customerPending" => Results.Accepted(AccountRoute, result),
                _ => Results.Ok(result)
            };
        })).Produces<SubscribeResponse>(201).Produces<SubscribeResponse>(200).Produces<SubscribeResponse>(202)
            .ProducesProblem(400).ProducesProblem(422);

        routes.MapGet("/my-subscriptions", (SubscriptionBilling billing, UserManager<ApplicationUser> users,
            HttpContext context) => ExecuteAsync(context, async ct =>
        {
            var user = await users.GetUserAsync(context.User);
            return user is null ? Results.Unauthorized() : Results.Ok(await billing.ListMySubscriptionsAsync(user.Id, ct));
        })).Produces<MySubscriptionsResponse>();
    }

    private static async Task<IResult> ExecuteAsync(HttpContext context, Func<CancellationToken, Task<IResult>> run)
    {
        context.Response.Headers.CacheControl = "no-store";
        using var budget = CancellationTokenSource.CreateLinkedTokenSource(context.RequestAborted);
        budget.CancelAfter(TimeSpan.FromSeconds(20));
        try { return await run(budget.Token); }
        catch (BillingException ex) { return Results.Problem(ex.Message, statusCode: ex.Status); }
        catch (OperationCanceledException) when (context.RequestAborted.IsCancellationRequested) { return Results.Empty; }
        catch (OperationCanceledException) when (budget.IsCancellationRequested)
        {
            return Results.Problem("The billing request did not finish in time.", statusCode: 504);
        }
    }
}
