using System;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;
using System.Text.RegularExpressions;
using System.Threading;
using System.Threading.Tasks;
using MaxioAdvancedBilling;
using MaxioAdvancedBilling.Core.ErrorResponse;
using MaxioAdvancedBilling.Core.Exceptions;
using MaxioAdvancedBilling.Models;
using MaxioAdvancedBilling.Models.Enums;
using MaxioAdvancedBilling.Requests.Customers;
using MaxioAdvancedBilling.Requests.ProductFamilies;
using MaxioAdvancedBilling.Requests.ProductPricePoints;
using MaxioAdvancedBilling.Requests.SubscriptionProducts;
using MaxioAdvancedBilling.Requests.Subscriptions;
using MaxioAdvancedBilling.Requests.SubscriptionStatus;
using Microsoft.AspNetCore.Identity;
using Microsoft.eShopWeb.ApplicationCore.Entities;
using Microsoft.eShopWeb.ApplicationCore.Interfaces;
using Microsoft.eShopWeb.Infrastructure.Data;
using Microsoft.eShopWeb.Infrastructure.Identity;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Logging;

namespace Microsoft.eShopWeb.PublicApi.Billing;

/// <summary>
/// Subscription billing with Maxio as the system of record. Every public method is one endpoint's work.
/// Nothing here is stubbed: every call goes through the Maxio SDK.
/// </summary>
public sealed partial class MaxioBillingService
{
    private const int MAX_PAGES = 50;
    private const int PER_PAGE = 20;
    private static readonly TimeSpan CallBudget = TimeSpan.FromSeconds(100);
    private static readonly TimeSpan ClaimLease = TimeSpan.FromMinutes(5);
    // Maxio allows 4 concurrent calls per site.
    private static readonly SemaphoreSlim Gate = new(4);
    private static readonly Regex FamilyHandle = new("^brand-(\\d+)$", RegexOptions.Compiled);

    private readonly MaxioAdvancedBillingClient _client;
    private readonly CatalogContext _db;
    private readonly IReadRepository<CatalogBrand> _brands;
    private readonly UserManager<ApplicationUser> _users;
    private readonly ILogger<MaxioBillingService> _log;

    public MaxioBillingService(MaxioAdvancedBillingClient client, CatalogContext db,
        IReadRepository<CatalogBrand> brands, UserManager<ApplicationUser> users, ILogger<MaxioBillingService> log)
    {
        _client = client;
        _db = db;
        _brands = brands;
        _users = users;
        _log = log;
    }

    // ------------------------------------------------------------------ plumbing

    /// <summary>Runs one endpoint's work under a whole-call budget linked to the request's abort token.</summary>
    private async Task<T> Budgeted<T>(Func<CancellationToken, Task<T>> work, CancellationToken requestAborted)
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

    private static BillingException Refuse(System.Net.HttpStatusCode status, string? detail)
    {
        var code = (int)status;
        var text = string.IsNullOrWhiteSpace(detail) ? "The billing provider refused the request." : detail!;
        if (text.Length > 500) text = text[..500];
        return code switch
        {
            401 or 403 => new BillingException(502, "Billing provider unavailable."),
            429 => new BillingException(503, "Billing provider is busy; try again shortly."),
            >= 400 and < 500 => new BillingException(code, text),
            _ => new BillingException(502, "Billing provider failed."),
        };
    }

    private BillingException Translate(SdkException ex)
    {
        _log.LogWarning("Maxio call failed: {Kind} {Call}", ex.GetType().Name, ex.Message);
        return ex switch
        {
            SdkConnectionException => new MaxioUnreachableException("Billing provider unreachable or timed out.", ex),
            ResponseDeserializationException rde when (int)rde.StatusCode >= 400 && (int)rde.StatusCode < 500 => Refuse(rde.StatusCode, null),
            ResponseDeserializationException => new BillingException(502, "The billing provider returned a response that could not be processed.", ex),
            ApiException api => Refuse(api.StatusCode, null),
            _ => new BillingException(502, "Billing provider unavailable.", ex),
        };
    }

    /// <summary>One Maxio call whose operation throws <c>ApiException&lt;RawError&gt;</c> (Case B).</summary>
    private async Task<T> Send<T>(Func<CancellationToken, Task<T>> call, CancellationToken ct)
    {
        await Gate.WaitAsync(ct);
        try
        {
            return await call(ct);
        }
        catch (ApiException<RawError> ex)
        {
            _log.LogInformation("Maxio refused: HTTP {Status}", (int)ex.StatusCode);
            throw Refuse(ex.StatusCode, ex.Error.ReadAsString());
        }
        catch (SdkException ex)
        {
            throw Translate(ex);
        }
        finally
        {
            Gate.Release();
        }
    }

    /// <summary>One Maxio call whose operation has a typed error (Case A).</summary>
    private async Task<T> SendA<T, TError>(Func<CancellationToken, Task<T>> call, Func<TError, string?> describe, CancellationToken ct)
        where TError : ApiError
    {
        await Gate.WaitAsync(ct);
        try
        {
            return await call(ct);
        }
        catch (ApiException<TError> ex)
        {
            string? detail = describe(ex.Error);
            if (detail == null && ex.Error.TryGetRawError(out var raw)) detail = raw.ReadAsString();
            _log.LogInformation("Maxio refused: HTTP {Status} {Detail}", (int)ex.StatusCode, detail);
            throw Refuse(ex.StatusCode, detail);
        }
        catch (SdkException ex)
        {
            throw Translate(ex);
        }
        finally
        {
            Gate.Release();
        }
    }

    private static string? Errs(ErrorListResponse1? e) => e == null ? null : string.Join("; ", e.Errors);

    private static string? Errs(ErrorArrayMapResponse1? e) =>
        e?.Errors == null ? null : string.Join("; ", e.Errors.Select(kv => $"{kv.Key}: {kv.Value}"));

    // ------------------------------------------------------------------ claims

    /// <summary>
    /// Claim -> SDK call -> release. The primary key (Kind, Key) refuses a second concurrent claimant;
    /// an expired claim (crashed request) is taken over.
    /// </summary>
    private async Task<bool> TryClaim(string kind, string key, CancellationToken ct)
    {
        for (var attempt = 0; attempt < 2; attempt++)
        {
            var now = DateTimeOffset.UtcNow;
            _db.MaxioClaims.Add(new MaxioClaim { Kind = kind, Key = key, CreatedAt = now, ExpiresAt = now + ClaimLease });
            try
            {
                await _db.SaveChangesAsync(ct);
                return true;
            }
            catch (Exception ex) when (IsDuplicateKey(ex))
            {
                _db.ChangeTracker.Clear();
                var existing = await _db.MaxioClaims.FirstOrDefaultAsync(c => c.Kind == kind && c.Key == key, ct);
                if (existing == null || existing.ExpiresAt > DateTimeOffset.UtcNow) return false;
                _log.LogWarning("Taking over expired Maxio claim {Kind}", kind);
                _db.MaxioClaims.Remove(existing);
                try { await _db.SaveChangesAsync(ct); }
                catch (Exception ex2) when (IsDuplicateKey(ex2) || ex2 is DbUpdateConcurrencyException) { _db.ChangeTracker.Clear(); return false; }
            }
        }
        return false;
    }

    // SQL Server reports a primary-key clash as DbUpdateException; the EF in-memory provider (tests) as ArgumentException.
    private static bool IsDuplicateKey(Exception ex) => ex is DbUpdateException or ArgumentException;

    private async Task ReleaseClaim(string kind, string key)
    {
        try
        {
            _db.ChangeTracker.Clear();
            var existing = await _db.MaxioClaims.FirstOrDefaultAsync(c => c.Kind == kind && c.Key == key);
            if (existing != null)
            {
                _db.MaxioClaims.Remove(existing);
                await _db.SaveChangesAsync();
            }
        }
        catch (Exception ex)
        {
            _log.LogError(ex, "Could not release Maxio claim {Kind}; it expires on its own", kind);
        }
    }

    /// <summary>Runs <paramref name="work"/> while holding the claim; 409 when someone else holds it.</summary>
    private async Task<T> Claimed<T>(string kind, string key, string busyMessage, Func<Task<T>> work, CancellationToken ct)
    {
        if (!await TryClaim(kind, key, ct)) throw new BillingException(409, busyMessage);
        try
        {
            return await work();
        }
        finally
        {
            await ReleaseClaim(kind, key);
        }
    }

    // ------------------------------------------------------------------ catalog mapping (brand -> product family)

    private static string FamilyHandleFor(int brandId) => $"brand-{brandId}";

    private async Task<Dictionary<int, CatalogBrand>> BrandsById(CancellationToken ct) =>
        (await _brands.ListAsync(ct)).ToDictionary(b => b.Id);

    private sealed record PlanRef(Product Product, CatalogBrand Brand);

    /// <summary>The plans this application offers: non-archived products in the family of a real catalog brand.</summary>
    private async Task<(List<PlanRef> Plans, bool Truncated)> ResolvePlans(CancellationToken ct)
    {
        var brands = await BrandsById(ct);
        var families = await Send(t => _client.ProductFamilies.ListProductFamilies(new ListProductFamiliesRequest(), cancellationToken: t), ct);
        var plans = new List<PlanRef>();
        var truncated = false;
        foreach (var fr in families)
        {
            var family = fr.ProductFamily;
            var m = family?.Handle == null ? null : FamilyHandle.Match(family.Handle);
            if (family?.Id == null || m == null || !m.Success) continue;
            if (!brands.TryGetValue(int.Parse(m.Groups[1].Value, CultureInfo.InvariantCulture), out var brand)) continue;

            var page = 1;
            while (true)
            {
                if (page > MAX_PAGES) { truncated = true; break; }
                var p = page;
                var products = await SendA<IReadOnlyList<ProductResponse>, MaxioAdvancedBilling.Errors.ListProductsForProductFamilyError>(
                    t => _client.ProductFamilies.ListProductsForProductFamily(new ListProductsForProductFamilyRequest
                    {
                        ProductFamilyId = family.Id.Value.ToString(CultureInfo.InvariantCulture),
                        Page = p,
                        PerPage = PER_PAGE,
                    }, cancellationToken: t),
                    e => e.TryGetString(out var s) ? s : null, ct);
                if (products.Count == 0) break;
                foreach (var pr in products)
                {
                    if (pr.Product.ArchivedAt == null) plans.Add(new PlanRef(pr.Product, brand));
                }
                page++;
            }
        }
        return (plans, truncated);
    }

    private static PlanDto ToDto(PlanRef p, IEnumerable<CurrencyPrice>? currencyPrices = null) => new()
    {
        PlanId = p.Product.Id ?? 0,
        Handle = p.Product.Handle ?? string.Empty,
        Name = p.Product.Name ?? string.Empty,
        BrandId = p.Brand.Id,
        Brand = p.Brand.Brand,
        MonthlyPrice = (p.Product.PriceInCents ?? 0) / 100m,
        CurrencyPrices = (currencyPrices ?? Enumerable.Empty<CurrencyPrice>())
            .Where(c => c.Currency != null && c.Price != null)
            .Select(c => new CurrencyPriceDto { Currency = c.Currency!, Price = (decimal)c.Price!.Value, FormattedPrice = c.FormattedPrice })
            .ToList(),
    };

    /// <summary>The currency prices on a product's default price point (empty when there are none).</summary>
    private async Task<(ProductPricePoint? Point, IReadOnlyList<CurrencyPrice> Prices)> DefaultPricePoint(int productId, CancellationToken ct)
    {
        var resp = await Send(t => _client.ProductPricePoints.ListProductPricePoints(new ListProductPricePointsRequest
        {
            ProductId = productId,
            CurrencyPrices = true,
            FilterType = new List<PricePointType> { PricePointType.Default },
        }, cancellationToken: t), ct);
        var point = resp.PricePoints.FirstOrDefault();
        return (point, point?.CurrencyPrices ?? new List<CurrencyPrice>());
    }

    // ------------------------------------------------------------------ feature 1: plans

    public Task<ListPlansResponse> ListPlans(Guid correlationId, CancellationToken requestAborted) => Budgeted(async ct =>
    {
        var (plans, truncated) = await ResolvePlans(ct);
        var response = new ListPlansResponse(correlationId) { Truncated = truncated };
        foreach (var plan in plans)
        {
            var (_, prices) = await DefaultPricePoint(plan.Product.Id!.Value, ct);
            response.Plans.Add(ToDto(plan, prices));
        }
        return response;
    }, requestAborted);

    private async Task<PlanRef> RequirePlanByHandle(string? handle, CancellationToken ct)
    {
        if (string.IsNullOrWhiteSpace(handle)) throw new BillingException(400, "planHandle is required.");
        var (plans, truncated) = await ResolvePlans(ct);
        var plan = plans.FirstOrDefault(p => string.Equals(p.Product.Handle, handle.Trim(), StringComparison.OrdinalIgnoreCase));
        if (plan == null)
        {
            throw new BillingException(truncated ? 503 : 404, truncated
                ? "The plan list is too large to verify the plan right now."
                : $"No plan with handle '{handle}' is offered.");
        }
        return plan;
    }

    // ------------------------------------------------------------------ shopper identity

    private static string UserReference(string userName) => "eshop-user:" + userName.Trim().ToLowerInvariant();

    private async Task<Customer> EnsureCustomer(string userName, string userRef, CancellationToken ct)
    {
        async Task<Customer?> Find()
        {
            try
            {
                return (await Send(t => _client.Customers.ReadCustomerByReference(new ReadCustomerByReferenceRequest { Reference = userRef }, cancellationToken: t), ct)).Customer;
            }
            catch (BillingException ex) when (ex.Status == 404)
            {
                return null;
            }
        }

        var existing = await Find();
        if (existing != null) return existing;

        if (!await TryClaim("customer", userRef, ct))
        {
            // Another request is creating this shopper's customer: wait briefly for it and reuse it.
            for (var i = 0; i < 10; i++)
            {
                await Task.Delay(500, ct);
                var other = await Find();
                if (other != null) return other;
            }
            throw new BillingException(409, "Your billing profile is being created; try again shortly.");
        }

        try
        {
            var user = await _users.FindByNameAsync(userName);
            var email = user?.Email;
            if (string.IsNullOrWhiteSpace(email)) email = userName.Contains('@') ? userName : $"{userName}@example.com";
            var first = userName.Split('@')[0];
            try
            {
                return (await SendA<CustomerResponse, MaxioAdvancedBilling.Errors.CreateCustomerError>(
                    t => _client.Customers.CreateCustomer(new CreateCustomerOperationRequest
                    {
                        Body = new CreateCustomerRequest
                        {
                            Customer = new CreateCustomer { FirstName = first, LastName = "Shopper", Email = email!, Reference = userRef },
                        },
                    }, cancellationToken: t),
                    e => e.TryGetCustomerErrorResponse1(out var c) ? c.Errors?.ToString() : null, ct)).Customer;
            }
            catch (MaxioUnreachableException)
            {
                // Outcome unknown: look the customer up by the reference we sent.
                var found = await Find();
                if (found != null) return found;
                throw;
            }
        }
        finally
        {
            await ReleaseClaim("customer", userRef);
        }
    }

    private Task<Subscription> ReadSub(int id, CancellationToken ct) =>
        Send(t => _client.Subscriptions.ReadSubscription(new ReadSubscriptionRequest { SubscriptionId = id }, cancellationToken: t), ct)
            .ContinueWith(t => t.Result.Subscription ?? throw new BillingException(502, "Billing provider returned no subscription."),
                TaskContinuationOptions.OnlyOnRanToCompletion);

    private async Task<Subscription> LoadOwned(int subscriptionId, string userName, CancellationToken ct)
    {
        Subscription sub;
        try
        {
            sub = await ReadSub(subscriptionId, ct);
        }
        catch (BillingException ex) when (ex.Status == 404)
        {
            throw new BillingException(404, "Subscription not found.");
        }
        if (!string.Equals(sub.Customer?.Reference, UserReference(userName), StringComparison.Ordinal))
        {
            throw new BillingException(404, "Subscription not found.");
        }
        return sub;
    }

    private static SubscriptionDto ToDto(Subscription s)
    {
        // balance_in_cents is what the shopper still owes; null means Maxio did not say.
        if (s.BalanceInCents == null) throw new BillingException(502, "The billing provider did not report a balance for this subscription.");
        return new SubscriptionDto
        {
            SubscriptionId = s.Id ?? 0,
            State = s.State?.Value ?? "unknown",
            PlanId = s.Product?.Id,
            PlanHandle = s.Product?.Handle,
            PlanName = s.Product?.Name,
            Paid = s.BalanceInCents.Value <= 0,
            Balance = s.BalanceInCents.Value / 100m,
            NextBillingAt = s.CurrentPeriodEndsAt,
            CanceledAt = s.CanceledAt,
            AutomaticallyResumeAt = s.AutomaticallyResumeAt,
        };
    }

    // ------------------------------------------------------------------ feature 2: subscribe

    private static readonly HashSet<string> DeadStates = new() { "canceled", "expired", "failed_to_create" };

    public Task<SubscriptionDto> Subscribe(string userName, string? planHandle, CancellationToken requestAborted) => Budgeted(async ct =>
    {
        var plan = await RequirePlanByHandle(planHandle, ct);
        var userRef = UserReference(userName);
        return await Claimed("subscribe", $"{userRef}|{plan.Product.Handle}",
            "A subscription request for this plan is already in progress.", async () =>
        {
            var customer = await EnsureCustomer(userName, userRef, ct);

            // Several different plans are fine; a second live subscription to the same plan is not.
            var page = 1;
            while (true)
            {
                if (page > MAX_PAGES) throw new BillingException(503, "Cannot verify your existing subscriptions right now.");
                var p = page;
                var subs = await Send(t => _client.Subscriptions.ListSubscriptions(new ListSubscriptionsRequest
                {
                    CustomerId = customer.Id, Page = p, PerPage = PER_PAGE,
                }, cancellationToken: t), ct);
                if (subs.Count == 0) break;
                if (subs.Any(s => s.Subscription?.Product?.Handle == plan.Product.Handle
                    && !DeadStates.Contains(s.Subscription.State?.Value ?? string.Empty)))
                {
                    throw new BillingException(409, "You already have a live subscription to this plan.");
                }
                page++;
            }

            var site = (await Send(t => _client.Sites.ReadSite(cancellationToken: t), ct)).Site;
            var methods = site.RelationshipInvoicingEnabled == true
                ? new[] { CollectionMethod.Remittance, CollectionMethod.Invoice }
                : new[] { CollectionMethod.Invoice, CollectionMethod.Remittance };

            var token = "eshop-sub:" + Guid.NewGuid().ToString("N");
            for (var i = 0; i < methods.Length; i++)
            {
                var method = methods[i];
                try
                {
                    var created = await SendA<SubscriptionResponse, MaxioAdvancedBilling.Errors.CreateSubscriptionError>(
                        t => _client.Subscriptions.CreateSubscription(new CreateSubscriptionOperationRequest
                        {
                            Body = new CreateSubscriptionRequest
                            {
                                Subscription = new CreateSubscription
                                {
                                    ProductHandle = plan.Product.Handle,
                                    CustomerReference = userRef,
                                    PaymentCollectionMethod = method,
                                    Reference = token,
                                },
                            },
                        }, cancellationToken: t), e => Errs(e.TryGetErrorListResponse1(out var l) ? l : null), ct);
                    return ToDto(created.Subscription!);
                }
                catch (MaxioUnreachableException)
                {
                    // Outcome unknown: search Maxio for the reference stamped on this attempt.
                    var found = await FindByReference(token, ct);
                    if (found != null) return ToDto(found);
                    throw new BillingException(503, "The subscription was not created; please try again.");
                }
                catch (BillingException ex) when (i + 1 < methods.Length && ex.Status == 422
                    && ex.Message.Contains("collection", StringComparison.OrdinalIgnoreCase))
                {
                    _log.LogWarning("Maxio refused collection method {Method}; trying the other", method.Value);
                }
            }
            throw new BillingException(422, "The billing provider could not create the subscription.");
        }, ct);
    }, requestAborted);

    private async Task<Subscription?> FindByReference(string reference, CancellationToken ct)
    {
        try
        {
            var r = await SendA<SubscriptionResponse, MaxioAdvancedBilling.Errors.FindSubscriptionError>(
                t => _client.Subscriptions.FindSubscription(new FindSubscriptionRequest { Reference = reference }, cancellationToken: t),
                e => e.TryGetNoContent(out _) ? "not found" : null, ct);
            return r.Subscription;
        }
        catch (BillingException)
        {
            return null; // not found, or the re-read failed as well: the outcome stays unknown to the caller
        }
    }

    // ------------------------------------------------------------------ feature 3: subscription page

    public Task<SubscriptionDto> GetSubscription(string userName, int subscriptionId, CancellationToken requestAborted) =>
        Budgeted(async ct => ToDto(await LoadOwned(subscriptionId, userName, ct)), requestAborted);

    // ------------------------------------------------------------------ features 4-6: state changes

    private static bool Is(Subscription s, params SubscriptionState[] states) => s.State != null && states.Any(x => s.State == x);

    /// <summary>
    /// One state-changing call on a subscription the caller owns, one at a time per subscription. When the
    /// connection fails after Maxio may have acted, the subscription is re-read and the outcome settled.
    /// </summary>
    private Task<SubscriptionDto> StateChange(string userName, int id, Func<Subscription, BillingException?> precheck,
        Func<Subscription, CancellationToken, Task<Subscription>> apply, Func<Subscription, bool> reached, CancellationToken requestAborted) =>
        Budgeted(async ct =>
        {
            var current = await LoadOwned(id, userName, ct);
            var refusal = precheck(current);
            if (refusal != null) throw refusal;
            return await Claimed("sub-op", id.ToString(CultureInfo.InvariantCulture),
                "Another change to this subscription is in progress.", async () =>
            {
                try
                {
                    return ToDto(await apply(current, ct));
                }
                catch (MaxioUnreachableException)
                {
                    var after = await ReadSub(id, ct);
                    if (reached(after)) return ToDto(after);
                    throw new BillingException(503, "The billing provider did not confirm the change; check the subscription and retry.");
                }
            }, ct);
        }, requestAborted);

    public Task<SubscriptionDto> Pause(string userName, int id, CancellationToken ct) => StateChange(userName, id,
        s =>
        {
            if (!Is(s, SubscriptionState.Active, SubscriptionState.Trialing))
                return new BillingException(409, $"Only an active subscription can be paused (it is {s.State?.Value}).");
            var next = s.NextAssessmentAt ?? s.CurrentPeriodEndsAt;
            if (next != null && next.Value - DateTimeOffset.UtcNow < TimeSpan.FromHours(24))
                return new BillingException(409, "A subscription cannot be paused within 24 hours of its next billing date.");
            return null;
        },
        async (s, t) => (await SendA<SubscriptionResponse, MaxioAdvancedBilling.Errors.PauseSubscriptionError>(
            c => _client.SubscriptionStatus.PauseSubscription(new PauseSubscriptionRequest
            {
                SubscriptionId = s.Id!.Value,
                Body = new PauseRequest { Hold = new AutoResume() },
            }, cancellationToken: c), e => Errs(e.TryGetErrorListResponse1(out var l) ? l : null), t)).Subscription!,
        s => Is(s, SubscriptionState.OnHold, SubscriptionState.Paused), ct);

    public Task<SubscriptionDto> Resume(string userName, int id, CancellationToken ct) => StateChange(userName, id,
        s => Is(s, SubscriptionState.OnHold, SubscriptionState.Paused) ? null
            : new BillingException(409, Is(s, SubscriptionState.Canceled)
                ? "A canceled subscription cannot be resumed; restart it instead."
                : $"Only a paused subscription can be resumed (it is {s.State?.Value})."),
        async (s, t) => (await SendA<SubscriptionResponse, MaxioAdvancedBilling.Errors.ResumeSubscriptionError>(
            c => _client.SubscriptionStatus.ResumeSubscription(new ResumeSubscriptionRequest { SubscriptionId = s.Id!.Value }, cancellationToken: c),
            e => Errs(e.TryGetErrorListResponse1(out var l) ? l : null), t)).Subscription!,
        s => !Is(s, SubscriptionState.OnHold, SubscriptionState.Paused), ct);

    public Task<SubscriptionDto> Cancel(string userName, int id, CancellationToken ct) => StateChange(userName, id,
        s => Is(s, SubscriptionState.Canceled, SubscriptionState.Expired)
            ? new BillingException(409, "The subscription is already canceled.") : null,
        async (s, t) => (await SendA<SubscriptionResponse, MaxioAdvancedBilling.Errors.CancelSubscriptionError>(
            c => _client.SubscriptionStatus.CancelSubscription(new CancelSubscriptionRequest
            {
                SubscriptionId = s.Id!.Value,
                Body = new CancellationRequest { Subscription = new CancellationOptions { CancellationMessage = "Canceled by the shopper" } },
            }, cancellationToken: c),
            e => e.TryGetCancelSubscriptionErrorResponse(out var r) ? r.ToString() : (e.TryGetNoContent(out _) ? "Subscription not found." : null), t)).Subscription!,
        s => Is(s, SubscriptionState.Canceled), ct);

    private static bool Restartable(Subscription s) => Is(s, SubscriptionState.Canceled, SubscriptionState.Unpaid, SubscriptionState.TrialEnded);

    private async Task<Subscription> Reactivate(int id, CancellationToken ct) =>
        (await SendA<SubscriptionResponse, MaxioAdvancedBilling.Errors.ReactivateSubscriptionError>(
            c => _client.SubscriptionStatus.ReactivateSubscription(new ReactivateSubscriptionOperationRequest
            {
                SubscriptionId = id,
                Body = new ReactivateSubscriptionRequest { Resume = true, PreserveBalance = true },
            }, cancellationToken: c), e => Errs(e.TryGetErrorListResponse1(out var l) ? l : null), ct)).Subscription!;

    public Task<SubscriptionDto> Restart(string userName, int id, CancellationToken ct) => StateChange(userName, id,
        s => Restartable(s) ? null : new BillingException(409, $"Only a canceled subscription can be restarted (it is {s.State?.Value})."),
        (s, t) => Reactivate(s.Id!.Value, t),
        s => !Restartable(s), ct);

    public Task<SubscriptionDto> Switch(string userName, int id, string? planHandle, CancellationToken requestAborted) => Budgeted(async ct =>
    {
        var plan = await RequirePlanByHandle(planHandle, ct);
        var current = await LoadOwned(id, userName, ct);
        if (string.Equals(current.Product?.Handle, plan.Product.Handle, StringComparison.OrdinalIgnoreCase))
            throw new BillingException(409, "The subscription is already on that plan.");

        return await Claimed("sub-op", id.ToString(CultureInfo.InvariantCulture),
            "Another change to this subscription is in progress.", async () =>
        {
            try
            {
                Subscription result;
                if (Restartable(current))
                {
                    // A canceled subscription: put it on the new plan, then bring it back so it is on that plan.
                    await UpdateProduct(id, plan.Product.Handle!, ct);
                    result = await Reactivate(id, ct);
                }
                else if (Is(current, SubscriptionState.Active, SubscriptionState.Trialing, SubscriptionState.PastDue,
                             SubscriptionState.SoftFailure, SubscriptionState.Assessing))
                {
                    result = await Migrate(id, plan.Product.Handle!, ct);
                }
                else
                {
                    result = await UpdateProduct(id, plan.Product.Handle!, ct);
                }
                return ToDto(result);
            }
            catch (MaxioUnreachableException)
            {
                var after = await ReadSub(id, ct);
                if (after.Product?.Handle == plan.Product.Handle && (!Restartable(current) || !Restartable(after))) return ToDto(after);
                throw new BillingException(503, "The billing provider did not confirm the plan switch; check the subscription and retry.");
            }
        }, ct);
    }, requestAborted);

    private async Task<Subscription> UpdateProduct(int id, string handle, CancellationToken ct) =>
        (await SendA<SubscriptionResponse, MaxioAdvancedBilling.Errors.UpdateSubscriptionError>(
            c => _client.Subscriptions.UpdateSubscription(new UpdateSubscriptionOperationRequest
            {
                SubscriptionId = id,
                Body = new UpdateSubscriptionRequest { Subscription = new UpdateSubscription { ProductHandle = handle } },
            }, cancellationToken: c), e => Errs(e.TryGetErrorListResponse1(out var l) ? l : null), ct)).Subscription!;

    private async Task<Subscription> Migrate(int id, string handle, CancellationToken ct)
    {
        async Task<Subscription> Call(bool preservePeriod) =>
            (await SendA<SubscriptionResponse, MaxioAdvancedBilling.Errors.MigrateSubscriptionProductError>(
                c => _client.SubscriptionProducts.MigrateSubscriptionProduct(new MigrateSubscriptionProductRequest
                {
                    SubscriptionId = id,
                    Body = new SubscriptionProductMigrationRequest
                    {
                        Migration = new SubscriptionProductMigration { ProductHandle = handle, PreservePeriod = preservePeriod },
                    },
                }, cancellationToken: c), e => Errs(e.TryGetErrorListResponse1(out var l) ? l : null), ct)).Subscription!;
        try
        {
            return await Call(true);
        }
        catch (BillingException ex) when (ex.Status == 422 && ex.Message.Contains("prorat", StringComparison.OrdinalIgnoreCase))
        {
            _log.LogWarning("Prorated migration refused; migrating without preserving the period");
            return await Call(false);
        }
    }
}
