using System;
using System.Linq;
using System.Threading.Tasks;
using MaxioAdvancedBilling;
using MaxioAdvancedBilling.Errors;
using MaxioAdvancedBilling.Models;
using MaxioAdvancedBilling.Models.Enums;
using MaxioAdvancedBilling.Requests.Products;
using Microsoft.AspNetCore.Authentication.JwtBearer;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Routing;
using Microsoft.eShopWeb.ApplicationCore.Entities;
using Microsoft.eShopWeb.ApplicationCore.Interfaces;
using MinimalApi.Endpoint;

namespace Microsoft.eShopWeb.PublicApi.Maxio;

/// <summary>
/// Adds a Maxio plan for one of the shop's catalog brands.
/// </summary>
public class CreatePlanEndpoint : IEndpoint<IResult, CreatePlanRequest>
{
    private readonly MaxioAdvancedBillingClient _client;
    private readonly IRepository<CatalogBrand> _brandRepository;
    private readonly IHttpContextAccessor _httpContextAccessor;

    public CreatePlanEndpoint(
        MaxioAdvancedBillingClient client,
        IRepository<CatalogBrand> brandRepository,
        IHttpContextAccessor httpContextAccessor)
    {
        _client = client;
        _brandRepository = brandRepository;
        _httpContextAccessor = httpContextAccessor;
    }

    public void AddRoute(IEndpointRouteBuilder app)
    {
        app.MapPost("api/admin/plans",
                [Authorize(Roles = BlazorShared.Authorization.Constants.Roles.ADMINISTRATORS, AuthenticationSchemes = JwtBearerDefaults.AuthenticationScheme)] async (CreatePlanRequest request) =>
                {
                    return await HandleAsync(request);
                })
            .Produces<PlanDto>()
            .WithTags("AdminPlans");
    }

    public async Task<IResult> HandleAsync(CreatePlanRequest request)
    {
        if (string.IsNullOrWhiteSpace(request.Name))
        {
            return MaxioResults.BadRequest("A plan name is required.");
        }

        if (request.MonthlyPrice < 0 || request.Price < 0)
        {
            return MaxioResults.BadRequest("The monthly price cannot be negative.");
        }

        if (request.BrandId <= 0 && string.IsNullOrWhiteSpace(request.Brand))
        {
            return MaxioResults.BadRequest("A brand id or brand name is required.");
        }

        var monthlyPrice = request.MonthlyPrice != 0 ? request.MonthlyPrice : request.Price ?? 0;
        var cancellationToken = MaxioHelpers.GetCancellationToken(_httpContextAccessor.HttpContext);
        CatalogBrand? brand = null;
        string? handle = null;

        try
        {
            if (request.BrandId > 0)
            {
                brand = await _brandRepository.GetByIdAsync(request.BrandId);
            }
            else
            {
                var brands = await _brandRepository.ListAsync();
                brand = brands.FirstOrDefault(candidate =>
                    string.Equals(candidate.Brand, request.Brand, StringComparison.OrdinalIgnoreCase));
            }

            if (brand is null)
            {
                return MaxioResults.BadRequest(
                    request.BrandId > 0
                        ? $"Unknown brand id '{request.BrandId}'."
                        : $"Unknown brand '{request.Brand}'.");
            }

            var family = await MaxioHelpers.EnsureProductFamilyAsync(_client, brand, cancellationToken);
            handle = MaxioHelpers.BuildProductHandle(request.Name, brand.Id);
            var priceInCents = MaxioHelpers.ToCents(monthlyPrice);

            var response = await MaxioCall.ExecuteAsync<ProductResponse, CreateProductError>(
                () => _client.Products.CreateProduct(
                    new CreateProductRequest
                    {
                        ProductFamilyId = family.Id?.ToString() ?? string.Empty,
                        Body = new CreateOrUpdateProductRequest
                        {
                            Product = new CreateOrUpdateProduct
                            {
                                Name = request.Name,
                                Handle = handle,
                                Description = request.Name,
                                PriceInCents = priceInCents,
                                Interval = 1,
                                IntervalUnit = IntervalUnit.Month
                            }
                        }
                    },
                    cancellationToken: cancellationToken),
                error => error.TryGetErrorListResponseModel(out var model)
                    ? MaxioHelpers.DescribeErrorList(model)
                    : null);

            var product = response.Product
                          ?? throw new MaxioProviderException(null, "Maxio did not return the product.");

            var dto = MaxioHelpers.MapPlan(product);
            dto.Brand = brand.Brand;
            dto.ProductFamilyId = family.Id;
            dto.ProductFamilyName = family.Name;

            return Results.Created($"api/plans/{dto.Id}", dto);
        }
        catch (MaxioProviderException exception) when (exception.StatusCode == 422)
        {
            return MaxioResults.Conflict(exception.Message);
        }
        catch (MaxioProviderException exception) when (exception.StatusCode is null
                                                        && handle is not null
                                                        && brand is not null)
        {
            var existing = await MaxioHelpers.TryReadProductByHandleAsync(
                _client, handle, cancellationToken);

            if (existing is not null)
            {
                var settled = MaxioHelpers.MapPlan(existing);
                settled.Brand = brand.Brand;
                return Results.Ok(settled);
            }

            return MaxioResults.FromException(exception);
        }
        catch (MaxioProviderException exception)
        {
            return MaxioResults.FromException(exception);
        }
    }
}
