using System.Collections.Generic;
using System.Threading.Tasks;
using Microsoft.AspNetCore.Authentication.JwtBearer;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Routing;
using Microsoft.eShopWeb.ApplicationCore.Interfaces;
using MinimalApi.Endpoint;

namespace Microsoft.eShopWeb.PublicApi.SubscriptionEndpoints;

public sealed class MySubscriptionsResponse(IReadOnlyList<ShopperSubscription> subscriptions) : BaseResponse
{
    public IReadOnlyList<ShopperSubscription> Subscriptions { get; } = subscriptions;
}

public sealed class MySubscriptionsEndpoint : IEndpoint<IResult, HttpContext, BillingRequest>
{
    public void AddRoute(IEndpointRouteBuilder app) => app.MapGet("api/my-subscriptions", HandleAsync)
        .RequireAuthorization(new AuthorizeAttribute { AuthenticationSchemes = JwtBearerDefaults.AuthenticationScheme })
        .Produces<MySubscriptionsResponse>().WithTags("SubscriptionEndpoints");

    public Task<IResult> HandleAsync(HttpContext context, BillingRequest request) =>
        request.RunAsync(context, async (billing, user, ct) => Results.Ok(new MySubscriptionsResponse(await billing.ListMineAsync(user.Id, ct))));
}
