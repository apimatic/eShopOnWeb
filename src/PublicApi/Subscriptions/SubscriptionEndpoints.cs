using System.Security.Claims;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.AspNetCore.Authentication.JwtBearer;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Routing;
using MinimalApi.Endpoint;

namespace Microsoft.eShopWeb.PublicApi.Subscriptions;

public class SubscriptionPlansEndpoint : IEndpoint<IResult, SubscriptionService, ClaimsPrincipal, CancellationToken>
{
    public void AddRoute(IEndpointRouteBuilder app) => app.MapGet("api/subscription-plans",
        [Authorize(AuthenticationSchemes = JwtBearerDefaults.AuthenticationScheme)]
        (SubscriptionService service, ClaimsPrincipal user, CancellationToken ct) => HandleAsync(service, user, ct))
        .WithTags("Subscriptions");
    public Task<IResult> HandleAsync(SubscriptionService service, ClaimsPrincipal user, CancellationToken ct) => service.Plans(user, ct);
}

public class CreateSubscriptionEndpoint : IEndpoint<IResult, SubscribeRequest, SubscriptionService, HttpContext>
{
    public void AddRoute(IEndpointRouteBuilder app) => app.MapPost("api/subscriptions",
        [Authorize(AuthenticationSchemes = JwtBearerDefaults.AuthenticationScheme)]
        (SubscribeRequest request, SubscriptionService service, HttpContext context) => HandleAsync(request, service, context))
        .WithTags("Subscriptions");
    public Task<IResult> HandleAsync(SubscribeRequest request, SubscriptionService service, HttpContext context) => service.Subscribe(context.User, request, context.RequestAborted);
}

public class MySubscriptionsEndpoint : IEndpoint<IResult, SubscriptionService, ClaimsPrincipal, CancellationToken>
{
    public void AddRoute(IEndpointRouteBuilder app) => app.MapGet("api/my-subscriptions",
        [Authorize(AuthenticationSchemes = JwtBearerDefaults.AuthenticationScheme)]
        (SubscriptionService service, ClaimsPrincipal user, CancellationToken ct) => HandleAsync(service, user, ct))
        .WithTags("Subscriptions");
    public Task<IResult> HandleAsync(SubscriptionService service, ClaimsPrincipal user, CancellationToken ct) => service.Mine(user, ct);
}
