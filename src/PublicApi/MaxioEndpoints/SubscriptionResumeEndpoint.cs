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
/// Resumes one of the signed-in shopper's paused subscriptions.
/// </summary>
public class SubscriptionResumeEndpoint : IEndpoint<IResult, SubscriptionIdRequest, MaxioGateway>
{
    private readonly IHttpContextAccessor _httpContextAccessor;

    public SubscriptionResumeEndpoint(IHttpContextAccessor httpContextAccessor)
    {
        _httpContextAccessor = httpContextAccessor;
    }

    public void AddRoute(IEndpointRouteBuilder app)
    {
        app.MapPost("api/subscriptions/{subscriptionId}/resume",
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
        await gateway.EnsureOwnedAsync(userName, request.SubscriptionId, cancellationToken);
        var subscription = await gateway.ResumeAsync(request.SubscriptionId, cancellationToken);

        var response = new SubscriptionResponseDto(request.CorrelationId())
        {
            Subscription = MaxioEndpointMapping.ToDto(subscription)
        };
        return Results.Ok(response);
    }
}
