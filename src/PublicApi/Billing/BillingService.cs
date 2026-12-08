using System;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;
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
using Microsoft.AspNetCore.Identity;
using Microsoft.eShopWeb.ApplicationCore.Entities;
using Microsoft.eShopWeb.ApplicationCore.Interfaces;
using Microsoft.eShopWeb.Infrastructure.Identity;
using Microsoft.Extensions.Logging;
using MaxioSubscription = MaxioAdvancedBilling.Models.Subscription;
using MaxioProduct = MaxioAdvancedBilling.Models.Product;

namespace Microsoft.eShopWeb.PublicApi.Billing;

/// <summary>
/// All Maxio calls of the billing endpoints. Maxio is the system of record; the only local state is the
/// short-lived write claim (<see cref="MaxioClaimStore"/>).
/// </summary>
public class BillingService
{
    public const string FamilyHandlePrefix = "eshop-brand-";
    private const int MaxPlanPages = 20;
    private const int MaxUsagePages = 50;
    private const int MaxInvoicePages = 20;
    private static readonly TimeSpan CallBudget = TimeSpan.FromSeconds(45);

    private readonly MaxioAdvancedBillingClient _client;
    private readonly IReadRepository<CatalogBrand> _brands;
    private readonly UserManager<ApplicationUser> _users;
    private readonly MaxioClaimStore _claims;
    private readonly ILogger<BillingService> _logger;

    public BillingService(MaxioAdvancedBillingClient client, IReadRepository<CatalogBrand> brands,
        UserManager<ApplicationUser> users, MaxioClaimStore claims, ILogger<BillingService> logger)
    {
        _client = client;
        _brands = brands;
        _users = users;
        _claims = claims;
        _logger = logger;
    }

    // ---------------------------------------------------------------- error boundary

    private sealed class UnknownOutcomeException : BillingException
    {
        public UnknownOutcomeException(Exception inner)
            : base(503, "The billing provider did not answer, so it is unknown whether the change was applied. Check the subscription before retrying.", inner) { }
    }

    private static string Join(IEnumerable<string>? errors) => string.Join("; ", errors ?? Array.Empty<string>());

    private static string? ReadRaw(RawError raw)
    {
        try
        {
            var text = raw.ReadAsString();
            return string.IsNullOrWhiteSpace(text) ? null : (text.Length > 300 ? text[..300] : text);
        }
        catch (Exception) { return null; }
    }

    private static string? Detail(ApiException ex)
    {
        switch (ex)
        {
            case ApiException<RawError> r: return ReadRaw(r.Error);
            case ApiException<CreateProductFamilyError> e: return e.Error.TryGetErrorListResponse1(out var b1) ? Join(b1.Errors) : null;
            case ApiException<CreateProductError> e: return e.Error.TryGetErrorListResponse1(out var b2) ? Join(b2.Errors) : null;
            case ApiException<CreateSubscriptionError> e: return e.Error.TryGetErrorListResponse1(out var b3) ? Join(b3.Errors) : null;
            case ApiException<UpdateSubscriptionError> e: return e.Error.TryGetErrorListResponse1(out var b4) ? Join(b4.Errors) : null;
            case ApiException<PauseSubscriptionError> e: return e.Error.TryGetErrorListResponse1(out var b5) ? Join(b5.Errors) : null;
            case ApiException<ResumeSubscriptionError> e: return e.Error.TryGetErrorListResponse1(out var b6) ? Join(b6.Errors) : null;
            case ApiException<ReactivateSubscriptionError> e: return e.Error.TryGetErrorListResponse1(out var b7) ? Join(b7.Errors) : null;
            case ApiException<MigrateSubscriptionProductError> e: return e.Error.TryGetErrorListResponse1(out var b8) ? Join(b8.Errors) : null;
            case ApiException<CancelSubscriptionError> e:
                if (e.Error.TryGetCancelSubscriptionErrorResponse(out var c) && c.TryGetErrorListResponse1(out var cl)) return Join(cl.Errors);
                return null;
            case ApiException<CreateProductCurrencyPricesError> e:
                return e.Error.TryGetErrorArrayMapResponse1(out var m1) && m1.Errors != null ? string.Join("; ", m1.Errors.Select(kv => kv.Key + ": " + kv.Value)) : null;
            case ApiException<UpdateProductCurrencyPricesError> e:
                return e.Error.TryGetErrorArrayMapResponse1(out var m2) && m2.Errors != null ? string.Join("; ", m2.Errors.Select(kv => kv.Key + ": " + kv.Value)) : null;
            default: return null;
        }
    }

    private BillingException Translate(ApiException ex)
    {
        var status = (int)ex.StatusCode;
        var detail = Detail(ex);
        _logger.LogWarning("Maxio refused {Method} {Status}: {Detail}", ex.Method, status, detail);
        if (status == 404) return BillingException.NotFound(detail ?? "Not found at the billing provider.");
        if (status is 401 or 403) return new BillingException(502, "The billing provider is unavailable.", ex);
        if (status == 429) return new BillingException(503, "The billing provider is busy. Try again shortly.", ex);
        if (status >= 500) return new BillingException(502, "The billing provider failed to process the request.", ex);
        return BillingException.Unprocessable(detail ?? $"The billing provider refused the request (HTTP {status}).");
    }

    /// <summary>The one catch ladder: every SDK failure becomes a BillingException.</summary>
    private async Task<T> Call<T>(Func<Task<T>> call, bool write = false)
    {
        try
        {
            return await call();
        }
        catch (ResponseDeserializationException ex)
        {
            var status = (int)ex.StatusCode;
            if (status is >= 200 and < 300)
            {
                _logger.LogError(ex, "Maxio returned an unreadable success body");
                throw write ? new UnknownOutcomeException(ex) : new BillingException(502, "The billing provider returned a response that could not be processed.", ex);
            }
            throw Translate(ex);
        }
        catch (ApiException ex)
        {
            throw Translate(ex);
        }
        catch (SdkConnectionException ex)    // includes SdkTimeoutException
        {
            _logger.LogError(ex, "Maxio unreachable or timed out");
            throw write ? new UnknownOutcomeException(ex) : new BillingException(503, "The billing provider did not answer. Try again shortly.", ex);
        }
        catch (AuthSchemeException ex)
        {
            _logger.LogError(ex, "Maxio credentials missing or rejected");
            throw new BillingException(502, "The billing provider is unavailable.", ex);
        }
    }

    private static CancellationTokenSource Budget(CancellationToken ct)
    {
        var cts = CancellationTokenSource.CreateLinkedTokenSource(ct);
        cts.CancelAfter(CallBudget);
        return cts;
    }

    private static async Task<T?> NullIf404<T>(Func<Task<T>> call) where T : class
    {
        try { return await call(); }
        catch (BillingException e) when (e.StatusCode == 404) { return null; }
    }

    // ---------------------------------------------------------------- identity

    /// <summary>Maxio customer reference of the caller (lower-cased JWT name claim).</summary>
    public static string CustomerReference(string? userName)
    {
        if (string.IsNullOrWhiteSpace(userName)) throw new BillingException(401, "Sign in to use subscriptions.");
        return userName.Trim().ToLowerInvariant();
    }

    // ---------------------------------------------------------------- plans

    private sealed record Offered(MaxioProduct Product, int BrandId, string BrandName);

    private async Task<(List<Offered> Plans, bool Truncated)> OfferedAsync(bool includeArchived, CancellationToken ct)
    {
        var brands = (await _brands.ListAsync(ct)).ToDictionary(b => b.Id, b => b.Brand);
        var families = await Call(() => _client.ProductFamilies.ListProductFamilies(new ListProductFamiliesRequest(), cancellationToken: ct));
        var result = new List<Offered>();
        var truncated = false;
        foreach (var f in families.Select(x => x.ProductFamily).Where(x => x?.Id != null && x.Handle != null && x.ArchivedAt == null))
        {
            if (!f!.Handle!.StartsWith(FamilyHandlePrefix, StringComparison.Ordinal)) continue;
            if (!int.TryParse(f.Handle[FamilyHandlePrefix.Length..], NumberStyles.None, CultureInfo.InvariantCulture, out var brandId)) continue;
            if (!brands.TryGetValue(brandId, out var brandName)) continue;   // brand no longer in the catalog

            for (var page = 1; ; page++)
            {
                if (page > MaxPlanPages) { truncated = true; break; }
                var familyId = f.Id!.Value.ToString(CultureInfo.InvariantCulture);
                var pageNo = page;
                var products = await Call(() => _client.ProductFamilies.ListProductsForProductFamily(new ListProductsForProductFamilyRequest
                {
                    ProductFamilyId = familyId,
                    Page = pageNo,
                    PerPage = 200,
                    IncludeArchived = includeArchived ? true : null
                }, cancellationToken: ct));
                foreach (var p in products.Select(x => x.Product).Where(x => x?.Id != null && x.Handle != null))
                {
                    if (!includeArchived && p!.ArchivedAt != null) continue;
                    result.Add(new Offered(p!, brandId, brandName));
                }
                if (products.Count < 200) break;
            }
        }
        return (result, truncated);
    }

    private static PlanDto ToDto(Offered o) => new()
    {
        Id = o.Product.Id!.Value,
        Handle = o.Product.Handle!,
        Name = o.Product.Name ?? o.Product.Handle!,
        PriceInCents = o.Product.PriceInCents ?? 0,
        MonthlyPrice = (o.Product.PriceInCents ?? 0) / 100m,
        BrandId = o.BrandId,
        Brand = o.BrandName
    };

    public async Task<ListPlansResponse> ListPlansAsync(CancellationToken requestCt)
    {
        using var cts = Budget(requestCt);
        var (plans, truncated) = await OfferedAsync(false, cts.Token);
        return new ListPlansResponse { Plans = plans.Select(ToDto).OrderBy(p => p.Name).ToList(), Truncated = truncated };
    }

    // ---------------------------------------------------------------- subscriptions: read

    private async Task<MaxioSubscription> ReadOwnedAsync(string userName, int subscriptionId, CancellationToken ct)
    {
        var reference = CustomerReference(userName);
        var response = await NullIf404(() => Call(() => _client.Subscriptions.ReadSubscription(
            new ReadSubscriptionRequest { SubscriptionId = subscriptionId }, cancellationToken: ct)));
        var sub = response?.Subscription;
        // somebody else's subscription answers exactly like a missing one
        if (sub == null || !string.Equals(sub.Customer?.Reference, reference, StringComparison.OrdinalIgnoreCase))
            throw BillingException.NotFound("Subscription not found.");
        return sub;
    }

    /// <summary>Money still owed: the subscription balance and any open invoice amount due.</summary>
    private async Task<(bool Paid, decimal Due, string? Note)> ComputePaidAsync(MaxioSubscription sub, CancellationToken ct)
    {
        var due = (sub.BalanceInCents ?? 0) / 100m;
        try
        {
            for (var page = 1; ; page++)
            {
                if (page > MaxInvoicePages) return (false, due, "Invoices could not be fully read; not reported as paid.");
                var pageNo = page;
                var invoices = await Call(() => _client.Invoices.ListInvoices(new ListInvoicesRequest
                {
                    SubscriptionId = sub.Id,
                    Page = pageNo,
                    PerPage = 200
                }, cancellationToken: ct));
                var rows = invoices.Invoices ?? new List<Invoice>();
                foreach (var inv in rows)
                {
                    if (inv.Status == InvoiceStatus.Canceled || inv.Status == InvoiceStatus.Voided || inv.Status == InvoiceStatus.Draft) continue;
                    if (inv.DueAmount != null && decimal.TryParse(inv.DueAmount, NumberStyles.Number, CultureInfo.InvariantCulture, out var amount) && amount > 0)
                        due += amount;
                }
                if (rows.Count < 200) break;
            }
        }
        catch (BillingException e) when (e.StatusCode is 404 or 422)
        {
            // invoices are not available on this site: the subscription balance is the only signal
        }
        return (due <= 0, due, null);
    }

    private async Task<SubscriptionDto> ToDtoAsync(MaxioSubscription sub, CancellationToken ct, string? note = null)
    {
        var (paid, due, paidNote) = await ComputePaidAsync(sub, ct);
        return new SubscriptionDto
        {
            Id = sub.Id ?? 0,
            PlanHandle = sub.Product?.Handle,
            PlanName = sub.Product?.Name,
            State = sub.State?.Value,
            Paid = paid,
            BalanceDue = due,
            NextBillingAt = sub.CurrentPeriodEndsAt,
            CanceledAt = sub.CanceledAt,
            Note = note ?? paidNote
        };
    }

    public async Task<SubscriptionDto> GetSubscriptionAsync(string userName, int subscriptionId, CancellationToken requestCt)
    {
        using var cts = Budget(requestCt);
        var sub = await ReadOwnedAsync(userName, subscriptionId, cts.Token);
        return await ToDtoAsync(sub, cts.Token);
    }

    // ---------------------------------------------------------------- subscribe

    private static bool IsLive(MaxioSubscription s) =>
        !(s.State == SubscriptionState.Canceled || s.State == SubscriptionState.Expired || s.State == SubscriptionState.FailedToCreate);

    private async Task<Customer> EnsureCustomerAsync(string reference, string userName, CancellationToken ct)
    {
        var existing = await NullIf404(() => Call(() => _client.Customers.ReadCustomerByReference(
            new ReadCustomerByReferenceRequest { Reference = reference }, cancellationToken: ct)));
        if (existing?.Customer?.Id != null) return existing.Customer;

        var user = await _users.FindByNameAsync(userName);
        var email = user?.Email ?? (userName.Contains('@') ? userName : null);
        if (string.IsNullOrWhiteSpace(email)) throw BillingException.Unprocessable("Your account has no e-mail address, so a billing customer cannot be created.");
        var local = email.Split('@')[0];
        var parts = local.Split(new[] { '.', '_', '-', '+' }, StringSplitOptions.RemoveEmptyEntries);
        static string Cap(string s) => char.ToUpperInvariant(s[0]) + s[1..];
        var first = parts.Length > 0 ? Cap(parts[0]) : "Shopper";
        var last = parts.Length > 1 ? Cap(parts[^1]) : "Shopper";

        await using var claim = await _claims.AcquireAsync("cust:" + reference, null, ct);
        try
        {
            var created = await Call(() => _client.Customers.CreateCustomer(new CreateCustomerOperationRequest
            {
                Body = new CreateCustomerRequest
                {
                    Customer = new CreateCustomer { FirstName = first, LastName = last, Email = email, Reference = reference }
                }
            }, cancellationToken: ct), write: true);
            return created.Customer;
        }
        catch (UnknownOutcomeException)
        {
            var settled = await NullIf404(() => Call(() => _client.Customers.ReadCustomerByReference(
                new ReadCustomerByReferenceRequest { Reference = reference }, cancellationToken: ct)));
            if (settled?.Customer?.Id != null) return settled.Customer;
            claim.KeepUntilExpiry = true;
            throw;
        }
    }

    public async Task<SubscriptionDto> SubscribeAsync(string userName, string? planHandle, CancellationToken requestCt)
    {
        if (string.IsNullOrWhiteSpace(planHandle)) throw BillingException.BadRequest("planHandle is required.");
        var reference = CustomerReference(userName);
        using var cts = Budget(requestCt);
        var ct = cts.Token;

        // CROSS-OPERATION: the handle must be one of the plans this app offers
        var (plans, _) = await OfferedAsync(false, ct);
        var plan = plans.FirstOrDefault(p => string.Equals(p.Product.Handle, planHandle.Trim(), StringComparison.Ordinal));
        if (plan == null) throw BillingException.NotFound($"No plan with handle '{planHandle}' is available.");

        await using var claim = await _claims.AcquireAsync($"sub:{reference}:{plan.Product.Handle}", null, ct);

        var customer = await EnsureCustomerAsync(reference, userName, ct);
        var current = await Call(() => _client.Customers.ListCustomerSubscriptions(
            new ListCustomerSubscriptionsRequest { CustomerId = customer.Id!.Value }, cancellationToken: ct));
        if (current.Any(s => s.Subscription != null && IsLive(s.Subscription) && s.Subscription.Product?.Handle == plan.Product.Handle))
            throw BillingException.Conflict("You already have a subscription to this plan.");

        var site = (await Call(() => _client.Sites.ReadSite(cancellationToken: ct))).Site;
        var method = site.RelationshipInvoicingEnabled == true ? CollectionMethod.Remittance : CollectionMethod.Invoice;
        var subReference = "eshop-" + Guid.NewGuid().ToString("N");

        MaxioSubscription? created;
        try
        {
            var response = await Call(() => _client.Subscriptions.CreateSubscription(new CreateSubscriptionOperationRequest
            {
                Body = new CreateSubscriptionRequest
                {
                    Subscription = new CreateSubscription
                    {
                        ProductHandle = plan.Product.Handle,
                        CustomerId = customer.Id,
                        PaymentCollectionMethod = method,
                        Reference = subReference
                    }
                }
            }, cancellationToken: ct), write: true);
            created = response.Subscription;
        }
        catch (UnknownOutcomeException)
        {
            // settle: look the write up by the reference we sent
            var found = await NullIf404(() => Call(() => _client.Subscriptions.FindSubscription(
                new FindSubscriptionRequest { Reference = subReference }, cancellationToken: ct)));
            created = found?.Subscription;
            if (created == null) { claim.KeepUntilExpiry = true; throw; }
        }
        if (created?.Id == null) throw new BillingException(502, "The billing provider returned no subscription.");
        _logger.LogInformation("Subscription {Id} created for {Reference} on {Plan}", created.Id, reference, plan.Product.Handle);
        return await ToDtoAsync(created, ct);
    }

    // ---------------------------------------------------------------- lifecycle

    private static bool Is(MaxioSubscription s, params SubscriptionState[] states) =>
        s.State != null && states.Any(x => s.State == x);

    private async Task<SubscriptionDto> LifecycleAsync(string userName, int subscriptionId, CancellationToken requestCt,
        Func<MaxioSubscription, string?> precondition,
        Func<CancellationToken, Task<SubscriptionResponse>> act,
        Func<MaxioSubscription, bool> settled,
        string? note = null)
    {
        using var cts = Budget(requestCt);
        var ct = cts.Token;
        var sub = await ReadOwnedAsync(userName, subscriptionId, ct);
        var problem = precondition(sub);
        if (problem != null) throw BillingException.Conflict(problem);

        await using var claim = await _claims.AcquireAsync("subop:" + subscriptionId, null, ct);
        MaxioSubscription? after;
        try
        {
            after = (await act(ct)).Subscription;
        }
        catch (UnknownOutcomeException)
        {
            after = (await Call(() => _client.Subscriptions.ReadSubscription(new ReadSubscriptionRequest { SubscriptionId = subscriptionId }, cancellationToken: ct))).Subscription;
            if (after == null || !settled(after)) { claim.KeepUntilExpiry = true; throw; }
        }
        if (after == null) throw new BillingException(502, "The billing provider returned no subscription.");
        return await ToDtoAsync(after, ct, note);
    }

    public Task<SubscriptionDto> PauseAsync(string userName, int id, CancellationToken ct) =>
        LifecycleAsync(userName, id, ct,
            s => Is(s, SubscriptionState.Active, SubscriptionState.Trialing) ? null : $"A subscription that is {s.State?.Value} cannot be paused.",
            c => Call(() => _client.SubscriptionStatus.PauseSubscription(new PauseSubscriptionRequest { SubscriptionId = id }, cancellationToken: c), write: true),
            s => Is(s, SubscriptionState.OnHold, SubscriptionState.Paused));

    public Task<SubscriptionDto> ResumeAsync(string userName, int id, CancellationToken ct) =>
        LifecycleAsync(userName, id, ct,
            s => Is(s, SubscriptionState.OnHold, SubscriptionState.Paused) ? null : $"Only a paused subscription can be resumed; this one is {s.State?.Value}.",
            c => Call(() => _client.SubscriptionStatus.ResumeSubscription(new ResumeSubscriptionRequest { SubscriptionId = id }, cancellationToken: c), write: true),
            s => Is(s, SubscriptionState.Active, SubscriptionState.Trialing));

    public Task<SubscriptionDto> CancelAsync(string userName, int id, CancellationToken ct) =>
        LifecycleAsync(userName, id, ct,
            s => Is(s, SubscriptionState.Canceled, SubscriptionState.Expired) ? "The subscription is already cancelled." : null,
            c => Call(() => _client.SubscriptionStatus.CancelSubscription(new CancelSubscriptionRequest { SubscriptionId = id }, cancellationToken: c), write: true),
            s => Is(s, SubscriptionState.Canceled));

    public Task<SubscriptionDto> RestartAsync(string userName, int id, CancellationToken ct) =>
        LifecycleAsync(userName, id, ct,
            s => Is(s, SubscriptionState.Canceled) ? null : $"Only a cancelled subscription can be restarted; this one is {s.State?.Value}.",
            c => Call(() => _client.SubscriptionStatus.ReactivateSubscription(new ReactivateSubscriptionOperationRequest
            {
                SubscriptionId = id,
                Body = new ReactivateSubscriptionRequest { PreserveBalance = true }
            }, cancellationToken: c), write: true),
            s => Is(s, SubscriptionState.Active, SubscriptionState.Trialing));

    // ---------------------------------------------------------------- switch plan

    public async Task<SubscriptionDto> SwitchPlanAsync(string userName, int id, string? planHandle, CancellationToken requestCt)
    {
        if (string.IsNullOrWhiteSpace(planHandle)) throw BillingException.BadRequest("planHandle is required.");
        planHandle = planHandle.Trim();
        using var cts = Budget(requestCt);
        var ct = cts.Token;
        var sub = await ReadOwnedAsync(userName, id, ct);

        var (plans, _) = await OfferedAsync(false, ct);
        var target = plans.FirstOrDefault(p => p.Product.Handle == planHandle);
        if (target == null) throw BillingException.NotFound($"No plan with handle '{planHandle}' is available.");
        if (sub.Product?.Handle == planHandle && Is(sub, SubscriptionState.Active, SubscriptionState.Trialing))
            throw BillingException.Conflict("The subscription is already on this plan.");
        if (!Is(sub, SubscriptionState.Active, SubscriptionState.Trialing, SubscriptionState.Canceled, SubscriptionState.OnHold, SubscriptionState.Paused))
            throw BillingException.Conflict($"A subscription that is {sub.State?.Value} cannot be switched to another plan.");

        await using var claim = await _claims.AcquireAsync("subop:" + id, null, ct);
        try
        {
            Task<SubscriptionResponse> Migrate() => Call(() => _client.SubscriptionProducts.MigrateSubscriptionProduct(new MigrateSubscriptionProductRequest
            {
                SubscriptionId = id,
                Body = new SubscriptionProductMigrationRequest
                {
                    Migration = new SubscriptionProductMigration { ProductHandle = planHandle, PreservePeriod = true }
                }
            }, cancellationToken: ct), write: true);
            Task<SubscriptionResponse> Reactivate() => Call(() => _client.SubscriptionStatus.ReactivateSubscription(new ReactivateSubscriptionOperationRequest
            {
                SubscriptionId = id,
                Body = new ReactivateSubscriptionRequest { PreserveBalance = true }
            }, cancellationToken: ct), write: true);

            if (Is(sub, SubscriptionState.Canceled))
            {
                // new plan first (immediate on a cancelled subscription), then bring the subscription back
                try
                {
                    await Call(() => _client.Subscriptions.UpdateSubscription(new UpdateSubscriptionOperationRequest
                    {
                        SubscriptionId = id,
                        Body = new UpdateSubscriptionRequest { Subscription = new UpdateSubscription { ProductHandle = planHandle } }
                    }, cancellationToken: ct), write: true);
                    await Reactivate();
                }
                catch (BillingException e) when (e is not UnknownOutcomeException && e.StatusCode == 422)
                {
                    var now = (await Call(() => _client.Subscriptions.ReadSubscription(new ReadSubscriptionRequest { SubscriptionId = id }, cancellationToken: ct))).Subscription;
                    if (now != null && Is(now, SubscriptionState.Canceled)) await Reactivate();
                    if (now?.Product?.Handle != planHandle) await Migrate();
                }
            }
            else
            {
                if (Is(sub, SubscriptionState.OnHold, SubscriptionState.Paused))
                    await Call(() => _client.SubscriptionStatus.ResumeSubscription(new ResumeSubscriptionRequest { SubscriptionId = id }, cancellationToken: ct), write: true);
                await Migrate();
            }
        }
        catch (UnknownOutcomeException)
        {
            claim.KeepUntilExpiry = true;
            throw;
        }

        // postcondition by re-read: active (or trialing) on the new plan
        var final = (await Call(() => _client.Subscriptions.ReadSubscription(new ReadSubscriptionRequest { SubscriptionId = id }, cancellationToken: ct))).Subscription;
        if (final == null || final.Product?.Handle != planHandle || !Is(final, SubscriptionState.Active, SubscriptionState.Trialing))
            throw BillingException.Unprocessable(
                $"The plan change did not complete: the subscription is {final?.State?.Value} on plan '{final?.Product?.Handle}'.");
        return await ToDtoAsync(final, ct, "Plan switched; components and coupons of the old plan are not carried over.");
    }

    // ---------------------------------------------------------------- usage for a day

    public async Task<UsageDto> UsageAsync(string userName, int id, string? dateText, CancellationToken requestCt)
    {
        if (!DateTime.TryParseExact(dateText, "yyyy-MM-dd", CultureInfo.InvariantCulture, DateTimeStyles.None, out var day))
            throw BillingException.BadRequest("date is required and must look like YYYY-MM-DD.");
        using var cts = Budget(requestCt);
        var ct = cts.Token;
        await ReadOwnedAsync(userName, id, ct);

        var components = await Call(() => _client.SubscriptionComponents.ListSubscriptionComponents(
            new ListSubscriptionComponentsRequest { SubscriptionId = id, InUse = true }, cancellationToken: ct));
        var result = new UsageDto { SubscriptionId = id, Date = day.ToString("yyyy-MM-dd", CultureInfo.InvariantCulture) };

        // Maxio reads since/until as site-local midnights; ask for [day, day+1] and keep only usages created on `day`
        var since = new DateTimeOffset(day, TimeSpan.Zero);
        var until = since.AddDays(1);
        foreach (var comp in components.Select(c => c.Component).Where(c => c?.ComponentId != null && c.Kind == ComponentKind.MeteredComponent && c.ArchivedAt == null))
        {
            var componentId = comp!.ComponentId!.Value;
            decimal sum = 0;
            for (var page = 1; ; page++)
            {
                if (page > MaxUsagePages) throw new BillingException(502, "Usage for that day is too large to total.");
                var pageNo = page;
                var usages = await Call(() => _client.SubscriptionComponents.ListUsages(new ListUsagesRequest
                {
                    SubscriptionIdOrReference = SubscriptionIdOrReference.Int(id),
                    ComponentId = ComponentIdModel.Int(componentId),
                    SinceDate = since,
                    UntilDate = until,
                    Page = pageNo,
                    PerPage = 200
                }, cancellationToken: ct));
                foreach (var u in usages.Select(x => x.Usage).Where(x => x != null))
                {
                    if (u!.CreatedAt == null || u.CreatedAt.Value.Date != day.Date) continue;
                    sum += QuantityOf(u.Quantity);
                }
                if (usages.Count < 200) break;
            }
            result.Components.Add(new UsageEntryDto { ComponentId = componentId, Component = comp.Name, Unit = comp.UnitName, Quantity = sum });
            result.TotalQuantity += sum;
        }
        return result;
    }

    private static decimal QuantityOf(Quantity1? q)
    {
        if (q == null) return 0;
        if (q.TryGetInt(out var i)) return i;
        if (q.TryGetString(out var s) && decimal.TryParse(s, NumberStyles.Number, CultureInfo.InvariantCulture, out var d)) return d;
        return 0;
    }

    // ---------------------------------------------------------------- staff: plans

    private static string Slug(string name)
    {
        var chars = name.Trim().ToLowerInvariant().Select(c => char.IsLetterOrDigit(c) && c < 128 ? c : '-').ToArray();
        return System.Text.RegularExpressions.Regex.Replace(new string(chars), "-+", "-").Trim('-');
    }

    public async Task<PlanDto> CreatePlanAsync(CreatePlanRequest request, CancellationToken requestCt)
    {
        if (string.IsNullOrWhiteSpace(request.Name) || request.Name.Trim().Length > 255) throw BillingException.BadRequest("name is required (at most 255 characters).");
        if (request.MonthlyPrice == null || request.MonthlyPrice <= 0) throw BillingException.BadRequest("monthlyPrice must be greater than zero.");
        var cents = request.MonthlyPrice.Value * 100m;
        if (cents != decimal.Truncate(cents) || cents > long.MaxValue / 2) throw BillingException.BadRequest("monthlyPrice can have at most two decimals.");
        var handle = Slug(request.Name);
        if (handle.Length == 0) throw BillingException.BadRequest("name must contain letters or digits.");

        using var cts = Budget(requestCt);
        var ct = cts.Token;

        // CROSS-OPERATION: the brand must be one of the catalog's brands
        var brands = await _brands.ListAsync(ct);
        var brand = request.BrandId != null
            ? brands.FirstOrDefault(b => b.Id == request.BrandId)
            : brands.FirstOrDefault(b => string.Equals(b.Brand, request.Brand?.Trim(), StringComparison.OrdinalIgnoreCase));
        if (brand == null) throw BillingException.BadRequest("brand (or brandId) must be one of the brands in the catalog.");

        var existing = await NullIf404(() => Call(() => _client.Products.ReadProductByHandle(new ReadProductByHandleRequest { ApiHandle = handle }, cancellationToken: ct)));
        if (existing?.Product != null) throw BillingException.Conflict($"A plan with handle '{handle}' already exists.");

        var familyId = await EnsureFamilyAsync(brand, ct);

        await using var claim = await _claims.AcquireAsync("plan:" + handle, null, ct);
        MaxioProduct? product;
        try
        {
            product = (await Call(() => _client.Products.CreateProduct(new CreateProductRequest
            {
                ProductFamilyId = familyId.ToString(CultureInfo.InvariantCulture),
                Body = new CreateOrUpdateProductRequest
                {
                    Product = new CreateOrUpdateProduct
                    {
                        Name = request.Name.Trim(),
                        Description = request.Name.Trim(),
                        Handle = handle,
                        PriceInCents = (long)cents,
                        Interval = 1,
                        IntervalUnit = IntervalUnit.Month,
                        RequireCreditCard = false
                    }
                }
            }, cancellationToken: ct), write: true)).Product;
        }
        catch (UnknownOutcomeException)
        {
            product = (await NullIf404(() => Call(() => _client.Products.ReadProductByHandle(new ReadProductByHandleRequest { ApiHandle = handle }, cancellationToken: ct))))?.Product;
            if (product == null) { claim.KeepUntilExpiry = true; throw; }
        }
        if (product?.Id == null) throw new BillingException(502, "The billing provider returned no plan.");
        return ToDto(new Offered(product, brand.Id, brand.Brand));
    }

    private async Task<int> EnsureFamilyAsync(CatalogBrand brand, CancellationToken ct)
    {
        var handle = FamilyHandlePrefix + brand.Id.ToString(CultureInfo.InvariantCulture);
        async Task<ProductFamily?> Find() =>
            (await Call(() => _client.ProductFamilies.ListProductFamilies(new ListProductFamiliesRequest(), cancellationToken: ct)))
                .Select(x => x.ProductFamily).FirstOrDefault(f => f?.Handle == handle);

        var found = await Find();
        if (found == null)
        {
            await using var claim = await _claims.AcquireAsync("family:" + brand.Id, null, ct);
            try
            {
                found = (await Call(() => _client.ProductFamilies.CreateProductFamily(new CreateProductFamilyOperationRequest
                {
                    Body = new CreateProductFamilyRequest
                    {
                        ProductFamily = new MaxioAdvancedBilling.Models.CreateProductFamily { Name = brand.Brand, Handle = handle }
                    }
                }, cancellationToken: ct), write: true)).ProductFamily;
            }
            catch (UnknownOutcomeException)
            {
                found = await Find();
                if (found == null) { claim.KeepUntilExpiry = true; throw; }
            }
        }
        if (found?.Id == null) throw new BillingException(502, "The billing provider returned no product family.");
        if (found.ArchivedAt != null) throw BillingException.Conflict("The product family for this brand is archived.");
        return found.Id.Value;
    }

    public async Task<CurrencyPriceDto> AddCurrencyPriceAsync(int planId, CurrencyPriceRequest request, CancellationToken requestCt)
    {
        var currency = request.Currency?.Trim().ToUpperInvariant();
        if (string.IsNullOrEmpty(currency) || currency.Length != 3 || !currency.All(char.IsLetter)) throw BillingException.BadRequest("currency must be a three-letter ISO code.");
        if (request.Price == null || request.Price <= 0) throw BillingException.BadRequest("price must be greater than zero.");
        if (request.Price != decimal.Round(request.Price.Value, 2)) throw BillingException.BadRequest("price can have at most two decimals.");
        var price = request.Price.Value;

        using var cts = Budget(requestCt);
        var ct = cts.Token;

        // CROSS-OPERATION: the plan must be one this app offers; the price point comes from Maxio, never the caller
        var (plans, _) = await OfferedAsync(true, ct);
        var plan = plans.FirstOrDefault(p => p.Product.Id == planId);
        if (plan?.Product.DefaultProductPricePointId == null) throw BillingException.NotFound("Plan not found.");
        var pricePointId = plan.Product.DefaultProductPricePointId.Value;

        // CROSS-OPERATION: the currency must be one of the site's non-primary currencies
        var site = (await Call(() => _client.Sites.ReadSite(cancellationToken: ct))).Site;
        var allowed = (site.NonPrimaryCurrencies ?? new List<string>()).Select(c => c.ToUpperInvariant()).ToList();
        if (string.Equals(site.Currency, currency, StringComparison.OrdinalIgnoreCase))
            throw BillingException.Conflict($"{currency} is the plan's primary currency; its price is the monthly price.");
        if (!allowed.Contains(currency))
            throw BillingException.Conflict(allowed.Count == 0
                ? "Multi-currency is not enabled on the billing site, so no other currency can be priced."
                : $"{currency} is not a currency of the billing site (allowed: {string.Join(", ", allowed)}).");

        async Task<IReadOnlyList<CurrencyPrice>> ReadPrices() =>
            (await Call(() => _client.ProductPricePoints.ReadProductPricePoint(new ReadProductPricePointRequest
            {
                ProductId = ProductIdModel.Int(planId),
                PricePointId = PricePointIdModel.Int(pricePointId),
                CurrencyPrices = true
            }, cancellationToken: ct))).PricePoint.CurrencyPrices ?? new List<CurrencyPrice>();
        CurrencyPrice? Baseline(IReadOnlyList<CurrencyPrice> all) =>
            all.FirstOrDefault(p => string.Equals(p.Currency, currency, StringComparison.OrdinalIgnoreCase) && p.Role == CurrencyPriceRole.Baseline);

        var current = Baseline(await ReadPrices());

        await using var claim = await _claims.AcquireAsync($"ccy:{pricePointId}:{currency}", null, ct);
        try
        {
            if (current?.Id == null)
            {
                var whole = (int)Math.Max(1, decimal.Truncate(price));
                await Call(() => _client.ProductPricePoints.CreateProductCurrencyPrices(new CreateProductCurrencyPricesOperationRequest
                {
                    ProductPricePointId = pricePointId,
                    Body = new CreateProductCurrencyPricesRequest
                    {
                        CurrencyPrices = new List<CreateProductCurrencyPrice> { new() { Currency = currency, Price = whole, Role = CurrencyPriceRole.Baseline } }
                    }
                }, cancellationToken: ct), write: true);
                current = Baseline(await ReadPrices());
            }
            if (current?.Id != null && (decimal?)current.Price != price)
            {
                var priceId = current.Id.Value;
                await Call(() => _client.ProductPricePoints.UpdateProductCurrencyPrices(new UpdateProductCurrencyPricesRequest
                {
                    ProductPricePointId = pricePointId,
                    Body = new UpdateCurrencyPricesRequest
                    {
                        CurrencyPrices = new List<UpdateCurrencyPrice> { new() { Id = priceId, Price = (double)price } }
                    }
                }, cancellationToken: ct), write: true);
            }
        }
        catch (UnknownOutcomeException)
        {
            var settled = Baseline(await ReadPrices());
            if (settled == null || (decimal?)settled.Price != price) { claim.KeepUntilExpiry = true; throw; }
        }

        var final = Baseline(await ReadPrices());
        if (final == null) throw new BillingException(502, "The currency price could not be confirmed at the billing provider.");
        return new CurrencyPriceDto { PlanId = planId, Currency = currency, Price = (decimal)(final.Price ?? 0) };
    }

    // ---------------------------------------------------------------- staff: next billing date

    public async Task<SubscriptionDto> SetNextBillingDateAsync(int id, string? dateText, CancellationToken requestCt)
    {
        if (!DateTime.TryParseExact(dateText, "yyyy-MM-dd", CultureInfo.InvariantCulture, DateTimeStyles.None, out var day))
            throw BillingException.BadRequest("date is required and must look like YYYY-MM-DD.");
        using var cts = Budget(requestCt);
        var ct = cts.Token;

        var sub = (await NullIf404(() => Call(() => _client.Subscriptions.ReadSubscription(new ReadSubscriptionRequest { SubscriptionId = id }, cancellationToken: ct))))
            ?.Subscription ?? throw BillingException.NotFound("Subscription not found.");
        if (!Is(sub, SubscriptionState.Active, SubscriptionState.Trialing))
            throw BillingException.Conflict($"The next billing date of a {sub.State?.Value} subscription cannot be changed.");

        // CROSS-OPERATION: only subscriptions on plans this app offers
        var (plans, _) = await OfferedAsync(true, ct);
        if (!plans.Any(p => p.Product.Handle == sub.Product?.Handle))
            throw BillingException.Conflict("This subscription is not on a plan managed by this shop.");

        var offset = sub.CurrentPeriodEndsAt?.Offset ?? TimeSpan.Zero;
        var siteToday = DateTimeOffset.UtcNow.ToOffset(offset).Date;
        if (day.Date <= siteToday) throw BillingException.BadRequest("The next billing date must be in the future.");
        if (!string.IsNullOrEmpty(sub.SnapDay)) throw BillingException.Conflict("The subscription bills on a fixed day (calendar billing), so its next billing date cannot be moved.");

        var when = new DateTimeOffset(day.Date.AddHours(12), offset);   // a bare date would be read as noon site time anyway

        await using var claim = await _claims.AcquireAsync("subop:" + id, null, ct);
        MaxioSubscription? after;
        try
        {
            await Call(() => _client.Subscriptions.UpdateSubscription(new UpdateSubscriptionOperationRequest
            {
                SubscriptionId = id,
                Body = new UpdateSubscriptionRequest { Subscription = new UpdateSubscription { NextBillingAt = when } }
            }, cancellationToken: ct), write: true);
        }
        catch (UnknownOutcomeException)
        {
            after = (await Call(() => _client.Subscriptions.ReadSubscription(new ReadSubscriptionRequest { SubscriptionId = id }, cancellationToken: ct))).Subscription;
            if (after?.CurrentPeriodEndsAt?.Date != day.Date) { claim.KeepUntilExpiry = true; throw; }
        }

        after = (await Call(() => _client.Subscriptions.ReadSubscription(new ReadSubscriptionRequest { SubscriptionId = id }, cancellationToken: ct))).Subscription;
        if (after?.CurrentPeriodEndsAt == null || after.CurrentPeriodEndsAt.Value.Date != day.Date)
            throw BillingException.Unprocessable($"The billing provider did not move the next billing date (it is {after?.CurrentPeriodEndsAt:yyyy-MM-dd}).");
        return await ToDtoAsync(after, ct, "The subscriber is billed on this date; with invoice collection an invoice is issued that day.");
    }
}
