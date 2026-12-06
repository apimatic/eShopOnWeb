using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;
using System.Net;
using System.Security.Claims;
using System.Text.RegularExpressions;
using System.Threading;
using System.Threading.Tasks;
using MaxioAdvancedBilling;
using MaxioAdvancedBilling.Core.ErrorResponse;
using MaxioAdvancedBilling.Core.Exceptions;
using Microsoft.eShopWeb.ApplicationCore.Entities;
using Microsoft.eShopWeb.ApplicationCore.Interfaces;
using Microsoft.Extensions.Logging;
using E = MaxioAdvancedBilling.Models.Enums;
using M = MaxioAdvancedBilling.Models;
using R = MaxioAdvancedBilling.Requests;

namespace Microsoft.eShopWeb.PublicApi.Billing;

/// <summary>
/// Subscription billing on top of Maxio. Maxio is the only store of plans, customers and subscriptions;
/// the shop catalog only supplies the brands.
/// </summary>
public sealed partial class BillingService
{
    public const string FAMILY_HANDLE_PREFIX = "eshop-brand-";
    private const string CUSTOMER_REFERENCE_PREFIX = "eshop:";
    private const int MAX_PAGES = 50;
    private const int PAGE_SIZE = 100;
    private static readonly TimeSpan CallBudget = TimeSpan.FromSeconds(45);

    // In-process claims for writes a caller can trigger twice (see Assumptions: no store outlives the process here).
    private static readonly ConcurrentDictionary<string, byte> Claims = new();

    private readonly MaxioAdvancedBillingClient _client;
    private readonly IReadRepository<CatalogBrand> _brands;
    private readonly ILogger<BillingService> _logger;

    public BillingService(MaxioAdvancedBillingClient client, IReadRepository<CatalogBrand> brands, ILogger<BillingService> logger)
    {
        _client = client;
        _brands = brands;
        _logger = logger;
    }

    // ------------------------------------------------------------------ budget

    /// <summary>Bounds the whole endpoint call (every SDK call, remedies included) to <see cref="CallBudget"/>.</summary>
    public async Task<T> Bounded<T>(Func<CancellationToken, Task<T>> work, CancellationToken requestAborted)
    {
        using var cts = CancellationTokenSource.CreateLinkedTokenSource(requestAborted);
        cts.CancelAfter(CallBudget);
        try
        {
            return await work(cts.Token);
        }
        catch (OperationCanceledException) when (!requestAborted.IsCancellationRequested)
        {
            throw new BillingException(504, "Billing provider did not answer in time.");
        }
    }

    // ------------------------------------------------------------------ SDK call wrappers (error ladder)

    private static BillingException Refusal(string op, HttpStatusCode status, string? body)
    {
        var code = (int)status;
        var reason = string.IsNullOrWhiteSpace(body) ? $"Billing provider refused {op} ({code})." : $"{op}: {Trim(body)}";
        return code switch
        {
            401 or 403 => new BillingException(500, "Billing is misconfigured.", code),
            429 => new BillingException(503, "Billing provider is busy, try again shortly.", code),
            >= 500 => new BillingException(502, $"Billing provider failed during {op}.", code, unknownOutcome: true),
            _ => new BillingException(code, reason, code),
        };
    }

    private static string Trim(string s) => s.Length <= 400 ? s : s[..400];

    private BillingException? Transport(string op, Exception ex)
    {
        switch (ex)
        {
            case ResponseDeserializationException rde:
                var code = (int)rde.StatusCode;
                _logger.LogError(rde, "Maxio {Op}: unreadable response ({Status})", op, code);
                return code is >= 200 and < 300
                    ? new BillingException(502, $"{op}: billing provider answer could not be read.", code, unknownOutcome: true)
                    : Refusal(op, rde.StatusCode, null);
            case SdkTimeoutException te:
                _logger.LogError(te, "Maxio {Op}: timeout", op);
                return new BillingException(504, $"{op}: billing provider did not answer in time.", unknownOutcome: true, inner: te);
            case SdkConnectionException ce:
                _logger.LogError(ce, "Maxio {Op}: unreachable", op);
                return new BillingException(502, $"{op}: billing provider is unreachable.", unknownOutcome: true, inner: ce);
            case AuthSchemeException ae:
                _logger.LogError(ae, "Maxio {Op}: credentials missing or not applicable", op);
                return new BillingException(500, "Billing is misconfigured.", inner: ae);
            case ApiException api:
                _logger.LogError(api, "Maxio {Op}: unexpected API error {Status}", op, (int)api.StatusCode);
                return Refusal(op, api.StatusCode, null);
            default:
                return null;
        }
    }

    /// <summary>Case B operation (<c>ApiException&lt;RawError&gt;</c>).</summary>
    private async Task<T> Call<T>(string op, CancellationToken ct, Func<CancellationToken, Task<T>> send)
    {
        try
        {
            _logger.LogInformation("Maxio {Op}", op);
            return await send(ct);
        }
        catch (ApiException<RawError> ex)
        {
            throw Refusal(op, ex.StatusCode, ex.Error.ReadAsString());
        }
        catch (Exception ex) when (ex is SdkException)
        {
            throw Transport(op, ex)!;
        }
    }

    /// <summary>Case A operation: <paramref name="describe"/> reads the typed body inside the catch.</summary>
    private async Task<T> Call<T, TError>(string op, CancellationToken ct, Func<CancellationToken, Task<T>> send, Func<TError, string?> describe)
        where TError : ApiError
    {
        try
        {
            _logger.LogInformation("Maxio {Op}", op);
            return await send(ct);
        }
        catch (ApiException<TError> ex)
        {
            var text = describe(ex.Error);
            if (text == null && ex.Error.TryGetRawError(out var raw)) text = raw.ReadAsString();
            throw Refusal(op, ex.StatusCode, text);
        }
        catch (Exception ex) when (ex is SdkException)
        {
            throw Transport(op, ex)!;
        }
    }

    private static string? ErrorList(M.ErrorListResponse1? list) =>
        list == null ? null : string.Join("; ", list.Errors);

    /// <summary>
    /// A write whose connection or answer failed after Maxio may have acted: re-read to settle the outcome
    /// instead of reporting a blind failure. <paramref name="settle"/> returns the result when the write landed, else null.
    /// </summary>
    private async Task<T> Write<T>(string op, CancellationToken ct, Func<Task<T>> write, Func<CancellationToken, Task<T?>> settle)
        where T : class
    {
        try
        {
            return await write();
        }
        catch (BillingException ex) when (ex.UnknownOutcome)
        {
            _logger.LogWarning("Maxio {Op}: outcome unknown ({Message}); re-reading to settle", op, ex.Message);
            T? found;
            try
            {
                found = await settle(ct);
            }
            catch (BillingException settleFailure)
            {
                _logger.LogError(settleFailure, "Maxio {Op}: could not settle the outcome", op);
                throw new BillingException(ex.Status, $"{op}: the outcome is unknown; check before retrying.", unknownOutcome: true, inner: ex);
            }

            if (found != null) return found;
            throw new BillingException(ex.Status, $"{op}: the request did not take effect; you can retry.", inner: ex);
        }
    }

    // ------------------------------------------------------------------ claims

    private IDisposable Claim(string key)
    {
        if (!Claims.TryAdd(key, 0))
        {
            throw new BillingException(409, "The same request is already being processed.");
        }
        return new ClaimRelease(key);
    }

    private sealed class ClaimRelease : IDisposable
    {
        private readonly string _key;
        public ClaimRelease(string key) => _key = key;
        public void Dispose() => Claims.TryRemove(_key, out _);
    }

    // ------------------------------------------------------------------ identity

    /// <summary>The Maxio customer reference of the signed-in shopper (from the JWT Name claim).</summary>
    public static string CustomerReference(ClaimsPrincipal user)
    {
        var name = user.FindFirst(ClaimTypes.Name)?.Value ?? user.Identity?.Name;
        if (string.IsNullOrWhiteSpace(name))
        {
            throw new BillingException(401, "The token carries no user name.");
        }
        return CUSTOMER_REFERENCE_PREFIX + name.Trim().ToLowerInvariant();
    }

    private static string UserEmail(ClaimsPrincipal user)
    {
        var name = (user.FindFirst(ClaimTypes.Name)?.Value ?? "").Trim();
        if (!Regex.IsMatch(name, @"^[^@\s]+@[^@\s]+\.[^@\s]+$"))
        {
            throw new BillingException(400, "Your user name is not an e-mail address, so a billing customer cannot be created for you.");
        }
        return name;
    }

    // ------------------------------------------------------------------ plans (the set this app offers)

    private async Task<(Dictionary<int, string> BrandNames, List<M.ProductFamilyResponse> Families)> OfferedFamilies(CancellationToken ct)
    {
        var brands = await _brands.ListAsync(ct);
        var brandNames = brands.ToDictionary(b => b.Id, b => b.Brand);

        var all = await Call("ListProductFamilies", ct, t => _client.ProductFamilies.ListProductFamilies(new R.ProductFamilies.ListProductFamiliesRequest(), cancellationToken: t));
        var families = all
            .Where(f => f.ProductFamily?.ArchivedAt == null && BrandIdOf(f.ProductFamily?.Handle) is int id && brandNames.ContainsKey(id))
            .ToList();
        return (brandNames, families);
    }

    private static int? BrandIdOf(string? familyHandle) =>
        familyHandle != null && familyHandle.StartsWith(FAMILY_HANDLE_PREFIX, StringComparison.Ordinal)
        && int.TryParse(familyHandle[FAMILY_HANDLE_PREFIX.Length..], NumberStyles.None, CultureInfo.InvariantCulture, out var id)
            ? id : null;

    private async Task<ListPlansResponse> LoadPlans(CancellationToken ct)
    {
        var (brandNames, families) = await OfferedFamilies(ct);
        var result = new ListPlansResponse();
        foreach (var family in families)
        {
            var brandId = BrandIdOf(family.ProductFamily!.Handle)!.Value;
            for (var page = 1; ; page++)
            {
                if (page > MAX_PAGES)
                {
                    result.Truncated = true;
                    break;
                }

                var products = await Call<IReadOnlyList<M.ProductResponse>, MaxioAdvancedBilling.Errors.ListProductsForProductFamilyError>(
                    "ListProductsForProductFamily", ct,
                    t => _client.ProductFamilies.ListProductsForProductFamily(new R.ProductFamilies.ListProductsForProductFamilyRequest
                    {
                        ProductFamilyId = family.ProductFamily.Id!.Value.ToString(CultureInfo.InvariantCulture),
                        Page = page,
                        PerPage = PAGE_SIZE,
                    }, cancellationToken: t),
                    e => e.TryGetString(out var s) ? s : null);

                foreach (var p in products)
                {
                    var prod = p.Product;
                    if (prod?.ArchivedAt != null || prod?.Id == null || prod.Handle == null) continue;
                    result.Plans.Add(ToPlan(prod, brandId, brandNames));
                }

                if (products.Count < PAGE_SIZE) break;
            }
        }
        return result;
    }

    private static PlanDto ToPlan(M.Product prod, int brandId, IReadOnlyDictionary<int, string> brandNames) =>
        new(prod.Id!.Value, prod.Handle!, prod.Name ?? prod.Handle!, (prod.PriceInCents ?? 0) / 100m,
            prod.Interval ?? 1, prod.IntervalUnit?.Value ?? "month", brandId,
            brandNames.TryGetValue(brandId, out var bn) ? bn : null);

    public Task<ListPlansResponse> ListPlans(CancellationToken ct) => Bounded(LoadPlans, ct);

    private async Task<PlanDto> OfferedPlanByHandle(string handle, CancellationToken ct)
    {
        var plans = await LoadPlans(ct);
        var plan = plans.Plans.FirstOrDefault(p => string.Equals(p.Handle, handle, StringComparison.Ordinal));
        if (plan == null) throw new BillingException(404, $"No plan with handle '{handle}' is offered.");
        return plan;
    }

    // ------------------------------------------------------------------ customers

    private async Task<int> EnsureCustomer(ClaimsPrincipal user, CancellationToken ct)
    {
        var reference = CustomerReference(user);
        var existing = await FindCustomer(reference, ct);
        if (existing != null) return existing.Value;

        var email = UserEmail(user);
        try
        {
            return await CreateCustomer(reference, email, ct);
        }
        catch (BillingException ex) when (ex.MaxioStatus == 422)
        {
            // refused: a customer with this reference may have just been made by a concurrent request
            _logger.LogWarning("Maxio CreateCustomer refused (422); re-reading by reference");
            var again = await FindCustomer(reference, ct);
            if (again != null) return again.Value;
            throw;
        }
    }

    private async Task<int?> FindCustomer(string reference, CancellationToken ct)
    {
        try
        {
            var resp = await Call("ReadCustomerByReference", ct, t => _client.Customers.ReadCustomerByReference(new R.Customers.ReadCustomerByReferenceRequest { Reference = reference }, cancellationToken: t));
            return resp.Customer?.Id;
        }
        catch (BillingException ex) when (ex.MaxioStatus == 404)
        {
            return null;
        }
    }

    private async Task<int> CreateCustomer(string reference, string email, CancellationToken ct)
    {
        var local = email[..email.IndexOf('@')];
        var created = await Write("CreateCustomer", ct, () => Call<M.CustomerResponse, MaxioAdvancedBilling.Errors.CreateCustomerError>(
            "CreateCustomer", ct,
            t => _client.Customers.CreateCustomer(new R.Customers.CreateCustomerOperationRequest
            {
                Body = new M.CreateCustomerRequest
                {
                    Customer = new M.CreateCustomer { FirstName = local, LastName = "Shopper", Email = email, Reference = reference },
                },
            }, cancellationToken: t),
            e => e.TryGetCustomerErrorResponse1(out var c) ? CustomerErrors(c) : null),
            async t =>
            {
                var id = await FindCustomer(reference, t);
                return id == null ? null : new M.CustomerResponse { Customer = new M.Customer { Id = id, Reference = reference } };
            });
        return created.Customer?.Id ?? throw new BillingException(502, "CreateCustomer: the answer carried no customer id.");
    }

    private static string? CustomerErrors(M.CustomerErrorResponse1? c) => c == null ? null : System.Text.Json.JsonSerializer.Serialize(c);

    // ------------------------------------------------------------------ subscriptions

    private async Task<M.Subscription> ReadSubscription(int id, CancellationToken ct)
    {
        var resp = await Call("ReadSubscription", ct, t => _client.Subscriptions.ReadSubscription(new R.Subscriptions.ReadSubscriptionRequest { SubscriptionId = id }, cancellationToken: t));
        return resp.Subscription ?? throw new BillingException(502, "ReadSubscription: the answer carried no subscription.");
    }

    /// <summary>The subscription, only when it belongs to the caller; otherwise a 404 that does not reveal it exists.</summary>
    private async Task<M.Subscription> ReadOwned(ClaimsPrincipal user, int id, CancellationToken ct)
    {
        var reference = CustomerReference(user);
        M.Subscription sub;
        try
        {
            sub = await ReadSubscription(id, ct);
        }
        catch (BillingException ex) when (ex.MaxioStatus == 404)
        {
            throw new BillingException(404, "Subscription not found.");
        }
        if (!string.Equals(sub.Customer?.Reference, reference, StringComparison.Ordinal))
        {
            throw new BillingException(404, "Subscription not found.");
        }
        return sub;
    }

    private static SubscriptionDto ToDto(M.Subscription s)
    {
        if (s.BalanceInCents == null)
        {
            throw new BillingException(502, "The billing provider did not report the balance of this subscription.");
        }
        return new SubscriptionDto(
            s.Id ?? 0,
            s.State?.Value ?? "unknown",
            s.Product?.Handle,
            s.Product?.Name,
            s.Product?.Id,
            s.BalanceInCents <= 0,
            s.NextAssessmentAt ?? s.CurrentPeriodEndsAt,
            s.CanceledAt);
    }

    public Task<SubscriptionDto> GetSubscription(ClaimsPrincipal user, int id, CancellationToken ct) =>
        Bounded(async t => ToDto(await ReadOwned(user, id, t)), ct);

    public Task<SubscriptionDto> Subscribe(ClaimsPrincipal user, string? planHandle, CancellationToken ct) =>
        Bounded(async t =>
        {
            if (string.IsNullOrWhiteSpace(planHandle)) throw new BillingException(400, "planHandle is required.");
            var reference = CustomerReference(user);
            var plan = await OfferedPlanByHandle(planHandle.Trim(), t);

            using var claim = Claim($"subscribe|{reference}|{plan.Handle}");
            var customerId = await EnsureCustomer(user, t);
            var collection = await CollectionMethodForSite(t);
            var subRef = "eshop-sub-" + Guid.NewGuid().ToString("N");

            M.SubscriptionResponse created;
            try
            {
                created = await SendCreateSubscription(customerId, plan.Handle, collection, subRef, t);
            }
            catch (BillingException ex) when (ex.MaxioStatus == 422)
            {
                // refused: when the customer is absent, make it, then send the write once more
                if (!await CustomerMissing(reference, t)) throw;
                _logger.LogWarning("Maxio CreateSubscription refused: customer missing; creating it");
                customerId = await CreateCustomer(reference, UserEmail(user), t);
                created = await SendCreateSubscription(customerId, plan.Handle, collection, subRef, t);
            }

            var id = created.Subscription?.Id ?? throw new BillingException(502, "CreateSubscription: the answer carried no subscription id.");
            return ToDto(await ReadSubscription(id, t));
        }, ct);

    private async Task<bool> CustomerMissing(string reference, CancellationToken ct) => await FindCustomer(reference, ct) == null;

    private Task<M.SubscriptionResponse> SendCreateSubscription(int customerId, string handle, E.CollectionMethod collection, string subRef, CancellationToken ct) =>
        Write("CreateSubscription", ct, () => Call<M.SubscriptionResponse, MaxioAdvancedBilling.Errors.CreateSubscriptionError>(
            "CreateSubscription", ct,
            t => _client.Subscriptions.CreateSubscription(new R.Subscriptions.CreateSubscriptionOperationRequest
            {
                Body = new M.CreateSubscriptionRequest
                {
                    Subscription = new M.CreateSubscription
                    {
                        ProductHandle = handle,
                        CustomerId = customerId,
                        PaymentCollectionMethod = collection,
                        Reference = subRef,
                    },
                },
            }, cancellationToken: t),
            e => e.TryGetErrorListResponse1(out var l) ? ErrorList(l) : null),
            async t =>
            {
                try
                {
                    return await Call<M.SubscriptionResponse, MaxioAdvancedBilling.Errors.FindSubscriptionError>(
                        "FindSubscription", t,
                        x => _client.Subscriptions.FindSubscription(new R.Subscriptions.FindSubscriptionRequest { Reference = subRef }, cancellationToken: x),
                        e => null);
                }
                catch (BillingException ex) when (ex.MaxioStatus == 404)
                {
                    return null;
                }
            });

    /// <summary>Signup has no card: pick the collection method the site accepts without a payment profile.</summary>
    private async Task<E.CollectionMethod> CollectionMethodForSite(CancellationToken ct)
    {
        var site = await Call("ReadSite", ct, t => _client.Sites.ReadSite(cancellationToken: t));
        if (site.Site?.Test != true)
        {
            _logger.LogWarning("The Maxio site is not flagged as a test site.");
        }
        return site.Site?.RelationshipInvoicingEnabled == true ? E.CollectionMethod.Remittance : E.CollectionMethod.Remittance;
    }

    // ------------------------------------------------------------------ pause / resume / cancel / restart

    private static bool Is(M.Subscription s, E.SubscriptionState state) => s.State != null && s.State == state;

    public Task<SubscriptionDto> Pause(ClaimsPrincipal user, int id, CancellationToken ct) =>
        Bounded(async t =>
        {
            var sub = await ReadOwned(user, id, t);
            if (Is(sub, E.SubscriptionState.OnHold)) return ToDto(sub);
            if (Is(sub, E.SubscriptionState.Canceled) || Is(sub, E.SubscriptionState.Expired))
            {
                throw new BillingException(409, $"A {sub.State!.Value} subscription cannot be paused.");
            }
            if (sub.NextAssessmentAt is { } next && next - DateTimeOffset.UtcNow < TimeSpan.FromHours(24))
            {
                throw new BillingException(409, "A subscription cannot be paused within 24 hours of its next billing.");
            }

            try
            {
                await StatusWrite("PauseSubscription", id, t,
                    () => Call<M.SubscriptionResponse, MaxioAdvancedBilling.Errors.PauseSubscriptionError>(
                        "PauseSubscription", t,
                        x => _client.SubscriptionStatus.PauseSubscription(new R.SubscriptionStatus.PauseSubscriptionRequest { SubscriptionId = id }, cancellationToken: x),
                        e => e.TryGetErrorListResponse1(out var l) ? ErrorList(l) : null),
                    s => Is(s, E.SubscriptionState.OnHold));
            }
            catch (BillingException ex) when (ex.MaxioStatus == 422)
            {
                var now = await ReadSubscription(id, t);
                if (Is(now, E.SubscriptionState.OnHold)) return ToDto(now); // already done
                throw;
            }
            return ToDto(await ReadSubscription(id, t));
        }, ct);

    public Task<SubscriptionDto> Resume(ClaimsPrincipal user, int id, CancellationToken ct) =>
        Bounded(async t =>
        {
            var sub = await ReadOwned(user, id, t);
            if (Is(sub, E.SubscriptionState.Canceled))
            {
                throw new BillingException(409, "A canceled subscription cannot be resumed; restart it instead.");
            }
            if (!Is(sub, E.SubscriptionState.OnHold))
            {
                return ToDto(sub); // not paused: already running
            }

            try
            {
                await ResumeWrite(id, t);
            }
            catch (BillingException ex) when (ex.MaxioStatus == 422)
            {
                var now = await ReadSubscription(id, t);
                if (!Is(now, E.SubscriptionState.OnHold) && !Is(now, E.SubscriptionState.Canceled)) return ToDto(now); // already resumed
                throw;
            }
            return ToDto(await ReadSubscription(id, t));
        }, ct);

    private Task<M.SubscriptionResponse> ResumeWrite(int id, CancellationToken t) =>
        StatusWrite("ResumeSubscription", id, t,
            () => Call<M.SubscriptionResponse, MaxioAdvancedBilling.Errors.ResumeSubscriptionError>(
                "ResumeSubscription", t,
                x => _client.SubscriptionStatus.ResumeSubscription(new R.SubscriptionStatus.ResumeSubscriptionRequest { SubscriptionId = id }, cancellationToken: x),
                e => e.TryGetErrorListResponse1(out var l) ? ErrorList(l) : null),
            s => !Is(s, E.SubscriptionState.OnHold));

    public Task<SubscriptionDto> Cancel(ClaimsPrincipal user, int id, CancellationToken ct) =>
        Bounded(async t =>
        {
            var sub = await ReadOwned(user, id, t);
            if (Is(sub, E.SubscriptionState.Canceled)) return ToDto(sub);

            try
            {
                await StatusWrite("CancelSubscription", id, t,
                    () => Call<M.SubscriptionResponse, MaxioAdvancedBilling.Errors.CancelSubscriptionError>(
                        "CancelSubscription", t,
                        x => _client.SubscriptionStatus.CancelSubscription(new R.SubscriptionStatus.CancelSubscriptionRequest { SubscriptionId = id }, cancellationToken: x),
                        e => e.TryGetCancelSubscriptionErrorResponse(out var c) ? System.Text.Json.JsonSerializer.Serialize(c)
                            : e.TryGetNoContent(out var nc) ? nc.ReadAsString() : null),
                    s => Is(s, E.SubscriptionState.Canceled));
            }
            catch (BillingException ex) when (ex.MaxioStatus == 422)
            {
                var now = await ReadSubscription(id, t);
                if (Is(now, E.SubscriptionState.Canceled)) return ToDto(now); // already canceled
                throw;
            }
            return ToDto(await ReadSubscription(id, t));
        }, ct);

    public Task<SubscriptionDto> Restart(ClaimsPrincipal user, int id, CancellationToken ct) =>
        Bounded(async t =>
        {
            var sub = await ReadOwned(user, id, t);
            if (Is(sub, E.SubscriptionState.OnHold))
            {
                throw new BillingException(409, "This subscription is paused, not canceled; resume it instead.");
            }
            if (!IsRestartable(sub)) return ToDto(sub); // already running

            try
            {
                await ReactivateWrite(id, t);
            }
            catch (BillingException ex) when (ex.MaxioStatus == 422)
            {
                var now = await ReadSubscription(id, t);
                if (!IsRestartable(now) && !Is(now, E.SubscriptionState.OnHold)) return ToDto(now); // already running
                throw;
            }
            return ToDto(await ReadSubscription(id, t));
        }, ct);

    private static bool IsRestartable(M.Subscription s) =>
        Is(s, E.SubscriptionState.Canceled) || Is(s, E.SubscriptionState.Unpaid) || Is(s, E.SubscriptionState.TrialEnded);

    private Task<M.SubscriptionResponse> ReactivateWrite(int id, CancellationToken t) =>
        StatusWrite("ReactivateSubscription", id, t,
            () => Call<M.SubscriptionResponse, MaxioAdvancedBilling.Errors.ReactivateSubscriptionError>(
                "ReactivateSubscription", t,
                x => _client.SubscriptionStatus.ReactivateSubscription(new R.SubscriptionStatus.ReactivateSubscriptionOperationRequest
                {
                    SubscriptionId = id,
                    Body = new M.ReactivateSubscriptionRequest { Resume = true, PreserveBalance = true },
                }, cancellationToken: x),
                e => e.TryGetErrorListResponse1(out var l) ? ErrorList(l) : null),
            s => !IsRestartable(s));

    /// <summary>A subscription-status write; when its outcome is unknown the subscription is re-read and judged by <paramref name="landed"/>.</summary>
    private Task<M.SubscriptionResponse> StatusWrite(string op, int id, CancellationToken ct, Func<Task<M.SubscriptionResponse>> write, Func<M.Subscription, bool> landed) =>
        Write(op, ct, write, async t =>
        {
            var s = await ReadSubscription(id, t);
            return landed(s) ? new M.SubscriptionResponse { Subscription = s } : null;
        });

    // ------------------------------------------------------------------ switch plan

    public Task<SubscriptionDto> Switch(ClaimsPrincipal user, int id, string? planHandle, CancellationToken ct) =>
        Bounded(async t =>
        {
            if (string.IsNullOrWhiteSpace(planHandle)) throw new BillingException(400, "planHandle is required.");
            var handle = planHandle.Trim();
            var sub = await ReadOwned(user, id, t);
            var plan = await OfferedPlanByHandle(handle, t);
            if (string.Equals(sub.Product?.Handle, plan.Handle, StringComparison.Ordinal))
            {
                throw new BillingException(409, "The subscription is already on that plan.");
            }

            try
            {
                await MigrateWrite(id, plan.Handle, t);
            }
            catch (BillingException ex) when (ex.MaxioStatus == 422)
            {
                // refused: not in a state that accepts a plan change. Bring it into one, then send the write once more.
                var now = await ReadSubscription(id, t);
                if (IsRestartable(now))
                {
                    _logger.LogWarning("Maxio MigrateSubscriptionProduct refused on a {State} subscription; reactivating first", now.State?.Value);
                    await ReactivateWrite(id, t);
                }
                else if (Is(now, E.SubscriptionState.OnHold))
                {
                    _logger.LogWarning("Maxio MigrateSubscriptionProduct refused on a paused subscription; resuming first");
                    await ResumeWrite(id, t);
                }
                else
                {
                    throw;
                }
                await MigrateWrite(id, plan.Handle, t);
            }

            var after = await ReadSubscription(id, t);
            if (!string.Equals(after.Product?.Handle, plan.Handle, StringComparison.Ordinal))
            {
                throw new BillingException(502, "The plan change could not be confirmed with the billing provider.");
            }
            return ToDto(after);
        }, ct);

    private Task<M.SubscriptionResponse> MigrateWrite(int id, string handle, CancellationToken t) =>
        Write("MigrateSubscriptionProduct", t,
            () => Call<M.SubscriptionResponse, MaxioAdvancedBilling.Errors.MigrateSubscriptionProductError>(
                "MigrateSubscriptionProduct", t,
                x => _client.SubscriptionProducts.MigrateSubscriptionProduct(new R.SubscriptionProducts.MigrateSubscriptionProductRequest
                {
                    SubscriptionId = id,
                    Body = new M.SubscriptionProductMigrationRequest
                    {
                        Migration = new M.SubscriptionProductMigration { ProductHandle = handle },
                    },
                }, cancellationToken: x),
                e => e.TryGetErrorListResponse1(out var l) ? ErrorList(l) : null),
            async x =>
            {
                var s = await ReadSubscription(id, x);
                return string.Equals(s.Product?.Handle, handle, StringComparison.Ordinal) ? new M.SubscriptionResponse { Subscription = s } : null;
            });
}
