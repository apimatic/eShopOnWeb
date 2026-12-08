using System;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;
using System.Text.RegularExpressions;
using System.Threading;
using System.Threading.Tasks;
using MaxioAdvancedBilling;
using MaxioAdvancedBilling.Core.Exceptions;
using MaxioAdvancedBilling.Core.ErrorResponse;
using MaxioAdvancedBilling.Errors;
using MaxioAdvancedBilling.Models;
using MaxioAdvancedBilling.Models.Enums;
using MaxioAdvancedBilling.Requests.Customers;
using MaxioAdvancedBilling.Requests.Invoices;
using MaxioAdvancedBilling.Requests.ProductFamilies;
using MaxioAdvancedBilling.Requests.ProductPricePoints;
using MaxioAdvancedBilling.Requests.Products;
using MaxioAdvancedBilling.Requests.SubscriptionComponents;
using MaxioAdvancedBilling.Requests.SubscriptionProducts;
using MaxioAdvancedBilling.Requests.SubscriptionStatus;
using MaxioAdvancedBilling.Requests.Subscriptions;
using Microsoft.eShopWeb.ApplicationCore.Entities;
using Microsoft.eShopWeb.ApplicationCore.Interfaces;
using Microsoft.eShopWeb.PublicApi.Middleware;
using Microsoft.Extensions.Logging;

namespace Microsoft.eShopWeb.PublicApi.Maxio;

public record PlanDto(int Id, string Handle, string Name, string? Description, decimal MonthlyPrice, int BrandId, string Brand);
public record PlansResult(List<PlanDto> Plans, bool Truncated);
public record SubscriptionDto(int Id, string? State, string? PlanHandle, string? PlanName, bool Paid, long? BalanceInCents,
    DateTimeOffset? NextBillingAt, DateTimeOffset? CurrentPeriodEndsAt, DateTimeOffset? CanceledAt);
public record UsageEntryDto(long? Id, string? Quantity, string? Memo, DateTimeOffset? CreatedAt);
public record ComponentUsageDto(int ComponentId, string? Name, string? UnitName, decimal TotalQuantity, List<UsageEntryDto> Usages, bool Truncated);
public record DailyUsageDto(int SubscriptionId, DateOnly Date, List<ComponentUsageDto> Components, bool Truncated);
public record CurrencyPriceDto(int Id, string? Currency, double? Price);

/// <summary>All Maxio-backed behaviour for the subscription endpoints. Maxio is the system of record.</summary>
public class MaxioBilling
{
    private const string FamilyPrefix = "eshop-brand-";
    private const int PageSize = 200;
    private const int MaxPages = 25;
    private static readonly TimeSpan CallBudget = TimeSpan.FromSeconds(100);
    private static Site? _site; // the site's configuration rarely changes; read once per process

    private readonly MaxioAdvancedBillingClient _client;
    private readonly MaxioClaimStore _claims;
    private readonly IReadRepository<CatalogBrand> _brands;
    private readonly ILogger<MaxioBilling> _logger;

    public MaxioBilling(MaxioAdvancedBillingClient client, MaxioClaimStore claims, IReadRepository<CatalogBrand> brands, ILogger<MaxioBilling> logger)
    {
        _client = client;
        _claims = claims;
        _brands = brands;
        _logger = logger;
    }

    // ---------------------------------------------------------------- error boundary

    /// <summary>One catch ladder for every Maxio call: bounds the total time and turns SDK failures into 4xx/5xx with a reason.</summary>
    private async Task<T> Run<T>(Func<CancellationToken, Task<T>> call, CancellationToken ct)
    {
        using var cts = CancellationTokenSource.CreateLinkedTokenSource(ct);
        cts.CancelAfter(CallBudget);
        try
        {
            return await call(cts.Token);
        }
        catch (ApiProblemException) { throw; }
        catch (ResponseDeserializationException ex)
        {
            _logger.LogError(ex, "Maxio returned an unreadable body ({Status})", (int)ex.StatusCode);
            var ok = (int)ex.StatusCode is >= 200 and < 300;
            throw new ApiProblemException(ok ? 502 : Translate((int)ex.StatusCode), ok
                ? "Maxio answered, but the response could not be read; the outcome is unknown."
                : "Maxio rejected the request.", ex);
        }
        catch (ApiException ex)
        {
            var reason = Describe(ex);
            var status = (int)ex.StatusCode;
            _logger.LogWarning("Maxio answered {Status}: {Reason}", status, reason);
            throw new ApiProblemException(Translate(status), reason, ex);
        }
        catch (SdkTimeoutException ex)
        {
            _logger.LogError(ex, "Maxio call timed out");
            throw new ApiProblemException(504, "Maxio did not answer in time; the outcome of a change is unknown.", ex);
        }
        catch (SdkConnectionException ex)
        {
            _logger.LogError(ex, "Maxio unreachable");
            throw new ApiProblemException(502, "Maxio could not be reached; the outcome of a change is unknown.", ex);
        }
        catch (AuthSchemeException ex)
        {
            _logger.LogError(ex, "Maxio credentials rejected");
            throw new ApiProblemException(502, "Billing provider is unavailable.", ex);
        }
        catch (OperationCanceledException) when (!ct.IsCancellationRequested)
        {
            throw new ApiProblemException(504, "The billing provider took too long to answer.");
        }
    }

    // Our own credentials (401/403) and our quota (429) are not the caller's fault.
    private static int Translate(int status) => status switch
    {
        401 or 403 => 502,
        429 => 503,
        >= 400 and < 500 => status,
        _ => 502
    };

    private static string Describe(ApiException ex)
    {
        static string L(ErrorListResponse1 l) => string.Join("; ", l.Errors);
        static string R(RawError r) { var t = r.ReadAsString(); return t.Length > 300 ? t[..300] : t; }
        static string? M(ErrorArrayMapResponse1 m) => m.Errors is null ? null : System.Text.Json.JsonSerializer.Serialize(m.Errors);
        static string Err(ApiError e, Func<string?> typed) => typed() ?? (e.TryGetRawError(out var r) ? R(r) : "Maxio rejected the request.");

        var text = ex switch
        {
            ApiException<CreateSubscriptionError> e => Err(e.Error, () => e.Error.TryGetErrorListResponse1(out var l) ? L(l) : null),
            ApiException<UpdateSubscriptionError> e => Err(e.Error, () => e.Error.TryGetErrorListResponse1(out var l) ? L(l) : null),
            ApiException<PauseSubscriptionError> e => Err(e.Error, () => e.Error.TryGetErrorListResponse1(out var l) ? L(l) : null),
            ApiException<ResumeSubscriptionError> e => Err(e.Error, () => e.Error.TryGetErrorListResponse1(out var l) ? L(l) : null),
            ApiException<ReactivateSubscriptionError> e => Err(e.Error, () => e.Error.TryGetErrorListResponse1(out var l) ? L(l) : null),
            ApiException<MigrateSubscriptionProductError> e => Err(e.Error, () => e.Error.TryGetErrorListResponse1(out var l) ? L(l) : null),
            ApiException<CreateProductError> e => Err(e.Error, () => e.Error.TryGetErrorListResponse1(out var l) ? L(l) : null),
            ApiException<CreateProductFamilyError> e => Err(e.Error, () => e.Error.TryGetErrorListResponse1(out var l) ? L(l) : null),
            ApiException<CreateProductCurrencyPricesError> e => Err(e.Error, () => e.Error.TryGetErrorArrayMapResponse1(out var m) ? M(m) : null),
            ApiException<UpdateProductCurrencyPricesError> e => Err(e.Error, () => e.Error.TryGetErrorArrayMapResponse1(out var m) ? M(m) : null),
            ApiException<CreateCustomerError> e => Err(e.Error, () => null),
            ApiException<CancelSubscriptionError> e => Err(e.Error, () => null),
            ApiException<RawError> e => R(e.Error),
            _ => null
        };
        return string.IsNullOrWhiteSpace(text) ? $"Maxio rejected the request ({(int)ex.StatusCode})." : text;
    }

    private static bool IsStatus(ApiException ex, int status) => (int)ex.StatusCode == status;

    // ---------------------------------------------------------------- plans

    private async Task<Dictionary<int, string>> BrandsAsync(CancellationToken ct)
        => (await _brands.ListAsync(ct)).ToDictionary(b => b.Id, b => b.Brand);

    private static int? BrandIdOfFamily(string? handle)
        => handle is not null && handle.StartsWith(FamilyPrefix, StringComparison.Ordinal)
           && int.TryParse(handle[FamilyPrefix.Length..], NumberStyles.None, CultureInfo.InvariantCulture, out var id) ? id : null;

    /// <summary>The plans this shop offers: live products of an eshop-brand-{id} family whose brand is in the catalog.</summary>
    private async Task<PlansResult> OfferedAsync(CancellationToken ct)
    {
        var brands = await BrandsAsync(ct);
        var plans = new List<PlanDto>();
        var truncated = true;
        for (var page = 1; page <= MaxPages; page++)
        {
            var batch = await _client.Products.ListProducts(new ListProductsRequest { Page = page, PerPage = PageSize }, cancellationToken: ct);
            foreach (var item in batch)
            {
                var p = item.Product;
                var brandId = BrandIdOfFamily(p.ProductFamily?.Handle);
                if (p.ArchivedAt is not null || brandId is null || !brands.TryGetValue(brandId.Value, out var brandName)) continue;
                if (p.Id is null || p.Handle is null) continue;
                plans.Add(new PlanDto(p.Id.Value, p.Handle, p.Name ?? p.Handle, p.Description, (p.PriceInCents ?? 0) / 100m, brandId.Value, brandName));
            }
            if (batch.Count < PageSize) { truncated = false; break; }
        }
        return new PlansResult(plans, truncated);
    }

    public Task<PlansResult> ListPlansAsync(CancellationToken ct) => Run(OfferedAsync, ct);

    private async Task<PlanDto> OfferedByHandleAsync(string? handle, CancellationToken ct)
    {
        if (string.IsNullOrWhiteSpace(handle)) throw new ApiProblemException(400, "A plan handle is required.");
        var offered = await OfferedAsync(ct);
        var plan = offered.Plans.FirstOrDefault(p => string.Equals(p.Handle, handle, StringComparison.Ordinal));
        if (plan is null)
            throw offered.Truncated
                ? new ApiProblemException(422, "The plan list is too large to verify this plan right now.")
                : new ApiProblemException(404, $"'{handle}' is not a plan that can be subscribed to.");
        return plan;
    }

    private async Task<PlanDto> OfferedByIdAsync(int planId, CancellationToken ct)
    {
        var offered = await OfferedAsync(ct);
        return offered.Plans.FirstOrDefault(p => p.Id == planId)
            ?? throw (offered.Truncated
                ? new ApiProblemException(422, "The plan list is too large to verify this plan right now.")
                : new ApiProblemException(404, $"Plan {planId} does not exist."));
    }

    // ---------------------------------------------------------------- customer

    private static string RequireIdentity(string? name)
        => string.IsNullOrWhiteSpace(name) ? throw new ApiProblemException(401, "A signed-in shopper is required.") : name;

    private async Task<Customer?> FindCustomerAsync(string reference, CancellationToken ct)
    {
        try
        {
            return (await _client.Customers.ReadCustomerByReference(new ReadCustomerByReferenceRequest { Reference = reference }, cancellationToken: ct)).Customer;
        }
        catch (ApiException ex) when (IsStatus(ex, 404)) { return null; }
    }

    private async Task<Customer> EnsureCustomerAsync(string reference, CancellationToken ct)
    {
        var found = await FindCustomerAsync(reference, ct);
        if (found is not null) return found;

        if (!reference.Contains('@'))
            throw new ApiProblemException(422, "The signed-in user has no e-mail style user name, so a billing customer cannot be created.");

        await using var claim = await _claims.ClaimAsync($"customer:{reference}", "Your billing profile is being created; try again in a moment.");
        found = await FindCustomerAsync(reference, ct); // someone may have created it while we claimed
        if (found is not null) return found;

        var local = reference[..reference.IndexOf('@')];
        var request = new CreateCustomerOperationRequest
        {
            Body = new CreateCustomerRequest
            {
                Customer = new CreateCustomer
                {
                    FirstName = string.IsNullOrWhiteSpace(local) ? "Shopper" : local,
                    LastName = "Shopper",
                    Email = reference,
                    Reference = reference
                }
            }
        };
        try
        {
            return (await _client.Customers.CreateCustomer(request, cancellationToken: ct)).Customer;
        }
        catch (SdkConnectionException)
        {
            // The write may have landed: settle by re-reading with the reference we sent.
            return await FindCustomerAsync(reference, ct)
                ?? throw new ApiProblemException(502, "Could not confirm the billing profile was created; try again.");
        }
    }

    // ---------------------------------------------------------------- subscription helpers

    private async Task<Subscription> OwnedAsync(string? name, int subscriptionId, CancellationToken ct)
    {
        var reference = RequireIdentity(name);
        var sub = await ReadAsync(subscriptionId, ct);
        if (!string.Equals(sub.Customer?.Reference, reference, StringComparison.OrdinalIgnoreCase))
            throw new ApiProblemException(404, $"Subscription {subscriptionId} was not found.");
        return sub;
    }

    private async Task<Subscription> ReadAsync(int subscriptionId, CancellationToken ct)
    {
        try
        {
            return (await _client.Subscriptions.ReadSubscription(new ReadSubscriptionRequest { SubscriptionId = subscriptionId }, cancellationToken: ct)).Subscription;
        }
        catch (ApiException ex) when (IsStatus(ex, 404))
        {
            throw new ApiProblemException(404, $"Subscription {subscriptionId} was not found.");
        }
    }

    private static string StateOf(Subscription s) => s.State?.ToString() ?? string.Empty;
    private static bool Is(Subscription s, SubscriptionState state) => s.State is { } st && st == state;

    private async Task<bool> IsPaidAsync(Subscription s, CancellationToken ct)
    {
        if (s.BalanceInCents is null or > 0) return false;
        SubscriptionState[] bad = [SubscriptionState.PastDue, SubscriptionState.Unpaid, SubscriptionState.SoftFailure, SubscriptionState.Suspended,
            SubscriptionState.Pending, SubscriptionState.Assessing, SubscriptionState.FailedToCreate];
        if (bad.Any(b => Is(s, b))) return false;

        for (var page = 1; page <= MaxPages; page++)
        {
            var res = await _client.Invoices.ListInvoices(new ListInvoicesRequest
            {
                SubscriptionId = s.Id, Status = InvoiceStatus.Open, Page = page, PerPage = PageSize
            }, cancellationToken: ct);
            foreach (var inv in res.Invoices)
                if (decimal.TryParse(inv.DueAmount, NumberStyles.Number, CultureInfo.InvariantCulture, out var due) && due > 0) return false;
            if (res.Invoices.Count < PageSize) return true;
        }
        return false; // could not see every invoice: do not claim the shopper owes nothing
    }

    private async Task<SubscriptionDto> ToDtoAsync(Subscription s, CancellationToken ct)
        => new(s.Id ?? 0, s.State?.ToString(), s.Product?.Handle, s.Product?.Name, await IsPaidAsync(s, ct), s.BalanceInCents,
            s.NextAssessmentAt, s.CurrentPeriodEndsAt, s.CanceledAt);

    // ---------------------------------------------------------------- shopper features

    public Task<SubscriptionDto> SubscribeAsync(string? name, string? planHandle, CancellationToken ct) => Run(async token =>
    {
        var reference = RequireIdentity(name);
        var plan = await OfferedByHandleAsync(planHandle, token);
        var customer = await EnsureCustomerAsync(reference, token);

        _site ??= (await _client.Sites.ReadSite(cancellationToken: token)).Site;
        var method = _site.RelationshipInvoicingEnabled == true ? CollectionMethod.Remittance : CollectionMethod.Invoice;

        await using var claim = await _claims.ClaimAsync($"subscribe:{reference}:{plan.Handle}", "A subscription to this plan is already being created.");
        var attemptToken = Guid.NewGuid().ToString("N");
        var request = new CreateSubscriptionOperationRequest
        {
            Body = new CreateSubscriptionRequest
            {
                Subscription = new CreateSubscription
                {
                    ProductHandle = plan.Handle,
                    CustomerReference = customer.Reference ?? reference,
                    PaymentCollectionMethod = method,
                    Reference = attemptToken
                }
            }
        };
        Subscription created;
        try
        {
            created = (await _client.Subscriptions.CreateSubscription(request, cancellationToken: token)).Subscription;
        }
        catch (SdkConnectionException)
        {
            // Settle the unknown outcome: look for the subscription carrying our token.
            var all = await _client.Customers.ListCustomerSubscriptions(new ListCustomerSubscriptionsRequest { CustomerId = customer.Id ?? 0 }, cancellationToken: token);
            created = all.Select(a => a.Subscription).FirstOrDefault(s => s.Reference == attemptToken)
                ?? throw new ApiProblemException(502, "Could not confirm the subscription was created; check your subscriptions before retrying.");
        }
        return await ToDtoAsync(created, token);
    }, ct);

    public Task<SubscriptionDto> GetSubscriptionAsync(string? name, int id, CancellationToken ct) => Run(async token =>
        await ToDtoAsync(await OwnedAsync(name, id, token), token), ct);

    private async Task<SubscriptionDto> ChangeAsync(string? name, int id, Func<Subscription, string?> precondition,
        Func<Subscription, CancellationToken, Task<Subscription>> change, Func<Subscription, bool> done, CancellationToken token)
    {
        var current = await OwnedAsync(name, id, token);
        if (precondition(current) is { } refusal) throw new ApiProblemException(409, refusal);

        await using var claim = await _claims.ClaimAsync($"sub:{id}", "Another change to this subscription is in progress.");
        Subscription result;
        try
        {
            result = await change(current, token);
        }
        catch (SdkConnectionException)
        {
            result = await ReadAsync(id, token);
            if (!done(result)) throw new ApiProblemException(502, "Could not confirm whether the change was applied; check the subscription before retrying.");
        }
        return await ToDtoAsync(result, token);
    }

    public Task<SubscriptionDto> PauseAsync(string? name, int id, CancellationToken ct) => Run(token => ChangeAsync(name, id,
        s => Is(s, SubscriptionState.Active) || Is(s, SubscriptionState.Trialing) ? null : $"A subscription in state '{StateOf(s)}' cannot be paused.",
        async (_, t) => (await _client.SubscriptionStatus.PauseSubscription(new PauseSubscriptionRequest { SubscriptionId = id }, cancellationToken: t)).Subscription,
        s => Is(s, SubscriptionState.OnHold), token), ct);

    public Task<SubscriptionDto> ResumeAsync(string? name, int id, CancellationToken ct) => Run(token => ChangeAsync(name, id,
        s => Is(s, SubscriptionState.OnHold) ? null : $"A subscription in state '{StateOf(s)}' is not paused.",
        async (_, t) => (await _client.SubscriptionStatus.ResumeSubscription(new ResumeSubscriptionRequest { SubscriptionId = id }, cancellationToken: t)).Subscription,
        s => !Is(s, SubscriptionState.OnHold), token), ct);

    public Task<SubscriptionDto> CancelAsync(string? name, int id, CancellationToken ct) => Run(token => ChangeAsync(name, id,
        s => Is(s, SubscriptionState.Canceled) ? "The subscription is already cancelled." : null,
        async (_, t) => (await _client.SubscriptionStatus.CancelSubscription(new CancelSubscriptionRequest { SubscriptionId = id }, cancellationToken: t)).Subscription,
        s => Is(s, SubscriptionState.Canceled), token), ct);

    public Task<SubscriptionDto> RestartAsync(string? name, int id, CancellationToken ct) => Run(token => ChangeAsync(name, id,
        s => Is(s, SubscriptionState.Canceled) || Is(s, SubscriptionState.Unpaid) || Is(s, SubscriptionState.TrialEnded) ? null
            : $"A subscription in state '{StateOf(s)}' is not cancelled, so it cannot be restarted.",
        (_, t) => ReactivateAsync(id, t),
        s => Is(s, SubscriptionState.Active) || Is(s, SubscriptionState.Trialing), token), ct);

    private async Task<Subscription> ReactivateAsync(int id, CancellationToken t)
        => (await _client.SubscriptionStatus.ReactivateSubscription(new ReactivateSubscriptionOperationRequest
        {
            SubscriptionId = id,
            Body = new ReactivateSubscriptionRequest { PreserveBalance = true }
        }, cancellationToken: t)).Subscription;

    public Task<SubscriptionDto> SwitchAsync(string? name, int id, string? planHandle, CancellationToken ct) => Run(async token =>
    {
        var plan = await OfferedByHandleAsync(planHandle, token);
        return await ChangeAsync(name, id,
            s => s.Product?.Handle == plan.Handle && (Is(s, SubscriptionState.Active) || Is(s, SubscriptionState.Trialing))
                ? "The subscription is already on that plan." : null,
            async (s, t) =>
            {
                var wasInactive = Is(s, SubscriptionState.Canceled) || Is(s, SubscriptionState.Unpaid) || Is(s, SubscriptionState.TrialEnded);
                if (Is(s, SubscriptionState.Active) || Is(s, SubscriptionState.Trialing))
                {
                    await _client.SubscriptionProducts.MigrateSubscriptionProduct(new MigrateSubscriptionProductRequest
                    {
                        SubscriptionId = id,
                        Body = new SubscriptionProductMigrationRequest { Migration = new SubscriptionProductMigration { ProductHandle = plan.Handle } }
                    }, cancellationToken: t);
                }
                else
                {
                    await _client.Subscriptions.UpdateSubscription(new UpdateSubscriptionOperationRequest
                    {
                        SubscriptionId = id,
                        Body = new UpdateSubscriptionRequest { Subscription = new UpdateSubscription { ProductHandle = plan.Handle } }
                    }, cancellationToken: t);
                    if (wasInactive) await ReactivateAsync(id, t);
                }
                var check = await ReadAsync(id, t);
                if (check.Product?.Handle != plan.Handle)
                    throw new ApiProblemException(409, "Maxio did not move the subscription to the requested plan.");
                if (wasInactive && !(Is(check, SubscriptionState.Active) || Is(check, SubscriptionState.Trialing)))
                    throw new ApiProblemException(409, $"The plan was changed but the subscription is '{StateOf(check)}', not active.");
                return check;
            },
            s => s.Product?.Handle == plan.Handle, token);
    }, ct);

    public Task<DailyUsageDto> UsageAsync(string? name, int id, DateOnly date, CancellationToken ct) => Run(async token =>
    {
        await OwnedAsync(name, id, token);
        var components = await _client.SubscriptionComponents.ListSubscriptionComponents(new ListSubscriptionComponentsRequest { SubscriptionId = id }, cancellationToken: token);
        var since = new DateTimeOffset(date.ToDateTime(TimeOnly.MinValue), TimeSpan.Zero);
        var until = since.AddDays(1);
        var result = new List<ComponentUsageDto>();
        var anyTruncated = false;

        foreach (var c in components.Select(x => x.Component))
        {
            if (c.ComponentId is null) continue;
            var isUsage = c.Kind is { } k && (k == ComponentKind.MeteredComponent || k == ComponentKind.PrepaidUsageComponent);
            if (!isUsage) continue;

            var entries = new List<UsageEntryDto>();
            decimal total = 0;
            var truncated = true;
            for (var page = 1; page <= MaxPages; page++)
            {
                var batch = await _client.SubscriptionComponents.ListUsages(new ListUsagesRequest
                {
                    SubscriptionIdOrReference = id,
                    ComponentId = c.ComponentId.Value,
                    SinceDate = since,
                    UntilDate = until,
                    Page = page,
                    PerPage = PageSize
                }, cancellationToken: token);
                foreach (var u in batch.Select(b => b.Usage))
                {
                    // until_date is inclusive of midnight, so keep only usages dated on the day itself (site time).
                    if (u.CreatedAt is null || DateOnly.FromDateTime(u.CreatedAt.Value.DateTime) != date) continue;
                    var q = QuantityText(u.Quantity);
                    if (decimal.TryParse(q, NumberStyles.Number, CultureInfo.InvariantCulture, out var n)) total += n;
                    entries.Add(new UsageEntryDto(u.Id, q, u.Memo, u.CreatedAt));
                }
                if (batch.Count < PageSize) { truncated = false; break; }
            }
            anyTruncated |= truncated;
            result.Add(new ComponentUsageDto(c.ComponentId.Value, c.Name, c.UnitName, total, entries, truncated));
        }
        return new DailyUsageDto(id, date, result, anyTruncated);
    }, ct);

    private static string? QuantityText(MaxioAdvancedBilling.Models.AnyOf.Quantity1? q)
        => q is null ? null : q.TryGetString(out var s) ? s : q.TryGetInt(out var i) ? i.ToString(CultureInfo.InvariantCulture) : null;

    // ---------------------------------------------------------------- staff features

    private static readonly Regex NonSlug = new("[^a-z0-9]+", RegexOptions.Compiled);

    public Task<PlanDto> CreatePlanAsync(string? name, decimal? monthlyPrice, string? brand, CancellationToken ct) => Run(async token =>
    {
        if (string.IsNullOrWhiteSpace(name)) throw new ApiProblemException(400, "A plan name is required.");
        if (monthlyPrice is null or <= 0) throw new ApiProblemException(400, "The monthly price must be greater than zero.");
        var cents = monthlyPrice.Value * 100m;
        if (cents != decimal.Truncate(cents)) throw new ApiProblemException(400, "The monthly price can have at most two decimals.");
        if (string.IsNullOrWhiteSpace(brand)) throw new ApiProblemException(400, "A brand is required.");

        var brands = await BrandsAsync(token);
        int brandId;
        if (int.TryParse(brand, NumberStyles.None, CultureInfo.InvariantCulture, out var asId) && brands.ContainsKey(asId)) brandId = asId;
        else
        {
            var match = brands.Where(b => string.Equals(b.Value, brand.Trim(), StringComparison.OrdinalIgnoreCase)).Select(b => (int?)b.Key).FirstOrDefault();
            brandId = match ?? throw new ApiProblemException(422, $"'{brand}' is not a brand in the shop's catalog.");
        }

        var slug = NonSlug.Replace(name.Trim().ToLowerInvariant(), "-").Trim('-');
        if (slug.Length == 0) throw new ApiProblemException(400, "The plan name must contain letters or digits.");
        var handle = $"eshop-b{brandId}-{slug}";

        await using var claim = await _claims.ClaimAsync($"plan:{brandId}:{slug}", "A plan with this name is already being created.");

        if (await FindProductByHandleAsync(handle, token) is not null)
            throw new ApiProblemException(409, $"A plan named '{name}' already exists for brand '{brands[brandId]}'.");

        var familyId = await EnsureFamilyAsync(brandId, brands[brandId], token);
        var request = new CreateProductRequest
        {
            ProductFamilyId = familyId.ToString(CultureInfo.InvariantCulture),
            Body = new CreateOrUpdateProductRequest
            {
                Product = new CreateOrUpdateProduct
                {
                    Name = name.Trim(),
                    Description = name.Trim(),
                    PriceInCents = (long)cents,
                    Interval = 1,
                    IntervalUnit = IntervalUnit.Month,
                    Handle = handle,
                    RequireCreditCard = false
                }
            }
        };
        Product product;
        try
        {
            product = (await _client.Products.CreateProduct(request, cancellationToken: token)).Product;
        }
        catch (SdkConnectionException)
        {
            product = await FindProductByHandleAsync(handle, token)
                ?? throw new ApiProblemException(502, "Could not confirm the plan was created; check the plan list before retrying.");
        }
        return new PlanDto(product.Id ?? 0, product.Handle ?? handle, product.Name ?? name, product.Description, (product.PriceInCents ?? 0) / 100m, brandId, brands[brandId]);
    }, ct);

    private async Task<Product?> FindProductByHandleAsync(string handle, CancellationToken ct)
    {
        try { return (await _client.Products.ReadProductByHandle(new ReadProductByHandleRequest { ApiHandle = handle }, cancellationToken: ct)).Product; }
        catch (ApiException ex) when (IsStatus(ex, 404)) { return null; }
    }

    private async Task<int> EnsureFamilyAsync(int brandId, string brandName, CancellationToken ct)
    {
        var handle = FamilyPrefix + brandId.ToString(CultureInfo.InvariantCulture);
        async Task<int?> Find() => (await _client.ProductFamilies.ListProductFamilies(new ListProductFamiliesRequest(), cancellationToken: ct))
            .Select(f => f.ProductFamily).FirstOrDefault(f => f.Handle == handle)?.Id;

        if (await Find() is { } existing) return existing;
        try
        {
            var created = await _client.ProductFamilies.CreateProductFamily(new CreateProductFamilyOperationRequest
            {
                Body = new CreateProductFamilyRequest { ProductFamily = new CreateProductFamily { Name = brandName, Handle = handle } }
            }, cancellationToken: ct);
            return created.ProductFamily.Id ?? throw new ApiProblemException(502, "Maxio created the product family without an id.");
        }
        catch (Exception ex) when (ex is SdkConnectionException || (ex is ApiException<CreateProductFamilyError> api && IsStatus(api, 422)))
        {
            // Unknown outcome, or the handle already exists (a concurrent creator): re-read by handle.
            var again = await Find();
            if (again is null) throw;
            return again.Value;
        }
    }

    public Task<List<CurrencyPriceDto>> SetCurrencyPriceAsync(int planId, string? currency, decimal? price, CancellationToken ct) => Run(async token =>
    {
        if (string.IsNullOrWhiteSpace(currency)) throw new ApiProblemException(400, "A currency is required.");
        if (price is null or <= 0) throw new ApiProblemException(400, "The price must be greater than zero.");
        currency = currency.Trim().ToUpperInvariant();

        await OfferedByIdAsync(planId, token);
        _site = (await _client.Sites.ReadSite(cancellationToken: token)).Site;
        if (string.Equals(_site.Currency, currency, StringComparison.OrdinalIgnoreCase))
            throw new ApiProblemException(422, $"{currency} is the shop's main currency; its price is the plan's monthly price.");
        // Whether the currency is defined on the site is Maxio's call: its 422 reason is passed through.

        await using var claim = await _claims.ClaimAsync($"currency:{planId}:{currency}", "A price for this currency is already being set.");

        var product = (await _client.Products.ReadProduct(new ReadProductRequest { ProductId = planId }, cancellationToken: token)).Product;
        var pricePointId = product.DefaultProductPricePointId ?? throw new ApiProblemException(422, "The plan has no default price point.");
        var point = (await _client.ProductPricePoints.ReadProductPricePoint(new ReadProductPricePointRequest
        {
            ProductId = planId, PricePointId = pricePointId, CurrencyPrices = true
        }, cancellationToken: token)).PricePoint;

        var existing = point.CurrencyPrices?.FirstOrDefault(c => string.Equals(c.Currency, currency, StringComparison.OrdinalIgnoreCase));
        IReadOnlyList<CurrencyPrice> prices;
        if (existing?.Id is { } existingId)
        {
            prices = await UpdatePriceAsync(pricePointId, existingId, price.Value, token);
        }
        else
        {
            prices = (await _client.ProductPricePoints.CreateProductCurrencyPrices(new CreateProductCurrencyPricesOperationRequest
            {
                ProductPricePointId = pricePointId,
                Body = new CreateProductCurrencyPricesRequest
                {
                    CurrencyPrices = [new CreateProductCurrencyPrice { Currency = currency, Price = (int)Math.Round(price.Value), Role = CurrencyPriceRole.Baseline }]
                }
            }, cancellationToken: token)).CurrencyPrices;
            var created = prices.FirstOrDefault(c => string.Equals(c.Currency, currency, StringComparison.OrdinalIgnoreCase));
            // The create model only carries whole numbers; set the exact amount afterwards.
            if (created?.Id is { } createdId && price.Value != Math.Round(price.Value))
                prices = await UpdatePriceAsync(pricePointId, createdId, price.Value, token);
        }
        return prices.Select(c => new CurrencyPriceDto(c.Id ?? 0, c.Currency, c.Price)).ToList();
    }, ct);

    private async Task<IReadOnlyList<CurrencyPrice>> UpdatePriceAsync(int pricePointId, int currencyPriceId, decimal price, CancellationToken ct)
        => (await _client.ProductPricePoints.UpdateProductCurrencyPrices(new UpdateProductCurrencyPricesRequest
        {
            ProductPricePointId = pricePointId,
            Body = new UpdateCurrencyPricesRequest { CurrencyPrices = [new UpdateCurrencyPrice { Id = currencyPriceId, Price = (double)price }] }
        }, cancellationToken: ct)).CurrencyPrices;

    public Task<SubscriptionDto> SetNextBillingDateAsync(int id, DateOnly? date, CancellationToken ct) => Run(async token =>
    {
        if (date is null) throw new ApiProblemException(400, "A date is required.");
        var current = await ReadAsync(id, token);
        if (!(Is(current, SubscriptionState.Active) || Is(current, SubscriptionState.Trialing) || Is(current, SubscriptionState.PastDue)))
            throw new ApiProblemException(409, $"A subscription in state '{StateOf(current)}' is not billed, so it has no next billing date.");

        var offset = current.CurrentPeriodEndsAt?.Offset ?? current.NextAssessmentAt?.Offset ?? TimeSpan.Zero;
        var today = DateOnly.FromDateTime(DateTimeOffset.UtcNow.ToOffset(offset).DateTime);
        if (date <= today) throw new ApiProblemException(422, "The next billing date must be in the future.");

        // Noon in the subscription's own offset, so the day cannot slip across a time-zone boundary.
        var at = new DateTimeOffset(date.Value.ToDateTime(new TimeOnly(12, 0)), offset);

        await using var claim = await _claims.ClaimAsync($"sub:{id}", "Another change to this subscription is in progress.");
        try
        {
            await _client.Subscriptions.UpdateSubscription(new UpdateSubscriptionOperationRequest
            {
                SubscriptionId = id,
                Body = new UpdateSubscriptionRequest { Subscription = new UpdateSubscription { NextBillingAt = at } }
            }, cancellationToken: token);
        }
        catch (SdkConnectionException) { /* settled by the re-read below */ }

        var updated = await ReadAsync(id, token);
        var landed = (updated.NextAssessmentAt is { } n && DateOnly.FromDateTime(n.DateTime) == date)
                     || (updated.CurrentPeriodEndsAt is { } e && DateOnly.FromDateTime(e.DateTime) == date);
        if (!landed) throw new ApiProblemException(409, "Maxio did not apply the requested billing date.");
        return await ToDtoAsync(updated, token);
    }, ct);
}
