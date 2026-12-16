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

public class GetUsageEndpoint : IEndpoint<IResult, UsageRouteRequest, MaxioBillingService>
{
    private readonly IHttpContextAccessor _httpContextAccessor;

    public GetUsageEndpoint(IHttpContextAccessor httpContextAccessor)
    {
        _httpContextAccessor = httpContextAccessor;
    }

    public void AddRoute(IEndpointRouteBuilder app)
    {
        app.MapGet("api/subscriptions/{subscriptionId}/usage",
            [Authorize(AuthenticationSchemes = JwtBearerDefaults.AuthenticationScheme)] async
            (int subscriptionId, string? date, MaxioBillingService billing) =>
                await HandleAsync(new UsageRouteRequest(subscriptionId, date), billing))
            .Produces<UsageDayDto>()
            .WithTags("MaxioBillingEndpoints");
    }

    public async Task<IResult> HandleAsync(UsageRouteRequest request, MaxioBillingService billing)
    {
        var httpContext = _httpContextAccessor.HttpContext;
        var username = CallerIdentity.Username(httpContext?.User ?? new ClaimsPrincipal());
        var cancellationToken = httpContext?.RequestAborted ?? CancellationToken.None;

        var usage = await billing.GetUsageAsync(
            username,
            request.SubscriptionId,
            request.Date,
            cancellationToken);

        return Results.Ok(usage);
    }
}
