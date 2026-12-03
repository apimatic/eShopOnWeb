using System;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;
using System.Net;
using System.Threading;
using System.Threading.Tasks;
using MaxioAdvancedBilling;
using MaxioAdvancedBilling.Core.Exceptions;
using MaxioAdvancedBilling.Core.ErrorResponse;
using MaxioAdvancedBilling.Errors;
using MaxioAdvancedBilling.Models;
using MaxioAdvancedBilling.Models.AnyOf;
using MaxioAdvancedBilling.Models.Enums;
using MaxioAdvancedBilling.Requests.Customers;
using MaxioAdvancedBilling.Requests.Invoices;
using MaxioAdvancedBilling.Requests.ProductFamilies;
using MaxioAdvancedBilling.Requests.ProductPricePoints;
using MaxioAdvancedBilling.Requests.Products;
using MaxioAdvancedBilling.Requests.SubscriptionComponents;
using MaxioAdvancedBilling.Requests.SubscriptionProducts;
using MaxioAdvancedBilling.Requests.Subscriptions;
using MaxioAdvancedBilling.Requests.SubscriptionStatus;
using Microsoft.eShopWeb.ApplicationCore.Entities;
using Microsoft.eShopWeb.ApplicationCore.Interfaces;
using Microsoft.Extensions.Logging;

namespace Microsoft.eShopWeb.PublicApi.Maxio;

public record PlanDto(int Id, string Handle, string Name, string? Description, long PriceInCents, decimal Price,
    int? Interval, string? IntervalUnit, string? Brand);

public record PlansResult(IReadOnlyList<PlanDto> Plans, bool Truncated);

public record SubscriptionDto(int Id, string State, string? PlanHandle, string? PlanName, bool Paid,
    long BalanceInCents, DateTimeOffset? CurrentPeriodEndsAt, DateTimeOffset? NextAssessmentAt, DateTimeOffset? CanceledAt);

public record UsageComponentDto(int ComponentId, string? Name, string? UnitName, decimal TotalQuantity,
    IReadOnlyList<UsageEntryDto> Entries, bool Truncated);

public record UsageEntryDto(long? Id, string? Quantity, string? Memo, DateTimeOffset? CreatedAt);

public record UsageDayDto(int SubscriptionId, string Date, IReadOnlyList<UsageComponentDto> Components, bool Truncated);

public record CurrencyPriceDto(string? Currency, double? Price, string? FormattedPrice, string? Role);

/// <summary>
/// All calls to Maxio (the billing system of record) go through here. SDK failures are translated
/// into <see cref="BillingException"/> with a caller-safe status and reason.
/// </summary>
public class MaxioBillingService
{
    private const int PerPage = 200;
    private const int MaxPages = 25;
    private const string FamilyHandlePrefix = "eshop-brand-";

    private readonly MaxioAdvancedBillingClient _client;
    private readonly IReadRepository<CatalogBrand> _brands;
    private readonly ILogger<MaxioBillingService> _logger;

    public MaxioBillingService(MaxioAdvancedBillingClient client, IReadRepository<CatalogBrand> brands,
        ILogger<MaxioBillingService> logger)
    {
        _client = client;
        _brands = brands;
        _logger = logger;
    }

    // ---------------------------------------------------------------- error boundary

    private static string Join(IEnumerable<string>? errors) => string.Join("; ", errors ?? Array.Empty<string>());

    private BillingException Map(HttpStatusCode status, string? reason, Exception inner)
    {
        var code = (int)status;
        _logger.LogWarning("Maxio answered {Status}: {Reason}", code, reason);
        return code switch
        {
            404 => new BillingException(404, reason ?? "Not found.", inner),
            400 or 409 or 422 => new BillingException(code == 400 ? 422 : code, reason ?? "Maxio refused the request.", inner),
            429 => new BillingException(503, "Billing system is busy, try again later.", inner),
            _ => new BillingException(502, "The billing system could not process the request.", inner)
        };
    }

    private async Task<T> Call<T, TErr>(Func<Task<T>> call, Func<TErr, string?> describe) where TErr : ApiError
    {
        try
        {
            return await call();
        }
        catch (ApiException<TErr> ex)
        {
            throw Map(ex.StatusCode, describe(ex.Error) ?? RawText(ex.Error), ex);
        }
        catch (ApiException<RawError> ex)
        {
            throw Map(ex.StatusCode, SafeRaw(ex.Error), ex);
        }
        catch (ResponseDeserializationException ex)
        {
            _logger.LogError(ex, "Unreadable Maxio response");
            throw new BillingException(502, "The billing system returned a response that could not be processed.", ex);
        }
        catch (SdkTimeoutException ex)
        {
            _logger.LogError(ex, "Maxio timed out");
            throw new BillingException(504, "The billing system did not answer in time.", ex);
        }
        catch (SdkConnectionException ex)
        {
            _logger.LogError(ex, "Maxio unreachable");
            throw new BillingException(502, "The billing system is unreachable.", ex);
        }
        catch (AuthSchemeException ex)
        {
            _logger.LogError(ex, "Maxio credentials rejected");
            throw new BillingException(502, "The billing system is not available.", ex);
        }
    }

    private static string? RawText(ApiError e) => e.TryGetRawError(out var raw) ? SafeRaw(raw) : null;

    private static string? SafeRaw(RawError raw)
    {
        try
        {
            var s = raw.ReadAsString();
            return string.IsNullOrWhiteSpace(s) || s.Length > 300 || s.TrimStart().StartsWith("<") ? null : s;
        }
        catch
        {
            return null;
        }
    }

    // Raw (Case B) operations
    private Task<T> CallRaw<T>(Func<Task<T>> call) => Call<T, ApiError>(call, _ => null);

    private async Task<T?> TryRead<T>(Func<Task<T>> call) where T : class
    {
        try
        {
            return await call();
        }
        catch (ApiException<RawError> ex) when (ex.StatusCode == HttpStatusCode.NotFound)
        {
            return null;
        }
        catch (ApiException<RawError> ex)
        {
            throw Map(ex.StatusCode, SafeRaw(ex.Error), ex);
        }
        catch (ResponseDeserializationException ex)
        {
            throw new BillingException(502, "The billing system returned a response that could not be processed.", ex);
        }
        catch (SdkTimeoutException ex)
        {
            throw new BillingException(504, "The billing system did not answer in time.", ex);
        }
        catch (SdkConnectionException ex)
        {
            throw new BillingException(502, "The billing system is unreachable.", ex);
        }
        catch (AuthSchemeException ex)
        {
            throw new BillingException(502, "The billing system is not available.", ex);
        }
    }

    // ---------------------------------------------------------------- plans

    private async Task<(List<Product> Products, bool Truncated)> LoadProducts(CancellationToken ct)
    {
        var all = new List<Product>();
        for (var page = 1; page <= MaxPages; page++)
        {
            var batch = await CallRaw(() => _client.Products.ListProducts(
                new ListProductsRequest { Page = page, PerPage = PerPage }, cancellationToken: ct));
            all.AddRange(batch.Select(b => b.Product).Where(p => p != null && p.ArchivedAt == null && !string.IsNullOrWhiteSpace(p.Handle))!);
            if (batch.Count < PerPage) return (all, false);
        }
        return (all, true);
    }

    private static PlanDto ToDto(Product p) => new(
        p.Id ?? 0, p.Handle ?? "", p.Name ?? "", p.Description, p.PriceInCents ?? 0,
        (p.PriceInCents ?? 0) / 100m, p.Interval, p.IntervalUnit?.Value, p.ProductFamily?.Name);

    public async Task<PlansResult> ListPlans(CancellationToken ct)
    {
        var (products, truncated) = await LoadProducts(ct);
        return new PlansResult(products.Select(ToDto).ToList(), truncated);
    }

    private async Task<Product> RequireOfferedPlan(string? handle, CancellationToken ct)
    {
        if (string.IsNullOrWhiteSpace(handle))
            throw new BillingException(400, "A plan handle is required.");
        var (products, truncated) = await LoadProducts(ct);
        var match = products.FirstOrDefault(p => string.Equals(p.Handle, handle.Trim(), StringComparison.Ordinal));
        if (match == null)
        {
            if (truncated) throw new BillingException(502, "The plan list is incomplete, try again later.");
            throw new BillingException(404, $"Plan '{handle}' is not available.");
        }
        return match;
    }

    // ---------------------------------------------------------------- customers & ownership

    private async Task<Customer> EnsureCustomer(string user, CancellationToken ct)
    {
        var existing = await TryRead(() => _client.Customers.ReadCustomerByReference(
            new ReadCustomerByReferenceRequest { Reference = user }, cancellationToken: ct));
        if (existing?.Customer?.Id != null) return existing.Customer;

        var at = user.IndexOf('@');
        if (at <= 0 || at == user.Length - 1)
            throw new BillingException(400, "Your account has no e-mail address, so a billing customer cannot be created.");
        var local = user[..at];
        try
        {
            var created = await Call<CustomerResponse, CreateCustomerError>(
                () => _client.Customers.CreateCustomer(new CreateCustomerOperationRequest
                {
                    Body = new CreateCustomerRequest
                    {
                        Customer = new CreateCustomer { FirstName = local, LastName = local, Email = user, Reference = user }
                    }
                }, cancellationToken: ct),
                e => e.TryGetCustomerErrorResponse1(out var b) ? b.ToString() : null);
            return created.Customer;
        }
        catch (Exception ex) when (ex is BillingException or SdkConnectionException)
        {
            // Ambiguous outcome or a concurrent create: settle by re-reading with the reference we sent.
            var again = await TryRead(() => _client.Customers.ReadCustomerByReference(
                new ReadCustomerByReferenceRequest { Reference = user }, cancellationToken: ct));
            if (again?.Customer?.Id != null) return again.Customer;
            throw;
        }
    }

    /// <summary>Reads a subscription and answers 404 unless it belongs to the caller.</summary>
    private async Task<Subscription> ReadOwned(string user, int subscriptionId, CancellationToken ct)
    {
        var s = await ReadAny(subscriptionId, ct);
        if (!string.Equals(s.Customer?.Reference, user, StringComparison.Ordinal))
            throw new BillingException(404, "Subscription not found.");
        return s;
    }

    private async Task<Subscription> ReadAny(int subscriptionId, CancellationToken ct)
    {
        var r = await TryRead(() => _client.Subscriptions.ReadSubscription(
            new ReadSubscriptionRequest { SubscriptionId = subscriptionId }, cancellationToken: ct));
        return r?.Subscription ?? throw new BillingException(404, "Subscription not found.");
    }

    // ---------------------------------------------------------------- subscriptions

    public async Task<SubscriptionDto> Subscribe(string user, string? planHandle, CancellationToken ct)
    {
        var plan = await RequireOfferedPlan(planHandle, ct);
        var customer = await EnsureCustomer(user, ct);
        var site = await CallRaw(() => _client.Sites.ReadSite(cancellationToken: ct));
        var method = site.Site.RelationshipInvoicingEnabled == true ? CollectionMethod.Remittance : CollectionMethod.Invoice;
        var reference = $"{user}|{plan.Handle}|{Guid.NewGuid():N}";

        try
        {
            var created = await Call<SubscriptionResponse, CreateSubscriptionError>(
                () => _client.Subscriptions.CreateSubscription(new CreateSubscriptionOperationRequest
                {
                    Body = new CreateSubscriptionRequest
                    {
                        Subscription = new CreateSubscription
                        {
                            ProductHandle = plan.Handle,
                            CustomerId = customer.Id,
                            PaymentCollectionMethod = method,
                            Reference = reference
                        }
                    }
                }, cancellationToken: ct),
                e => e.TryGetErrorListResponse1(out var b) ? Join(b.Errors) : null);
            _logger.LogInformation("Subscribed {User} to {Plan}: subscription {Id}", user, plan.Handle, created.Subscription?.Id);
            return await ToSubscriptionDto(created.Subscription!, ct);
        }
        catch (BillingException ex) when (ex.InnerException is SdkConnectionException)
        {
            // Unknown outcome: look the subscription up by the reference we sent.
            var found = await TryFind(reference, ct);
            if (found != null) return await ToSubscriptionDto(found, ct);
            throw new BillingException(504, "The outcome of the subscription request is unknown; check your subscriptions before retrying.", ex);
        }
    }

    private async Task<Subscription?> TryFind(string reference, CancellationToken ct)
    {
        try
        {
            var r = await _client.Subscriptions.FindSubscription(new FindSubscriptionRequest { Reference = reference }, cancellationToken: ct);
            return r.Subscription;
        }
        catch (Exception)
        {
            return null;
        }
    }

    public async Task<SubscriptionDto> GetSubscription(string user, int id, CancellationToken ct)
        => await ToSubscriptionDto(await ReadOwned(user, id, ct), ct);

    /// <summary>paid = nothing owed: zero balance and no open invoice with an amount due.</summary>
    private async Task<bool> IsPaid(Subscription s, CancellationToken ct)
    {
        if (s.BalanceInCents == null)
            throw new BillingException(502, "The billing system did not report a balance for this subscription.");
        if (s.BalanceInCents != 0) return false;

        for (var page = 1; page <= 5; page++)
        {
            var invoices = await CallRaw(() => _client.Invoices.ListInvoices(new ListInvoicesRequest
            {
                SubscriptionId = s.Id,
                Status = InvoiceStatus.Open,
                Page = page,
                PerPage = PerPage
            }, cancellationToken: ct));
            foreach (var inv in invoices.Invoices)
            {
                if (!decimal.TryParse(inv.DueAmount, NumberStyles.Any, CultureInfo.InvariantCulture, out var due) || due > 0)
                    return false;
            }
            if (invoices.Invoices.Count < PerPage) return true;
        }
        return false; // could not prove nothing is owed
    }

    private async Task<SubscriptionDto> ToSubscriptionDto(Subscription s, CancellationToken ct)
    {
        var paid = await IsPaid(s, ct);
        return new SubscriptionDto(s.Id ?? 0, s.State?.Value ?? "", s.Product?.Handle, s.Product?.Name, paid,
            s.BalanceInCents ?? 0, s.CurrentPeriodEndsAt, s.NextAssessmentAt, s.CanceledAt);
    }

    private static bool Is(Subscription s, params SubscriptionState[] states) => states.Any(x => s.State == x);

    /// <summary>Runs a state-changing write; on a lost connection, re-reads to see if the target state was reached.</summary>
    private async Task<SubscriptionDto> Change(string user, int id, string verb, Func<Subscription, bool> reached,
        Func<Subscription, Task> write, Func<Subscription, string?> refuse, CancellationToken ct)
    {
        var current = await ReadOwned(user, id, ct);
        var why = refuse(current);
        if (why != null) throw new BillingException(409, why);
        try
        {
            await write(current);
        }
        catch (BillingException ex) when (ex.InnerException is SdkConnectionException)
        {
            var again = await ReadAny(id, ct);
            if (!reached(again))
                throw new BillingException(504, $"The outcome of the {verb} request is unknown; check the subscription before retrying.", ex);
        }
        var after = await ReadAny(id, ct);
        _logger.LogInformation("{Verb} subscription {Id} for {User}: now {State}", verb, id, user, after.State?.Value);
        return await ToSubscriptionDto(after, ct);
    }

    public Task<SubscriptionDto> Pause(string user, int id, CancellationToken ct) =>
        Change(user, id, "pause", s => Is(s, SubscriptionState.OnHold),
            async s => await Call<SubscriptionResponse, PauseSubscriptionError>(
                () => _client.SubscriptionStatus.PauseSubscription(new PauseSubscriptionRequest
                {
                    SubscriptionId = id,
                    Body = new PauseRequest { Hold = new AutoResume() }
                }, cancellationToken: ct),
                e => e.TryGetErrorListResponse1(out var b) ? Join(b.Errors) : null),
            s => Is(s, SubscriptionState.OnHold) ? "The subscription is already paused."
                : Is(s, SubscriptionState.Active, SubscriptionState.Trialing, SubscriptionState.PastDue) ? null
                : $"A subscription that is {s.State?.Value} cannot be paused.", ct);

    public Task<SubscriptionDto> Resume(string user, int id, CancellationToken ct) =>
        Change(user, id, "resume", s => !Is(s, SubscriptionState.OnHold),
            async s => await Call<SubscriptionResponse, ResumeSubscriptionError>(
                () => _client.SubscriptionStatus.ResumeSubscription(new ResumeSubscriptionRequest { SubscriptionId = id }, cancellationToken: ct),
                e => e.TryGetErrorListResponse1(out var b) ? Join(b.Errors) : null),
            s => Is(s, SubscriptionState.OnHold) ? null : "Only a paused subscription can be resumed.", ct);

    public Task<SubscriptionDto> Cancel(string user, int id, CancellationToken ct) =>
        Change(user, id, "cancel", s => Is(s, SubscriptionState.Canceled),
            async s => await Call<SubscriptionResponse, CancelSubscriptionError>(
                () => _client.SubscriptionStatus.CancelSubscription(new CancelSubscriptionRequest { SubscriptionId = id }, cancellationToken: ct),
                e => e.Match(
                    onNoContent: _ => "Subscription not found.",
                    onCancelSubscriptionErrorResponse: b => b.ToString(),
                    otherwise: raw => SafeRaw(raw))),
            s => Is(s, SubscriptionState.Canceled) ? "The subscription is already cancelled." : null, ct);

    public Task<SubscriptionDto> Restart(string user, int id, CancellationToken ct) =>
        Change(user, id, "restart", s => !Is(s, SubscriptionState.Canceled),
            async s => await Call<SubscriptionResponse, ReactivateSubscriptionError>(
                () => _client.SubscriptionStatus.ReactivateSubscription(new ReactivateSubscriptionOperationRequest
                {
                    SubscriptionId = id,
                    Body = new ReactivateSubscriptionRequest { PreserveBalance = true, Resume = MaxioAdvancedBilling.Models.AnyOf.Resume.Bool(true) }
                }, cancellationToken: ct),
                e => e.TryGetErrorListResponse1(out var b) ? Join(b.Errors) : null),
            s => Is(s, SubscriptionState.Canceled) ? null : "Only a cancelled subscription can be restarted.", ct);

    public async Task<SubscriptionDto> Switch(string user, int id, string? newHandle, CancellationToken ct)
    {
        var target = await RequireOfferedPlan(newHandle, ct);
        return await Change(user, id, "switch", s => s.Product?.Handle == target.Handle,
            async s =>
            {
                if (Is(s, SubscriptionState.Active, SubscriptionState.Trialing))
                {
                    await Call<SubscriptionResponse, MigrateSubscriptionProductError>(
                        () => _client.SubscriptionProducts.MigrateSubscriptionProduct(new MigrateSubscriptionProductRequest
                        {
                            SubscriptionId = id,
                            Body = new SubscriptionProductMigrationRequest
                            {
                                Migration = new SubscriptionProductMigration { ProductHandle = target.Handle, PreservePeriod = true }
                            }
                        }, cancellationToken: ct),
                        e => e.TryGetErrorListResponse1(out var b) ? Join(b.Errors) : null);
                }
                else
                {
                    await Call<SubscriptionResponse, UpdateSubscriptionError>(
                        () => _client.Subscriptions.UpdateSubscription(new UpdateSubscriptionOperationRequest
                        {
                            SubscriptionId = id,
                            Body = new UpdateSubscriptionRequest
                            {
                                Subscription = new UpdateSubscription { ProductHandle = target.Handle }
                            }
                        }, cancellationToken: ct),
                        e => e.TryGetErrorListResponse1(out var b) ? Join(b.Errors) : null);
                }
            },
            s => s.Product?.Handle == target.Handle ? "The subscription is already on that plan." : null, ct);
    }

    // ---------------------------------------------------------------- usage

    public async Task<UsageDayDto> UsageForDay(string user, int id, DateOnly date, CancellationToken ct)
    {
        await ReadOwned(user, id, ct);
        var comps = await CallRaw(() => _client.SubscriptionComponents.ListSubscriptionComponents(
            new ListSubscriptionComponentsRequest { SubscriptionId = id }, cancellationToken: ct));

        // Fetch a window one day wider on each side, then keep only entries created on the requested calendar day
        // (in the offset Maxio reports them in), so site time-zone edges and boundary semantics cannot leak other days in.
        var since = new DateTimeOffset(date.ToDateTime(TimeOnly.MinValue), TimeSpan.Zero).AddDays(-1);
        var until = since.AddDays(3);
        var result = new List<UsageComponentDto>();
        var anyTruncated = false;

        foreach (var c in comps.Select(x => x.Component)
                     .Where(c => c?.ComponentId != null && c.Kind == ComponentKind.MeteredComponent && c.ArchivedAt == null))
        {
            var entries = new List<UsageEntryDto>();
            decimal total = 0;
            var truncated = true;
            for (var page = 1; page <= MaxPages; page++)
            {
                var batch = await CallRaw(() => _client.SubscriptionComponents.ListUsages(new ListUsagesRequest
                {
                    SubscriptionIdOrReference = SubscriptionIdOrReference.Int(id),
                    ComponentId = ComponentIdModel.Int(c!.ComponentId!.Value),
                    SinceDate = since,
                    UntilDate = until,
                    Page = page,
                    PerPage = PerPage
                }, cancellationToken: ct));
                foreach (var u in batch.Select(b => b.Usage))
                {
                    if (u.CreatedAt == null || DateOnly.FromDateTime(u.CreatedAt.Value.DateTime) != date) continue;
                    var q = u.Quantity?.Match(s => s, i => i.ToString(CultureInfo.InvariantCulture), _ => null);
                    if (decimal.TryParse(q, NumberStyles.Any, CultureInfo.InvariantCulture, out var n)) total += n;
                    entries.Add(new UsageEntryDto(u.Id, q, u.Memo, u.CreatedAt));
                }
                if (batch.Count < PerPage) { truncated = false; break; }
            }
            anyTruncated |= truncated;
            result.Add(new UsageComponentDto(c!.ComponentId!.Value, c.Name, c.UnitName, total, entries, truncated));
        }
        return new UsageDayDto(id, date.ToString("yyyy-MM-dd", CultureInfo.InvariantCulture), result, anyTruncated);
    }

    // ---------------------------------------------------------------- staff

    private static string Slug(string name)
    {
        var chars = name.Trim().ToLowerInvariant().Select(ch => char.IsLetterOrDigit(ch) ? ch : '-').ToArray();
        var s = string.Join("-", new string(chars).Split('-', StringSplitOptions.RemoveEmptyEntries));
        return s;
    }

    public async Task<PlanDto> CreatePlan(string? name, decimal price, string? brand, CancellationToken ct)
    {
        if (string.IsNullOrWhiteSpace(name)) throw new BillingException(400, "A plan name is required.");
        if (price <= 0 || decimal.Round(price, 2) != price) throw new BillingException(400, "The monthly price must be greater than zero with at most 2 decimals.");
        var handle = Slug(name);
        if (handle.Length == 0) throw new BillingException(400, "The plan name must contain letters or digits.");

        var brands = await _brands.ListAsync(ct);
        var cb = brands.FirstOrDefault(b => string.Equals(b.Brand, brand?.Trim(), StringComparison.OrdinalIgnoreCase))
                 ?? (int.TryParse(brand, out var bid) ? brands.FirstOrDefault(b => b.Id == bid) : null);
        if (cb == null)
            throw new BillingException(400, $"Unknown brand '{brand}'. Brands in the catalog: {string.Join(", ", brands.Select(b => b.Brand))}.");

        var familyHandle = FamilyHandlePrefix + cb.Id;
        await EnsureFamily(familyHandle, cb.Brand, ct);

        var existing = await TryRead(() => _client.Products.ReadProductByHandle(new ReadProductByHandleRequest { ApiHandle = handle }, cancellationToken: ct));
        if (existing?.Product != null) throw new BillingException(409, $"A plan with handle '{handle}' already exists.");

        try
        {
            var created = await Call<ProductResponse, CreateProductError>(
                () => _client.Products.CreateProduct(new CreateProductRequest
                {
                    ProductFamilyId = "handle:" + familyHandle,
                    Body = new CreateOrUpdateProductRequest
                    {
                        Product = new CreateOrUpdateProduct
                        {
                            Name = name.Trim(),
                            Handle = handle,
                            Description = name.Trim(),
                            PriceInCents = (long)(price * 100),
                            Interval = 1,
                            IntervalUnit = IntervalUnit.Month
                        }
                    }
                }, cancellationToken: ct),
                e => e.TryGetErrorListResponse1(out var b) ? Join(b.Errors) : null);
            _logger.LogInformation("Created plan {Handle} in brand {Brand}", handle, cb.Brand);
            var p = created.Product!;
            return new PlanDto(p.Id ?? 0, p.Handle ?? handle, p.Name ?? name, p.Description, p.PriceInCents ?? 0,
                (p.PriceInCents ?? 0) / 100m, p.Interval, p.IntervalUnit?.Value, p.ProductFamily?.Name ?? cb.Brand);
        }
        catch (BillingException ex) when (ex.InnerException is SdkConnectionException)
        {
            var found = await TryRead(() => _client.Products.ReadProductByHandle(new ReadProductByHandleRequest { ApiHandle = handle }, cancellationToken: ct));
            if (found?.Product != null) return ToDto(found.Product);
            throw new BillingException(504, "The outcome of the plan creation is unknown; list the plans before retrying.", ex);
        }
    }

    private async Task EnsureFamily(string handle, string name, CancellationToken ct)
    {
        var families = await CallRaw(() => _client.ProductFamilies.ListProductFamilies(new ListProductFamiliesRequest(), cancellationToken: ct));
        if (families.Any(f => f.ProductFamily?.Handle == handle && f.ProductFamily.ArchivedAt == null)) return;
        try
        {
            await Call<ProductFamilyResponse, CreateProductFamilyError>(
                () => _client.ProductFamilies.CreateProductFamily(new CreateProductFamilyOperationRequest
                {
                    Body = new CreateProductFamilyRequest { ProductFamily = new CreateProductFamily { Name = name, Handle = handle } }
                }, cancellationToken: ct),
                e => e.TryGetErrorListResponse1(out var b) ? Join(b.Errors) : null);
        }
        catch (BillingException)
        {
            // Concurrent creation or unknown outcome: settle by re-listing.
            var again = await CallRaw(() => _client.ProductFamilies.ListProductFamilies(new ListProductFamiliesRequest(), cancellationToken: ct));
            if (!again.Any(f => f.ProductFamily?.Handle == handle)) throw;
        }
    }

    public async Task<IReadOnlyList<CurrencyPriceDto>> AddCurrencyPrice(int planId, string? currency, decimal price, CancellationToken ct)
    {
        if (string.IsNullOrWhiteSpace(currency)) throw new BillingException(400, "A currency is required.");
        if (price <= 0 || price != decimal.Truncate(price))
            throw new BillingException(400, "The price must be a positive whole number of currency units.");
        var code = currency.Trim().ToUpperInvariant();

        var (products, _) = await LoadProducts(ct);
        var plan = products.FirstOrDefault(p => p.Id == planId) ?? throw new BillingException(404, "Plan not found.");
        if (plan.DefaultProductPricePointId == null) throw new BillingException(409, "The plan has no default price point to price.");

        var site = await CallRaw(() => _client.Sites.ReadSite(cancellationToken: ct));
        var legal = site.Site.NonPrimaryCurrencies ?? Array.Empty<string>();
        if (!legal.Contains(code, StringComparer.OrdinalIgnoreCase))
            throw new BillingException(400, legal.Count == 0
                ? "The billing site has no additional currencies enabled."
                : $"Currency '{code}' is not enabled on the billing site. Enabled: {string.Join(", ", legal)}.");

        var ppId = plan.DefaultProductPricePointId.Value;
        var res = await Call<CurrencyPricesResponse, CreateProductCurrencyPricesError>(
            () => _client.ProductPricePoints.CreateProductCurrencyPrices(new CreateProductCurrencyPricesOperationRequest
            {
                ProductPricePointId = ppId,
                Body = new CreateProductCurrencyPricesRequest
                {
                    CurrencyPrices = new[]
                    {
                        new CreateProductCurrencyPrice { Currency = code, Price = (int)price, Role = CurrencyPriceRole.Baseline }
                    }
                }
            }, cancellationToken: ct),
            e => e.TryGetErrorArrayMapResponse1(out var b) ? string.Join("; ", b.Errors?.Select(kv => $"{kv.Key}: {kv.Value}") ?? Array.Empty<string>()) : null);
        return res.CurrencyPrices.Select(c => new CurrencyPriceDto(c.Currency, c.Price, c.FormattedPrice, c.Role?.Value)).ToList();
    }

    public async Task<SubscriptionDto> SetNextBillingDate(int id, DateOnly date, CancellationToken ct)
    {
        if (date <= DateOnly.FromDateTime(DateTime.UtcNow.Date))
            throw new BillingException(400, "The next billing date must be in the future.");
        var current = await ReadAny(id, ct);
        if (!Is(current, SubscriptionState.Active, SubscriptionState.Trialing, SubscriptionState.PastDue))
            throw new BillingException(409, $"A subscription that is {current.State?.Value} is not billed, so its next billing date cannot be set.");

        // Midday UTC keeps the calendar date stable across site time zones (a bare date is read as noon site time).
        var at = new DateTimeOffset(date.ToDateTime(new TimeOnly(12, 0)), TimeSpan.Zero);
        try
        {
            await Call<SubscriptionResponse, UpdateSubscriptionError>(
                () => _client.Subscriptions.UpdateSubscription(new UpdateSubscriptionOperationRequest
                {
                    SubscriptionId = id,
                    Body = new UpdateSubscriptionRequest { Subscription = new UpdateSubscription { NextBillingAt = at } }
                }, cancellationToken: ct),
                e => e.TryGetErrorListResponse1(out var b) ? Join(b.Errors) : null);
        }
        catch (BillingException ex) when (ex.InnerException is SdkConnectionException)
        {
            var again = await ReadAny(id, ct);
            if (again.CurrentPeriodEndsAt?.UtcDateTime.Date != at.UtcDateTime.Date)
                throw new BillingException(504, "The outcome of the request is unknown; check the subscription before retrying.", ex);
        }
        var after = await ReadAny(id, ct);
        _logger.LogInformation("Next billing of subscription {Id} set to {Date}", id, date);
        return await ToSubscriptionDto(after, ct);
    }
}
