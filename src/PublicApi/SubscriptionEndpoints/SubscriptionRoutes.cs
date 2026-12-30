using System.Threading.Tasks;
using Microsoft.AspNetCore.Authentication.JwtBearer;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Routing;
using MinimalApi.Endpoint;

namespace Microsoft.eShopWeb.PublicApi.SubscriptionEndpoints;

public sealed class ListSubscriptionPlansEndpoint : IEndpoint<IResult, HttpContext, SubscriptionBilling>
{
    public void AddRoute(IEndpointRouteBuilder app) =>
        app.MapGet("/api/subscription-plans", HandleAsync)
            .RequireAuthorization(new AuthorizeAttribute { AuthenticationSchemes = JwtBearerDefaults.AuthenticationScheme })
            .Produces<SubscriptionPlansResponse>()
            .WithTags("Subscriptions");

    public Task<IResult> HandleAsync(HttpContext context, SubscriptionBilling billing) =>
        billing.RunAsync(context, billing.ListPlansAsync);
}

public sealed class SubscribeEndpoint : IEndpoint<IResult, SubscribeRequest, HttpContext, SubscriptionBilling>
{
    public void AddRoute(IEndpointRouteBuilder app) =>
        app.MapPost("/api/subscriptions", HandleAsync)
            .RequireAuthorization(new AuthorizeAttribute { AuthenticationSchemes = JwtBearerDefaults.AuthenticationScheme })
            .Produces<SubscriptionDetails>(StatusCodes.Status201Created)
            .Produces<SubscriptionDetails>(StatusCodes.Status200OK)
            .Produces<SubscriptionPendingResponse>(StatusCodes.Status202Accepted)
            .WithTags("Subscriptions");

    public Task<IResult> HandleAsync(SubscribeRequest request, HttpContext context, SubscriptionBilling billing) =>
        billing.RunAsync(context, token => billing.SubscribeAsync(context.User, request, token), writes: true);
}

public sealed class ListMySubscriptionsEndpoint : IEndpoint<IResult, HttpContext, SubscriptionBilling>
{
    public void AddRoute(IEndpointRouteBuilder app) =>
        app.MapGet("/api/my-subscriptions", HandleAsync)
            .RequireAuthorization(new AuthorizeAttribute { AuthenticationSchemes = JwtBearerDefaults.AuthenticationScheme })
            .Produces<MySubscriptionsResponse>()
            .WithTags("Subscriptions");

    public Task<IResult> HandleAsync(HttpContext context, SubscriptionBilling billing) =>
        billing.RunAsync(context, token => billing.ListSubscriptionsAsync(context.User, token));
}
