using System;
using System.Globalization;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using MaxioAdvancedBilling;
using MaxioAdvancedBilling.Core.Exceptions;
using MaxioAdvancedBilling.Errors;
using MaxioAdvancedBilling.Models;
using MaxioAdvancedBilling.Models.Enums;
using MaxioAdvancedBilling.Requests.ProductFamilies;
using MaxioAdvancedBilling.Requests.Products;
using Microsoft.AspNetCore.Authentication.JwtBearer;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Routing;
using Microsoft.eShopWeb.PublicApi.Maxio;
using MinimalApi.Endpoint;

namespace Microsoft.eShopWeb.PublicApi.AdminPlanEndpoints;

public sealed class CreatePlanRequest
{
    public string? Name { get; set; }
    public decimal MonthlyPrice { get; set; }
    public string? Brand { get; set; }
}

/// <summary>
/// Adds a Maxio plan in one of the shop's catalog brands.
/// </summary>
public class CreatePlanEndpoint : IEndpoint<IResult, CreatePlanRequest>
{
    private readonly MaxioAdvancedBillingClient _client;
    private readonly MaxioBillingService _billing;
    private readonly MaxioClaimStore _claims;

    public CreatePlanEndpoint(
        MaxioAdvancedBillingClient client,
        MaxioBillingService billing,
        MaxioClaimStore claims)
    {
        _client = client;
        _billing = billing;
        _claims = claims;
    }

    public void AddRoute(IEndpointRouteBuilder app)
    {
        app.MapPost("api/admin/plans",
            [Authorize(Roles = BlazorShared.Authorization.Constants.Roles.ADMINISTRATORS, AuthenticationSchemes = JwtBearerDefaults.AuthenticationScheme)] async
            (CreatePlanRequest request, CancellationToken cancellationToken) =>
                await HandleAsync(request, cancellationToken))
            .Produces<PlanDto>()
            .WithTags("AdminPlanEndpoints");
    }

    public Task<IResult> HandleAsync(CreatePlanRequest request) =>
        HandleAsync(request, CancellationToken.None);

    public async Task<IResult> HandleAsync(CreatePlanRequest request, CancellationToken cancellationToken)
    {
        if (string.IsNullOrWhiteSpace(request.Name))
        {
            return MaxioResults.Fail(400, "name is required.");
        }

        if (string.IsNullOrWhiteSpace(request.Brand))
        {
            return MaxioResults.Fail(400, "brand is required.");
        }

        if (request.MonthlyPrice < 0)
        {
            return MaxioResults.Fail(400, "monthlyPrice must be zero or greater.");
        }

        try
        {
            var admin = await _billing.GetShopperAsync(cancellationToken);
            var brands = await _billing.ListBrandsAsync(cancellationToken);
            var brand = brands.FirstOrDefault(item =>
                string.Equals(item.Brand, request.Brand.Trim(), StringComparison.OrdinalIgnoreCase));
            if (brand is null)
            {
                return MaxioResults.Fail(400, $"Brand '{request.Brand}' is not in the catalog.");
            }

            var name = request.Name.Trim();
            var priceInCents = MaxioText.ToCents(request.MonthlyPrice);
            var claimKey = MaxioClaimStore.ComputeKey(
                "plans.create",
                admin.Key,
                name,
                request.MonthlyPrice.ToString(CultureInfo.InvariantCulture),
                brand.Brand);
            var claim = await _claims.AcquireAsync(claimKey, "plans.create", cancellationToken);
            if (!claim.Acquired)
            {
                return MaxioResults.Fail(409, "This plan request has already been processed.");
            }

            try
            {
                var family = await _billing.FindProductFamilyAsync(brand.Brand, cancellationToken);
                if (family is null)
                {
                    try
                    {
                        var familyResponse = await _client.ProductFamilies.CreateProductFamily(
                            new CreateProductFamilyOperationRequest
                            {
                                Body = new CreateProductFamilyRequest
                                {
                                    ProductFamily = new CreateProductFamily
                                    {
                                        Name = brand.Brand,
                                        Handle = MaxioText.Slug(brand.Brand)
                                    }
                                }
                            },
                            requestOptions: MaxioRequestOptions.NoRetries, cancellationToken: cancellationToken);
                        family = familyResponse.ProductFamily;
                    }
                    catch (ApiException<CreateProductFamilyError> exception)
                    {
                        family = await _billing.FindProductFamilyAsync(brand.Brand, cancellationToken);
                        if (family is null)
                        {
                            await _claims.ReleaseAsync(claimKey, cancellationToken);
                            return exception.Error.TryGetErrorListResponseModel(out var familyBody)
                                ? MaxioResults.ProviderFailure(exception.StatusCode, MaxioResults.Describe(familyBody))
                                : MaxioResults.FromException(exception);
                        }
                    }
                    catch (SdkConnectionException)
                    {
                        family = await _billing.FindProductFamilyAsync(brand.Brand, cancellationToken);
                        if (family is null)
                        {
                            return MaxioResults.Fail(502,
                                "Maxio did not confirm the product family. The request may still be processed.");
                        }
                    }
                }

                if (family?.Id is null)
                {
                    await _claims.ReleaseAsync(claimKey, cancellationToken);
                    return MaxioResults.Fail(502, "Maxio did not return the product family id.");
                }

                var handle = $"{MaxioText.Slug(name)}-{claimKey[..8]}";
                Product product;
                try
                {
                    var response = await _client.Products.CreateProduct(
                        new CreateProductRequest
                        {
                            ProductFamilyId = family.Id.Value.ToString(CultureInfo.InvariantCulture),
                            Body = new CreateOrUpdateProductRequest
                            {
                                Product = new CreateOrUpdateProduct
                                {
                                    Name = name,
                                    Description = name,
                                    PriceInCents = priceInCents,
                                    Interval = 1,
                                    IntervalUnit = IntervalUnit.Month,
                                    Handle = handle,
                                    RequireCreditCard = false
                                }
                            }
                        },
                        requestOptions: MaxioRequestOptions.NoRetries, cancellationToken: cancellationToken);

                    product = response.Product
                        ?? throw new InvalidOperationException("Maxio returned no product.");
                }
                catch (SdkConnectionException)
                {
                    var existing = await TryReadProductAsync(handle, cancellationToken);
                    if (existing is not null)
                    {
                        await _claims.CompleteAsync(claimKey, existing.Id?.ToString(), cancellationToken);
                        return Results.Ok(MaxioDtos.ToPlan(existing));
                    }

                    return MaxioResults.Fail(502,
                        "Maxio did not confirm the plan. The request may still be processed.");
                }

                await _claims.CompleteAsync(claimKey, product.Id?.ToString(), cancellationToken);
                return Results.Created($"/api/admin/plans/{product.Id}", MaxioDtos.ToPlan(product));
            }
            catch (ApiException<CreateProductError> exception)
            {
                await _claims.ReleaseAsync(claimKey, cancellationToken);
                return exception.Error.TryGetErrorListResponseModel(out var body)
                    ? MaxioResults.ProviderFailure(exception.StatusCode, MaxioResults.Describe(body))
                    : MaxioResults.FromException(exception);
            }
            catch (Exception exception)
            {
                await _claims.ReleaseAsync(claimKey, cancellationToken);
                return MaxioResults.FromException(exception);
            }
        }
        catch (Exception exception)
        {
            return MaxioResults.FromException(exception);
        }
    }

    private async Task<Product?> TryReadProductAsync(string handle, CancellationToken cancellationToken)
    {
        try
        {
            var response = await _client.Products.ReadProductByHandle(
                new ReadProductByHandleRequest { ApiHandle = handle },
                cancellationToken: cancellationToken);
            return response.Product;
        }
        catch (Exception)
        {
            return null;
        }
    }
}
