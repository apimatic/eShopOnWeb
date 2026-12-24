using System;
using System.Collections.Generic;
using System.Text.Json.Serialization;
using System.Threading.Tasks;
using Microsoft.AspNetCore.Authentication.JwtBearer;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Identity;
using Microsoft.AspNetCore.Routing;
using Microsoft.eShopWeb.ApplicationCore.Interfaces;
using Microsoft.eShopWeb.Infrastructure.Billing;
using Microsoft.eShopWeb.Infrastructure.Identity;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using MinimalApi.Endpoint;

namespace Microsoft.eShopWeb.PublicApi.SubscriptionEndpoints;

[JsonUnmappedMemberHandling(JsonUnmappedMemberHandling.Disallow)]
public sealed class SubscribeRequest : BaseRequest
{
    public string? ProductHandle { get; init; }
}

public sealed record MySubscriptionsResponse(IReadOnlyList<SubscriptionSummary> Subscriptions);
public sealed record SubscriptionResponse(SubscriptionSummary Subscription);

internal static class ShopperEndpoint
{
    public static RouteHandlerBuilder ForShopper(this RouteHandlerBuilder route) => route
        .RequireAuthorization(new AuthorizeAttribute { AuthenticationSchemes = JwtBearerDefaults.AuthenticationScheme })
        .WithTags("SubscriptionEndpoints")
        .Produces(StatusCodes.Status401Unauthorized)
        .ProducesProblem(502).ProducesProblem(503).ProducesProblem(504)
        .AddEndpointFilter(async (context, next) =>
        {
            var http = context.HttpContext;
            http.Response.Headers.CacheControl = "no-store";
            try
            {
                if (string.IsNullOrWhiteSpace(http.User.Identity?.Name)) return Results.Unauthorized();
                var users = http.RequestServices.GetRequiredService<UserManager<ApplicationUser>>();
                var user = await users.FindByNameAsync(http.User.Identity.Name);
                if (user == null) return Results.Unauthorized();
                http.Items[typeof(Shopper)] = new Shopper(user.Id, user.Email);
                return await next(context);
            }
            catch (BillingException ex) { return Results.Problem(statusCode: ex.StatusCode, title: ex.Message); }
            catch (OperationCanceledException) when (http.RequestAborted.IsCancellationRequested) { return Results.Empty; }
            catch (Exception ex)
            {
                http.RequestServices.GetRequiredService<ILogger<SubscribeEndpoint>>()
                    .LogError("Billing request {Trace} failed ({Kind})", http.TraceIdentifier, ex.GetType().Name);
                return Results.Problem(statusCode: 500, title: "Unable to process billing request.");
            }
        });

    public static Shopper Shopper(this HttpContext http) => (Shopper)http.Items[typeof(Shopper)]!;
}

public class ListSubscriptionPlansEndpoint : IEndpoint<IResult, HttpContext, ISubscriptionService>
{
    public void AddRoute(IEndpointRouteBuilder app) => app.MapGet("api/subscription-plans", HandleAsync)
        .ForShopper().Produces<PlanCatalog>();

    public async Task<IResult> HandleAsync(HttpContext http, ISubscriptionService service) =>
        Results.Ok(await service.ListPlansAsync(http.RequestAborted));
}

public class MySubscriptionsEndpoint : IEndpoint<IResult, HttpContext, ISubscriptionService>
{
    public void AddRoute(IEndpointRouteBuilder app) => app.MapGet("api/my-subscriptions", HandleAsync)
        .ForShopper().Produces<MySubscriptionsResponse>();

    public async Task<IResult> HandleAsync(HttpContext http, ISubscriptionService service) =>
        Results.Ok(new MySubscriptionsResponse(await service.ListAsync(http.Shopper(), http.RequestAborted)));
}

public class SubscribeEndpoint : IEndpoint<IResult, SubscribeRequest, HttpContext, ISubscriptionService>
{
    public void AddRoute(IEndpointRouteBuilder app) => app.MapPost("api/subscriptions", HandleAsync)
        .ForShopper().Produces<SubscriptionResponse>(201).Produces<SubscriptionResponse>()
        .Produces(202).ProducesProblem(400).ProducesProblem(409).ProducesProblem(422);

    public async Task<IResult> HandleAsync(SubscribeRequest request, HttpContext http, ISubscriptionService service)
    {
        if (string.IsNullOrWhiteSpace(request.ProductHandle))
            return Results.Problem(statusCode: 400, title: "A productHandle is required.");

        var result = await service.SubscribeAsync(http.Shopper(), request.ProductHandle, http.RequestAborted);
        const string account = "/api/my-subscriptions";
        if (result.Subscription == null)
            return Results.Accepted(account, new { status = "pending", traceId = http.TraceIdentifier });
        var response = new SubscriptionResponse(result.Subscription);
        return result.Created ? Results.Created(account, response) : Results.Ok(response);
    }
}
