using System.Linq;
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
/// Lists the plans a shopper can subscribe to.
/// </summary>
public class PlansListEndpoint : IEndpoint<IResult, MaxioGateway>
{
    private readonly IRepository<CatalogBrand> _brandRepository;
    private readonly IHttpContextAccessor _httpContextAccessor;

    public PlansListEndpoint(IRepository<CatalogBrand> brandRepository, IHttpContextAccessor httpContextAccessor)
    {
        _brandRepository = brandRepository;
        _httpContextAccessor = httpContextAccessor;
    }

    public void AddRoute(IEndpointRouteBuilder app)
    {
        app.MapGet("api/plans",
                [Authorize(AuthenticationSchemes = JwtBearerDefaults.AuthenticationScheme)] async (MaxioGateway gateway) =>
                {
                    return await HandleAsync(gateway);
                })
            .Produces<ListPlansResponse>()
            .WithTags("MaxioEndpoints");
    }

    public async Task<IResult> HandleAsync(MaxioGateway gateway)
    {
        var brands = await _brandRepository.ListAsync();
        var result = await gateway.ListPlansAsync(brands, MaxioEndpointUser.RequestToken(_httpContextAccessor));

        var response = new ListPlansResponse
        {
            Truncated = result.Truncated
        };
        response.Plans.AddRange(result.Items.Select(MaxioEndpointMapping.ToDto));

        return Results.Ok(response);
    }
}
