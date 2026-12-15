using System.Threading;
using System.Threading.Tasks;
using Microsoft.AspNetCore.Authentication.JwtBearer;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Routing;
using Microsoft.eShopWeb.PublicApi.Maxio;
using MinimalApi.Endpoint;

namespace Microsoft.eShopWeb.PublicApi.SubscriptionEndpoints;

/// <summary>
/// Switch one of the signed-in shopper's subscriptions to another plan.
/// </summary>
public class SubscriptionSwitchEndpoint : IEndpoint<IResult, SwitchPlanRequest, MaxioBillingService>
{
    private readonly IHttpContextAccessor _httpContextAccessor;

    public SubscriptionSwitchEndpoint(IHttpContextAccessor httpContextAccessor)
    {
        _httpContextAccessor = httpContextAccessor;
    }

    public void AddRoute(IEndpointRouteBuilder app)
    {
        app.MapPost("api/subscriptions/{subscriptionId:int}/switch",
            [Authorize(AuthenticationSchemes = JwtBearerDefaults.AuthenticationScheme)] async
            (int subscriptionId, SwitchPlanRequest request, MaxioBillingService billing, CancellationToken cancellationToken) =>
            {
                request.SubscriptionId = subscriptionId;
                return await HandleAsync(request, billing, cancellationToken);
            })
            .Produces<SubscriptionViewResponse>()
            .WithTags("SubscriptionEndpoints");
    }

    public Task<IResult> HandleAsync(SwitchPlanRequest request, MaxioBillingService billing) =>
        HandleAsync(request, billing, CancellationToken.None);

    public async Task<IResult> HandleAsync(
        SwitchPlanRequest request,
        MaxioBillingService billing,
        CancellationToken cancellationToken)
    {
        var userName = _httpContextAccessor.HttpContext?.User.Identity?.Name;
        if (string.IsNullOrWhiteSpace(userName))
        {
            return Results.Unauthorized();
        }

        if (string.IsNullOrWhiteSpace(request.PlanHandle))
        {
            return Results.BadRequest(new { message = "A plan handle is required." });
        }

        try
        {
            var subscription = await billing.SwitchAsync(
                userName,
                request.SubscriptionId,
                request.PlanHandle,
                cancellationToken);
            return Results.Ok(new SubscriptionViewResponse { Subscription = subscription });
        }
        catch (MaxioApiException ex)
        {
            return MaxioEndpointResults.FromException(ex);
        }
    }
}
