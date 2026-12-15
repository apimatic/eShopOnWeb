using System.Threading.Tasks;
using Microsoft.AspNetCore.Authentication.JwtBearer;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Routing;
using Microsoft.eShopWeb.ApplicationCore.Entities;
using Microsoft.eShopWeb.ApplicationCore.Interfaces;
using Microsoft.eShopWeb.PublicApi.MaxioBilling;
using MinimalApi.Endpoint;

namespace Microsoft.eShopWeb.PublicApi.MaxioEndpoints;

/// <summary>
/// Subscribes the signed-in shopper to a plan without card details.
/// </summary>
public class SubscribeEndpoint : IEndpoint<IResult, SubscribeBody, MaxioGateway>
{
    private readonly IRepository<CatalogBrand> _brandRepository;
    private readonly IHttpContextAccessor _httpContextAccessor;

    public SubscribeEndpoint(IRepository<CatalogBrand> brandRepository, IHttpContextAccessor httpContextAccessor)
    {
        _brandRepository = brandRepository;
        _httpContextAccessor = httpContextAccessor;
    }

    public void AddRoute(IEndpointRouteBuilder app)
    {
        app.MapPost("api/subscriptions",
                [Authorize(AuthenticationSchemes = JwtBearerDefaults.AuthenticationScheme)] async
                (SubscribeBody request, MaxioGateway gateway) =>
                {
                    return await HandleAsync(request, gateway);
                })
            .Produces<SubscriptionResponseDto>()
            .WithTags("MaxioEndpoints");
    }

    public async Task<IResult> HandleAsync(SubscribeBody request, MaxioGateway gateway)
    {
        var userName = MaxioEndpointUser.RequireUserName(_httpContextAccessor);
        var cancellationToken = MaxioEndpointUser.RequestToken(_httpContextAccessor);
        var brands = await _brandRepository.ListAsync();
        var plan = await gateway.RequirePlanAsync(request.PlanHandle, brands, cancellationToken);
        var subscription = await gateway.SubscribeAsync(userName, plan, cancellationToken);

        var response = new SubscriptionResponseDto(request.CorrelationId())
        {
            Subscription = MaxioEndpointMapping.ToDto(subscription)
        };
        return Results.Created($"api/subscriptions/{response.Subscription!.Id}", response);
    }
}
