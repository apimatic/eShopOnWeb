using System;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;
using System.Text;
using System.Threading;
using System.Threading.Tasks;
using MaxioAdvancedBilling.Core.ErrorResponse;
using MaxioAdvancedBilling.Core.Exceptions;
using MaxioAdvancedBilling.Errors;
using MaxioAdvancedBilling.Models;
using MaxioAdvancedBilling.Models.Enums;
using Microsoft.eShopWeb.ApplicationCore.Entities;
using Req = MaxioAdvancedBilling.Requests;

namespace Microsoft.eShopWeb.PublicApi.Billing;

public partial class BillingService
{
    private static string Slug(string s)
    {
        var sb = new StringBuilder();
        foreach (var ch in s.Trim().ToLowerInvariant())
            sb.Append(char.IsAsciiLetterOrDigit(ch) ? ch : '-');
        return string.Join('-', sb.ToString().Split('-', StringSplitOptions.RemoveEmptyEntries));
    }

    private async Task<ProductFamily?> FindFamily(string handle, CancellationToken ct)
    {
        var all = await Call<IReadOnlyList<ProductFamilyResponse>, RawError>(
            () => _client.ProductFamilies.ListProductFamilies(new Req.ProductFamilies.ListProductFamiliesRequest(), cancellationToken: ct));
        return all.Select(f => f.ProductFamily).FirstOrDefault(f => f is not null && f.Handle == handle && f.ArchivedAt is null);
    }

    private async Task<ProductFamily> EnsureFamily(CatalogBrand brand, CancellationToken ct)
    {
        var handle = $"brand-{brand.Id}";
        var existing = await FindFamily(handle, ct);
        if (existing is not null) return existing;

        var key = $"family:{brand.Id}";
        if (!await TryClaim(key, handle))
        {
            for (var i = 0; i < 10; i++)
            {
                await Task.Delay(500, ct);
                existing = await FindFamily(handle, ct);
                if (existing is not null) return existing;
            }
            throw new BillingException(409, "The brand is being set up; try again shortly.");
        }
        try
        {
            var body = new CreateProductFamilyRequest { ProductFamily = new CreateProductFamily { Name = brand.Brand, Handle = handle } };
            var created = await Call<ProductFamilyResponse, CreateProductFamilyError>(
                () => _client.ProductFamilies.CreateProductFamily(new Req.ProductFamilies.CreateProductFamilyOperationRequest { Body = body }, cancellationToken: ct),
                e => e.TryGetErrorListResponse1(out var l) ? ListDetail(l) : null,
                async () => (await FindFamily(handle, ct)) is { } f ? new ProductFamilyResponse { ProductFamily = f } : null);
            return created.ProductFamily ?? throw new BillingException(502, "The billing system returned no product family.");
        }
        finally
        {
            await Release(key);
        }
    }

    public async Task<PlanDto> CreatePlan(string? name, decimal? monthlyPrice, string? brandText, CancellationToken ct)
    {
        using var cts = Budget(ct);
        ct = cts.Token;
        if (string.IsNullOrWhiteSpace(name)) throw new BillingException(400, "name is required.");
        if (monthlyPrice is null or <= 0) throw new BillingException(400, "monthlyPrice must be greater than zero.");
        var cents = monthlyPrice.Value * 100m;
        if (cents != decimal.Truncate(cents)) throw new BillingException(400, "monthlyPrice cannot have more than two decimals.");
        if (string.IsNullOrWhiteSpace(brandText)) throw new BillingException(400, "brand is required.");

        var brands = await _brands.ListAsync(ct);
        var brand = brands.FirstOrDefault(b => string.Equals(b.Brand, brandText.Trim(), StringComparison.OrdinalIgnoreCase))
            ?? (int.TryParse(brandText, out var bid) ? brands.FirstOrDefault(b => b.Id == bid) : null);
        if (brand is null)
            throw new BillingException(400, $"Unknown brand '{brandText}'. Brands in the catalog: {string.Join(", ", brands.Select(b => b.Brand))}.");

        var handle = $"{Slug(brand.Brand)}-{Slug(name)}";
        if (handle.Length > 80) throw new BillingException(400, "name is too long.");
        var family = await EnsureFamily(brand, ct);

        var key = $"plan:{brand.Id}:{Slug(name)}";
        if (!await TryClaim(key, handle))
            throw new BillingException(409, "A plan with this name is already being created.");
        try
        {
            async Task<ProductResponse?> Existing()
            {
                try { return await _client.Products.ReadProductByHandle(new Req.Products.ReadProductByHandleRequest { ApiHandle = handle }, cancellationToken: ct); }
                catch (ApiException<RawError> ex) when ((int)ex.StatusCode == 404) { return null; }
            }
            var body = new CreateOrUpdateProductRequest
            {
                Product = new CreateOrUpdateProduct
                {
                    Name = name.Trim(),
                    Description = name.Trim(),
                    PriceInCents = (long)cents,
                    Interval = 1,
                    IntervalUnit = IntervalUnit.Month,
                    Handle = handle,
                },
            };
            var created = await Call<ProductResponse, CreateProductError>(
                () => _client.Products.CreateProduct(new Req.Products.CreateProductRequest { ProductFamilyId = family.Id!.Value.ToString(CultureInfo.InvariantCulture), Body = body }, cancellationToken: ct),
                e => e.TryGetErrorListResponse1(out var l) ? ListDetail(l) : null,
                Existing);
            return ToPlan(created.Product ?? throw new BillingException(502, "The billing system returned no product."));
        }
        finally
        {
            await Release(key);
        }
    }

    public async Task<CurrencyPriceDto> SetCurrencyPrice(int planId, string? currency, decimal? price, CancellationToken ct)
    {
        using var cts = Budget(ct);
        ct = cts.Token;
        if (string.IsNullOrWhiteSpace(currency) || currency.Trim().Length != 3) throw new BillingException(400, "currency must be a 3-letter code.");
        if (price is null or <= 0) throw new BillingException(400, "price must be greater than zero.");
        var code = currency.Trim().ToUpperInvariant();

        var site = (await Call<SiteResponse, RawError>(() => _client.Sites.ReadSite(cancellationToken: ct))).Site;
        var legal = new List<string>();
        if (site?.Currency is { } primary) legal.Add(primary.ToUpperInvariant());
        if (site?.NonPrimaryCurrencies is { } more) legal.AddRange(more.Select(c => c.ToUpperInvariant()));
        if (!legal.Contains(code))
            throw new BillingException(422, $"Currency '{code}' is not enabled on the billing site. Enabled: {string.Join(", ", legal)}.");

        Product product;
        try
        {
            product = (await Call<ProductResponse, RawError>(
                () => _client.Products.ReadProduct(new Req.Products.ReadProductRequest { ProductId = planId }, cancellationToken: ct))).Product
                ?? throw new BillingException(404, "Plan not found.");
        }
        catch (BillingException ex) when (ex.StatusCode == 404) { throw new BillingException(404, "Plan not found.", ex); }
        if (product.ArchivedAt is not null || product.ProductFamily?.Handle?.StartsWith("brand-", StringComparison.Ordinal) != true)
            throw new BillingException(404, "Plan not found.");
        var pricePointId = product.DefaultProductPricePointId ?? throw new BillingException(502, "The plan has no default price point.");

        async Task<IReadOnlyList<CurrencyPrice>> Existing() =>
            (await _client.ProductPricePoints.ReadProductPricePoint(new Req.ProductPricePoints.ReadProductPricePointRequest
            {
                ProductId = planId,
                PricePointId = pricePointId,
                CurrencyPrices = true,
            }, cancellationToken: ct)).PricePoint?.CurrencyPrices ?? [];

        var current = await Call<IReadOnlyList<CurrencyPrice>, RawError>(Existing);
        var row = current.FirstOrDefault(c => string.Equals(c.Currency, code, StringComparison.OrdinalIgnoreCase));

        var key = $"ccy:{planId}:{code}";
        if (!await TryClaim(key, code)) throw new BillingException(409, "A price for this currency is already being set.");
        try
        {
            IReadOnlyList<CurrencyPrice>? written = null;
            if (row?.Id is null)
            {
                // The create operation only takes whole units; a fractional price is applied by an update right after.
                var body = new CreateProductCurrencyPricesRequest
                {
                    CurrencyPrices = [new CreateProductCurrencyPrice { Currency = code, Price = (int)decimal.Ceiling(price.Value), Role = CurrencyPriceRole.Baseline }],
                };
                written = (await Call<CurrencyPricesResponse, CreateProductCurrencyPricesError>(
                    () => _client.ProductPricePoints.CreateProductCurrencyPrices(new Req.ProductPricePoints.CreateProductCurrencyPricesOperationRequest { ProductPricePointId = pricePointId, Body = body }, cancellationToken: ct),
                    e => e.TryGetErrorArrayMapResponse1(out var m) ? MapDetail(m) : null,
                    async () => (await Existing()) is { } rows && rows.Any(c => string.Equals(c.Currency, code, StringComparison.OrdinalIgnoreCase))
                        ? new CurrencyPricesResponse { CurrencyPrices = rows } : null)).CurrencyPrices;
                row = (written ?? []).FirstOrDefault(c => string.Equals(c.Currency, code, StringComparison.OrdinalIgnoreCase));
            }
            if (row?.Id is { } rowId && (written is null || row.Price != (double)price.Value))
            {
                var body = new UpdateCurrencyPricesRequest { CurrencyPrices = [new UpdateCurrencyPrice { Id = rowId, Price = (double)price.Value }] };
                written = (await Call<CurrencyPricesResponse, UpdateProductCurrencyPricesError>(
                    () => _client.ProductPricePoints.UpdateProductCurrencyPrices(new Req.ProductPricePoints.UpdateProductCurrencyPricesRequest { ProductPricePointId = pricePointId, Body = body }, cancellationToken: ct),
                    e => e.TryGetErrorArrayMapResponse1(out var m) ? MapDetail(m) : null,
                    async () => (await Existing()) is { } rows && rows.Any(c => string.Equals(c.Currency, code, StringComparison.OrdinalIgnoreCase) && c.Price == (double)price.Value)
                        ? new CurrencyPricesResponse { CurrencyPrices = rows } : null)).CurrencyPrices;
            }
            var saved = (written ?? []).FirstOrDefault(c => string.Equals(c.Currency, code, StringComparison.OrdinalIgnoreCase))
                ?? (await Call<IReadOnlyList<CurrencyPrice>, RawError>(Existing)).FirstOrDefault(c => string.Equals(c.Currency, code, StringComparison.OrdinalIgnoreCase))
                ?? throw new BillingException(502, "The billing system did not record the currency price.");
            return new CurrencyPriceDto(planId, code, (decimal)(saved.Price ?? 0), saved.FormattedPrice);
        }
        finally
        {
            await Release(key);
        }
    }

    public async Task<NextBillingDateDto> SetNextBillingDate(int id, string? date, CancellationToken ct)
    {
        using var cts = Budget(ct);
        ct = cts.Token;
        if (!DateOnly.TryParseExact(date, "yyyy-MM-dd", CultureInfo.InvariantCulture, DateTimeStyles.None, out var day))
            throw new BillingException(400, "date is required and must be formatted YYYY-MM-DD.");
        Subscription sub;
        try { sub = await ReadSub(id, ct); }
        catch (BillingException ex) when (ex.StatusCode == 404) { throw new BillingException(404, "Subscription not found.", ex); }

        if (!(Is(sub.State, SubscriptionState.Active) || Is(sub.State, SubscriptionState.Trialing) || Is(sub.State, SubscriptionState.PastDue)
              || Is(sub.State, SubscriptionState.SoftFailure) || Is(sub.State, SubscriptionState.Assessing)))
            throw new BillingException(409, $"The next billing date of a subscription in state '{sub.State?.Value}' cannot be set.");

        var anchor = sub.NextAssessmentAt ?? sub.CurrentPeriodEndsAt;
        var offset = anchor?.Offset ?? sub.CreatedAt?.Offset ?? TimeSpan.Zero;
        var time = anchor is { } a ? TimeOnly.FromTimeSpan(a.TimeOfDay) : new TimeOnly(12, 0);
        var target = new DateTimeOffset(day.ToDateTime(time), offset);
        if (target <= DateTimeOffset.UtcNow)
            throw new BillingException(422, "The next billing date must be in the future.");

        bool Matches(Subscription s) => s.NextAssessmentAt is { } n && DateOnly.FromDateTime(n.ToOffset(offset).DateTime) == day;

        var body = new UpdateSubscriptionRequest { Subscription = new UpdateSubscription { NextBillingAt = target } };
        await Call<SubscriptionResponse, UpdateSubscriptionError>(
            () => _client.Subscriptions.UpdateSubscription(new Req.Subscriptions.UpdateSubscriptionOperationRequest { SubscriptionId = id, Body = body }, cancellationToken: ct),
            e => e.TryGetErrorListResponse1(out var l) ? ListDetail(l) : null,
            async () => Matches(await ReadSub(id, ct)) ? new SubscriptionResponse() : null);

        var after = await ReadSub(id, ct);
        if (!Matches(after))
            throw new BillingException(502, "The billing system did not apply the requested next billing date.");
        return new NextBillingDateDto(id, day.ToString("yyyy-MM-dd", CultureInfo.InvariantCulture), after.NextAssessmentAt);
    }
}
