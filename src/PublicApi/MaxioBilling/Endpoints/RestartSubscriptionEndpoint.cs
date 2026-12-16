using System.Security.Claims;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.AspNetCore.Authentication.JwtBearer;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Routing;
using MinimalApi.Endpoint;

namespace Microsoft.eShopWeb.PublicApi.MaxioBilling.Endpoints;

public class RestartSubscriptionEndpoint : IEndpoint<IResult, SubscriptionRouteRequest, MaxioBillingService>
{
    private readonly IHttpContextAccessor _httpContextAccessor;

    public RestartSubscriptionEndpoint(IHttpContextAccessor httpContextAccessor)
    {
        _httpContextAccessor = httpContextAccessor;
    }

    public void AddRoute(IEndpointRouteBuilder app)
    {
        app.MapPost("api/subscriptions/{subscriptionId}/restart",
            [Authorize(AuthenticationSchemes = JwtBearerDefaults.AuthenticationScheme)] async
            (int subscriptionId, MaxioBillingService billing) =>
                await HandleAsync(new SubscriptionRouteRequest(subscriptionId), billing))
            .Produces<SubscriptionDto>()
            .WithTags("MaxioBillingEndpoints");
    }

    public async Task<IResult> HandleAsync(SubscriptionRouteRequest request, MaxioBillingService billing)
    {
        var httpContext = _httpContextAccessor.HttpContext;
        var username = CallerIdentity.Username(httpContext?.User ?? new ClaimsPrincipal());
        var cancellationToken = httpContext?.RequestAborted ?? CancellationToken.None;

        var subscription = await billing.RestartAsync(username, request.SubscriptionId, null, cancellationToken);
        return Results.Ok(subscription);
    }
}
