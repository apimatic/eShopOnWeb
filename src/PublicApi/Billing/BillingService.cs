using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;
using System.Net;
using System.Threading;
using System.Threading.Tasks;
using MaxioAdvancedBilling;
using MaxioAdvancedBilling.Core;
using MaxioAdvancedBilling.Core.Exceptions;
using MaxioAdvancedBilling.Core.ErrorResponse;
using MaxioAdvancedBilling.Errors;
using MaxioAdvancedBilling.Models;
using MaxioAdvancedBilling.Models.AnyOf;
using MaxioAdvancedBilling.Models.Enums;
using Microsoft.Extensions.Logging;
using Rq = MaxioAdvancedBilling.Requests;

namespace Microsoft.eShopWeb.PublicApi.Billing;

/// <summary>
/// Fronts every call to Maxio: ownership, state checks, deadline, and translation of Maxio failures to BillingException.
/// </summary>
public class BillingService
{
    private const int MaxPages = 50;
    private static readonly TimeSpan Deadline = TimeSpan.FromSeconds(45);
    // Writes are never resent by the SDK: an automatic retry of a charge or state change could duplicate it.
    private static readonly RequestOptions NoRetry = new() { MaxRetries = 0 };

    // In-flight claims: a second caller for the same write is refused before it reaches Maxio.
    private readonly ConcurrentDictionary<string, byte> _claims = new();

    private readonly MaxioAdvancedBillingClient _client;
    private readonly ILogger<BillingService> _logger;

    public BillingService(MaxioAdvancedBillingClient client, ILogger<BillingService> logger)
    {
        _client = client;
        _logger = logger;
    }

    // ---------------------------------------------------------------- plans

    public async Task<List<Product>> ListOfferedProducts(CancellationToken ct)
    {
        var result = new List<Product>();
        for (var page = 1; page <= MaxPages; page++)
        {
            var p = page;
            var batch = await Call(c => _client.Products.ListProducts(
                new Rq.Products.ListProductsRequest { Page = p, PerPage = 200 }, cancellationToken: c), ct);
            result.AddRange(batch.Select(b => b.Product).Where(x => x.ArchivedAt == null && !string.IsNullOrWhiteSpace(x.Handle)));
            if (batch.Count < 200)
            {
                return result;
            }
        }
        throw new BillingException(503, "The plan catalog is too large to be read completely; try again later.");
    }

    public static PlanDto ToDto(Product p) => new(p.Id, p.Handle, p.Name, p.Description,
        p.PriceInCents.HasValue ? p.PriceInCents.Value / 100m : null, p.Interval, p.IntervalUnit?.ToString(),
        p.ProductFamily == null ? null : new BrandRef(p.ProductFamily.Id, p.ProductFamily.Handle, p.ProductFamily.Name));

    public async Task<List<PlanDto>> ListPlans(CancellationToken ct) =>
        (await ListOfferedProducts(ct)).Select(ToDto).ToList();

    private async Task<Product> RequireOfferedPlan(string? handle, CancellationToken ct)
    {
        if (string.IsNullOrWhiteSpace(handle))
        {
            throw new BillingException(400, "A plan handle is required.");
        }
        var plan = (await ListOfferedProducts(ct)).FirstOrDefault(p => string.Equals(p.Handle, handle, StringComparison.Ordinal));
        return plan ?? throw new BillingException(404, $"Plan '{handle}' is not offered.");
    }

    public async Task<PlanDto> CreatePlan(string? name, decimal monthlyPrice, int brandId, string brandName, CancellationToken ct)
    {
        if (string.IsNullOrWhiteSpace(name)) throw new BillingException(400, "A plan name is required.");
        var cents = ToCents(monthlyPrice);
        var claim = $"plan:{brandId}:{name.Trim().ToLowerInvariant()}";
        Claim(claim, "A plan with this name is already being created.");
        try
        {
            var family = await ResolveFamily($"brand-{brandId}", brandName, ct);
            var created = await Call(c => _client.Products.CreateProduct(new Rq.Products.CreateProductRequest
            {
                ProductFamilyId = family.Id!.Value.ToString(CultureInfo.InvariantCulture),
                Body = new CreateOrUpdateProductRequest
                {
                    Product = new CreateOrUpdateProduct
                    {
                        Name = name.Trim(),
                        Handle = Slug(name),
                        Description = name.Trim(),
                        PriceInCents = cents,
                        Interval = 1,
                        IntervalUnit = IntervalUnit.Month
                    }
                }
            }, NoRetry, c), ct);
            return ToDto(created.Product);
        }
        finally
        {
            Release(claim);
        }
    }

    private async Task<ProductFamily> ResolveFamily(string handle, string brandName, CancellationToken ct)
    {
        async Task<ProductFamily?> Find()
        {
            var all = await Call(c => _client.ProductFamilies.ListProductFamilies(
                new Rq.ProductFamilies.ListProductFamiliesRequest(), cancellationToken: c), ct);
            return all.Select(f => f.ProductFamily).FirstOrDefault(f =>
                f != null && f.ArchivedAt == null && string.Equals(f.Handle, handle, StringComparison.Ordinal));
        }

        var existing = await Find();
        if (existing != null) return existing;

        var claim = "family:" + handle;
        if (!_claims.TryAdd(claim, 0))
        {
            for (var i = 0; i < 10; i++)
            {
                await Task.Delay(500, ct);
                existing = await Find();
                if (existing != null) return existing;
            }
            throw new BillingException(409, "The brand is being set up; try again.");
        }
        try
        {
            var created = await Call(c => _client.ProductFamilies.CreateProductFamily(
                new Rq.ProductFamilies.CreateProductFamilyOperationRequest
                {
                    Body = new CreateProductFamilyRequest
                    {
                        ProductFamily = new CreateProductFamily { Name = brandName, Handle = handle }
                    }
                }, NoRetry, c), ct);
            return created.ProductFamily ?? throw new BillingException(502, "Maxio returned no product family.");
        }
        finally
        {
            _claims.TryRemove(claim, out _);
        }
    }

    public async Task<CurrencyPriceResponse> AddCurrencyPrice(int planId, string? currency, decimal price, CancellationToken ct)
    {
        if (string.IsNullOrWhiteSpace(currency)) throw new BillingException(400, "A currency is required.");
        currency = currency.Trim().ToUpperInvariant();
        if (price <= 0) throw new BillingException(422, "The price must be greater than zero.");
        if (price != decimal.Truncate(price) || price > int.MaxValue)
        {
            throw new BillingException(422, "Maxio accepts currency prices as whole units only.");
        }

        var plan = (await ListOfferedProducts(ct)).FirstOrDefault(p => p.Id == planId)
                   ?? throw new BillingException(404, $"Plan {planId} not found.");
        var pricePointId = plan.DefaultProductPricePointId
                           ?? throw new BillingException(409, "The plan has no default price point.");

        var site = (await Call(c => _client.Sites.ReadSite(cancellationToken: c), ct)).Site;
        var nonPrimary = site?.NonPrimaryCurrencies;
        if (nonPrimary == null || nonPrimary.Count == 0)
        {
            throw new BillingException(422, "Multi-currency is not enabled on this site.");
        }
        if (!nonPrimary.Contains(currency, StringComparer.OrdinalIgnoreCase))
        {
            throw new BillingException(422, $"'{currency}' is not one of the site's additional currencies ({string.Join(", ", nonPrimary)}).");
        }

        var claim = $"currency:{planId}:{currency}";
        Claim(claim, "This currency price is already being set.");
        try
        {
            await Call(c => _client.ProductPricePoints.CreateProductCurrencyPrices(
                new Rq.ProductPricePoints.CreateProductCurrencyPricesOperationRequest
                {
                    ProductPricePointId = pricePointId,
                    Body = new CreateProductCurrencyPricesRequest
                    {
                        CurrencyPrices = new List<CreateProductCurrencyPrice>
                        {
                            new() { Currency = currency, Price = (int)price, Role = CurrencyPriceRole.Baseline }
                        }
                    }
                }, NoRetry, c), ct);

            // Read back: the unit of Maxio's integer price is not documented, so confirm what was stored.
            var point = await Call(c => _client.ProductPricePoints.ReadProductPricePoint(
                new Rq.ProductPricePoints.ReadProductPricePointRequest
                {
                    ProductId = ProductIdModel.Int(planId),
                    PricePointId = PricePointIdModel.Int(pricePointId),
                    CurrencyPrices = true
                }, cancellationToken: c), ct);
            var stored = point.PricePoint?.CurrencyPrices?.FirstOrDefault(cp =>
                string.Equals(cp.Currency, currency, StringComparison.OrdinalIgnoreCase));
            if (stored?.Price == null)
            {
                throw new BillingException(502, "Maxio did not confirm the currency price.");
            }
            if ((decimal)stored.Price.Value != price)
            {
                _logger.LogWarning("Currency price read-back mismatch for plan {PlanId} {Currency}: stored {Stored}, requested {Requested}",
                    planId, currency, stored.Price, price);
                throw new BillingException(502, $"Maxio stored {stored.Price} instead of the requested price.");
            }
            return new CurrencyPriceResponse(Guid.NewGuid()) { PlanId = planId, Currency = currency, Price = price };
        }
        finally
        {
            Release(claim);
        }
    }

    // ---------------------------------------------------------------- subscriptions

    public async Task<SubscriptionDto> Subscribe(string identity, string email, string? planHandle, CancellationToken ct)
    {
        var plan = await RequireOfferedPlan(planHandle, ct);
        var claim = $"subscribe:{identity}:{plan.Handle}";
        Claim(claim, "A subscription request for this plan is already in progress.");
        try
        {
            var customerId = await ResolveCustomer(identity, email, ct);

            var existing = await Call(c => _client.Customers.ListCustomerSubscriptions(
                new Rq.Customers.ListCustomerSubscriptionsRequest { CustomerId = customerId }, cancellationToken: c), ct);
            if (existing.Any(s => s.Subscription?.Product?.Handle == plan.Handle && IsLive(s.Subscription.State)))
            {
                throw new BillingException(409, "You already have a subscription to this plan.");
            }

            var site = (await Call(c => _client.Sites.ReadSite(cancellationToken: c), ct)).Site;
            var method = site?.RelationshipInvoicingEnabled == true ? CollectionMethod.Remittance : CollectionMethod.Invoice;

            var created = await Call(c => _client.Subscriptions.CreateSubscription(
                new Rq.Subscriptions.CreateSubscriptionOperationRequest
                {
                    Body = new CreateSubscriptionRequest
                    {
                        Subscription = new CreateSubscription
                        {
                            ProductHandle = plan.Handle,
                            CustomerId = customerId,
                            PaymentCollectionMethod = method
                        }
                    }
                }, NoRetry, c), ct);
            var sub = created.Subscription ?? throw new BillingException(502, "Maxio returned no subscription.");
            return ToDto(sub);
        }
        finally
        {
            Release(claim);
        }
    }

    private static bool IsLive(SubscriptionState? s) =>
        s != null && !Is(s, SubscriptionState.Canceled) && !Is(s, SubscriptionState.Expired) && !Is(s, SubscriptionState.FailedToCreate);

    private async Task<int> ResolveCustomer(string identity, string email, CancellationToken ct)
    {
        async Task<int?> Find()
        {
            try
            {
                var r = await _client.Customers.ReadCustomerByReference(
                    new Rq.Customers.ReadCustomerByReferenceRequest { Reference = identity }, cancellationToken: ct);
                return r.Customer.Id;
            }
            catch (ApiException<RawError> ex) when (ex.StatusCode == HttpStatusCode.NotFound)
            {
                return null;
            }
            catch (Exception ex) when (ex is not BillingException && ex is not OperationCanceledException)
            {
                throw Translate(ex);
            }
        }

        var found = await Find();
        if (found.HasValue) return found.Value;

        var claim = "customer:" + identity;
        if (!_claims.TryAdd(claim, 0))
        {
            for (var i = 0; i < 10; i++)
            {
                await Task.Delay(500, ct);
                found = await Find();
                if (found.HasValue) return found.Value;
            }
            throw new BillingException(409, "Your customer record is being created; try again.");
        }
        try
        {
            var local = identity.Split('@')[0];
            var created = await Call(c => _client.Customers.CreateCustomer(new Rq.Customers.CreateCustomerOperationRequest
            {
                Body = new CreateCustomerRequest
                {
                    Customer = new CreateCustomer
                    {
                        FirstName = string.IsNullOrWhiteSpace(local) ? identity : local,
                        LastName = identity,
                        Email = string.IsNullOrWhiteSpace(email) ? identity : email,
                        Reference = identity
                    }
                }
            }, NoRetry, c), ct);
            return created.Customer.Id ?? throw new BillingException(502, "Maxio returned no customer id.");
        }
        finally
        {
            _claims.TryRemove(claim, out _);
        }
    }

    private async Task<Subscription> ReadOwned(string identity, int id, CancellationToken ct)
    {
        var sub = await ReadAny(id, ct);
        if (!string.Equals(sub.Customer?.Reference, identity, StringComparison.Ordinal))
        {
            throw new BillingException(404, "Subscription not found.");
        }
        return sub;
    }

    private async Task<Subscription> ReadAny(int id, CancellationToken ct)
    {
        try
        {
            var r = await Call(c => _client.Subscriptions.ReadSubscription(
                new Rq.Subscriptions.ReadSubscriptionRequest { SubscriptionId = id }, cancellationToken: c), ct);
            return r.Subscription ?? throw new BillingException(502, "Maxio returned no subscription.");
        }
        catch (BillingException ex) when (ex.StatusCode == 404)
        {
            throw new BillingException(404, "Subscription not found.");
        }
    }

    public static bool Is(SubscriptionState? state, SubscriptionState expected) => state != null && state.Equals(expected);

    public static SubscriptionDto ToDto(Subscription s, bool? componentsCarriedOver = null)
    {
        if (s.BalanceInCents == null)
        {
            throw new BillingException(502, "Maxio did not report the subscription balance.");
        }
        var owing = s.BalanceInCents.Value > 0 ||
                    Is(s.State, SubscriptionState.PastDue) || Is(s.State, SubscriptionState.Unpaid) ||
                    Is(s.State, SubscriptionState.SoftFailure);
        return new SubscriptionDto(s.Id ?? 0, s.State?.ToString(), s.Product?.Handle, s.Product?.Name, !owing,
            s.BalanceInCents.Value, s.CurrentPeriodEndsAt, s.CanceledAt, componentsCarriedOver);
    }

    public async Task<SubscriptionDto> Get(string identity, int id, CancellationToken ct) =>
        ToDto(await ReadOwned(identity, id, ct));

    public async Task<SubscriptionDto> Pause(string identity, int id, CancellationToken ct)
    {
        var sub = await ReadOwned(identity, id, ct);
        if (!(Is(sub.State, SubscriptionState.Active) || Is(sub.State, SubscriptionState.Trialing)))
            throw new BillingException(409, $"A subscription in state '{sub.State}' cannot be paused.");
        if (sub.NextAssessmentAt is { } next && next - DateTimeOffset.UtcNow < TimeSpan.FromHours(24))
            throw new BillingException(409, "A subscription cannot be paused within 24 hours of its next billing.");
        await Call(c => _client.SubscriptionStatus.PauseSubscription(
            new Rq.SubscriptionStatus.PauseSubscriptionRequest { SubscriptionId = id }, NoRetry, c), ct);
        return ToDto(await ReadAny(id, ct));
    }

    public async Task<SubscriptionDto> Resume(string identity, int id, CancellationToken ct)
    {
        var sub = await ReadOwned(identity, id, ct);
        if (!Is(sub.State, SubscriptionState.OnHold))
            throw new BillingException(409, $"Only a paused subscription can be resumed; this one is '{sub.State}'.");
        await Call(c => _client.SubscriptionStatus.ResumeSubscription(
            new Rq.SubscriptionStatus.ResumeSubscriptionRequest { SubscriptionId = id }, NoRetry, c), ct);
        return ToDto(await ReadAny(id, ct));
    }

    public async Task<SubscriptionDto> Cancel(string identity, int id, CancellationToken ct)
    {
        var sub = await ReadOwned(identity, id, ct);
        if (Is(sub.State, SubscriptionState.Canceled))
            throw new BillingException(409, "The subscription is already canceled.");
        await Call(c => _client.SubscriptionStatus.CancelSubscription(
            new Rq.SubscriptionStatus.CancelSubscriptionRequest { SubscriptionId = id }, NoRetry, c), ct);
        return ToDto(await ReadAny(id, ct));
    }

    public async Task<SubscriptionDto> Restart(string identity, int id, CancellationToken ct)
    {
        var sub = await ReadOwned(identity, id, ct);
        if (!Is(sub.State, SubscriptionState.Canceled))
            throw new BillingException(409, $"Only a canceled subscription can be restarted; this one is '{sub.State}'.");
        await Reactivate(id, true, ct);
        return ToDto(await ReadAny(id, ct));
    }

    private Task Reactivate(int id, bool resume, CancellationToken ct) =>
        Call(c => _client.SubscriptionStatus.ReactivateSubscription(
            new Rq.SubscriptionStatus.ReactivateSubscriptionOperationRequest
            {
                SubscriptionId = id,
                Body = new ReactivateSubscriptionRequest
                {
                    PreserveBalance = true, // never forgive what the shopper owes
                    Resume = resume ? MaxioAdvancedBilling.Models.AnyOf.Resume.Bool(true) : null
                }
            }, NoRetry, c), ct);

    public async Task<SubscriptionDto> Switch(string identity, int id, string? planHandle, CancellationToken ct)
    {
        var plan = await RequireOfferedPlan(planHandle, ct);
        var sub = await ReadOwned(identity, id, ct);
        if (sub.Product?.Handle == plan.Handle)
            throw new BillingException(409, "The subscription is already on this plan.");
        var claim = "switch:" + id;
        Claim(claim, "A plan switch for this subscription is already in progress.");
        try
        {
            var crossBrand = sub.Product?.ProductFamily?.Id != plan.ProductFamily?.Id;
            if (Is(sub.State, SubscriptionState.Active) || Is(sub.State, SubscriptionState.Trialing))
            {
                await Call(c => _client.SubscriptionProducts.MigrateSubscriptionProduct(
                    new Rq.SubscriptionProducts.MigrateSubscriptionProductRequest
                    {
                        SubscriptionId = id,
                        Body = new SubscriptionProductMigrationRequest
                        {
                            Migration = new SubscriptionProductMigration
                            {
                                ProductHandle = plan.Handle,
                                PreservePeriod = true,
                                IncludeTrial = false,
                                IncludeInitialCharge = false
                            }
                        }
                    }, NoRetry, c), ct);
            }
            else if (Is(sub.State, SubscriptionState.Canceled) || Is(sub.State, SubscriptionState.Unpaid) ||
                     Is(sub.State, SubscriptionState.TrialEnded))
            {
                await ChangeProduct(id, plan.Handle!, ct);
                await Reactivate(id, false, ct);
            }
            else if (Is(sub.State, SubscriptionState.OnHold))
            {
                await ChangeProduct(id, plan.Handle!, ct);
            }
            else
            {
                throw new BillingException(409, $"A subscription in state '{sub.State}' cannot be switched.");
            }

            var after = await ReadAny(id, ct);
            var stateOk = Is(sub.State, SubscriptionState.OnHold)
                ? Is(after.State, SubscriptionState.OnHold)
                : Is(after.State, SubscriptionState.Active) || Is(after.State, SubscriptionState.Trialing);
            if (after.Product?.Handle != plan.Handle || !stateOk)
            {
                _logger.LogWarning("Switch of subscription {Id} not applied: state {State}, plan {Plan}", id, after.State, after.Product?.Handle);
                throw new BillingException(502, $"Maxio did not put the subscription on '{plan.Handle}' (state '{after.State}', plan '{after.Product?.Handle}').");
            }
            return ToDto(after, crossBrand ? false : null);
        }
        finally
        {
            Release(claim);
        }
    }

    private Task ChangeProduct(int id, string handle, CancellationToken ct) =>
        Call(c => _client.Subscriptions.UpdateSubscription(new Rq.Subscriptions.UpdateSubscriptionOperationRequest
        {
            SubscriptionId = id,
            Body = new UpdateSubscriptionRequest { Subscription = new UpdateSubscription { ProductHandle = handle } }
        }, NoRetry, c), ct);

    // ---------------------------------------------------------------- usage

    public async Task<UsageResponse> Usage(string identity, int id, string? date, CancellationToken ct)
    {
        if (!DateOnly.TryParseExact(date, "yyyy-MM-dd", CultureInfo.InvariantCulture, DateTimeStyles.None, out var day))
            throw new BillingException(400, "The 'date' query parameter must be a valid date formatted yyyy-MM-dd.");
        await ReadOwned(identity, id, ct);

        var comps = await Call(c => _client.SubscriptionComponents.ListSubscriptionComponents(
            new Rq.SubscriptionComponents.ListSubscriptionComponentsRequest { SubscriptionId = id }, cancellationToken: c), ct);
        var metered = comps.Select(x => x.Component)
            .Where(x => x?.ComponentId != null && x.Kind != null && x.Kind.Equals(ComponentKind.MeteredComponent))
            .GroupBy(x => x!.ComponentId!.Value).Select(g => g.First()!).ToList();

        var response = new UsageResponse(Guid.NewGuid()) { SubscriptionId = id, Date = day.ToString("yyyy-MM-dd", CultureInfo.InvariantCulture) };
        var since = new DateTimeOffset(day.ToDateTime(TimeOnly.MinValue), TimeSpan.Zero);
        var until = since.AddDays(1);
        foreach (var comp in metered)
        {
            var componentId = comp.ComponentId!.Value;
            decimal total = 0;
            var truncated = true;
            for (var page = 1; page <= 20; page++)
            {
                var p = page;
                var batch = await Call(c => _client.SubscriptionComponents.ListUsages(
                    new Rq.SubscriptionComponents.ListUsagesRequest
                    {
                        SubscriptionIdOrReference = SubscriptionIdOrReference.Int(id),
                        ComponentId = ComponentIdModel.Int(componentId),
                        SinceDate = since,
                        UntilDate = until,
                        Page = p,
                        PerPage = 200
                    }, cancellationToken: c), ct);
                foreach (var u in batch.Select(b => b.Usage))
                {
                    // until_date includes midnight of the next day; keep only usage recorded on the picked day
                    if (u.CreatedAt is { } at && DateOnly.FromDateTime(at.DateTime) != day) continue;
                    total += ReadQuantity(u.Quantity);
                }
                if (batch.Count < 200) { truncated = false; break; }
            }
            response.Components.Add(new ComponentUsageDto(componentId, comp.Name, comp.UnitName, total, truncated));
            response.Truncated |= truncated;
            response.TotalQuantity += total;
        }
        return response;
    }

    private static decimal ReadQuantity(Quantity1? q)
    {
        if (q == null) return 0;
        if (q.TryGetInt(out var i)) return i;
        if (q.TryGetString(out var s) && decimal.TryParse(s, NumberStyles.Float, CultureInfo.InvariantCulture, out var d)) return d;
        throw new BillingException(502, "Maxio returned a usage quantity in an unexpected format.");
    }

    // ---------------------------------------------------------------- next billing date

    public async Task<SubscriptionDto> SetNextBillingDate(int id, string? date, CancellationToken ct)
    {
        if (!DateOnly.TryParseExact(date, "yyyy-MM-dd", CultureInfo.InvariantCulture, DateTimeStyles.None, out var day))
            throw new BillingException(400, "The date must be a valid date formatted yyyy-MM-dd.");
        var sub = await ReadAny(id, ct);
        if (!(Is(sub.State, SubscriptionState.Active) || Is(sub.State, SubscriptionState.Trialing)))
            throw new BillingException(409, $"A subscription in state '{sub.State}' is not billed on a schedule.");
        if (!string.IsNullOrEmpty(sub.SnapDay?.ToString()))
            throw new BillingException(409, "The subscription uses calendar billing; its billing date cannot be set directly.");
        if (sub.PaymentCollectionMethod != null && sub.PaymentCollectionMethod.Equals(CollectionMethod.Automatic) &&
            sub.CreditCard == null && sub.BankAccount == null)
            throw new BillingException(409, "The subscription has no payment method, so it cannot be billed automatically.");
        var offset = sub.CurrentPeriodEndsAt?.Offset ?? TimeSpan.Zero;
        var today = DateOnly.FromDateTime(DateTimeOffset.UtcNow.ToOffset(offset).DateTime);
        if (day <= today)
            throw new BillingException(422, "The next billing date must be in the future.");

        var noon = new DateTimeOffset(day.ToDateTime(new TimeOnly(12, 0)), offset);
        await Call(c => _client.Subscriptions.UpdateSubscription(new Rq.Subscriptions.UpdateSubscriptionOperationRequest
        {
            SubscriptionId = id,
            Body = new UpdateSubscriptionRequest { Subscription = new UpdateSubscription { NextBillingAt = noon } }
        }, NoRetry, c), ct);

        var after = await ReadAny(id, ct);
        if (after.CurrentPeriodEndsAt is not { } applied || DateOnly.FromDateTime(applied.DateTime) != day)
        {
            _logger.LogWarning("Next billing date of subscription {Id} not applied: now {Now}", id, after.CurrentPeriodEndsAt);
            throw new BillingException(502, "Maxio did not apply the requested billing date.");
        }
        return ToDto(after);
    }

    // ---------------------------------------------------------------- plumbing

    // Maxio leaves a product without a handle unless one is given, and a plan cannot be subscribed to without one.
    private static string Slug(string name)
    {
        var chars = name.Trim().ToLowerInvariant().Select(ch => char.IsAsciiLetterOrDigit(ch) ? ch : '-').ToArray();
        var slug = string.Join('-', new string(chars).Split('-', StringSplitOptions.RemoveEmptyEntries));
        return slug.Length == 0 ? "plan" : slug;
    }

    private static long ToCents(decimal price)
    {
        if (price <= 0) throw new BillingException(422, "The monthly price must be greater than zero.");
        var cents = price * 100m;
        if (cents != decimal.Truncate(cents) || cents > long.MaxValue)
            throw new BillingException(422, "The monthly price can have at most two decimals.");
        return (long)cents;
    }

    private void Claim(string key, string conflictMessage)
    {
        if (!_claims.TryAdd(key, 0)) throw new BillingException(409, conflictMessage);
    }

    private void Release(string key) => _claims.TryRemove(key, out _);

    private async Task<T> Call<T>(Func<CancellationToken, Task<T>> call, CancellationToken ct)
    {
        using var cts = CancellationTokenSource.CreateLinkedTokenSource(ct);
        cts.CancelAfter(Deadline);
        try
        {
            return await call(cts.Token);
        }
        catch (OperationCanceledException) when (!ct.IsCancellationRequested)
        {
            throw new BillingException(504, "Maxio did not answer in time; the outcome of this request is unknown.");
        }
        catch (Exception ex) when (ex is not BillingException && ex is not OperationCanceledException)
        {
            throw Translate(ex);
        }
    }

    private async Task Call(Func<CancellationToken, Task> call, CancellationToken ct) =>
        await Call(async c => { await call(c); return 0; }, ct);

    private BillingException Translate(Exception ex)
    {
        switch (ex)
        {
            case ApiException<CreateSubscriptionError> e: return Api(e, e.Error.TryGetErrorListResponse1(out var l1) ? l1 : null);
            case ApiException<UpdateSubscriptionError> e: return Api(e, e.Error.TryGetErrorListResponse1(out var l2) ? l2 : null);
            case ApiException<PauseSubscriptionError> e: return Api(e, e.Error.TryGetErrorListResponse1(out var l3) ? l3 : null);
            case ApiException<ResumeSubscriptionError> e: return Api(e, e.Error.TryGetErrorListResponse1(out var l4) ? l4 : null);
            case ApiException<ReactivateSubscriptionError> e: return Api(e, e.Error.TryGetErrorListResponse1(out var l5) ? l5 : null);
            case ApiException<MigrateSubscriptionProductError> e: return Api(e, e.Error.TryGetErrorListResponse1(out var l6) ? l6 : null);
            case ApiException<CreateProductError> e: return Api(e, e.Error.TryGetErrorListResponse1(out var l7) ? l7 : null);
            case ApiException<CreateProductFamilyError> e: return Api(e, null, ListOf(e.Error.TryGetErrorListResponse1(out var l8) ? l8 : null));
            case ApiException<CancelSubscriptionError> e:
                return Api(e, e.Error.TryGetCancelSubscriptionErrorResponse(out var cu) && cu.TryGetErrorListResponse1(out var l9) ? l9 : null);
            case ApiException<RawError> e: return Api(e, null, e.Error.ReadAsString());
            case ApiException e: return Api(e, null);
            case SdkTimeoutException:
                return new BillingException(504, "Maxio did not answer in time; the outcome of this request is unknown.", ex);
            case SdkConnectionException:
                return new BillingException(502, "Maxio could not be reached; the outcome of this request is unknown.", ex);
            case AuthSchemeException:
                _logger.LogError(ex, "Maxio credentials are missing or were refused");
                return new BillingException(502, "The billing service is not available.", ex);
            default:
                _logger.LogError(ex, "Unexpected failure calling Maxio");
                return new BillingException(502, "The billing service is not available.", ex);
        }
    }

    private static string? ListOf(ErrorListResponse1? l) => l == null ? null : string.Join(" ", l.Errors);

    private BillingException Api(ApiException e, ErrorListResponse1? list, string? raw = null)
    {
        var status = (int)e.StatusCode;
        var detail = list != null ? string.Join(" ", list.Errors) : raw;
        _logger.LogWarning("Maxio answered {Status}: {Detail}", status, detail);
        var safe = string.IsNullOrWhiteSpace(detail) || detail.Length > 400 || detail.TrimStart().StartsWith('<') ? null : detail;
        return status switch
        {
            404 => new BillingException(404, safe == null ? "Not found." : $"Not found: {safe}", e),
            409 => new BillingException(409, safe ?? "Conflict.", e),
            422 or 400 => new BillingException(422, safe ?? "Maxio refused the request.", e),
            429 => new BillingException(503, "The billing service is busy; try again shortly.", e),
            // 401/403 are our credentials, not the caller's problem
            _ => new BillingException(502, "The billing service failed to process the request.", e)
        };
    }
}
