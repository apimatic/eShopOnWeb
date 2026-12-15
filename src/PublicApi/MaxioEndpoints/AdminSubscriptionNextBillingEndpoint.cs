using System.Threading.Tasks;
using Microsoft.AspNetCore.Authentication.JwtBearer;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Mvc;
using Microsoft.AspNetCore.Routing;
using Microsoft.eShopWeb.PublicApi.MaxioBilling;
using MinimalApi.Endpoint;

namespace Microsoft.eShopWeb.PublicApi.MaxioEndpoints;

/// <summary>
/// Sets the date a subscriber is next billed, for staff.
/// </summary>
public class AdminSubscriptionNextBillingEndpoint : IEndpoint<IResult, AdminNextBillingDateRequest, MaxioGateway>
{
    private readonly IHttpContextAccessor _httpContextAccessor;

    public AdminSubscriptionNextBillingEndpoint(IHttpContextAccessor httpContextAccessor)
    {
        _httpContextAccessor = httpContextAccessor;
    }

    public void AddRoute(IEndpointRouteBuilder app)
    {
        app.MapPut("api/admin/subscriptions/{subscriptionId}/next-billing-date",
                [Authorize(Roles = BlazorShared.Authorization.Constants.Roles.ADMINISTRATORS,
                    AuthenticationSchemes = JwtBearerDefaults.AuthenticationScheme)] async
                (int subscriptionId, [FromBody] NextBillingDateBody body, MaxioGateway gateway) =>
                {
                    return await HandleAsync(
                        new AdminNextBillingDateRequest(subscriptionId, body.Date),
                        gateway);
                })
            .Produces<SubscriptionResponseDto>()
            .WithTags("MaxioEndpoints");
    }

    public async Task<IResult> HandleAsync(AdminNextBillingDateRequest request, MaxioGateway gateway)
    {
        var cancellationToken = MaxioEndpointUser.RequestToken(_httpContextAccessor);
        var subscription = await gateway.SetNextBillingDateAsync(
            request.SubscriptionId,
            request.Date,
            cancellationToken);

        var response = new SubscriptionResponseDto(request.CorrelationId())
        {
            Subscription = MaxioEndpointMapping.ToDto(subscription)
        };
        return Results.Ok(response);
    }
}
