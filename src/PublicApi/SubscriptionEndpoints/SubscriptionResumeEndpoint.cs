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
/// Resume one of the signed-in shopper's paused subscriptions.
/// </summary>
public class SubscriptionResumeEndpoint : IEndpoint<IResult, SubscriptionIdRequest, MaxioBillingService>
{
    private readonly IHttpContextAccessor _httpContextAccessor;

    public SubscriptionResumeEndpoint(IHttpContextAccessor httpContextAccessor)
    {
        _httpContextAccessor = httpContextAccessor;
    }

    public void AddRoute(IEndpointRouteBuilder app)
    {
        app.MapPost("api/subscriptions/{subscriptionId:int}/resume",
            [Authorize(AuthenticationSchemes = JwtBearerDefaults.AuthenticationScheme)] async
            (int subscriptionId, MaxioBillingService billing, CancellationToken cancellationToken) =>
            {
                return await HandleAsync(new SubscriptionIdRequest(subscriptionId), billing, cancellationToken);
            })
            .Produces<SubscriptionViewResponse>()
            .WithTags("SubscriptionEndpoints");
    }

    public Task<IResult> HandleAsync(SubscriptionIdRequest request, MaxioBillingService billing) =>
        HandleAsync(request, billing, CancellationToken.None);

    public async Task<IResult> HandleAsync(
        SubscriptionIdRequest request,
        MaxioBillingService billing,
        CancellationToken cancellationToken)
    {
        var userName = _httpContextAccessor.HttpContext?.User.Identity?.Name;
        if (string.IsNullOrWhiteSpace(userName))
        {
            return Results.Unauthorized();
        }

        try
        {
            var subscription = await billing.ResumeAsync(userName, request.SubscriptionId, cancellationToken);
            return Results.Ok(new SubscriptionViewResponse { Subscription = subscription });
        }
        catch (MaxioApiException ex)
        {
            return MaxioEndpointResults.FromException(ex);
        }
    }
}
