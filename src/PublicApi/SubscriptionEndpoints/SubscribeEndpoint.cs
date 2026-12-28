using System.Security.Claims;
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
/// Subscribes the calling user to a plan (idempotent per user and plan)
/// </summary>
public class SubscribeEndpoint : IEndpoint
{
    /// <summary>The plan subscribed to when the request names none.</summary>
    public const string DefaultPlanHandle = "eshop-pro";

    public void AddRoute(IEndpointRouteBuilder app)
    {
        app.MapPost("api/subscriptions",
            [Authorize(AuthenticationSchemes = JwtBearerDefaults.AuthenticationScheme)] async
            (SubscribeRequest? request, ClaimsPrincipal user, ISubscriptionBilling billing, CancellationToken ct) =>
                await HandleAsync(request ?? new SubscribeRequest(), user, billing, ct))
            .Produces<SubscriptionResponse>()
            .WithTags("SubscriptionEndpoints");
    }

    public async Task<IResult> HandleAsync(SubscribeRequest request, ClaimsPrincipal user,
        ISubscriptionBilling billing, CancellationToken ct)
    {
        var response = new SubscriptionResponse(request.CorrelationId());
        try
        {
            var plan = string.IsNullOrWhiteSpace(request.PlanHandle) ? DefaultPlanHandle : request.PlanHandle;
            response.Subscription = await billing.SubscribeAsync(user, plan, ct);
            return Results.Ok(response);
        }
        catch (BillingException ex) { return BillingResults.Failure(ex); }
    }
}
