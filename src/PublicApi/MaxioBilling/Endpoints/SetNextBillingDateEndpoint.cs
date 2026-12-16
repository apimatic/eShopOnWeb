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

public class SetNextBillingDateEndpoint : IEndpoint<IResult, SetNextBillingDateRequest, MaxioBillingService>
{
    private readonly IHttpContextAccessor _httpContextAccessor;

    public SetNextBillingDateEndpoint(IHttpContextAccessor httpContextAccessor)
    {
        _httpContextAccessor = httpContextAccessor;
    }

    public void AddRoute(IEndpointRouteBuilder app)
    {
        app.MapPut("api/admin/subscriptions/{subscriptionId}/next-billing-date",
            [Authorize(Roles = BlazorShared.Authorization.Constants.Roles.ADMINISTRATORS, AuthenticationSchemes = JwtBearerDefaults.AuthenticationScheme)] async
            (int subscriptionId, SetNextBillingDateRequest request, MaxioBillingService billing) =>
            {
                request.SubscriptionId = subscriptionId;
                return await HandleAsync(request, billing);
            })
            .Produces<SubscriptionDto>()
            .WithTags("MaxioBillingEndpoints");
    }

    public async Task<IResult> HandleAsync(SetNextBillingDateRequest request, MaxioBillingService billing)
    {
        var httpContext = _httpContextAccessor.HttpContext;
        var username = CallerIdentity.Username(httpContext?.User ?? new ClaimsPrincipal());
        var cancellationToken = httpContext?.RequestAborted ?? CancellationToken.None;

        var subscription = await billing.SetNextBillingDateAsync(
            username,
            request.SubscriptionId,
            request,
            cancellationToken);

        return Results.Ok(subscription);
    }
}
