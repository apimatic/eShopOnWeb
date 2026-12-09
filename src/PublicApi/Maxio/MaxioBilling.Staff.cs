using System;
using System.Globalization;
using System.Linq;
using System.Net;
using System.Text.Json;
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
using Microsoft.eShopWeb.ApplicationCore.Entities;
using Microsoft.Extensions.Logging;
using MaxioProduct = MaxioAdvancedBilling.Models.Product;
using MaxioSubscription = MaxioAdvancedBilling.Models.Subscription;

namespace Microsoft.eShopWeb.PublicApi.Maxio;

public sealed partial class MaxioBilling
{
    private static readonly JsonSerializerOptions Json = new(JsonSerializerDefaults.Web);

    // ----------------------------------------------------------------- staff

    public Task<PlanDto> CreatePlanAsync(string? name, decimal? price, int? brandId, CancellationToken ct) => RunAsync(async t =>
    {
        if (string.IsNullOrWhiteSpace(name)) throw new MaxioProblem(400, "A plan name is required.");
        if (price is null || price < 0 || decimal.Round(price.Value, 2) != price.Value)
            throw new MaxioProblem(400, "The monthly price must be zero or more, with at most two decimals.");
        if (brandId is null) throw new MaxioProblem(400, "A brand is required.");
        var brand = (await _brands.ListAsync(t)).FirstOrDefault(b => b.Id == brandId.Value);
        if (brand is null) throw new MaxioProblem(422, $"Brand {brandId} is not a brand in the catalog.");
        var handle = Slug(name);
        if (handle.Length == 0) throw new MaxioProblem(400, "The plan name must contain letters or digits.");
        var cents = (long)decimal.Round(price.Value * 100m);
        var tag = BrandTag + brand.Id.ToString(CultureInfo.InvariantCulture);

        var families = await _client.ProductFamilies.ListProductFamilies(new ListProductFamiliesRequest(), cancellationToken: t);
        var familyId = families.Select(f => f.ProductFamily).Where(f => f is { Id: not null, ArchivedAt: null })
            .Select(f => f!.Id!.Value).DefaultIfEmpty(0).Min();
        if (familyId == 0) throw new MaxioProblem(409, "The billing site has no product family to add the plan to.");

        var fingerprint = $"{brand.Id}|{cents}|{name.Trim()}";
        var productId = await ClaimedAsync($"plan:{handle}", fingerprint, t,
            create: async (_, t2) =>
            {
                var r = await _client.Products.CreateProduct(new CreateProductRequest
                {
                    ProductFamilyId = familyId.ToString(CultureInfo.InvariantCulture),
                    Body = new CreateOrUpdateProductRequest
                    {
                        Product = new CreateOrUpdateProduct
                        {
                            Name = name.Trim(),
                            Description = name.Trim(),
                            Handle = handle,
                            AccountingCode = tag,
                            PriceInCents = cents,
                            Interval = 1,
                            IntervalUnit = IntervalUnit.Month,
                        }
                    }
                }, cancellationToken: t2);
                return r.Product.Id ?? throw new MaxioProblem(502, "The billing system did not return the plan.");
            },
            reconcile: async (_, t2) => (await ReadProductByHandleOrNullAsync(handle, t2))?.Id,
            recoverRefusal: async (_, t2) =>
            {
                var existing = await ReadProductByHandleOrNullAsync(handle, t2);
                if (existing is null) return null;
                if (existing.AccountingCode == tag && existing.PriceInCents == cents) return existing.Id;
                throw new MaxioProblem(409, $"A plan named '{name.Trim()}' already exists with a different price or brand.");
            });
        var product = (await _client.Products.ReadProduct(new ReadProductRequest { ProductId = productId }, cancellationToken: t)).Product;
        return ToPlan(product, brand.Id, brand.Brand);
    }, ct);

    private async Task<MaxioProduct?> ReadProductByHandleOrNullAsync(string handle, CancellationToken ct)
    {
        try
        {
            return (await _client.Products.ReadProductByHandle(new ReadProductByHandleRequest { ApiHandle = handle }, cancellationToken: ct)).Product;
        }
        catch (ApiException<RawError> e) when (e.StatusCode == HttpStatusCode.NotFound)
        {
            return null;
        }
    }

    private static string Slug(string name)
    {
        var s = Regex.Replace(name.Trim().ToLowerInvariant(), "[^a-z0-9]+", "-").Trim('-');
        return s.Length > 60 ? s[..60].Trim('-') : s;
    }

    public Task<CurrencyPriceDto> AddCurrencyPriceAsync(int planId, string? currency, decimal? price, CancellationToken ct) => RunAsync(async t =>
    {
        if (string.IsNullOrWhiteSpace(currency) || !Regex.IsMatch(currency.Trim(), "^[A-Za-z]{3}$"))
            throw new MaxioProblem(400, "A three-letter currency code is required.");
        if (price is null || price <= 0) throw new MaxioProblem(400, "The price must be greater than zero.");
        var code = currency.Trim().ToUpperInvariant();

        var site = await GetSiteAsync(t);
        if (string.Equals(site.Currency, code, StringComparison.OrdinalIgnoreCase))
            throw new MaxioProblem(422, $"{code} is the plan's own currency; it is priced by the plan's monthly price.");
        if (site.NonPrimaryCurrencies is null || !site.NonPrimaryCurrencies.Contains(code, StringComparer.OrdinalIgnoreCase))
            throw new MaxioProblem(422, $"{code} is not a currency enabled on the billing site.");

        MaxioProduct product;
        try
        {
            product = (await _client.Products.ReadProduct(new ReadProductRequest { ProductId = planId }, cancellationToken: t)).Product;
        }
        catch (ApiException<RawError> e) when (e.StatusCode == HttpStatusCode.NotFound)
        {
            throw new MaxioProblem(404, "Plan not found.");
        }
        var brands = await _brands.ListAsync(t);
        if (product.ArchivedAt is not null || !TryParseBrand(product.AccountingCode, out var brandId) || brands.All(b => b.Id != brandId))
            throw new MaxioProblem(404, "Plan not found.");
        var ppId = product.DefaultProductPricePointId ?? throw new MaxioProblem(409, "The plan has no default price point.");

        var wire = ToWirePrice(price.Value);
        var read = new ReadProductPricePointRequest { ProductId = planId, PricePointId = ppId, CurrencyPrices = true };
        var pp = (await _client.ProductPricePoints.ReadProductPricePoint(read, cancellationToken: t)).PricePoint;
        if ((pp.TrialPriceInCents ?? 0) > 0 || (pp.InitialChargeInCents ?? 0) > 0)
            throw new MaxioProblem(422, "Plans with a trial or setup fee cannot be priced in another currency.");

        async Task<CurrencyPrice?> CurrentAsync(CancellationToken c) =>
            (await _client.ProductPricePoints.ReadProductPricePoint(read, cancellationToken: c)).PricePoint.CurrencyPrices?
                .FirstOrDefault(p => string.Equals(p.Currency, code, StringComparison.OrdinalIgnoreCase));

        await ClaimedAsync($"ccy:{planId}:{code}", wire.ToString(CultureInfo.InvariantCulture), t,
            create: async (_, t2) =>
            {
                var existing = await CurrentAsync(t2);
                if (existing is not null)
                    return SamePrice(existing, price.Value)
                        ? planId
                        : throw new MaxioProblem(409, $"The plan already has a {code} price of {existing.Price}.");
                await _client.ProductPricePoints.CreateProductCurrencyPrices(new CreateProductCurrencyPricesOperationRequest
                {
                    ProductPricePointId = ppId,
                    Body = new CreateProductCurrencyPricesRequest
                    {
                        CurrencyPrices = [new CreateProductCurrencyPrice { Currency = code, Price = wire, Role = CurrencyPriceRole.Baseline }]
                    }
                }, cancellationToken: t2);
                return planId;
            },
            reconcile: async (_, t2) => await CurrentAsync(t2) is { } c && SamePrice(c, price.Value) ? planId : null,
            recoverRefusal: async (_, t2) =>
            {
                var c = await CurrentAsync(t2);
                if (c is null) return null;
                return SamePrice(c, price.Value) ? planId : throw new MaxioProblem(409, $"The plan already has a {code} price of {c.Price}.");
            });

        var stored = await CurrentAsync(t) ?? throw new MaxioProblem(502, "The billing system did not store the currency price.");
        if (!SamePrice(stored, price.Value))
            throw new MaxioProblem(502, $"The billing system stored {stored.Price} instead of {price}.");
        return new CurrencyPriceDto(planId, code, price.Value);
    }, ct);

    /// <summary>Whether the integer in a currency-price request is in minor units (cents) rather than whole units.</summary>
    private const bool CurrencyPriceMinorUnits = false;

    // Maxio's currency-price request carries an integer price.
    private static int ToWirePrice(decimal price)
    {
        if (CurrencyPriceMinorUnits) return checked((int)decimal.Round(price * 100m));
        if (decimal.Truncate(price) != price) throw new MaxioProblem(422, "The price must be a whole amount.");
        return checked((int)price);
    }

    private static bool SamePrice(CurrencyPrice stored, decimal price) =>
        stored.Price is double d && Math.Abs((decimal)d - price) < 0.005m;

    public Task<SubscriptionDto> SetNextBillingDateAsync(int id, string? date, CancellationToken ct) => RunAsync(async t =>
    {
        MaxioSubscription s;
        try
        {
            s = await ReadSubscriptionAsync(id, t);
        }
        catch (ApiException<RawError> e) when (e.StatusCode == HttpStatusCode.NotFound)
        {
            throw new MaxioProblem(404, "Subscription not found.");
        }
        var st = s.State;
        if (st != SubscriptionState.Active && st != SubscriptionState.Trialing && st != SubscriptionState.PastDue
            && st != SubscriptionState.SoftFailure && st != SubscriptionState.Unpaid && st != SubscriptionState.Assessing)
            throw new MaxioProblem(409, $"A subscription in state '{st?.Value}' is not billed again, so it has no next billing date to set.");
        if (!string.IsNullOrEmpty(s.SnapDay))
            throw new MaxioProblem(409, "The subscription uses calendar billing; its billing day cannot be set this way.");

        var offset = s.CurrentPeriodEndsAt?.Offset ?? TimeSpan.Zero;
        var next = ParseDate(date, offset);
        if (next <= DateTimeOffset.UtcNow) throw new MaxioProblem(400, "The next billing date must be in the future.");
        if (s.ExpiresAt is { } exp && exp < next) throw new MaxioProblem(409, "The subscription expires before that date.");
        if (s.DelayedCancelAt is { } cancelAt && cancelAt < next) throw new MaxioProblem(409, "The subscription is set to cancel before that date.");

        await StateWriteAsync(id, async () => (await _client.Subscriptions.UpdateSubscription(new UpdateSubscriptionOperationRequest
        {
            SubscriptionId = id,
            Body = new UpdateSubscriptionRequest { Subscription = new UpdateSubscription { NextBillingAt = next } }
        }, cancellationToken: t)).Subscription,
            x => x.CurrentPeriodEndsAt is { } c && Math.Abs((c - next).TotalMinutes) < 1, t);
        // The response does not carry the date: read it back and confirm it is the day that was asked for.
        var confirmed = await ReadSubscriptionAsync(id, t);
        if (confirmed.CurrentPeriodEndsAt is not { } actual
            || DateOnly.FromDateTime(actual.DateTime) != DateOnly.FromDateTime(next.ToOffset(actual.Offset).DateTime))
            throw new MaxioProblem(502, "The billing system did not apply the new billing date.");
        return await ToDtoAsync(confirmed, t);
    }, ct);

    private static DateTimeOffset ParseDate(string? input, TimeSpan siteOffset)
    {
        if (string.IsNullOrWhiteSpace(input)) throw new MaxioProblem(400, "A next billing date is required.");
        var text = input.Trim();
        if (DateOnly.TryParseExact(text, "yyyy-MM-dd", CultureInfo.InvariantCulture, DateTimeStyles.None, out var d))
            return new DateTimeOffset(d.ToDateTime(new TimeOnly(12, 0)), siteOffset);
        if (DateTimeOffset.TryParse(text, CultureInfo.InvariantCulture, DateTimeStyles.AssumeUniversal, out var dto)) return dto;
        throw new MaxioProblem(400, "The date must be YYYY-MM-DD or an ISO 8601 date and time.");
    }

    // --------------------------------------------------------------- helpers

    /// <summary>The shopper's Maxio customer reference: the normalized JWT username.</summary>
    private static string ShopperReference(string user) => user.Trim().ToLowerInvariant();

    private static CancellationToken ReconcileToken() => new CancellationTokenSource(TimeSpan.FromSeconds(10)).Token;

    /// <summary>
    /// claim -> Maxio write -> record the result. A repeat of the same request waits for the first one's
    /// result and returns it; if the first request's claim was released, the repeat does the work itself.
    /// </summary>
    private async Task<int> ClaimedAsync(string key, string fingerprint, CancellationToken ct,
        Func<string, CancellationToken, Task<int>> create,
        Func<string, CancellationToken, Task<int?>> reconcile,
        Func<string, CancellationToken, Task<int?>> recoverRefusal)
    {
        while (true)
        {
            var reference = Guid.NewGuid().ToString("N");
            if (await _claims.TryClaimAsync(key, reference, fingerprint, ct))
                return await PerformAsync(key, reference, create, reconcile, recoverRefusal, ct);

            var row = await _claims.GetAsync(key, ct);
            if (row is null) continue; // released in between: claim again
            if (row.Fingerprint != fingerprint)
                throw new MaxioProblem(409, "A different request for the same plan is already recorded.");
            while (row is { State: MaxioClaim.Pending })
            {
                await Task.Delay(200, ct);
                row = await _claims.GetAsync(key, ct);
            }
            if (row is null) continue;
            if (row.State == MaxioClaim.Done) return int.Parse(row.Result!, CultureInfo.InvariantCulture);
            // Unknown: settle it by re-reading Maxio with the reference the first attempt sent.
            var found = await reconcile(row.Reference, ct);
            if (found is int id)
            {
                await _claims.CompleteAsync(key, id.ToString(CultureInfo.InvariantCulture), ct);
                return id;
            }
            await _claims.ReleaseAsync(key);
        }
    }

    private async Task<int> PerformAsync(string key, string reference,
        Func<string, CancellationToken, Task<int>> create,
        Func<string, CancellationToken, Task<int?>> reconcile,
        Func<string, CancellationToken, Task<int?>> recoverRefusal, CancellationToken ct)
    {
        try
        {
            var id = await create(reference, ct);
            await _claims.CompleteAsync(key, id.ToString(CultureInfo.InvariantCulture), ct);
            return id;
        }
        catch (SdkConnectionException)
        {
            // The write may have landed: settle it by re-reading with our reference.
            int? found;
            try
            {
                found = await reconcile(reference, ReconcileToken());
            }
            catch (SdkException)
            {
                await _claims.MarkUnknownAsync(key, CancellationToken.None);
                throw new MaxioProblem(502, "The billing system did not confirm the request; repeating it is safe.");
            }
            if (found is int id)
            {
                await _claims.CompleteAsync(key, id.ToString(CultureInfo.InvariantCulture), CancellationToken.None);
                return id;
            }
            await _claims.ReleaseAsync(key);
            throw;
        }
        catch (ApiException)
        {
            // The provider refused. It may already hold the record (earlier attempt): re-read and carry on.
            try
            {
                if (await recoverRefusal(reference, ReconcileToken()) is int id)
                {
                    await _claims.CompleteAsync(key, id.ToString(CultureInfo.InvariantCulture), CancellationToken.None);
                    return id;
                }
            }
            catch (MaxioProblem)
            {
                await _claims.ReleaseAsync(key);
                throw;
            }
            catch (SdkException)
            {
                // could not re-read: fall through and report the refusal
            }
            await _claims.ReleaseAsync(key);
            throw;
        }
        catch
        {
            await _claims.ReleaseAsync(key);
            throw;
        }
    }

    // ------------------------------------------------ error translation

    private async Task<T> RunAsync<T>(Func<CancellationToken, Task<T>> work, CancellationToken ct)
    {
        using var cts = CancellationTokenSource.CreateLinkedTokenSource(ct);
        cts.CancelAfter(Budget);
        try
        {
            return await work(cts.Token);
        }
        catch (MaxioProblem)
        {
            throw;
        }
        catch (OperationCanceledException) when (!ct.IsCancellationRequested)
        {
            throw new MaxioProblem(502, "The billing system took too long to answer.");
        }
        catch (SdkException ex)
        {
            throw Translate(ex);
        }
    }

    private MaxioProblem Translate(SdkException ex)
    {
        switch (ex)
        {
            case ApiException api:
                var code = (int)api.StatusCode;
                var detail = Describe(api);
                _logger.LogWarning("Maxio answered {Status} for {Method} {Path}: {Detail}", code, api.Method, api.RequestUri?.AbsolutePath, detail);
                if (code is 401 or 403) return new MaxioProblem(502, "The billing system is unavailable.", ex);
                if (code == 429) return new MaxioProblem(503, "The billing system is busy; try again shortly.", ex);
                if (code is >= 400 and < 500) return new MaxioProblem(code, detail, ex);
                return new MaxioProblem(502, "The billing system failed to handle the request.", ex);
            case AuthSchemeException:
                _logger.LogError(ex, "Maxio credentials are missing or were not accepted");
                return new MaxioProblem(502, "The billing system is unavailable.", ex);
            case SdkTimeoutException:
                _logger.LogError(ex, "Maxio did not answer in time");
                return new MaxioProblem(502, "The billing system did not answer in time.", ex);
            default:
                _logger.LogError(ex, "Maxio call failed");
                return new MaxioProblem(502, "The billing system is unavailable.", ex);
        }
    }

    private static string Describe(ApiException ex)
    {
        string? text = ex switch
        {
            ApiException<RawError> e => Raw(e.Error),
            ApiException<CreateSubscriptionError> e => FromList(e.Error.TryGetErrorListResponse1(out var b) ? b : null, e.Error),
            ApiException<CreateProductError> e => FromList(e.Error.TryGetErrorListResponse1(out var b) ? b : null, e.Error),
            ApiException<UpdateSubscriptionError> e => FromList(e.Error.TryGetErrorListResponse1(out var b) ? b : null, e.Error),
            ApiException<PauseSubscriptionError> e => FromList(e.Error.TryGetErrorListResponse1(out var b) ? b : null, e.Error),
            ApiException<ResumeSubscriptionError> e => FromList(e.Error.TryGetErrorListResponse1(out var b) ? b : null, e.Error),
            ApiException<ReactivateSubscriptionError> e => FromList(e.Error.TryGetErrorListResponse1(out var b) ? b : null, e.Error),
            ApiException<MigrateSubscriptionProductError> e => FromList(e.Error.TryGetErrorListResponse1(out var b) ? b : null, e.Error),
            ApiException<CancelSubscriptionError> e => e.Error.TryGetCancelSubscriptionErrorResponse(out var b)
                ? JsonSerializer.Serialize(b, Json)
                : e.Error.TryGetNoContent(out _) ? "Subscription not found." : null,
            ApiException<CreateCustomerError> e => e.Error.TryGetCustomerErrorResponse1(out var b) ? JsonSerializer.Serialize(b, Json) : null,
            ApiException<CreateProductCurrencyPricesError> e => e.Error.TryGetErrorArrayMapResponse1(out var b) ? JsonSerializer.Serialize(b, Json) : null,
            ApiException<FindSubscriptionError> => "Subscription not found.",
            _ => null,
        };
        text = string.IsNullOrWhiteSpace(text) ? "The billing system rejected the request." : text.Trim();
        return text.Length > 300 ? text[..300] : text;
    }

    private static string? FromList(ErrorListResponse1? list, ApiError error)
    {
        if (list is { Errors.Count: > 0 }) return string.Join("; ", list.Errors);
        return error.TryGetRawError(out var raw) ? Raw(raw) : null;
    }

    private static string Raw(RawError raw)
    {
        var s = raw.ReadAsString();
        // A proxy can answer with HTML; do not hand markup to the caller.
        return s.TrimStart().StartsWith('<') ? "The billing system rejected the request." : s;
    }
}
