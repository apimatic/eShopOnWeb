using System;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;
using System.Net;
using System.Text;
using System.Threading;
using System.Threading.Tasks;
using MaxioAdvancedBilling.Core.ErrorResponse;
using MaxioAdvancedBilling.Core.Exceptions;
using MaxioAdvancedBilling.Models;
using MaxioAdvancedBilling.Models.AnyOf;
using MaxioAdvancedBilling.Models.Enums;
using Microsoft.Extensions.Logging;

namespace Microsoft.eShopWeb.PublicApi.Billing;

public partial class MaxioBillingService
{
    // ------------------------------------------------------------------ usage

    public async Task<UsageDto> UsageAsync(string caller, int id, string? date, CancellationToken ct)
    {
        if (!DateTime.TryParseExact(date, "yyyy-MM-dd", CultureInfo.InvariantCulture, DateTimeStyles.None, out var day))
            throw new BillingException(400, "date is required and must be a real calendar date formatted YYYY-MM-DD.");
        using var cts = Bounded(ct);
        var t = cts.Token;
        return await Guard(async () =>
        {
            await OwnedAsync(caller, id, t);
            var components = await _client.SubscriptionComponents.ListSubscriptionComponents(
                new MaxioAdvancedBilling.Requests.SubscriptionComponents.ListSubscriptionComponentsRequest { SubscriptionId = id },
                cancellationToken: t);

            var dtos = new List<UsageComponentDto>();
            var anyTruncated = false;
            foreach (var c in components.Select(x => x.Component).Where(x => x?.ComponentId != null && x.Kind == ComponentKind.MeteredComponent))
            {
                decimal sum = 0;
                var truncated = true;
                for (var page = 1; page <= MaxUsagePages; page++)
                {
                    var batch = await _client.SubscriptionComponents.ListUsages(
                        new MaxioAdvancedBilling.Requests.SubscriptionComponents.ListUsagesRequest
                        {
                            SubscriptionIdOrReference = SubscriptionIdOrReference.Int(id),
                            ComponentId = ComponentIdModel.Int(c!.ComponentId!.Value),
                            // widened by a day each side; the exact day is picked from each record's own offset below
                            SinceDate = new DateTimeOffset(day.AddDays(-1), TimeSpan.Zero),
                            UntilDate = new DateTimeOffset(day.AddDays(2), TimeSpan.Zero),
                            Page = page,
                            PerPage = PageSize
                        }, cancellationToken: t);
                    foreach (var u in batch.Select(x => x.Usage))
                    {
                        if (u?.CreatedAt == null || u.CreatedAt.Value.Date != day.Date) continue;
                        sum += QuantityOf(u.Quantity);
                    }
                    if (batch.Count < PageSize) { truncated = false; break; }
                }
                anyTruncated |= truncated;
                dtos.Add(new UsageComponentDto(c!.ComponentId, c.ComponentHandle, c.Name, c.UnitName, sum, truncated));
            }
            return new UsageDto(id, day.ToString("yyyy-MM-dd", CultureInfo.InvariantCulture), dtos.Sum(d => d.Quantity), dtos, anyTruncated);
        }, ct);
    }

    private static decimal QuantityOf(Quantity1? q)
    {
        if (q == null) return 0;
        if (q.TryGetInt(out var i)) return i;
        if (q.TryGetString(out var s) && decimal.TryParse(s, NumberStyles.Float, CultureInfo.InvariantCulture, out var d)) return d;
        return 0;
    }

    // ------------------------------------------------------------------ admin: plans

    public async Task<PlanDto> CreatePlanAsync(CreatePlanRequest request, CancellationToken ct)
    {
        var name = request.Name?.Trim();
        if (string.IsNullOrEmpty(name)) throw new BillingException(400, "name is required.");
        if (request.MonthlyPrice == null) throw new BillingException(400, "monthlyPrice is required.");
        var price = request.MonthlyPrice.Value;
        if (price < 0 || decimal.Round(price, 2) != price)
            throw new BillingException(422, "monthlyPrice must be non-negative with at most two decimals.");
        if (string.IsNullOrWhiteSpace(request.Brand)) throw new BillingException(400, "brand is required.");

        using var cts = Bounded(ct);
        var t = cts.Token;
        return await Guard(async () =>
        {
            var brands = await _brands.ListAsync(t);
            var brand = brands.FirstOrDefault(b => string.Equals(b.Brand?.Trim(), request.Brand.Trim(), StringComparison.OrdinalIgnoreCase))
                        ?? throw new BillingException(422, $"Brand '{request.Brand}' is not one of the brands in the catalog.");

            var familyHandle = $"brand-{Slug(brand.Brand, "brand")}";
            var productHandle = $"{Slug(brand.Brand, "brand")}-{Slug(name, "plan")}";

            await using var claim = await _claims.AcquireAsync($"plan-create:{brand.Id}:{productHandle}",
                "This plan is already being created.", t);

            if (await ReadProductByHandleAsync(productHandle, t) != null)
                throw new BillingException(409, $"A plan '{productHandle}' already exists.");

            var family = await FindOrCreateFamilyAsync(familyHandle, brand.Brand!, t);

            var product = await Write(
                async () =>
                {
                    var body = new CreateOrUpdateProductRequest
                    {
                        Product = new CreateOrUpdateProduct
                        {
                            Name = name,
                            Description = name,
                            PriceInCents = (long)(price * 100m),
                            Interval = 1,
                            IntervalUnit = IntervalUnit.Month,
                            Handle = productHandle,
                            RequireCreditCard = false
                        }
                    };
                    return (await _client.Products.CreateProduct(
                        new MaxioAdvancedBilling.Requests.Products.CreateProductRequest
                        {
                            ProductFamilyId = family.Id!.Value.ToString(CultureInfo.InvariantCulture),
                            Body = body
                        }, cancellationToken: t)).Product;
                },
                async () => await ReadProductByHandleAsync(productHandle, t));
            if (product?.Id == null) throw new BillingException(502, "Maxio returned no product.");
            return new PlanDto(product.Id.Value, product.Handle ?? productHandle, product.Name ?? name, price, 1, "month", brand.Brand);
        }, ct);
    }

    private async Task<Product?> ReadProductByHandleAsync(string handle, CancellationToken ct)
    {
        try
        {
            return (await _client.Products.ReadProductByHandle(
                new MaxioAdvancedBilling.Requests.Products.ReadProductByHandleRequest { ApiHandle = handle },
                cancellationToken: ct)).Product;
        }
        catch (ApiException<RawError> ex) when (ex.StatusCode == HttpStatusCode.NotFound) { return null; }
    }

    private async Task<ProductFamily?> FindFamilyAsync(string handle, CancellationToken ct)
    {
        var all = await _client.ProductFamilies.ListProductFamilies(
            new MaxioAdvancedBilling.Requests.ProductFamilies.ListProductFamiliesRequest(), cancellationToken: ct);
        return all.Select(f => f.ProductFamily)
            .FirstOrDefault(f => f != null && f.ArchivedAt == null && string.Equals(f.Handle, handle, StringComparison.OrdinalIgnoreCase));
    }

    private async Task<ProductFamily> FindOrCreateFamilyAsync(string handle, string brandName, CancellationToken ct)
    {
        var existing = await FindFamilyAsync(handle, ct);
        if (existing?.Id != null) return existing;
        var created = await Write(
            async () => (await _client.ProductFamilies.CreateProductFamily(
                new MaxioAdvancedBilling.Requests.ProductFamilies.CreateProductFamilyOperationRequest
                {
                    Body = new CreateProductFamilyRequest
                    {
                        ProductFamily = new CreateProductFamily { Name = brandName, Handle = handle, Description = $"Plans of the {brandName} brand" }
                    }
                }, cancellationToken: ct)).ProductFamily,
            async () => await FindFamilyAsync(handle, ct));
        if (created?.Id == null) throw new BillingException(502, "Maxio returned no product family.");
        return created;
    }

    // ------------------------------------------------------------------ admin: currency price

    public async Task<CurrencyPriceDto> SetCurrencyPriceAsync(int planId, CurrencyPriceRequest request, CancellationToken ct)
    {
        var currency = request.Currency?.Trim().ToUpperInvariant();
        if (string.IsNullOrEmpty(currency) || currency.Length != 3 || !currency.All(char.IsLetter))
            throw new BillingException(400, "currency must be a three-letter currency code.");
        if (request.Price == null || request.Price < 0) throw new BillingException(400, "price is required and must not be negative.");
        var price = request.Price.Value;
        if (decimal.Round(price, 2) != price) throw new BillingException(422, "price must have at most two decimals.");

        using var cts = Bounded(ct);
        var t = cts.Token;
        return await Guard(async () =>
        {
            var (plans, truncated) = await OfferedAsync(t);
            var plan = plans.FirstOrDefault(p => p.Id == planId);
            if (plan == null)
            {
                if (truncated) throw new BillingException(503, "The plan catalog is too large to verify the requested plan.");
                throw new BillingException(404, $"Plan {planId} was not found among the offered plans.");
            }

            var site = (await _client.Sites.ReadSite(cancellationToken: t)).Site;
            if (string.Equals(site.Currency, currency, StringComparison.OrdinalIgnoreCase))
                throw new BillingException(422, $"{currency} is the site's primary currency; the plan's own price is already in it.");
            var others = site.NonPrimaryCurrencies ?? new List<string>();
            if (others.Count == 0)
                throw new BillingException(422, "Multi-currency pricing is not enabled on the billing site.");
            if (!others.Contains(currency, StringComparer.OrdinalIgnoreCase))
                throw new BillingException(422, $"{currency} is not a currency defined on the billing site (defined: {string.Join(", ", others)}).");

            var pricePointId = plan.DefaultProductPricePointId
                               ?? throw new BillingException(409, "The plan has no default price point.");

            await using var claim = await _claims.AcquireAsync($"currency:{planId}:{currency}",
                "A price for this plan and currency is already being set.", t);

            var existing = (await ReadPricePointAsync(planId, pricePointId, t)).CurrencyPrices?
                .FirstOrDefault(c => string.Equals(c.Currency, currency, StringComparison.OrdinalIgnoreCase));

            CurrencyPrice? result;
            if (existing?.Id != null)
            {
                result = await UpdatePriceAsync(planId, pricePointId, existing.Id.Value, price, t);
            }
            else
            {
                // the create operation takes whole units
                result = await Write(
                    async () => (await _client.ProductPricePoints.CreateProductCurrencyPrices(
                        new MaxioAdvancedBilling.Requests.ProductPricePoints.CreateProductCurrencyPricesOperationRequest
                        {
                            ProductPricePointId = pricePointId,
                            Body = new CreateProductCurrencyPricesRequest
                            {
                                CurrencyPrices = new[]
                                {
                                    new CreateProductCurrencyPrice
                                    {
                                        Currency = currency, Price = (int)Math.Truncate(price), Role = CurrencyPriceRole.Baseline
                                    }
                                }
                            }
                        }, cancellationToken: t)).CurrencyPrices.FirstOrDefault(c => string.Equals(c.Currency, currency, StringComparison.OrdinalIgnoreCase)),
                    async () => (await ReadPricePointAsync(planId, pricePointId, t)).CurrencyPrices?
                        .FirstOrDefault(c => string.Equals(c.Currency, currency, StringComparison.OrdinalIgnoreCase)));

                // fractional part: set by an update of the row that was just created
                if (price != Math.Truncate(price) && result?.Id != null)
                    result = await UpdatePriceAsync(planId, pricePointId, result.Id.Value, price, t);
            }
            if (result == null) throw new BillingException(502, "Maxio returned no currency price.");
            return new CurrencyPriceDto(planId, currency, (decimal)(result.Price ?? (double)price), result.FormattedPrice);
        }, ct);
    }

    private Task<CurrencyPrice?> UpdatePriceAsync(int planId, int pricePointId, int currencyPriceId, decimal price, CancellationToken t) =>
        Write(
            async () => (await _client.ProductPricePoints.UpdateProductCurrencyPrices(
                new MaxioAdvancedBilling.Requests.ProductPricePoints.UpdateProductCurrencyPricesRequest
                {
                    ProductPricePointId = pricePointId,
                    Body = new UpdateCurrencyPricesRequest
                    {
                        CurrencyPrices = new[] { new UpdateCurrencyPrice { Id = currencyPriceId, Price = (double)price } }
                    }
                }, cancellationToken: t)).CurrencyPrices.FirstOrDefault(c => c.Id == currencyPriceId),
            async () => (await ReadPricePointAsync(planId, pricePointId, t)).CurrencyPrices?
                .FirstOrDefault(c => c.Id == currencyPriceId && (decimal?)c.Price == price));

    private async Task<ProductPricePoint> ReadPricePointAsync(int planId, int pricePointId, CancellationToken ct) =>
        (await _client.ProductPricePoints.ReadProductPricePoint(
            new MaxioAdvancedBilling.Requests.ProductPricePoints.ReadProductPricePointRequest
            {
                ProductId = ProductIdModel.Int(planId),
                PricePointId = PricePointIdModel.Int(pricePointId),
                CurrencyPrices = true
            }, cancellationToken: ct)).PricePoint;

    // ------------------------------------------------------------------ admin: next billing date

    public async Task<SubscriptionDto> SetNextBillingDateAsync(int id, string? date, CancellationToken ct)
    {
        if (!DateTime.TryParseExact(date, "yyyy-MM-dd", CultureInfo.InvariantCulture, DateTimeStyles.None, out var day))
            throw new BillingException(400, "nextBillingDate is required and must be a real calendar date formatted YYYY-MM-DD.");
        if (day.Date <= DateTime.UtcNow.Date)
            throw new BillingException(422, "nextBillingDate must be in the future.");

        using var cts = Bounded(ct);
        var t = cts.Token;
        return await Guard(async () =>
        {
            var current = await ReadSubscriptionAsync(id, t) ?? throw new BillingException(404, "Subscription not found.");
            if (current.State != SubscriptionState.Active && current.State != SubscriptionState.Trialing)
                throw new BillingException(409, $"A subscription in state '{current.State?.Value}' is not billed, so its next billing date cannot be set.");
            if (!string.IsNullOrEmpty(current.SnapDay))
                throw new BillingException(409, "The subscription uses calendar billing (snap day); its billing date follows the snap day.");

            var target = new DateTimeOffset(day.Year, day.Month, day.Day, 12, 0, 0, TimeSpan.Zero);
            await using var claim = await _claims.AcquireAsync($"sub:{id}", "Another change to this subscription is in progress.", t);

            bool Matches(Subscription s) => s.CurrentPeriodEndsAt != null && s.CurrentPeriodEndsAt.Value.Date == day.Date;

            var updated = await Write(
                async () => (await _client.Subscriptions.UpdateSubscription(
                    new MaxioAdvancedBilling.Requests.Subscriptions.UpdateSubscriptionOperationRequest
                    {
                        SubscriptionId = id,
                        Body = new UpdateSubscriptionRequest { Subscription = new UpdateSubscription { NextBillingAt = target } }
                    }, cancellationToken: t)).Subscription,
                async () =>
                {
                    var s = await ReadSubscriptionAsync(id, t);
                    return s != null && Matches(s) ? s : null;
                });
            // the update response omits the date: read it back and verify
            var after = await ReadSubscriptionAsync(id, t) ?? updated;
            if (after == null || !Matches(after))
                throw new BillingException(502, "Maxio did not apply the requested next billing date.");
            return await ToDtoAsync(after, t);
        }, ct);
    }

    // ------------------------------------------------------------------ plumbing

    private static CancellationTokenSource Bounded(CancellationToken ct)
    {
        var cts = CancellationTokenSource.CreateLinkedTokenSource(ct);
        cts.CancelAfter(Budget);
        return cts;
    }

    private static string Slug(string? s, string fallback)
    {
        var sb = new StringBuilder();
        foreach (var ch in (s ?? string.Empty).ToLowerInvariant())
        {
            if (ch is >= 'a' and <= 'z' or >= '0' and <= '9') sb.Append(ch);
            else if (sb.Length > 0 && sb[^1] != '-') sb.Append('-');
        }
        var r = sb.ToString().Trim('-');
        return r.Length == 0 ? fallback : r;
    }

    /// <summary>
    /// A write: when the connection fails (or a 2xx body cannot be read) the write may still have landed,
    /// so the outcome is settled by re-reading Maxio instead of being reported as a failure.
    /// </summary>
    private async Task<T?> Write<T>(Func<Task<T?>> send, Func<Task<T?>> settle) where T : class
    {
        try
        {
            return await send();
        }
        catch (Exception ex) when (ex is SdkConnectionException ||
                                   (ex is ResponseDeserializationException rde && (int)rde.StatusCode is >= 200 and < 300))
        {
            _logger.LogWarning(ex, "Maxio write outcome unknown; re-reading to settle it");
            T? found;
            try { found = await settle(); }
            catch (Exception) { throw new BillingException(503, "The outcome of the billing change is unknown; check the subscription before retrying.", ex); }
            if (found != null) return found;
            throw new BillingException(ex is SdkTimeoutException ? 504 : 503,
                "The billing system did not confirm the change; it was not applied. Please try again.", ex);
        }
    }

    private async Task<T> Guard<T>(Func<Task<T>> work, CancellationToken callerToken)
    {
        try
        {
            return await work();
        }
        catch (BillingException) { throw; }
        catch (OperationCanceledException) when (!callerToken.IsCancellationRequested)
        {
            throw new BillingException(504, "The billing system took too long to answer.");
        }
        catch (ApiException ex)
        {
            throw Translate(ex);
        }
        catch (SdkTimeoutException ex)
        {
            _logger.LogError(ex, "Maxio timed out");
            throw new BillingException(504, "The billing system did not answer in time.", ex);
        }
        catch (SdkConnectionException ex)
        {
            _logger.LogError(ex, "Maxio unreachable");
            throw new BillingException(503, "The billing system is unreachable.", ex);
        }
        catch (AuthSchemeException ex)
        {
            _logger.LogError(ex, "Maxio credentials missing or rejected");
            throw new BillingException(502, "The billing system is misconfigured.", ex);
        }
    }

    private BillingException Translate(ApiException ex)
    {
        var reason = ReasonOf(ex);
        var status = (int)ex.StatusCode;
        _logger.LogWarning("Maxio answered {Status} for {Method} {Uri}: {Reason}", status, ex.Method, ex.RequestUri, reason);
        return status switch
        {
            401 or 403 => new BillingException(502, "The billing system rejected our credentials.", ex),
            429 => new BillingException(503, "The billing system is busy; try again shortly.", ex),
            404 => new BillingException(404, reason ?? "Not found in the billing system.", ex),
            422 => new BillingException(422, reason ?? "The billing system rejected the request.", ex),
            >= 400 and < 500 => new BillingException(status == 400 ? 422 : status, reason ?? "The billing system rejected the request.", ex),
            _ => new BillingException(502, "The billing system failed to process the request.", ex)
        };
    }

    private static string? ReasonOf(ApiException ex)
    {
        static string? FromList(ErrorListResponse1? l) => l == null ? null : string.Join("; ", l.Errors);
        switch (ex)
        {
            case ApiException<RawError> r: return Trim(r.Error.ReadAsString());
            case ApiException<MaxioAdvancedBilling.Errors.CreateSubscriptionError> e:
                return e.Error.TryGetErrorListResponse1(out var a) ? FromList(a) : null;
            case ApiException<MaxioAdvancedBilling.Errors.UpdateSubscriptionError> e:
                return e.Error.TryGetErrorListResponse1(out var b) ? FromList(b) : null;
            case ApiException<MaxioAdvancedBilling.Errors.PauseSubscriptionError> e:
                return e.Error.TryGetErrorListResponse1(out var c) ? FromList(c) : null;
            case ApiException<MaxioAdvancedBilling.Errors.ResumeSubscriptionError> e:
                return e.Error.TryGetErrorListResponse1(out var d) ? FromList(d) : null;
            case ApiException<MaxioAdvancedBilling.Errors.ReactivateSubscriptionError> e:
                return e.Error.TryGetErrorListResponse1(out var f) ? FromList(f) : null;
            case ApiException<MaxioAdvancedBilling.Errors.CreateProductError> e:
                return e.Error.TryGetErrorListResponse1(out var g) ? FromList(g) : null;
            case ApiException<MaxioAdvancedBilling.Errors.CreateProductFamilyError> e:
                return e.Error.TryGetErrorListResponse1(out var h) ? FromList(h) : null;
            default:
                return null;
        }
    }

    private static string? Trim(string? s) => string.IsNullOrWhiteSpace(s) ? null : (s.Length > 500 ? s[..500] : s);
}
