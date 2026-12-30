using System;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;
using System.Net;
using System.Text.RegularExpressions;
using System.Threading;
using System.Threading.Tasks;
using MaxioAdvancedBilling;
using MaxioAdvancedBilling.Core;
using MaxioAdvancedBilling.Core.ErrorResponse;
using MaxioAdvancedBilling.Core.Exceptions;
using MaxioAdvancedBilling.Errors;
using MaxioAdvancedBilling.Models;
using MaxioAdvancedBilling.Models.AnyOf;
using MaxioAdvancedBilling.Models.Enums;
using Microsoft.AspNetCore.Identity;
using Microsoft.eShopWeb.ApplicationCore.Entities;
using Microsoft.eShopWeb.ApplicationCore.Interfaces;
using Microsoft.eShopWeb.Infrastructure.Identity;
using Microsoft.Extensions.Logging;
using Req = MaxioAdvancedBilling.Requests;

namespace Microsoft.eShopWeb.PublicApi.BillingEndpoints;

/// <summary>
/// A fixed set of locks picked by a key's hash: two copies of a repeat write take turns, and nothing is kept per key.
/// </summary>
public sealed class MaxioTurns
{
    private readonly SemaphoreSlim[] _locks = Enumerable.Range(0, 64).Select(_ => new SemaphoreSlim(1, 1)).ToArray();

    public async Task<T> Take<T>(string key, Func<Task<T>> work, CancellationToken ct)
    {
        var gate = _locks[(uint)StringComparer.Ordinal.GetHashCode(key) % (uint)_locks.Length];
        await gate.WaitAsync(ct);
        try { return await work(); }
        finally { gate.Release(); }
    }
}

/// <summary>The outcome of a write is unknown (connection dropped, timed out, or the answer was unreadable).</summary>
public class AmbiguousOutcomeException : BillingException
{
    public AmbiguousOutcomeException(int status, string reason, Exception? inner = null) : base(status, reason, inner) { }
}

public record BrandDto(int? Id, string? Name);

public record PlanDto(int Id, string? Handle, string? Name, long PriceInCents, decimal Price, string? Currency,
    int? Interval, string? IntervalUnit, BrandDto? Brand);

public record SubscriptionDto(int Id, string? State, string? PlanHandle, string? PlanName, DateTimeOffset? NextBillingAt,
    DateTimeOffset? CurrentPeriodEndsAt, DateTimeOffset? CanceledAt, bool CancelAtEndOfPeriod, long? BalanceInCents,
    bool? Paid);

public record UsageItemDto(int? ComponentId, string? ComponentHandle, string? ComponentName, string? Unit, string? Quantity,
    string? Memo, DateTimeOffset? RecordedAt);

public record UsageDayDto(int SubscriptionId, string Date, bool Complete, IReadOnlyList<UsageItemDto> Usage);

public record CurrencyPriceDto(int PlanId, string Currency, decimal Price, string? FormattedPrice);

public record NextBillingDateDto(int SubscriptionId, string NextBillingDate, string? State);

/// <summary>
/// Everything the billing endpoints do against Maxio (the billing system of record).
/// </summary>
public sealed class MaxioBillingService
{
    // Every write (each non-GET call) passes this one retries-off instance so the SDK never resends it.
    private static readonly RequestOptions SendOnce = new() { MaxRetries = 0 };

    private const int ReadBudgetSeconds = 45;
    private const int WriteBudgetSeconds = 60;
    private const int PerPage = 200;
    private const int MaxProductPages = 25;
    private const int MaxInvoicePages = 10;
    private const int MaxUsagePages = 25;
    private static readonly Regex BrandHandle = new(@"^eshop-brand-(\d+)$", RegexOptions.Compiled);

    private readonly MaxioAdvancedBillingClient _client;
    private readonly MaxioTurns _turns;
    private readonly UserManager<ApplicationUser> _userManager;
    private readonly IReadRepository<CatalogBrand> _brands;
    private readonly ILogger<MaxioBillingService> _logger;

    public MaxioBillingService(MaxioAdvancedBillingClient client, MaxioTurns turns,
        UserManager<ApplicationUser> userManager, IReadRepository<CatalogBrand> brands,
        ILogger<MaxioBillingService> logger)
    {
        _client = client;
        _turns = turns;
        _userManager = userManager;
        _brands = brands;
        _logger = logger;
    }

    // ---------------------------------------------------------------- budget and error handling

    /// <summary>One total budget per request. A write runs on the budget alone, so a hang-up never cuts it short.</summary>
    private static CancellationTokenSource Budget(bool write, CancellationToken requestAborted)
    {
        var cts = write ? new CancellationTokenSource() : CancellationTokenSource.CreateLinkedTokenSource(requestAborted);
        cts.CancelAfter(TimeSpan.FromSeconds(write ? WriteBudgetSeconds : ReadBudgetSeconds));
        return cts;
    }

    private static string? Trim(string? s) =>
        string.IsNullOrWhiteSpace(s) ? null : (s.Length > 400 ? s[..400] : s.Trim());

    private static string? RawText(RawError raw)
    {
        var text = raw.ReadAsString();
        try
        {
            using var doc = System.Text.Json.JsonDocument.Parse(text);
            if (doc.RootElement.ValueKind == System.Text.Json.JsonValueKind.Object)
            {
                if (doc.RootElement.TryGetProperty("errors", out var errors))
                {
                    return Trim(errors.ToString());
                }
            }
        }
        catch (System.Text.Json.JsonException) { }
        return Trim(text);
    }

    private static string? RawOf(ApiError e) => e.TryGetRawError(out var r) ? RawText(r) : null;

    private static string? ListMessage(ErrorListResponseModel? m) => m == null ? null : Trim(string.Join("; ", m.Errors));

    private BillingException FromStatus(HttpStatusCode status, string? detail, Exception inner)
    {
        var code = (int)status;
        var text = detail ?? "no detail given";
        BillingException result;
        if (code == 404) result = new BillingException(404, $"Not found at the billing system: {text}", inner);
        else if (code is 401 or 403)
            result = new BillingException(502, "The billing system is misconfigured and rejected our credentials.", inner);
        else if (code == 429) result = new BillingException(503, "The billing system is busy; try again shortly.", inner);
        else if (code >= 400 && code < 500) result = new BillingException(code, $"The billing system refused the request: {text}", inner);
        else result = new BillingException(502, "The billing system failed to process the request.", inner);

        if (result.Status >= 500) _logger.LogError(inner, "Maxio answered {Status}: {Detail}", code, text);
        else _logger.LogWarning("Maxio answered {Status}: {Detail}", code, text);
        return result;
    }

    private BillingException Transport(Exception ex)
    {
        switch (ex)
        {
            case ResponseDeserializationException rde:
                if ((int)rde.StatusCode is >= 200 and < 300)
                {
                    _logger.LogError(rde, "Unreadable 2xx answer from Maxio");
                    return new AmbiguousOutcomeException(502, "The billing system answered with something we could not read; the outcome is unknown.", ex);
                }
                return FromStatus(rde.StatusCode, null, ex);
            case ApiException api:
                return FromStatus(api.StatusCode, null, ex);
            case SdkTimeoutException:
                _logger.LogError(ex, "Maxio timed out");
                return new AmbiguousOutcomeException(504, "The billing system did not answer in time; the outcome is unknown.", ex);
            case SdkConnectionException:
                _logger.LogError(ex, "Maxio unreachable");
                return new AmbiguousOutcomeException(503, "The billing system could not be reached; the outcome is unknown.", ex);
            case AuthSchemeException:
                _logger.LogError(ex, "Maxio credentials missing or unusable");
                return new BillingException(502, "The billing system is misconfigured.", ex);
            default:
                throw ex is OperationCanceledException ? ex : new BillingException(500, "Unexpected error talking to the billing system.", ex);
        }
    }

    /// <summary>A call whose error answer is a plain RawError (map: Case B).</summary>
    private async Task<T> Call<T>(Func<Task<T>> call)
    {
        try { return await call(); }
        catch (ApiException<RawError> ex) { throw FromStatus(ex.StatusCode, RawText(ex.Error), ex); }
        catch (BillingException) { throw; }
        catch (Exception ex) when (ex is not OperationCanceledException) { throw Transport(ex); }
    }

    /// <summary>A call with a typed error (map: Case A); <paramref name="describe"/> reads the reason off the typed body.</summary>
    private async Task<T> Call<T, TErr>(Func<Task<T>> call, Func<TErr, string?> describe) where TErr : ApiError
    {
        try { return await call(); }
        catch (ApiException<TErr> ex) { throw FromStatus(ex.StatusCode, describe(ex.Error), ex); }
        catch (BillingException) { throw; }
        catch (Exception ex) when (ex is not OperationCanceledException) { throw Transport(ex); }
    }

    /// <summary>
    /// Runs a write once. When the outcome is unknown, runs the proof read once: a match is the success,
    /// no match keeps the "outcome unknown" answer (5xx).
    /// </summary>
    private async Task<T> Write<T>(Func<Task<T>> write, Func<CancellationToken, Task<T?>> proof) where T : class
    {
        try { return await write(); }
        catch (AmbiguousOutcomeException ex)
        {
            using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(15));
            T? found = null;
            try { found = await proof(cts.Token); }
            catch (Exception pe) when (pe is BillingException or OperationCanceledException)
            {
                _logger.LogError(pe, "The read that checks an unknown write outcome failed");
            }
            if (found != null) return found;
            throw;
        }
    }

    private static string Ref(string userName) => "eshop:" + userName.Trim().ToLowerInvariant();

    private static string State(Subscription s) => s.State?.Value ?? "";

    private static SubscriptionDto ToDto(Subscription s, bool? paid = null) =>
        new(s.Id ?? 0, s.State?.Value, s.Product?.Handle, s.Product?.Name, s.NextAssessmentAt, s.CurrentPeriodEndsAt,
            s.CanceledAt, s.CancelAtEndOfPeriod ?? false, s.BalanceInCents, paid);

    private static PlanDto ToDto(Product p)
    {
        int? brandId = null;
        var handle = p.ProductFamily?.Handle;
        if (handle != null && BrandHandle.Match(handle) is { Success: true } m) brandId = int.Parse(m.Groups[1].Value, CultureInfo.InvariantCulture);
        var cents = p.PriceInCents ?? 0;
        return new PlanDto(p.Id ?? 0, p.Handle, p.Name, cents, cents / 100m, "USD", p.Interval, p.IntervalUnit?.Value,
            p.ProductFamily == null ? null : new BrandDto(brandId, p.ProductFamily.Name));
    }

    // ---------------------------------------------------------------- plans

    /// <summary>Every non-archived product (one list for GET /api/plans and for every plan-handle check).</summary>
    private async Task<List<Product>> ListProducts(CancellationToken ct)
    {
        var all = new List<Product>();
        for (var page = 1; page <= MaxProductPages; page++)
        {
            var items = await Call(() => _client.Products.ListProducts(
                new Req.Products.ListProductsRequest { Page = page, PerPage = PerPage }, cancellationToken: ct));
            all.AddRange(items.Select(i => i.Product).Where(p => p.ArchivedAt == null));
            if (items.Count < PerPage) return all;
        }
        throw new BillingException(502, "The plan list is too large to read completely.");
    }

    public async Task<IReadOnlyList<PlanDto>> ListPlansAsync(CancellationToken requestAborted)
    {
        using var cts = Budget(false, requestAborted);
        var products = await ListProducts(cts.Token);
        return products.Select(ToDto).ToList();
    }

    public async Task<PlanDto> CreatePlanAsync(string? name, decimal? price, int? brandId)
    {
        if (string.IsNullOrWhiteSpace(name)) throw new BillingException(400, "name is required.");
        if (price is null or <= 0) throw new BillingException(400, "price must be greater than zero.");
        if (decimal.Round(price.Value, 2) != price.Value) throw new BillingException(400, "price may have at most two decimals.");
        if (brandId is null) throw new BillingException(400, "brandId is required.");

        using var cts = Budget(true, CancellationToken.None);
        var ct = cts.Token;

        var brand = await _brands.GetByIdAsync(brandId.Value, ct);
        if (brand == null) throw new BillingException(404, $"Brand {brandId} is not in the catalog.");

        var familyHandle = $"eshop-brand-{brand.Id}";
        var familyId = await EnsureFamily(familyHandle, brand.Brand, ct);
        var cents = (long)(price.Value * 100m);
        var trimmedName = name.Trim();
        // Maxio leaves a product without a handle unless we give one, and a plan is subscribed to by handle
        var slug = Regex.Replace(trimmedName.ToLowerInvariant(), "[^a-z0-9]+", "-").Trim('-');
        if (slug.Length > 40) slug = slug[..40].Trim('-');
        var planHandle = $"eshop-{brand.Id}-{(slug.Length == 0 ? "plan" : slug)}-{Guid.NewGuid().ToString("N")[..8]}";

        var created = await Write(
            () => Call<ProductResponse, CreateProductError>(() => _client.Products.CreateProduct(
                    new Req.Products.CreateProductRequest
                    {
                        ProductFamilyId = familyId.ToString(CultureInfo.InvariantCulture),
                        Body = new CreateOrUpdateProductRequest
                        {
                            Product = new CreateOrUpdateProduct
                            {
                                Name = trimmedName,
                                Handle = planHandle,
                                Description = $"{trimmedName} ({brand.Brand})",
                                PriceInCents = cents,
                                Interval = 1,
                                IntervalUnit = IntervalUnit.Month,
                                RequireCreditCard = false,
                            },
                        },
                    }, requestOptions: SendOnce, cancellationToken: ct),
                e => e.TryGetErrorListResponseModel(out var m) ? ListMessage(m) : RawOf(e)),
            async proofCt =>
            {
                // never a repeat: a read only settles an unknown outcome
                var current = await ListProducts(proofCt);
                var match = current.FirstOrDefault(p => p.Handle == planHandle);
                return match == null ? null : new ProductResponse { Product = match };
            });
        _logger.LogInformation("Created plan {PlanId} in brand {BrandId}", created.Product.Id, brand.Id);
        return ToDto(created.Product);
    }

    private async Task<int> EnsureFamily(string handle, string name, CancellationToken ct)
    {
        async Task<int?> Find(CancellationToken token)
        {
            var families = await Call(() => _client.ProductFamilies.ListProductFamilies(
                new Req.ProductFamilies.ListProductFamiliesRequest(), cancellationToken: token));
            return families.Select(f => f.ProductFamily).FirstOrDefault(f => f != null && f.Handle == handle && f.ArchivedAt == null)?.Id;
        }

        var existing = await Find(ct);
        if (existing != null) return existing.Value;

        return await _turns.Take("family|" + handle, async () =>
        {
            var again = await Find(ct);
            if (again != null) return again.Value;
            var created = await Write(
                () => Call<ProductFamilyResponse, CreateProductFamilyError>(() => _client.ProductFamilies.CreateProductFamily(
                        new Req.ProductFamilies.CreateProductFamilyOperationRequest
                        {
                            Body = new CreateProductFamilyRequest
                            {
                                ProductFamily = new CreateProductFamily { Name = name, Handle = handle },
                            },
                        }, requestOptions: SendOnce, cancellationToken: ct),
                    e => e.TryGetErrorListResponseModel(out var m) ? ListMessage(m) : RawOf(e)),
                async proofCt =>
                {
                    var id = await Find(proofCt);
                    return id == null ? null : new ProductFamilyResponse { ProductFamily = new ProductFamily { Id = id, Handle = handle } };
                });
            return created.ProductFamily?.Id ?? throw new BillingException(502, "The billing system did not return the brand's product family.");
        }, ct);
    }

    // ---------------------------------------------------------------- ownership

    private static readonly Func<ApiError, string?> RawDescribe = RawOf;

    private async Task<int?> FindCustomerId(string reference, CancellationToken ct)
    {
        try
        {
            var response = await Call(() => _client.Customers.ReadCustomerByReference(
                new Req.Customers.ReadCustomerByReferenceRequest { Reference = reference }, cancellationToken: ct));
            return response.Customer.Id;
        }
        catch (BillingException ex) when (ex.Status == 404)
        {
            return null;
        }
    }

    private async Task<int> EnsureCustomer(string userName, string reference, CancellationToken ct)
    {
        var found = await FindCustomerId(reference, ct);
        if (found != null) return found.Value;

        var user = await _userManager.FindByNameAsync(userName);
        var email = user?.Email ?? (userName.Contains('@') ? userName : $"{userName}@eshop.invalid");
        var first = email.Split('@')[0];
        var created = await Write(
            () => Call<CustomerResponse, CreateCustomerError>(() => _client.Customers.CreateCustomer(
                    new Req.Customers.CreateCustomerOperationRequest
                    {
                        Body = new CreateCustomerRequest
                        {
                            Customer = new CreateCustomer { FirstName = first, LastName = "Shopper", Email = email, Reference = reference },
                        },
                    }, requestOptions: SendOnce, cancellationToken: ct),
                e => e.TryGetCustomerErrorResponseModel(out var m) ? Trim(m.ToString()) : RawOf(e)),
            async proofCt =>
            {
                var id = await FindCustomerId(reference, proofCt);
                return id == null ? null : new CustomerResponse { Customer = new Customer { Id = id } };
            });
        return created.Customer.Id ?? throw new BillingException(502, "The billing system did not return the customer.");
    }

    private async Task<List<Subscription>> CustomerSubscriptions(int customerId, CancellationToken ct)
    {
        var list = await Call(() => _client.Customers.ListCustomerSubscriptions(
            new Req.Customers.ListCustomerSubscriptionsRequest { CustomerId = customerId }, cancellationToken: ct));
        return list.Select(r => r.Subscription).Where(s => s != null).Select(s => s!).ToList();
    }

    /// <summary>The subscription, only if it is one of the shopper's own; anything else is a 404.</summary>
    private async Task<Subscription> RequireOwned(string userName, int subscriptionId, CancellationToken ct)
    {
        var notFound = new BillingException(404, $"Subscription {subscriptionId} was not found.");
        var customerId = await FindCustomerId(Ref(userName), ct) ?? throw notFound;
        var mine = await CustomerSubscriptions(customerId, ct);
        return mine.FirstOrDefault(s => s.Id == subscriptionId) ?? throw notFound;
    }

    private async Task<Subscription> ReadSubscription(int id, CancellationToken ct)
    {
        var r = await Call(() => _client.Subscriptions.ReadSubscription(
            new Req.Subscriptions.ReadSubscriptionRequest { SubscriptionId = id }, cancellationToken: ct));
        return r.Subscription ?? throw new BillingException(502, "The billing system returned no subscription.");
    }

    private static Subscription RequireSubscription(SubscriptionResponse r) =>
        r.Subscription ?? throw new BillingException(502, "The billing system returned no subscription.");

    private static readonly string[] EndedStates = { "canceled", "expired", "failed_to_create" };

    // ---------------------------------------------------------------- subscribe

    public async Task<SubscriptionDto> SubscribeAsync(string userName, string? planHandle)
    {
        if (string.IsNullOrWhiteSpace(planHandle)) throw new BillingException(400, "planHandle is required.");
        planHandle = planHandle.Trim();
        using var cts = Budget(true, CancellationToken.None);
        var ct = cts.Token;

        var plans = await ListProducts(ct);
        if (plans.All(p => p.Handle != planHandle))
            throw new BillingException(404, $"Plan '{planHandle}' does not exist or cannot be subscribed to.");

        var reference = Ref(userName);
        return await _turns.Take(reference + "|" + planHandle, async () =>
        {
            var customerId = await _turns.Take("customer|" + reference, () => EnsureCustomer(userName, reference, ct), ct);

            async Task<Subscription?> Live(CancellationToken token) =>
                (await CustomerSubscriptions(customerId, token))
                .FirstOrDefault(s => s.Product?.Handle == planHandle && !EndedStates.Contains(State(s)));

            // a second request for a plan the shopper already holds is a repeat: the live subscription is the answer
            var existing = await Live(ct);
            if (existing != null) return ToDto(existing);

            var site = await Call(() => _client.Sites.ReadSite(cancellationToken: ct));
            var method = site.Site.RelationshipInvoicingEnabled == true ? CollectionMethod.Remittance : CollectionMethod.Invoice;

            var created = await Write(
                () => Call<SubscriptionResponse, CreateSubscriptionError>(() => _client.Subscriptions.CreateSubscription(
                        new Req.Subscriptions.CreateSubscriptionOperationRequest
                        {
                            Body = new CreateSubscriptionRequest
                            {
                                Subscription = new CreateSubscription
                                {
                                    ProductHandle = planHandle,
                                    CustomerId = customerId,
                                    PaymentCollectionMethod = method,
                                },
                            },
                        }, requestOptions: SendOnce, cancellationToken: ct),
                    e => e.TryGetErrorListResponseModel(out var m) ? ListMessage(m) : RawOf(e)),
                async proofCt =>
                {
                    var found = await Live(proofCt);
                    return found == null ? null : new SubscriptionResponse { Subscription = found };
                });
            var sub = RequireSubscription(created);
            _logger.LogInformation("Subscribed to plan {Plan}: subscription {SubscriptionId}", planHandle, sub.Id);
            return ToDto(sub);
        }, ct);
    }

    // ---------------------------------------------------------------- subscription page

    public async Task<SubscriptionDto> GetSubscriptionAsync(string userName, int subscriptionId, CancellationToken requestAborted)
    {
        using var cts = Budget(false, requestAborted);
        var ct = cts.Token;
        await RequireOwned(userName, subscriptionId, ct);
        var sub = await ReadSubscription(subscriptionId, ct);
        var paid = await IsPaid(sub, ct);
        return ToDto(sub, paid);
    }

    /// <summary>paid = the shopper owes nothing on this subscription.</summary>
    private async Task<bool> IsPaid(Subscription sub, CancellationToken ct)
    {
        if (sub.BalanceInCents is > 0) return false;

        var seenInvoices = false;
        for (var page = 1; page <= MaxInvoicePages; page++)
        {
            var r = await Call(() => _client.Invoices.ListInvoices(
                new Req.Invoices.ListInvoicesRequest { SubscriptionId = sub.Id, Page = page, PerPage = PerPage }, cancellationToken: ct));
            foreach (var inv in r.Invoices)
            {
                seenInvoices = true;
                var status = inv.Status?.Value;
                if (status is "open" or "pending" or "processing" &&
                    decimal.TryParse(inv.DueAmount, NumberStyles.Number, CultureInfo.InvariantCulture, out var due) && due > 0)
                    return false;
            }
            if (r.Invoices.Count < PerPage) return true;
        }
        _ = seenInvoices;
        throw new BillingException(502, "The invoice history is too long to check completely.");
    }

    // ---------------------------------------------------------------- pause / resume / cancel / restart

    public async Task<SubscriptionDto> PauseAsync(string userName, int id)
    {
        using var cts = Budget(true, CancellationToken.None);
        var ct = cts.Token;
        await RequireOwned(userName, id, ct);
        return await _turns.Take("sub|" + id, async () =>
        {
            var current = await ReadSubscription(id, ct);
            if (State(current) == "on_hold") return ToDto(current); // already paused: the record is in that state
            if (EndedStates.Contains(State(current)) || State(current) is "unpaid" or "trial_ended")
                throw new BillingException(409, $"A subscription in state '{State(current)}' cannot be paused.");
            var done = await Write(
                () => Call<SubscriptionResponse, PauseSubscriptionError>(() => _client.SubscriptionStatus.PauseSubscription(
                        new Req.SubscriptionStatus.PauseSubscriptionRequest { SubscriptionId = id, Body = new PauseRequest() },
                        requestOptions: SendOnce, cancellationToken: ct),
                    e => e.TryGetErrorListResponseModel(out var m) ? ListMessage(m) : RawOf(e)),
                async proofCt =>
                {
                    var s = await ReadSubscription(id, proofCt);
                    return State(s) == "on_hold" ? new SubscriptionResponse { Subscription = s } : null;
                });
            return ToDto(RequireSubscription(done));
        }, ct);
    }

    public async Task<SubscriptionDto> ResumeAsync(string userName, int id)
    {
        using var cts = Budget(true, CancellationToken.None);
        var ct = cts.Token;
        await RequireOwned(userName, id, ct);
        return await _turns.Take("sub|" + id, async () =>
        {
            var current = await ReadSubscription(id, ct);
            var state = State(current);
            if (state is "active" or "trialing") return ToDto(current); // already resumed
            if (state != "on_hold") throw new BillingException(409, $"Only a paused subscription can be resumed; this one is '{state}'.");
            var done = await Write(
                () => Call<SubscriptionResponse, ResumeSubscriptionError>(() => _client.SubscriptionStatus.ResumeSubscription(
                        new Req.SubscriptionStatus.ResumeSubscriptionRequest { SubscriptionId = id },
                        requestOptions: SendOnce, cancellationToken: ct),
                    e => e.TryGetErrorListResponseModel(out var m) ? ListMessage(m) : RawOf(e)),
                async proofCt =>
                {
                    var s = await ReadSubscription(id, proofCt);
                    return State(s) != "on_hold" ? new SubscriptionResponse { Subscription = s } : null;
                });
            return ToDto(RequireSubscription(done));
        }, ct);
    }

    public async Task<SubscriptionDto> CancelAsync(string userName, int id)
    {
        using var cts = Budget(true, CancellationToken.None);
        var ct = cts.Token;
        await RequireOwned(userName, id, ct);
        return await _turns.Take("sub|" + id, async () =>
        {
            var current = await ReadSubscription(id, ct);
            if (State(current) == "canceled") return ToDto(current); // already canceled
            if (State(current) is "expired" or "failed_to_create")
                throw new BillingException(409, $"A subscription in state '{State(current)}' cannot be canceled.");
            var done = await Write(
                () => Call<SubscriptionResponse, CancelSubscriptionError>(() => _client.SubscriptionStatus.CancelSubscription(
                        new Req.SubscriptionStatus.CancelSubscriptionRequest
                        {
                            SubscriptionId = id,
                            Body = new CancellationRequest { Subscription = new CancellationOptions() },
                        }, requestOptions: SendOnce, cancellationToken: ct),
                    e => e.TryGetNoContent(out _) ? "subscription not found" : RawOf(e)),
                async proofCt =>
                {
                    var s = await ReadSubscription(id, proofCt);
                    return State(s) == "canceled" ? new SubscriptionResponse { Subscription = s } : null;
                });
            return ToDto(RequireSubscription(done));
        }, ct);
    }

    public async Task<SubscriptionDto> RestartAsync(string userName, int id)
    {
        using var cts = Budget(true, CancellationToken.None);
        var ct = cts.Token;
        await RequireOwned(userName, id, ct);
        return await _turns.Take("sub|" + id, async () =>
        {
            var current = await ReadSubscription(id, ct);
            var state = State(current);

            if (state is "active" or "trialing" && current.CancelAtEndOfPeriod != true && current.DelayedCancelAt == null)
                return ToDto(current); // already live, nothing pending

            if (state is "active" or "trialing")
            {
                // a delayed cancellation is pending: restarting withdraws it
                await Write(
                    () => Call<DelayedCancellationResponse, CancelDelayedCancellationError>(() => _client.SubscriptionStatus.CancelDelayedCancellation(
                            new Req.SubscriptionStatus.CancelDelayedCancellationRequest { SubscriptionId = id },
                            requestOptions: SendOnce, cancellationToken: ct),
                        e => e.TryGetNoContent(out _) ? "subscription not found" : RawOf(e)),
                    async proofCt =>
                    {
                        var s = await ReadSubscription(id, proofCt);
                        return s.CancelAtEndOfPeriod != true && s.DelayedCancelAt == null ? new DelayedCancellationResponse() : null;
                    });
                return ToDto(await ReadSubscription(id, ct));
            }

            if (state is not ("canceled" or "unpaid" or "trial_ended"))
                throw new BillingException(409, $"A subscription in state '{state}' cannot be restarted.");

            var done = await Write(
                () => Call<SubscriptionResponse, ReactivateSubscriptionError>(() => _client.SubscriptionStatus.ReactivateSubscription(
                        new Req.SubscriptionStatus.ReactivateSubscriptionOperationRequest
                        {
                            SubscriptionId = id,
                            Body = new ReactivateSubscriptionRequest { Resume = Resume.Bool(true), PreserveBalance = true },
                        }, requestOptions: SendOnce, cancellationToken: ct),
                    e => e.TryGetErrorListResponseModel(out var m) ? ListMessage(m) : RawOf(e)),
                async proofCt =>
                {
                    var s = await ReadSubscription(id, proofCt);
                    return State(s) is "active" or "trialing" ? new SubscriptionResponse { Subscription = s } : null;
                });
            return ToDto(RequireSubscription(done));
        }, ct);
    }

    // ---------------------------------------------------------------- switch plan

    public async Task<SubscriptionDto> SwitchAsync(string userName, int id, string? planHandle)
    {
        if (string.IsNullOrWhiteSpace(planHandle)) throw new BillingException(400, "planHandle is required.");
        planHandle = planHandle.Trim();
        using var cts = Budget(true, CancellationToken.None);
        var ct = cts.Token;
        await RequireOwned(userName, id, ct);

        var plans = await ListProducts(ct);
        if (plans.All(p => p.Handle != planHandle))
            throw new BillingException(404, $"Plan '{planHandle}' does not exist or cannot be subscribed to.");

        return await _turns.Take("sub|" + id, async () =>
        {
            var current = await ReadSubscription(id, ct);
            if (current.Product?.Handle == planHandle) return ToDto(current); // already on that plan

            var state = State(current);
            Task<SubscriptionResponse> Send() => state is "active" or "trialing"
                ? Call<SubscriptionResponse, MigrateSubscriptionProductError>(() => _client.SubscriptionProducts.MigrateSubscriptionProduct(
                        new Req.SubscriptionProducts.MigrateSubscriptionProductRequest
                        {
                            SubscriptionId = id,
                            Body = new SubscriptionProductMigrationRequest
                            {
                                Migration = new SubscriptionProductMigration { ProductHandle = planHandle },
                            },
                        }, requestOptions: SendOnce, cancellationToken: ct),
                    e => e.TryGetErrorListResponseModel(out var m) ? ListMessage(m) : RawOf(e))
                : Call<SubscriptionResponse, UpdateSubscriptionError>(() => _client.Subscriptions.UpdateSubscription(
                        new Req.Subscriptions.UpdateSubscriptionOperationRequest
                        {
                            SubscriptionId = id,
                            Body = new UpdateSubscriptionRequest { Subscription = new UpdateSubscription { ProductHandle = planHandle } },
                        }, requestOptions: SendOnce, cancellationToken: ct),
                    e => e.TryGetErrorListResponseModel(out var m) ? ListMessage(m) : RawOf(e));

            var done = await Write(Send, async proofCt =>
            {
                var s = await ReadSubscription(id, proofCt);
                return s.Product?.Handle == planHandle ? new SubscriptionResponse { Subscription = s } : null;
            });

            // the answer must show the subscription on the new plan; read it back to be sure
            var after = await ReadSubscription(id, ct);
            if (after.Product?.Handle != planHandle)
                throw new BillingException(502, "The billing system accepted the switch but the subscription is not on the new plan.");
            _ = done;
            return ToDto(after);
        }, ct);
    }

    // ---------------------------------------------------------------- usage for a day

    public async Task<UsageDayDto> UsageForDayAsync(string userName, int id, string? date, CancellationToken requestAborted)
    {
        if (!DateOnly.TryParseExact(date, "yyyy-MM-dd", CultureInfo.InvariantCulture, DateTimeStyles.None, out var day))
            throw new BillingException(400, "date is required and must look like YYYY-MM-DD.");
        using var cts = Budget(false, requestAborted);
        var ct = cts.Token;

        var owned = await RequireOwned(userName, id, ct);
        var offset = SiteOffset(owned);
        var start = new DateTimeOffset(day.ToDateTime(TimeOnly.MinValue), offset);
        var end = start.AddDays(1);

        var comps = await Call(() => _client.SubscriptionComponents.ListSubscriptionComponents(
            new Req.SubscriptionComponents.ListSubscriptionComponentsRequest { SubscriptionId = id }, cancellationToken: ct));
        var metered = comps.Select(c => c.Component).Where(c => c is { ComponentId: not null } && c.Kind == ComponentKind.MeteredComponent).ToList();

        var items = new List<UsageItemDto>();
        foreach (var comp in metered)
        {
            var complete = false;
            for (var page = 1; page <= MaxUsagePages; page++)
            {
                var usages = await Call(() => _client.SubscriptionComponents.ListUsages(
                    new Req.SubscriptionComponents.ListUsagesRequest
                    {
                        SubscriptionIdOrReference = SubscriptionIdOrReference.Int(id),
                        ComponentId = ComponentIdCloneComponentPricePoint.Int(comp!.ComponentId!.Value),
                        SinceDate = start,
                        UntilDate = end,
                        Page = page,
                        PerPage = PerPage,
                    }, cancellationToken: ct));
                foreach (var u in usages.Select(x => x.Usage))
                {
                    // only usage recorded on the requested day (the bounds above are inclusive)
                    if (u.CreatedAt is not { } at || at < start || at >= end) continue;
                    items.Add(new UsageItemDto(comp.ComponentId, comp.ComponentHandle, comp.Name, comp.UnitName,
                        QuantityText(u.Quantity), u.Memo, at));
                }
                if (usages.Count < PerPage) { complete = true; break; }
            }
            if (!complete) throw new BillingException(502, "The usage for that day is too large to read completely.");
        }
        return new UsageDayDto(id, day.ToString("yyyy-MM-dd", CultureInfo.InvariantCulture), true, items);
    }

    private static string? QuantityText(QuantityAllocationPreviewItem? q)
    {
        if (q == null) return null;
        if (q.TryGetString(out var s)) return s;
        if (q.TryGetInt(out var i)) return i.ToString(CultureInfo.InvariantCulture);
        return null;
    }

    private static TimeSpan SiteOffset(Subscription s) =>
        (s.CreatedAt ?? s.CurrentPeriodEndsAt ?? s.NextAssessmentAt)?.Offset ?? TimeSpan.Zero;

    // ---------------------------------------------------------------- staff: currency price

    public async Task<CurrencyPriceDto> SetCurrencyPriceAsync(int planId, string? currency, decimal? price)
    {
        if (string.IsNullOrWhiteSpace(currency) || !Regex.IsMatch(currency.Trim(), "^[A-Za-z]{3}$"))
            throw new BillingException(400, "currency must be a three-letter ISO code.");
        if (price is null or <= 0) throw new BillingException(400, "price must be greater than zero.");
        if (decimal.Round(price.Value, 2) != price.Value) throw new BillingException(400, "price may have at most two decimals.");
        var code = currency.Trim().ToUpperInvariant();

        using var cts = Budget(true, CancellationToken.None);
        var ct = cts.Token;

        var plan = (await ListProducts(ct)).FirstOrDefault(p => p.Id == planId)
                   ?? throw new BillingException(404, $"Plan {planId} was not found.");
        var pricePointId = plan.DefaultProductPricePointId
                           ?? throw new BillingException(409, "The plan has no default price point to price.");
        var site = await Call(() => _client.Sites.ReadSite(cancellationToken: ct));
        if (string.Equals(site.Site.Currency, code, StringComparison.OrdinalIgnoreCase))
            throw new BillingException(422, $"{code} is the shop's own currency; set the plan's price instead.");
        if (site.Site.NonPrimaryCurrencies?.Contains(code, StringComparer.OrdinalIgnoreCase) != true)
            throw new BillingException(422, $"{code} is not a currency the billing site accepts.");

        return await _turns.Take("price|" + planId + "|" + code, async () =>
        {
            async Task<CurrencyPrice?> Existing(CancellationToken token)
            {
                var pp = await Call(() => _client.ProductPricePoints.ReadProductPricePoint(
                    new Req.ProductPricePoints.ReadProductPricePointRequest
                    {
                        ProductId = ProductId.Int(planId),
                        PricePointId = PricePointIdCloneComponentPricePoint.Int(pricePointId),
                        CurrencyPrices = true,
                    }, cancellationToken: token));
                return pp.PricePoint.CurrencyPrices?.FirstOrDefault(c => string.Equals(c.Currency, code, StringComparison.OrdinalIgnoreCase));
            }

            CurrencyPriceDto Out(CurrencyPrice c) => new(planId, code, (decimal)(c.Price ?? 0), c.FormattedPrice);
            bool Same(CurrencyPrice? c) => c?.Price != null && (decimal)c.Price.Value == price.Value;

            var current = await Existing(ct);
            if (Same(current)) return Out(current!); // already priced so

            var result = await Write(async () =>
                {
                    CurrencyPricesResponse resp;
                    if (current?.Id != null)
                    {
                        resp = await Call<CurrencyPricesResponse, UpdateProductCurrencyPricesError>(() => _client.ProductPricePoints.UpdateProductCurrencyPrices(
                                new Req.ProductPricePoints.UpdateProductCurrencyPricesRequest
                                {
                                    ProductPricePointId = pricePointId,
                                    Body = new UpdateCurrencyPricesRequest
                                    {
                                        CurrencyPrices = new[] { new UpdateCurrencyPrice { Id = current.Id.Value, Price = (double)price.Value } },
                                    },
                                }, requestOptions: SendOnce, cancellationToken: ct),
                            e => e.TryGetErrorArrayMapResponseModel(out var m) ? Trim(string.Join("; ", m.Errors?.Select(k => $"{k.Key}: {k.Value}") ?? [])) : RawOf(e));
                    }
                    else
                    {
                        if (decimal.Truncate(price.Value) != price.Value)
                            throw new BillingException(422, "A new currency price must be a whole number of currency units; the billing system takes no fraction when creating it.");
                        resp = await Call<CurrencyPricesResponse, CreateProductCurrencyPricesError>(() => _client.ProductPricePoints.CreateProductCurrencyPrices(
                                new Req.ProductPricePoints.CreateProductCurrencyPricesOperationRequest
                                {
                                    ProductPricePointId = pricePointId,
                                    Body = new CreateProductCurrencyPricesRequest
                                    {
                                        CurrencyPrices = new[]
                                        {
                                            new CreateProductCurrencyPrice
                                            {
                                                Currency = code, Price = (int)price.Value, Role = CurrencyPriceRole.Baseline,
                                            },
                                        },
                                    },
                                }, requestOptions: SendOnce, cancellationToken: ct),
                            e => e.TryGetErrorArrayMapResponseModel(out var m) ? Trim(string.Join("; ", m.Errors?.Select(k => $"{k.Key}: {k.Value}") ?? [])) : RawOf(e));
                    }
                    return resp;
                },
                async proofCt =>
                {
                    var c = await Existing(proofCt);
                    return Same(c) ? new CurrencyPricesResponse { CurrencyPrices = new[] { c! } } : null;
                });

            var written = result.CurrencyPrices.FirstOrDefault(c => string.Equals(c.Currency, code, StringComparison.OrdinalIgnoreCase));
            var final = written ?? await Existing(ct) ?? throw new BillingException(502, "The billing system did not confirm the currency price.");
            return Out(final);
        }, ct);
    }

    // ---------------------------------------------------------------- staff: next billing date

    public async Task<NextBillingDateDto> SetNextBillingDateAsync(int id, string? date)
    {
        if (!DateOnly.TryParseExact(date, "yyyy-MM-dd", CultureInfo.InvariantCulture, DateTimeStyles.None, out var day))
            throw new BillingException(400, "date is required and must look like YYYY-MM-DD.");
        using var cts = Budget(true, CancellationToken.None);
        var ct = cts.Token;

        return await _turns.Take("sub|" + id, async () =>
        {
            var current = await ReadSubscription(id, ct);
            var state = State(current);
            if (state is not ("active" or "trialing" or "past_due"))
                throw new BillingException(409, $"A subscription in state '{state}' is not billed, so it has no next billing date to set.");

            var offset = SiteOffset(current);
            var today = DateOnly.FromDateTime(DateTimeOffset.UtcNow.ToOffset(offset).DateTime);
            if (day <= today) throw new BillingException(422, "The next billing date must be after today.");

            bool OnDay(Subscription s) => s.NextAssessmentAt is { } at && DateOnly.FromDateTime(at.ToOffset(offset).DateTime) == day;
            if (OnDay(current)) return new NextBillingDateDto(id, day.ToString("yyyy-MM-dd", CultureInfo.InvariantCulture), state);

            var noon = new DateTimeOffset(day.ToDateTime(new TimeOnly(12, 0)), offset);
            await Write(
                () => Call<SubscriptionResponse, UpdateSubscriptionError>(() => _client.Subscriptions.UpdateSubscription(
                        new Req.Subscriptions.UpdateSubscriptionOperationRequest
                        {
                            SubscriptionId = id,
                            Body = new UpdateSubscriptionRequest { Subscription = new UpdateSubscription { NextBillingAt = noon } },
                        }, requestOptions: SendOnce, cancellationToken: ct),
                    e => e.TryGetErrorListResponseModel(out var m) ? ListMessage(m) : RawOf(e)),
                async proofCt =>
                {
                    var s = await ReadSubscription(id, proofCt);
                    return OnDay(s) ? new SubscriptionResponse { Subscription = s } : null;
                });

            var after = await ReadSubscription(id, ct);
            if (!OnDay(after))
                throw new BillingException(502, "The billing system accepted the date but the subscription's next billing date is not that day.");
            return new NextBillingDateDto(id, day.ToString("yyyy-MM-dd", CultureInfo.InvariantCulture), State(after));
        }, ct);
    }
}
