using System.Threading;
using System.Threading.Tasks;
using Microsoft.AspNetCore.Authentication.JwtBearer;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Routing;
using MinimalApi.Endpoint;

namespace Microsoft.eShopWeb.PublicApi.Maxio;

public class CreatePlanRequest : BaseRequest
{
    public string? Name { get; set; }
    public decimal? MonthlyPrice { get; set; }

    /// <summary>The catalog brand's id (or give <see cref="Brand"/>, its name).</summary>
    public int? BrandId { get; set; }
    public string? Brand { get; set; }
}

/// <summary>
/// Adds a plan, belonging to one of the catalog brands
/// </summary>
public class CreatePlanEndpoint : IEndpoint
{
    public void AddRoute(IEndpointRouteBuilder app)
    {
        app.MapPost("api/admin/plans",
            [Authorize(Roles = BlazorShared.Authorization.Constants.Roles.ADMINISTRATORS, AuthenticationSchemes = JwtBearerDefaults.AuthenticationScheme)] async
            (CreatePlanRequest request, IMaxioBillingService billing, CancellationToken ct) =>
                await MaxioEndpointSupport.RunAsync(async () =>
                {
                    if (request.MonthlyPrice is null)
                        return MaxioEndpointSupport.Fail(400, "A monthly price is required.");
                    var plan = await billing.CreatePlanAsync(request.Name ?? string.Empty, request.MonthlyPrice.Value,
                        request.BrandId, request.Brand, ct);
                    return Results.Created("api/plans", plan);
                }))
            .Produces<PlanDto>(StatusCodes.Status201Created)
            .WithTags(MaxioEndpointSupport.Tag);
    }
}
