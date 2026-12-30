using System;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.AspNetCore.Authentication.JwtBearer;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Routing;
using Microsoft.eShopWeb.ApplicationCore.Entities;
using Microsoft.eShopWeb.ApplicationCore.Interfaces;
using Microsoft.eShopWeb.PublicApi.Maxio;
using MinimalApi.Endpoint;

namespace Microsoft.eShopWeb.PublicApi.AdminEndpoints;

public class CreatePlanRequest : BaseRequest
{
    public string? Name { get; set; }
    public decimal MonthlyPrice { get; set; }
    public string? Brand { get; set; }
}

/// <summary>
/// Adds a plan (staff only). The plan belongs to one of the shop's catalog brands.
/// </summary>
public class PlanCreateEndpoint : IEndpoint
{
    public void AddRoute(IEndpointRouteBuilder app)
    {
        app.MapPost("api/admin/plans",
            [Authorize(Roles = BlazorShared.Authorization.Constants.Roles.ADMINISTRATORS, AuthenticationSchemes = JwtBearerDefaults.AuthenticationScheme)] async
            (CreatePlanRequest request, MaxioBilling billing, IRepository<CatalogBrand> brandRepository, CancellationToken ct) =>
            {
                return await BillingEndpointHelpers.Run(async () =>
                {
                    if (string.IsNullOrWhiteSpace(request?.Name)) return BillingEndpointHelpers.Refuse(400, "name is required.");
                    if (string.IsNullOrWhiteSpace(request.Brand)) return BillingEndpointHelpers.Refuse(400, "brand is required.");
                    if (request.MonthlyPrice <= 0) return BillingEndpointHelpers.Refuse(400, "monthlyPrice must be greater than zero.");
                    if (decimal.Round(request.MonthlyPrice, 2) != request.MonthlyPrice)
                        return BillingEndpointHelpers.Refuse(400, "monthlyPrice can have at most two decimal places.");

                    var brands = await brandRepository.ListAsync(ct);
                    var brand = brands.FirstOrDefault(b => string.Equals(b.Brand, request.Brand.Trim(), StringComparison.OrdinalIgnoreCase));
                    if (brand == null)
                    {
                        return BillingEndpointHelpers.Refuse(400,
                            $"Unknown brand '{request.Brand}'. Brands in the catalog: {string.Join(", ", brands.Select(b => b.Brand))}.");
                    }

                    var cents = decimal.ToInt64(request.MonthlyPrice * 100m);
                    var plan = await billing.CreatePlanAsync(request.Name.Trim(), cents, brand.Id, brand.Brand, ct);
                    return Results.Created($"api/plans/{plan.Handle}", plan);
                });
            })
            .Produces<PlanView>()
            .WithTags("AdminEndpoints");
    }
}
