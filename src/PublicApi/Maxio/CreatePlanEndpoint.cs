using System;
using System.Collections.Generic;
using System.Linq;
using System.Text;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.eShopWeb.Infrastructure.Data;
using MaxioAdvancedBilling.Core.Exceptions;
using MaxioAdvancedBilling.Models;
using MaxioAdvancedBilling.Models.Enums;
using Microsoft.AspNetCore.Authentication.JwtBearer;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Routing;
using Microsoft.eShopWeb.ApplicationCore.Entities;
using Microsoft.eShopWeb.ApplicationCore.Interfaces;
using MinimalApi.Endpoint;

namespace Microsoft.eShopWeb.PublicApi.Maxio;

public class CreatePlanEndpoint : IEndpoint<IResult, CreatePlanRequest>
{
    private readonly MaxioApiService _api;
    private readonly MaxioClaimStore _claims;
    private readonly IRepository<CatalogBrand> _brands;
    private readonly IHttpContextAccessor _http;

    public CreatePlanEndpoint(
        MaxioApiService api,
        MaxioClaimStore claims,
        IRepository<CatalogBrand> brands,
        IHttpContextAccessor http)
    {
        _api = api;
        _claims = claims;
        _brands = brands;
        _http = http;
    }

    public void AddRoute(IEndpointRouteBuilder app)
    {
        app.MapPost("api/admin/plans",
                [Authorize(Roles = BlazorShared.Authorization.Constants.Roles.ADMINISTRATORS,
                    AuthenticationSchemes = JwtBearerDefaults.AuthenticationScheme)]
                async (CreatePlanRequest request) => await HandleAsync(request))
            .Produces<PlanDto>(StatusCodes.Status201Created)
            .WithTags("AdminPlanEndpoints");
    }

    public async Task<IResult> HandleAsync(CreatePlanRequest request)
    {
        var ct = _http.HttpContext?.RequestAborted ?? default;
        var username = _http.HttpContext?.User?.Identity?.Name;

        if (string.IsNullOrWhiteSpace(username))
        {
            return MaxioResults.Error(StatusCodes.Status401Unauthorized, "A signed-in administrator is required.");
        }

        if (string.IsNullOrWhiteSpace(request.Name))
        {
            return MaxioResults.Error(StatusCodes.Status422UnprocessableEntity, "A plan name is required.");
        }

        if (request.MonthlyPrice <= 0)
        {
            return MaxioResults.Error(StatusCodes.Status422UnprocessableEntity, "A positive monthly price is required.");
        }

        MaxioOperationClaim? claim = null;
        var slug = Slug(request.Name);

        try
        {
            var brands = await _brands.ListAsync();
            var brand = brands.FirstOrDefault(candidate => candidate.Id == request.BrandId);
            if (brand is null)
            {
                return MaxioResults.Error(
                    StatusCodes.Status422UnprocessableEntity,
                    $"Unknown catalog brand id '{request.BrandId}'.");
            }

            var plans = await _api.ListPlansAsync(ct);
            slug = UniqueHandle(slug, plans.Select(plan => plan.Handle));
            var claimKey = $"create-plan:{username}:{slug}";

            claim = await _claims.AcquireAsync(claimKey, TimeSpan.FromSeconds(60), slug, ct);

            var families = await _api.ListFamiliesAsync(ct);
            var familyHandle = Slug(brand.Brand);
            var family = families.FirstOrDefault(candidate =>
                string.Equals(candidate.Name, brand.Brand, StringComparison.OrdinalIgnoreCase)
                || string.Equals(candidate.Handle, familyHandle, StringComparison.OrdinalIgnoreCase));

            family ??= await _api.CreateProductFamilyAsync(brand.Brand, familyHandle, ct);

            if (family.Id is null)
            {
                await _claims.ReleaseAsync(claim, ct);
                return MaxioResults.Error(StatusCodes.Status502BadGateway, "Maxio did not return a product family id.");
            }

            var product = await _api.CreateProductAsync(
                family.Id.Value.ToString(),
                new CreateOrUpdateProduct
                {
                    Name = request.Name.Trim(),
                    Description = string.IsNullOrWhiteSpace(request.Description) ? request.Name.Trim() : request.Description!,
                    PriceInCents = checked((long)Math.Round(request.MonthlyPrice * 100m, MidpointRounding.AwayFromZero)),
                    Interval = 1,
                    IntervalUnit = IntervalUnit.Month,
                    Handle = slug
                },
                ct);

            await _claims.CompleteAsync(claim, slug, ct);
            return Results.Created($"api/plans/{product.Id}", MaxioMapping.ToPlanDto(product));
        }
        catch (MaxioProviderException ex)
        {
            if (claim is not null)
            {
                await _claims.ReleaseAsync(claim, ct);
            }

            return MaxioResults.FromException(ex);
        }
        catch (SdkTimeoutException ex)
        {
            return await ReconcileAsync(claim, slug, ct, ex);
        }
        catch (SdkConnectionException ex)
        {
            return await ReconcileAsync(claim, slug, ct, ex);
        }
        catch (Exception ex)
        {
            if (claim is not null)
            {
                await _claims.ReleaseAsync(claim, ct);
            }

            return MaxioResults.FromException(ex);
        }
    }

    private async Task<IResult> ReconcileAsync(
        MaxioOperationClaim? claim,
        string slug,
        CancellationToken ct,
        Exception failure)
    {
        if (claim is null)
        {
            return MaxioResults.FromException(failure);
        }

        try
        {
            var product = await _api.TryReadProductByHandleAsync(slug, ct);
            if (product is not null)
            {
                await _claims.CompleteAsync(claim, slug, ct);
                return Results.Created($"api/plans/{product.Id}", MaxioMapping.ToPlanDto(product));
            }
        }
        catch
        {
        }

        await _claims.MarkUnknownAsync(claim, slug, ct);
        return MaxioResults.Error(StatusCodes.Status503ServiceUnavailable, "Maxio did not confirm the new plan.");
    }

    private static string UniqueHandle(string slug, IEnumerable<string?> existingHandles)
    {
        var handles = existingHandles
            .Where(handle => !string.IsNullOrWhiteSpace(handle))
            .Select(handle => handle!)
            .ToHashSet(StringComparer.OrdinalIgnoreCase);

        if (!handles.Contains(slug))
        {
            return slug;
        }

        var suffix = DateTimeOffset.UtcNow.ToUnixTimeSeconds();
        var candidate = $"{slug}-{suffix}";
        var counter = 1;

        while (handles.Contains(candidate))
        {
            candidate = $"{slug}-{suffix}-{counter++}";
        }

        return candidate;
    }

    private static string Slug(string value)
    {
        var builder = new StringBuilder();
        var previousWasDash = false;

        foreach (var character in value.Trim().ToLowerInvariant())
        {
            if (char.IsLetterOrDigit(character))
            {
                builder.Append(character);
                previousWasDash = false;
            }
            else if (!previousWasDash && builder.Length > 0)
            {
                builder.Append('-');
                previousWasDash = true;
            }
        }

        var slug = builder.ToString().Trim('-');
        return string.IsNullOrWhiteSpace(slug) ? "plan" : slug;
    }
}
