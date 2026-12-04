using System;
using System.Globalization;
using System.Linq;
using System.Text;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;
using MaxioAdvancedBilling.Errors;
using MaxioAdvancedBilling.Models;
using MaxioAdvancedBilling.Models.AnyOf;
using MaxioAdvancedBilling.Models.Enums;
using MaxioAdvancedBilling.Requests.ProductFamilies;
using MaxioAdvancedBilling.Requests.ProductPricePoints;
using MaxioAdvancedBilling.Requests.Products;
using MaxioAdvancedBilling.Requests.Subscriptions;
using Microsoft.eShopWeb.ApplicationCore.Entities;
using Microsoft.eShopWeb.ApplicationCore.Interfaces;

namespace Microsoft.eShopWeb.PublicApi.Maxio;

public record CurrencyPriceDto(int PlanId, string Currency, decimal Price, string? FormattedPrice);

public record NextBillingDateDto(int SubscriptionId, string NextBillingDate, string? State);

/// <summary>What staff can do: add plans, price them in other currencies, set a subscriber's next billing date.</summary>
public class AdminBillingService
{
    private readonly MaxioGateway _gateway;
    private readonly PlanCatalog _plans;
    private readonly MaxioClaimStore _claims;
    private readonly IRepository<CatalogBrand> _brands;

    public AdminBillingService(MaxioGateway gateway, PlanCatalog plans, MaxioClaimStore claims, IRepository<CatalogBrand> brands)
    {
        _gateway = gateway;
        _plans = plans;
        _claims = claims;
        _brands = brands;
    }

    private MaxioAdvancedBilling.MaxioAdvancedBillingClient Client => _gateway.Client;

    // ---- 8. new plans ------------------------------------------------------------------------------------

    public async Task<PlanDto> CreatePlanAsync(string? name, decimal? monthlyPrice, JsonElement? brand, CancellationToken ct)
    {
        if (string.IsNullOrWhiteSpace(name)) throw new MaxioException(400, "The plan needs a name.");
        if (monthlyPrice is not decimal price || price <= 0) throw new MaxioException(400, "The monthly price must be greater than zero.");
        if (decimal.Round(price, 2) != price) throw new MaxioException(400, "The monthly price can have at most two decimals.");
        if (brand is null || brand.Value.ValueKind is JsonValueKind.Null or JsonValueKind.Undefined)
            throw new MaxioException(400, "The plan needs a brand.");

        // The brand must be one of the shop's catalog brands: it is checked before anything is written to Maxio.
        var catalogBrands = await _brands.ListAsync(ct);
        CatalogBrand? chosen = brand.Value.ValueKind switch
        {
            JsonValueKind.Number when brand.Value.TryGetInt32(out var bid) => catalogBrands.FirstOrDefault(b => b.Id == bid),
            JsonValueKind.String => ResolveBrand(catalogBrands, brand.Value.GetString()!),
            _ => null,
        };
        if (chosen == null) throw new MaxioException(422, "The brand is not one of the catalog brands.");

        string slug = Slug(name);
        if (slug.Length == 0) throw new MaxioException(400, "The plan name must contain letters or digits.");
        string handle = $"eshop-{chosen.Id}-{slug}";
        string trimmedName = name.Trim();

        var product = await _claims.RunClaimedAsync("plan", handle, async () =>
        {
            var family = await EnsureFamilyAsync(chosen, ct);

            if (await FindProductAsync(handle, ct) != null)
                throw new MaxioException(409, $"A plan named '{trimmedName}' already exists for brand '{chosen.Brand}'.");

            return await MaxioGateway.SettleAsync<Product>(
                async () => (await _gateway.CallAsync<ProductResponse, CreateProductError>(
                    () => Client.Products.CreateProduct(new CreateProductRequest
                    {
                        ProductFamilyId = family.ToString(CultureInfo.InvariantCulture),
                        Body = new CreateOrUpdateProductRequest
                        {
                            Product = new CreateOrUpdateProduct
                            {
                                Name = trimmedName,
                                Handle = handle,
                                Description = $"{trimmedName} ({chosen.Brand})",
                                PriceInCents = (long)decimal.Round(price * 100m),
                                Interval = 1,
                                IntervalUnit = IntervalUnit.Month,
                                RequireCreditCard = false,
                            },
                        },
                    }, MaxioGateway.NoRetry, ct),
                    e => e.TryGetErrorListResponse1(out var b) ? MaxioGateway.JoinErrors(b.Errors) : null)).Product,
                () => FindProductAsync(handle, ct));
        });

        return new PlanDto(product.Id ?? 0, product.Handle ?? handle, product.Name ?? trimmedName, (product.PriceInCents ?? 0) / 100m, chosen.Id, chosen.Brand);
    }

    private static CatalogBrand? ResolveBrand(System.Collections.Generic.IReadOnlyList<CatalogBrand> brands, string value)
    {
        var byName = brands.FirstOrDefault(b => string.Equals(b.Brand, value.Trim(), StringComparison.OrdinalIgnoreCase));
        if (byName != null) return byName;
        return int.TryParse(value, NumberStyles.Integer, CultureInfo.InvariantCulture, out var id) ? brands.FirstOrDefault(b => b.Id == id) : null;
    }

    private static string Slug(string name)
    {
        var sb = new StringBuilder();
        foreach (char c in name.Trim().ToLowerInvariant())
        {
            if (c is >= 'a' and <= 'z' or >= '0' and <= '9') sb.Append(c);
            else if (sb.Length > 0 && sb[^1] != '-') sb.Append('-');
        }
        return sb.ToString().Trim('-');
    }

    private async Task<Product?> FindProductAsync(string handle, CancellationToken ct)
    {
        try
        {
            return (await _gateway.CallRawAsync(() => Client.Products.ReadProductByHandle(
                new ReadProductByHandleRequest { ApiHandle = handle }, cancellationToken: ct))).Product;
        }
        catch (MaxioException ex) when (ex.StatusCode == 404) { return null; }
    }

    /// <summary>The Maxio product family of a catalog brand (created on first use); returns its id.</summary>
    private async Task<int> EnsureFamilyAsync(CatalogBrand brand, CancellationToken ct)
    {
        string familyHandle = PlanCatalog.BrandFamilyHandle(brand.Id);

        async Task<ProductFamily?> FindAsync() =>
            (await _gateway.CallRawAsync(() => Client.ProductFamilies.ListProductFamilies(new ListProductFamiliesRequest(), cancellationToken: ct)))
                .Select(r => r.ProductFamily)
                .FirstOrDefault(f => f != null && string.Equals(f.Handle, familyHandle, StringComparison.Ordinal));

        var family = await FindAsync();
        family ??= await MaxioGateway.SettleAsync<ProductFamily>(
            async () => (await _gateway.CallAsync<ProductFamilyResponse, CreateProductFamilyError>(
                () => Client.ProductFamilies.CreateProductFamily(new CreateProductFamilyOperationRequest
                {
                    Body = new CreateProductFamilyRequest
                    {
                        ProductFamily = new CreateProductFamily { Name = brand.Brand, Handle = familyHandle },
                    },
                }, MaxioGateway.NoRetry, ct),
                e => e.TryGetErrorListResponse1(out var b) ? MaxioGateway.JoinErrors(b.Errors) : null)).ProductFamily,
            FindAsync);

        return family.Id ?? throw new MaxioException(502, "The billing provider returned no product family id.");
    }

    // ---- 9. price in another currency --------------------------------------------------------------------

    public async Task<CurrencyPriceDto> SetCurrencyPriceAsync(int planId, string? currency, decimal? price, CancellationToken ct)
    {
        if (string.IsNullOrWhiteSpace(currency) || currency.Trim().Length != 3 || !currency.Trim().All(char.IsLetter))
            throw new MaxioException(400, "The currency must be a 3-letter code.");
        if (price is not decimal amount || amount <= 0) throw new MaxioException(400, "The price must be greater than zero.");
        if (decimal.Round(amount, 2) != amount) throw new MaxioException(400, "The price can have at most two decimals.");
        string code = currency.Trim().ToUpperInvariant();

        await _plans.RequireOfferedByIdAsync(planId, ct);

        // Which currencies the site has enabled is Maxio's to judge: its refusal reaches the caller as a 422 with its reason.

        var product = (await _gateway.CallRawAsync(() => Client.Products.ReadProduct(new ReadProductRequest { ProductId = planId }, cancellationToken: ct))).Product;
        int pricePointId = product.DefaultProductPricePointId
            ?? throw new MaxioException(502, "The plan has no default price point to price in another currency.");

        async Task<CurrencyPrice?> ExistingAsync()
        {
            var point = (await _gateway.CallRawAsync(() => Client.ProductPricePoints.ReadProductPricePoint(new ReadProductPricePointRequest
            {
                ProductId = ProductIdModel.Int(planId),
                PricePointId = PricePointIdModel.Int(pricePointId),
                CurrencyPrices = true,
            }, cancellationToken: ct))).PricePoint;
            return point.CurrencyPrices?.FirstOrDefault(p => string.Equals(p.Currency, code, StringComparison.OrdinalIgnoreCase));
        }

        Task<CurrencyPricesResponse> UpdateAsync(int currencyPriceId) =>
            _gateway.CallAsync<CurrencyPricesResponse, UpdateProductCurrencyPricesError>(
                () => Client.ProductPricePoints.UpdateProductCurrencyPrices(new UpdateProductCurrencyPricesRequest
                {
                    ProductPricePointId = pricePointId,
                    Body = new UpdateCurrencyPricesRequest
                    {
                        CurrencyPrices = [new UpdateCurrencyPrice { Id = currencyPriceId, Price = (double)amount }],
                    },
                }, MaxioGateway.NoRetry, ct),
                e => e.TryGetErrorArrayMapResponse1(out var b) ? JsonSerializer.Serialize(b.Errors) : null);

        var written = await _claims.RunClaimedAsync("currency", $"{planId}:{code}", async () =>
        {
            var existing = await ExistingAsync();
            return await MaxioGateway.SettleAsync<CurrencyPrice>(
                async () =>
                {
                    CurrencyPricesResponse response;
                    if (existing?.Id is int existingId)
                    {
                        response = await UpdateAsync(existingId);
                    }
                    else
                    {
                        response = await _gateway.CallAsync<CurrencyPricesResponse, CreateProductCurrencyPricesError>(
                            () => Client.ProductPricePoints.CreateProductCurrencyPrices(new CreateProductCurrencyPricesOperationRequest
                            {
                                ProductPricePointId = pricePointId,
                                Body = new CreateProductCurrencyPricesRequest
                                {
                                    CurrencyPrices = [new CreateProductCurrencyPrice { Currency = code, Price = (int)decimal.Truncate(amount), Role = CurrencyPriceRole.Baseline }],
                                },
                            }, MaxioGateway.NoRetry, ct),
                            e => e.TryGetErrorArrayMapResponse1(out var b) ? JsonSerializer.Serialize(b.Errors) : null);

                        // Creating takes whole units only: a price with cents is then set exactly by updating the new price.
                        var created = response.CurrencyPrices.FirstOrDefault(p => string.Equals(p.Currency, code, StringComparison.OrdinalIgnoreCase));
                        if (amount != decimal.Truncate(amount) && created?.Id is int createdId) response = await UpdateAsync(createdId);
                    }
                    return response.CurrencyPrices.FirstOrDefault(p => string.Equals(p.Currency, code, StringComparison.OrdinalIgnoreCase))
                        ?? throw new MaxioException(502, "The billing provider did not return the new currency price.");
                },
                ExistingAsync);
        });

        return new CurrencyPriceDto(planId, code, (decimal)(written.Price ?? 0), written.FormattedPrice);
    }

    // ---- 10. next billing date ---------------------------------------------------------------------------

    public async Task<NextBillingDateDto> SetNextBillingDateAsync(int subscriptionId, DateOnly date, CancellationToken ct)
    {
        var sub = (await _gateway.CallRawAsync(() => Client.Subscriptions.ReadSubscription(
            new ReadSubscriptionRequest { SubscriptionId = subscriptionId }, cancellationToken: ct))).Subscription;

        string? state = sub.State?.Value;
        bool billable = state == SubscriptionState.Active.Value || state == SubscriptionState.Trialing.Value;
        if (!billable)
            throw new MaxioException(409, $"A subscription that is {state ?? "in an unknown state"} is not billed, so it has no next billing date to set.");
        if (sub.CancelAtEndOfPeriod == true || sub.ScheduledCancellationAt != null || sub.DelayedCancelAt != null)
            throw new MaxioException(409, "The subscription is set to cancel, so it will not be billed on that date.");
        if (!string.IsNullOrEmpty(sub.SnapDay))
            throw new MaxioException(409, "The subscription bills on a fixed calendar day (snap day); its next billing date cannot be moved.");

        var offset = (sub.NextAssessmentAt ?? sub.CurrentPeriodEndsAt)?.Offset ?? TimeSpan.Zero;
        var today = DateOnly.FromDateTime(DateTimeOffset.UtcNow.ToOffset(offset).DateTime);
        if (date <= today) throw new MaxioException(400, "The next billing date must be in the future.");

        var nextBillingAt = new DateTimeOffset(date.ToDateTime(new TimeOnly(12, 0)), offset);

        async Task<Subscription?> LandedAsync()
        {
            var current = (await _gateway.CallRawAsync(() => Client.Subscriptions.ReadSubscription(
                new ReadSubscriptionRequest { SubscriptionId = subscriptionId }, cancellationToken: ct))).Subscription;
            var due = current.NextAssessmentAt ?? current.CurrentPeriodEndsAt;
            return due != null && DateOnly.FromDateTime(due.Value.DateTime) == date ? current : null;
        }

        var after = await _claims.RunClaimedAsync("nextbilling", subscriptionId.ToString(CultureInfo.InvariantCulture), async () =>
        {
            await MaxioGateway.SettleAsync<Subscription>(
                async () => (await _gateway.CallAsync<SubscriptionResponse, UpdateSubscriptionError>(
                    () => Client.Subscriptions.UpdateSubscription(new UpdateSubscriptionOperationRequest
                    {
                        SubscriptionId = subscriptionId,
                        Body = new UpdateSubscriptionRequest { Subscription = new UpdateSubscription { NextBillingAt = nextBillingAt } },
                    }, MaxioGateway.NoRetry, ct),
                    e => e.TryGetErrorListResponse1(out var b) ? MaxioGateway.JoinErrors(b.Errors) : null)).Subscription,
                LandedAsync);

            // Maxio does not echo the date it stored: read it back and require it to be the requested one.
            return await LandedAsync()
                ?? throw new MaxioException(502, "The billing provider did not store the requested next billing date.");
        });

        return new NextBillingDateDto(subscriptionId, date.ToString("yyyy-MM-dd", CultureInfo.InvariantCulture), after.State?.Value);
    }
}
