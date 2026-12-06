using System;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;
using System.Net;
using System.Text;
using System.Text.RegularExpressions;
using System.Threading;
using System.Threading.Tasks;
using MaxioAdvancedBilling.Core.ErrorResponse;
using MaxioAdvancedBilling.Core.Exceptions;
using MaxioAdvancedBilling.Errors;
using MaxioAdvancedBilling.Models;
using MaxioAdvancedBilling.Models.Enums;
using MaxioAdvancedBilling.Requests.ProductFamilies;
using MaxioAdvancedBilling.Requests.ProductPricePoints;
using MaxioAdvancedBilling.Requests.Products;
using MaxioAdvancedBilling.Requests.Subscriptions;
using Microsoft.Extensions.Logging;

namespace Microsoft.eShopWeb.PublicApi.Billing;

public partial class BillingService
{
    // ───────────────────────── Staff: plans ─────────────────────────

    public async Task<PlanDto> CreatePlanAsync(string? name, decimal monthlyPrice, string? brand, CancellationToken requestAborted)
    {
        if (string.IsNullOrWhiteSpace(name))
        {
            throw new BillingException(400, "A plan name is required.");
        }
        if (string.IsNullOrWhiteSpace(brand))
        {
            throw new BillingException(400, "A brand is required.");
        }
        if (monthlyPrice <= 0 || decimal.Round(monthlyPrice, 2) != monthlyPrice)
        {
            throw new BillingException(400, "The monthly price must be greater than zero, with at most two decimals.");
        }
        var cents = decimal.ToInt64(monthlyPrice * 100m);

        using var cts = Bounded(requestAborted);
        var ct = cts.Token;

        // The brand must be one in the shop's catalog.
        var catalogBrand = (await _brands.ListAsync(ct))
            .FirstOrDefault(b => string.Equals(b.Brand, brand.Trim(), StringComparison.OrdinalIgnoreCase));
        if (catalogBrand is null)
        {
            throw new BillingException(400, $"'{brand}' is not a brand in the catalog.");
        }

        var handle = Slug($"{catalogBrand.Brand}-{name}");
        await using var claim = await _claims.ClaimAsync("plan", $"{catalogBrand.Brand.ToLowerInvariant()}|{name.Trim().ToLowerInvariant()}", ct);

        var familyId = await EnsureFamilyAsync(catalogBrand.Brand, ct);

        var (plans, _) = await LoadPlansAsync(ct);
        if (plans.Any(p => p.ProductFamily?.Id == familyId && string.Equals(p.Name, name.Trim(), StringComparison.OrdinalIgnoreCase)))
        {
            throw new BillingException(409, $"A plan named '{name.Trim()}' already exists for brand '{catalogBrand.Brand}'.");
        }

        var created = await Call(() => _maxio.Products.CreateProduct(new CreateProductRequest
            {
                ProductFamilyId = familyId.ToString(CultureInfo.InvariantCulture),
                Body = new CreateOrUpdateProductRequest
                {
                    Product = new CreateOrUpdateProduct
                    {
                        Name = name.Trim(),
                        Description = name.Trim(),
                        PriceInCents = cents,
                        Interval = 1,
                        IntervalUnit = IntervalUnit.Month,
                        Handle = handle,
                        RequireCreditCard = false
                    }
                }
            }, cancellationToken: ct),
            (CreateProductError e) => ListReason(e.TryGetErrorListResponse1(out var l) ? l : null),
            async () => await _maxio.Products.ReadProductByHandle(new ReadProductByHandleRequest { ApiHandle = handle }, cancellationToken: ct));
        return ToPlanDto(created.Product);
    }

    private async Task<int> EnsureFamilyAsync(string brand, CancellationToken ct)
    {
        async Task<int?> Find()
        {
            var families = await Call(() => _maxio.ProductFamilies.ListProductFamilies(new ListProductFamiliesRequest(), cancellationToken: ct));
            return families.Select(f => f.ProductFamily)
                .FirstOrDefault(f => f != null && f.ArchivedAt == null && string.Equals(f.Name, brand, StringComparison.OrdinalIgnoreCase))?.Id;
        }

        var existing = await Find();
        if (existing.HasValue)
        {
            return existing.Value;
        }

        await using var claim = await _claims.ClaimAsync("family", brand.ToLowerInvariant(), ct);
        existing = await Find();
        if (existing.HasValue)
        {
            return existing.Value;
        }
        var created = await Call(() => _maxio.ProductFamilies.CreateProductFamily(new CreateProductFamilyOperationRequest
            {
                Body = new CreateProductFamilyRequest { ProductFamily = new CreateProductFamily { Name = brand } }
            }, cancellationToken: ct),
            (CreateProductFamilyError e) => ListReason(e.TryGetErrorListResponse1(out var l) ? l : null),
            async () =>
            {
                var id = await Find();
                return id.HasValue ? new ProductFamilyResponse { ProductFamily = new ProductFamily { Id = id, Name = brand } } : null;
            });
        return created.ProductFamily?.Id ?? throw new BillingException(502, "The billing provider returned no product family.");
    }

    private static string Slug(string value)
    {
        var sb = new StringBuilder();
        foreach (var ch in value.Trim().ToLowerInvariant())
        {
            sb.Append(char.IsAsciiLetterOrDigit(ch) ? ch : '-');
        }
        return Regex.Replace(sb.ToString(), "-+", "-").Trim('-');
    }

    public async Task<CurrencyPriceDto> AddCurrencyPriceAsync(int planId, string? currency, decimal price, CancellationToken requestAborted)
    {
        if (string.IsNullOrWhiteSpace(currency) || currency.Trim().Length != 3 || !currency.Trim().All(char.IsAsciiLetter))
        {
            throw new BillingException(400, "The currency must be a three-letter ISO code, e.g. EUR.");
        }
        var code = currency.Trim().ToUpperInvariant();
        if (price <= 0 || price != decimal.Truncate(price) || price > int.MaxValue)
        {
            throw new BillingException(400, "The price must be a positive whole number of currency units.");
        }

        using var cts = Bounded(requestAborted);
        var ct = cts.Token;

        var (plans, _) = await LoadPlansAsync(ct);
        var plan = plans.FirstOrDefault(p => p.Id == planId) ?? throw new BillingException(404, "Plan not found.");
        var pricePointId = plan.DefaultProductPricePointId ?? throw new BillingException(422, "The plan has no default price point to price.");

        var site = (await Call(() => _maxio.Sites.ReadSite(cancellationToken: ct))).Site;
        var allowed = site.NonPrimaryCurrencies ?? new List<string>();
        if (!allowed.Contains(code, StringComparer.OrdinalIgnoreCase))
        {
            throw new BillingException(422, $"Currency '{code}' is not enabled for this billing site. Enabled: {(allowed.Count == 0 ? "none" : string.Join(", ", allowed))}.");
        }

        var point = (await Call(() => _maxio.ProductPricePoints.ReadProductPricePoint(new ReadProductPricePointRequest
            {
                ProductId = planId,
                PricePointId = pricePointId,
                CurrencyPrices = true
            }, cancellationToken: ct))).PricePoint;
        if (point.Type == PricePointType.Custom)
        {
            throw new BillingException(422, "Custom price points cannot be given currency prices.");
        }
        if ((point.TrialPriceInCents ?? 0) > 0 || (point.InitialChargeInCents ?? 0) > 0)
        {
            throw new BillingException(422, "The plan has trial or initial-charge amounts, which would need their own currency prices.");
        }
        if (point.CurrencyPrices?.Any(c => string.Equals(c.Currency, code, StringComparison.OrdinalIgnoreCase)) == true)
        {
            throw new BillingException(409, $"The plan already has a price in {code}.");
        }

        await using var claim = await _claims.ClaimAsync("currency", $"{planId}|{code}", ct);
        await Call(() => _maxio.ProductPricePoints.CreateProductCurrencyPrices(new CreateProductCurrencyPricesOperationRequest
            {
                ProductPricePointId = pricePointId,
                Body = new CreateProductCurrencyPricesRequest
                {
                    CurrencyPrices = [new CreateProductCurrencyPrice { Currency = code, Price = (int)price, Role = CurrencyPriceRole.Baseline }]
                }
            }, cancellationToken: ct),
            (CreateProductCurrencyPricesError e) => e.TryGetErrorArrayMapResponse1(out _) ? "Maxio rejected the currency price." : null,
            async () =>
            {
                var r = await _maxio.ProductPricePoints.ReadProductPricePoint(new ReadProductPricePointRequest
                    { ProductId = planId, PricePointId = pricePointId, CurrencyPrices = true }, cancellationToken: ct);
                var found = r.PricePoint.CurrencyPrices?.Where(c => string.Equals(c.Currency, code, StringComparison.OrdinalIgnoreCase)).ToList();
                return found is { Count: > 0 } ? new CurrencyPricesResponse { CurrencyPrices = found } : null;
            });

        // Read back: the stored price must be what staff asked for.
        var after = (await Call(() => _maxio.ProductPricePoints.ReadProductPricePoint(new ReadProductPricePointRequest
            {
                ProductId = planId,
                PricePointId = pricePointId,
                CurrencyPrices = true
            }, cancellationToken: ct))).PricePoint;
        var stored = after.CurrencyPrices?.FirstOrDefault(c => string.Equals(c.Currency, code, StringComparison.OrdinalIgnoreCase));
        if (stored?.Price is null || (decimal)stored.Price.Value != price)
        {
            _logger.LogWarning("Currency price for plan {Plan} {Currency} stored as {Stored}, requested {Requested}", planId, code, stored?.Price, price);
            throw new BillingException(502, $"The price was stored differently than requested ({stored?.FormattedPrice ?? "not found"}).");
        }
        return new CurrencyPriceDto { PlanId = planId, Currency = code, Price = (decimal)stored.Price.Value };
    }

    // ───────────────────────── Staff: next billing date ─────────────────────────

    public async Task<SubscriptionDto> SetNextBillingDateAsync(int id, string? date, CancellationToken requestAborted)
    {
        if (!DateTime.TryParseExact(date, "yyyy-MM-dd", CultureInfo.InvariantCulture, DateTimeStyles.None, out var day))
        {
            throw new BillingException(400, "The date is required, as YYYY-MM-DD.");
        }
        var target = new DateTimeOffset(day.Year, day.Month, day.Day, 12, 0, 0, TimeSpan.Zero);
        if (target <= DateTimeOffset.UtcNow)
        {
            throw new BillingException(400, "The next billing date must be in the future.");
        }

        using var cts = Bounded(requestAborted);
        var ct = cts.Token;

        var current = await ReadAsync(id, ct);
        if (current.State != SubscriptionState.Active && current.State != SubscriptionState.Trialing)
        {
            throw new BillingException(409, "Only an active or trialing subscription is billed again, so only those can be given a next billing date.");
        }
        if (!string.IsNullOrWhiteSpace(current.SnapDay))
        {
            throw new BillingException(409, "This subscription uses calendar billing; its billing day cannot be set this way.");
        }

        await using var claim = await _claims.ClaimAsync("subop", id.ToString(CultureInfo.InvariantCulture), ct);
        await Call(() => _maxio.Subscriptions.UpdateSubscription(new UpdateSubscriptionOperationRequest
            {
                SubscriptionId = id,
                Body = new UpdateSubscriptionRequest { Subscription = new UpdateSubscription { NextBillingAt = target } }
            }, cancellationToken: ct),
            (UpdateSubscriptionError e) => ListReason(e.TryGetErrorListResponse1(out var l) ? l : null),
            async () =>
            {
                var r = await _maxio.Subscriptions.ReadSubscription(new ReadSubscriptionRequest { SubscriptionId = id }, cancellationToken: ct);
                return BillsOn(r.Subscription, day) ? r : null;
            });

        var after = await ReadAsync(id, ct);
        if (!BillsOn(after, day))
        {
            throw new BillingException(502, "The billing provider did not apply the requested billing date.");
        }
        return await ToDtoAsync(after, includePaid: false, ct);
    }

    private static bool BillsOn(Subscription? s, DateTime day) =>
        s?.CurrentPeriodEndsAt is { } at && at.Date == day.Date;

    // ───────────────────────── Failure translation ─────────────────────────

    private static CancellationTokenSource Bounded(CancellationToken requestAborted)
    {
        var cts = CancellationTokenSource.CreateLinkedTokenSource(requestAborted);
        cts.CancelAfter(Budget);
        return cts;
    }

    private Task<T> Call<T>(Func<Task<T>> send) where T : class =>
        Call<T, RawError>(send, _ => null, null);

    /// <summary>
    /// Runs one Maxio call and turns every failure into a <see cref="BillingException"/>. When the connection fails
    /// after a write may have landed, <paramref name="settle"/> re-reads Maxio and returns the result if the write took effect.
    /// </summary>
    private async Task<T> Call<T, TErr>(Func<Task<T>> send, Func<TErr, string?> reason, Func<Task<T?>>? settle = null) where T : class
    {
        try
        {
            return await send();
        }
        catch (ApiException<TErr> ex)
        {
            throw FromStatus(ex, ex.StatusCode, reason(ex.Error));
        }
        catch (ResponseDeserializationException ex)
        {
            _logger.LogError(ex, "Maxio returned an unreadable body ({Status})", (int)ex.StatusCode);
            throw FromStatus(ex, ex.StatusCode, null, unreadable: true);
        }
        catch (ApiException ex)
        {
            // An error body of a shape this operation did not declare.
            throw FromStatus(ex, ex.StatusCode, null);
        }
        catch (SdkConnectionException ex)
        {
            if (settle != null)
            {
                try
                {
                    var settled = await settle();
                    if (settled != null)
                    {
                        return settled;
                    }
                }
                catch (Exception inner) when (inner is SdkException)
                {
                    _logger.LogError(inner, "Could not settle an unknown Maxio outcome");
                }
                _logger.LogError(ex, "Maxio connection failed; the outcome of the write is unknown");
                throw new BillingException(502, "The billing provider did not confirm the change. Check the subscription before trying again.", ex);
            }
            _logger.LogError(ex, "Maxio connection failed");
            throw new BillingException(ex is SdkTimeoutException ? 504 : 502, "The billing provider is not reachable right now.", ex);
        }
        catch (AuthSchemeException ex)
        {
            _logger.LogError(ex, "Maxio credentials are not usable");
            throw new BillingException(500, "Billing is not configured correctly.", ex);
        }
    }

    private BillingException FromStatus(Exception ex, HttpStatusCode status, string? reason, bool unreadable = false)
    {
        var code = (int)status;
        if (unreadable && code is >= 200 and < 300)
        {
            return new BillingException(502, "The billing provider returned a response that could not be processed.", ex);
        }
        switch (code)
        {
            case 404:
                return new BillingException(404, reason ?? "Not found.", ex);
            case 401:
            case 403:
                _logger.LogError(ex, "Maxio rejected our credentials ({Status})", code);
                return new BillingException(502, "The billing provider is unavailable.", ex);
            case 429:
                return new BillingException(503, "The billing provider is busy. Try again shortly.", ex);
            case 422:
                return new BillingException(422, reason ?? "The billing provider refused the request.", ex);
            case 400:
            case 409:
                return new BillingException(code, reason ?? "The billing provider refused the request.", ex);
            default:
                _logger.LogError(ex, "Maxio answered {Status}", code);
                return new BillingException(502, "The billing provider could not complete the request.", ex);
        }
    }
}
