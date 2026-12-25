using System.Security.Claims;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.AspNetCore.Authentication.JwtBearer;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Routing;
using MinimalApi.Endpoint;

namespace Microsoft.eShopWeb.PublicApi.SubscriptionEndpoints;

public sealed class SubscriptionPlansEndpoint : IEndpoint<IResult, SubscriptionService>
{
    public void AddRoute(IEndpointRouteBuilder app) => app.MapGet("api/subscription-plans",
        [Authorize(AuthenticationSchemes = JwtBearerDefaults.AuthenticationScheme)]
        (SubscriptionService service, CancellationToken cancellationToken) => service.ListPlansAsync(cancellationToken))
        .WithTags("Subscriptions");

    public Task<IResult> HandleAsync(SubscriptionService service) => service.ListPlansAsync(CancellationToken.None);
}

public sealed class CreateSubscriptionEndpoint : IEndpoint<IResult, ClaimsPrincipal, SubscribeRequest, SubscriptionService>
{
    public void AddRoute(IEndpointRouteBuilder app) => app.MapPost("api/subscriptions",
        [Authorize(AuthenticationSchemes = JwtBearerDefaults.AuthenticationScheme)]
        (ClaimsPrincipal principal, SubscribeRequest request, SubscriptionService service, CancellationToken cancellationToken) => service.SubscribeAsync(principal, request, cancellationToken))
        .WithTags("Subscriptions");

    public Task<IResult> HandleAsync(ClaimsPrincipal principal, SubscribeRequest request, SubscriptionService service) =>
        service.SubscribeAsync(principal, request, CancellationToken.None);
}

public sealed class MySubscriptionsEndpoint : IEndpoint<IResult, ClaimsPrincipal, SubscriptionService>
{
    public void AddRoute(IEndpointRouteBuilder app) => app.MapGet("api/my-subscriptions",
        [Authorize(AuthenticationSchemes = JwtBearerDefaults.AuthenticationScheme)]
        (ClaimsPrincipal principal, SubscriptionService service, CancellationToken cancellationToken) => service.ListMineAsync(principal, cancellationToken))
        .WithTags("Subscriptions");

    public Task<IResult> HandleAsync(ClaimsPrincipal principal, SubscriptionService service) => service.ListMineAsync(principal, CancellationToken.None);
}
