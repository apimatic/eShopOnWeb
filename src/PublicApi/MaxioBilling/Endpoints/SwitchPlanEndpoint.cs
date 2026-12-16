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

public class SwitchPlanEndpoint : IEndpoint<IResult, SwitchPlanRequest, MaxioBillingService>
{
    private readonly IHttpContextAccessor _httpContextAccessor;

    public SwitchPlanEndpoint(IHttpContextAccessor httpContextAccessor)
    {
        _httpContextAccessor = httpContextAccessor;
    }

    public void AddRoute(IEndpointRouteBuilder app)
    {
        app.MapPost("api/subscriptions/{subscriptionId}/switch",
            [Authorize(AuthenticationSchemes = JwtBearerDefaults.AuthenticationScheme)] async
            (int subscriptionId, SwitchPlanRequest request, MaxioBillingService billing) =>
            {
                request.SubscriptionId = subscriptionId;
                return await HandleAsync(request, billing);
            })
            .Produces<SubscriptionDto>()
            .WithTags("MaxioBillingEndpoints");
    }

    public async Task<IResult> HandleAsync(SwitchPlanRequest request, MaxioBillingService billing)
    {
        var httpContext = _httpContextAccessor.HttpContext;
        var username = CallerIdentity.Username(httpContext?.User ?? new ClaimsPrincipal());
        var cancellationToken = httpContext?.RequestAborted ?? CancellationToken.None;

        var subscription = await billing.SwitchPlanAsync(
            username,
            request.SubscriptionId,
            request,
            cancellationToken);

        return Results.Ok(subscription);
    }
}
