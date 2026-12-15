using System.Threading.Tasks;
using Microsoft.AspNetCore.Authentication.JwtBearer;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Mvc;
using Microsoft.AspNetCore.Routing;
using Microsoft.eShopWeb.ApplicationCore.Entities;
using Microsoft.eShopWeb.ApplicationCore.Interfaces;
using Microsoft.eShopWeb.PublicApi.MaxioBilling;
using MinimalApi.Endpoint;

namespace Microsoft.eShopWeb.PublicApi.MaxioEndpoints;

/// <summary>
/// Switches one of the signed-in shopper's subscriptions to another plan.
/// </summary>
public class SubscriptionSwitchEndpoint : IEndpoint<IResult, SwitchRequest, MaxioGateway>
{
    private readonly IRepository<CatalogBrand> _brandRepository;
    private readonly IHttpContextAccessor _httpContextAccessor;

    public SubscriptionSwitchEndpoint(IRepository<CatalogBrand> brandRepository, IHttpContextAccessor httpContextAccessor)
    {
        _brandRepository = brandRepository;
        _httpContextAccessor = httpContextAccessor;
    }

    public void AddRoute(IEndpointRouteBuilder app)
    {
        app.MapPost("api/subscriptions/{subscriptionId}/switch",
                [Authorize(AuthenticationSchemes = JwtBearerDefaults.AuthenticationScheme)] async
                (int subscriptionId, [FromBody] SwitchBody body, MaxioGateway gateway) =>
                {
                    return await HandleAsync(new SwitchRequest(subscriptionId, body.PlanHandle), gateway);
                })
            .Produces<SubscriptionResponseDto>()
            .WithTags("MaxioEndpoints");
    }

    public async Task<IResult> HandleAsync(SwitchRequest request, MaxioGateway gateway)
    {
        var userName = MaxioEndpointUser.RequireUserName(_httpContextAccessor);
        var cancellationToken = MaxioEndpointUser.RequestToken(_httpContextAccessor);
        var brands = await _brandRepository.ListAsync();
        var plan = await gateway.RequirePlanAsync(request.PlanHandle, brands, cancellationToken);
        await gateway.EnsureOwnedAsync(userName, request.SubscriptionId, cancellationToken);
        var subscription = await gateway.SwitchPlanAsync(request.SubscriptionId, plan.Handle, cancellationToken);

        var response = new SubscriptionResponseDto(request.CorrelationId())
        {
            Subscription = MaxioEndpointMapping.ToDto(subscription)
        };
        return Results.Ok(response);
    }
}
