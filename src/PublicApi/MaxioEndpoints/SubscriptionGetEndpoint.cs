using System.Threading.Tasks;
using Microsoft.AspNetCore.Authentication.JwtBearer;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Routing;
using Microsoft.eShopWeb.PublicApi.MaxioBilling;
using MinimalApi.Endpoint;

namespace Microsoft.eShopWeb.PublicApi.MaxioEndpoints;

/// <summary>
/// Shows one of the signed-in shopper's subscriptions.
/// </summary>
public class SubscriptionGetEndpoint : IEndpoint<IResult, SubscriptionIdRequest, MaxioGateway>
{
    private readonly IHttpContextAccessor _httpContextAccessor;

    public SubscriptionGetEndpoint(IHttpContextAccessor httpContextAccessor)
    {
        _httpContextAccessor = httpContextAccessor;
    }

    public void AddRoute(IEndpointRouteBuilder app)
    {
        app.MapGet("api/subscriptions/{subscriptionId}",
                [Authorize(AuthenticationSchemes = JwtBearerDefaults.AuthenticationScheme)] async
                (int subscriptionId, MaxioGateway gateway) =>
                {
                    return await HandleAsync(new SubscriptionIdRequest(subscriptionId), gateway);
                })
            .Produces<SubscriptionResponseDto>()
            .WithTags("MaxioEndpoints");
    }

    public async Task<IResult> HandleAsync(SubscriptionIdRequest request, MaxioGateway gateway)
    {
        var userName = MaxioEndpointUser.RequireUserName(_httpContextAccessor);
        var cancellationToken = MaxioEndpointUser.RequestToken(_httpContextAccessor);
        var subscription = await gateway.GetOwnedSubscriptionAsync(userName, request.SubscriptionId, cancellationToken);

        var response = new SubscriptionResponseDto(request.CorrelationId())
        {
            Subscription = MaxioEndpointMapping.ToDto(subscription)
        };
        return Results.Ok(response);
    }
}
