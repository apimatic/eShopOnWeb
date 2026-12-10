using System;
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
using MaxioAdvancedBilling.Requests.Subscriptions;
using MaxioAdvancedBilling.Requests.SubscriptionStatus;
using Microsoft.AspNetCore.Identity;
using Microsoft.eShopWeb.ApplicationCore.Entities;
using Microsoft.eShopWeb.ApplicationCore.Interfaces;
using Microsoft.eShopWeb.Infrastructure.Identity;
using Microsoft.Extensions.Logging;
using SdkProduct = MaxioAdvancedBilling.Models.Product;
using SdkSubscription = MaxioAdvancedBilling.Models.Subscription;

namespace Microsoft.eShopWeb.PublicApi.Billing;

/// <summary>
/// Subscription billing over Maxio (system of record). Every Maxio refusal is translated into a
/// <see cref="BillingException"/> carrying a status and a reason.
/// </summary>
public class MaxioBillingService
{
    public const string FamilyHandle = "eshoponweb-plans";
    private const string FamilyName = "eShopOnWeb plans";
    private const string PlanPrefix = "eshop-b";
    private static readonly TimeSpan Budget = TimeSpan.FromSeconds(30);
    private const int MaxPages = 50;
    private const int PerPage = 200;
    private static readonly Regex BrandFromHandle = new(@"^eshop-b(\d+)-", RegexOptions.Compiled);

    private readonly MaxioAdvancedBillingClient _client;
    private readonly Converge _converge;
    private readonly UserManager<ApplicationUser> _users;
    private readonly IReadRepository<CatalogBrand> _brands;
    private readonly ILogger<MaxioBillingService> _log;

    public MaxioBillingService(MaxioAdvancedBillingClient client, Converge converge,
        UserManager<ApplicationUser> users, IReadRepository<CatalogBrand> brands, ILogger<MaxioBillingService> log)
    {
        _client = client; _converge = converge; _users = users; _brands = brands; _log = log;
    }

    // ───────────────────────── budget / error translation ─────────────────────────

    /// <summary>One deadline for the whole Maxio work of an endpoint. Reads follow the caller's abort; writes do not.</summary>
    private static async Task<T> Bounded<T>(bool write, CancellationToken requestAborted, Func<CancellationToken, Task<T>> work)
    {
        using var cts = write ? new CancellationTokenSource() : CancellationTokenSource.CreateLinkedTokenSource(requestAborted);
        cts.CancelAfter(Budget);
        try { return await work(cts.Token); }
        catch (OperationCanceledException) when (!requestAborted.IsCancellationRequested || write)
        {
            throw new BillingException(504, "The billing provider did not answer in time.");
        }
    }

    private BillingException Refusal(HttpStatusCode status, string? reason, Exception inner)
    {
        var code = (int)status;
        _log.LogWarning("Maxio refused a request with HTTP {Status}: {Reason}", code, reason);
        var text = string.IsNullOrWhiteSpace(reason) ? $"The billing provider refused the request (HTTP {code})." : reason!;
        if (text.Length > 500) text = text[..500];
        return code switch
        {
            401 or 403 => new BillingException(502, "The billing provider is unavailable.", inner),
            429 => new BillingException(503, "The billing provider is busy; retry shortly.", inner),
            404 => new BillingException(404, text, inner),
            409 => new BillingException(409, text, inner),
            422 => new BillingException(422, text, inner),
            >= 400 and < 500 => new BillingException(400, text, inner),
            _ => new BillingException(502, "The billing provider failed to process the request.", inner),
        };
    }

    private static string? RawText(RawError raw)
    {
        try { return raw.ReadAsString(); } catch { return null; }
    }

    private static string? ListText(ErrorListResponse1 b) => string.Join("; ", b.Errors);
    private static string? MapText(ErrorArrayMapResponse1 b) =>
        b.Errors is null ? null : string.Join("; ", b.Errors.Select(kv => $"{kv.Key}: {string.Join(", ", Messages(kv.Value))}"));

    private static IEnumerable<string> Messages(System.Text.Json.JsonElement v) =>
        (v.ValueKind == System.Text.Json.JsonValueKind.Array ? v.EnumerateArray().Select(e => e.ToString()) : new[] { v.ToString() }).Distinct();

    /// <summary>Case B operation (RawError).</summary>
    private async Task<T> Sdk<T>(Func<Task<T>> call)
    {
        try { return await call(); }
        catch (ApiException<RawError> ex) { throw Refusal(ex.StatusCode, RawText(ex.Error), ex); }
        catch (ResponseDeserializationException ex) { throw Transport(ex); }
        catch (SdkTimeoutException ex) { throw new BillingException(504, "The billing provider did not answer in time.", ex); }
        catch (SdkConnectionException ex) { throw new BillingException(502, "The billing provider is unreachable.", ex); }
        catch (AuthSchemeException ex) { throw new BillingException(502, "The billing provider is unavailable.", ex); }
    }

    /// <summary>Case A operation (typed error); <paramref name="describe"/> reads the typed body.</summary>
    private async Task<T> Sdk<T, TErr>(Func<Task<T>> call, Func<TErr, string?> describe) where TErr : ApiError
    {
        try { return await call(); }
        catch (ApiException<TErr> ex)
        {
            string? text = describe(ex.Error);
            if (string.IsNullOrWhiteSpace(text) && ex.Error.TryGetRawError(out var raw)) text = RawText(raw);
            throw Refusal(ex.StatusCode, text, ex);
        }
        catch (ResponseDeserializationException ex) { throw Transport(ex); }
        catch (SdkTimeoutException ex) { throw new BillingException(504, "The billing provider did not answer in time.", ex); }
        catch (SdkConnectionException ex) { throw new BillingException(502, "The billing provider is unreachable.", ex); }
        catch (AuthSchemeException ex) { throw new BillingException(502, "The billing provider is unavailable.", ex); }
    }

    private BillingException Transport(ResponseDeserializationException ex) =>
        (int)ex.StatusCode is >= 200 and < 300
            ? new BillingException(502, "The billing provider returned a response that could not be processed.", ex)
            : Refusal(ex.StatusCode, null, ex);

    private static bool IsNotFound(BillingException ex) => ex.StatusCode == 404;

    // ───────────────────────── identity ─────────────────────────

    private async Task<ApplicationUser> CurrentUser(ClaimsPrincipal principal)
    {
        var name = principal.Identity?.Name ?? principal.FindFirst(ClaimTypes.Name)?.Value;
        var user = string.IsNullOrEmpty(name) ? null : await _users.FindByNameAsync(name);
        return user ?? throw new BillingException(401, "The signed-in user could not be identified.");
    }

    private static string CustomerReference(ApplicationUser u) => $"eshop-user-{u.Id}";

    private async Task<Customer> EnsureCustomer(ApplicationUser user, CancellationToken ct)
    {
        var reference = CustomerReference(user);
        var email = user.Email ?? user.UserName ?? reference;
        return await _converge.Once("customer:" + reference,
            async t =>
            {
                try
                {
                    return (await Sdk(() => _client.Customers.ReadCustomerByReference(
                        new ReadCustomerByReferenceRequest { Reference = reference }, cancellationToken: t))).Customer;
                }
                catch (BillingException ex) when (IsNotFound(ex)) { return null; }
            },
            async t => (await Sdk<CustomerResponse, CreateCustomerError>(() => _client.Customers.CreateCustomer(
                new CreateCustomerOperationRequest
                {
                    Body = new CreateCustomerRequest
                    {
                        Customer = new CreateCustomer
                        {
                            FirstName = email.Split('@')[0],
                            LastName = "Shopper",
                            Email = email,
                            Reference = reference,
                        }
                    }
                }, cancellationToken: t),
                e => e.TryGetCustomerErrorResponse1(out var b) ? b.ToString() : null)).Customer!,
            ct) ?? throw new BillingException(502, "Customer could not be established.");
    }

    // ───────────────────────── plans ─────────────────────────

    private static string Slug(string name)
    {
        var s = Regex.Replace(name.Trim().ToLowerInvariant(), "[^a-z0-9]+", "-").Trim('-');
        return s.Length == 0 ? "plan" : (s.Length > 60 ? s[..60].Trim('-') : s);
    }

    private PlanDto ToPlan(SdkProduct p, IReadOnlyDictionary<int, string> brands)
    {
        int? brandId = null;
        var m = BrandFromHandle.Match(p.Handle ?? "");
        if (m.Success && int.TryParse(m.Groups[1].Value, out var id)) brandId = id;
        BrandDto? brand = brandId is int b ? new BrandDto(b, brands.TryGetValue(b, out var n) ? n : null) : null;
        var cents = p.PriceInCents ?? 0;
        return new PlanDto(p.Id ?? 0, p.Handle ?? "", p.Name ?? "", cents / 100m, cents, brand);
    }

    private async Task<(List<SdkProduct> Products, bool Truncated)> OfferedProducts(CancellationToken ct)
    {
        var result = new List<SdkProduct>();
        for (var page = 1; page <= MaxPages; page++)
        {
            IReadOnlyList<ProductResponse> batch;
            try
            {
                batch = await Sdk<IReadOnlyList<ProductResponse>, ListProductsForProductFamilyError>(
                    () => _client.ProductFamilies.ListProductsForProductFamily(
                        new ListProductsForProductFamilyRequest { ProductFamilyId = "handle:" + FamilyHandle, Page = page, PerPage = PerPage }, cancellationToken: ct),
                    e => e.TryGetString(out var s) ? s : null);
            }
            catch (BillingException ex) when (IsNotFound(ex)) { return (result, false); } // family not created yet
            result.AddRange(batch.Select(b => b.Product).Where(p => p != null && p.ArchivedAt == null
                && (p.Handle ?? "").StartsWith(PlanPrefix, StringComparison.Ordinal))!);
            if (batch.Count < PerPage) return (result, false);
        }
        return (result, true);
    }

    private async Task<Dictionary<int, string>> BrandNames(CancellationToken ct) =>
        (await _brands.ListAsync(ct)).ToDictionary(b => b.Id, b => b.Brand);

    public Task<ListPlansResponse> ListPlans(CancellationToken requestAborted) =>
        Bounded(false, requestAborted, async ct =>
        {
            var (products, truncated) = await OfferedProducts(ct);
            var brands = await BrandNames(ct);
            return new ListPlansResponse(products.Select(p => ToPlan(p, brands)).ToList(), truncated);
        });

    private async Task<SdkProduct> FindOfferedPlan(string? handle, CancellationToken ct)
    {
        if (string.IsNullOrWhiteSpace(handle)) throw new BillingException(400, "planHandle is required.");
        var (products, _) = await OfferedProducts(ct);
        return products.FirstOrDefault(p => string.Equals(p.Handle, handle.Trim(), StringComparison.Ordinal))
            ?? throw new BillingException(404, $"Plan '{handle.Trim()}' is not a plan that can be subscribed to.");
    }

    // ───────────────────────── subscriptions ─────────────────────────

    private async Task<SdkSubscription> Read(int id, CancellationToken ct)
    {
        var sub = (await Sdk(() => _client.Subscriptions.ReadSubscription(
            new ReadSubscriptionRequest { SubscriptionId = id }, cancellationToken: ct))).Subscription;
        return sub ?? throw new BillingException(404, "Subscription not found.");
    }

    private static bool InFamily(SdkSubscription s) =>
        string.Equals(s.Product?.ProductFamily?.Handle, FamilyHandle, StringComparison.Ordinal);

    /// <summary>The caller's own subscription, or 404 (existence of others' subscriptions is not revealed).</summary>
    private async Task<SdkSubscription> ReadOwned(ApplicationUser user, int id, CancellationToken ct)
    {
        var s = await Read(id, ct);
        if (!InFamily(s) || !string.Equals(s.Customer?.Reference, CustomerReference(user), StringComparison.Ordinal))
            throw new BillingException(404, "Subscription not found.");
        return s;
    }

    private async Task<SdkSubscription> ReadStaff(int id, CancellationToken ct)
    {
        var s = await Read(id, ct);
        if (!InFamily(s)) throw new BillingException(404, "Subscription not found.");
        return s;
    }

    private static bool State(SdkSubscription s, params SubscriptionState[] states) =>
        s.State is { } st && states.Any(x => st == x);

    private static string StateText(SdkSubscription s) => s.State?.Value ?? "unknown";

    private async Task<SubscriptionDto> ToDto(SdkSubscription s, CancellationToken ct)
    {
        var balance = s.BalanceInCents ?? 0;
        var owes = balance > 0;
        var undetermined = false;
        if (!owes && s.Id is int sid)
        {
            for (var page = 1; ; page++)
            {
                var batch = await Sdk(() => _client.Invoices.ListInvoices(
                    new ListInvoicesRequest { SubscriptionId = sid, Status = InvoiceStatus.Open, Page = page, PerPage = PerPage }, cancellationToken: ct));
                var invoices = batch.Invoices ?? new List<Invoice>();
                if (invoices.Any(i => decimal.TryParse(i.DueAmount, NumberStyles.Any, CultureInfo.InvariantCulture, out var d) && d > 0)) { owes = true; break; }
                if (invoices.Count < PerPage) break;
                if (page >= MaxPages) { undetermined = true; break; }
            }
        }
        return new SubscriptionDto(s.Id ?? 0, s.Reference, s.State?.Value, s.Product?.Handle, s.Product?.Name,
            Paid: !owes && !undetermined, PaidUndetermined: undetermined, balance, s.CurrentPeriodEndsAt, s.CanceledAt);
    }

    public Task<SubscriptionDto> Subscribe(ClaimsPrincipal principal, string? planHandle, CancellationToken requestAborted) =>
        Bounded(true, requestAborted, async ct =>
        {
            var user = await CurrentUser(principal);
            var plan = await FindOfferedPlan(planHandle, ct);
            var customer = await EnsureCustomer(user, ct);
            var baseRef = $"eshop-{user.Id}-{plan.Handle}";
            for (var n = 1; n <= 5; n++)
            {
                var reference = n == 1 ? baseRef : $"{baseRef}-{n}";
                var sub = await _converge.Once("sub:" + reference,
                    t => FindByReference(reference, t),
                    t => CreateSubscription(plan.Handle!, customer.Reference ?? CustomerReference(user), reference, t), ct);
                if (!string.Equals(sub.Product?.Handle, plan.Handle, StringComparison.Ordinal)) continue; // reference used by a subscription since switched to another plan
                if (State(sub, SubscriptionState.Canceled))
                    throw new BillingException(409, "You cancelled this subscription earlier; restart it instead of subscribing again.");
                return await ToDto(sub, ct);
            }
            throw new BillingException(409, "Too many subscriptions exist for this plan.");
        });

    private async Task<SdkSubscription?> FindByReference(string reference, CancellationToken ct)
    {
        try
        {
            return (await Sdk<SubscriptionResponse, FindSubscriptionError>(
                () => _client.Subscriptions.FindSubscription(new FindSubscriptionRequest { Reference = reference }, cancellationToken: ct),
                _ => null)).Subscription;
        }
        catch (BillingException ex) when (IsNotFound(ex)) { return null; }
    }

    private async Task<SdkSubscription> CreateSubscription(string productHandle, string customerReference, string reference, CancellationToken ct)
    {
        async Task<SdkSubscription> Create(CollectionMethod method) =>
            (await Sdk<SubscriptionResponse, CreateSubscriptionError>(() => _client.Subscriptions.CreateSubscription(
                new CreateSubscriptionOperationRequest
                {
                    Body = new CreateSubscriptionRequest
                    {
                        Subscription = new CreateSubscription
                        {
                            ProductHandle = productHandle,
                            CustomerReference = customerReference,
                            Reference = reference,
                            PaymentCollectionMethod = method,
                        }
                    }
                }, cancellationToken: ct), e => e.TryGetErrorListResponse1(out var b) ? ListText(b) : null)).Subscription
            ?? throw new BillingException(502, "The billing provider returned no subscription.");

        // No card details are collected: the subscription is invoiced (remittance).
        return await Create(CollectionMethod.Remittance);
    }

    public Task<SubscriptionDto> Get(ClaimsPrincipal principal, int id, CancellationToken requestAborted) =>
        Bounded(false, requestAborted, async ct =>
        {
            var user = await CurrentUser(principal);
            return await ToDto(await ReadOwned(user, id, ct), ct);
        });

    /// <summary>Own subscription → check done-state → one write → on refusal/unknown outcome, re-read and answer with what Maxio holds.</summary>
    private Task<SubscriptionDto> Transition(ClaimsPrincipal principal, int id, CancellationToken requestAborted,
        Func<SdkSubscription, bool> done, Func<SdkSubscription, CancellationToken, Task> write, string key)
        => Bounded(true, requestAborted, async ct =>
        {
            var user = await CurrentUser(principal);
            await ReadOwned(user, id, ct);
            var result = await _converge.Once($"sub-{key}:{id}",
                async t => { var s = await Read(id, t); return done(s) ? s : null; },
                async t => { var s = await Read(id, t); await write(s, t); return await Read(id, t); }, ct);
            return await ToDto(result, ct);
        });

    public Task<SubscriptionDto> Pause(ClaimsPrincipal p, int id, CancellationToken ct) =>
        Transition(p, id, ct, s => State(s, SubscriptionState.OnHold, SubscriptionState.Paused),
            async (s, t) => await Sdk<SubscriptionResponse, PauseSubscriptionError>(
                () => _client.SubscriptionStatus.PauseSubscription(new PauseSubscriptionRequest { SubscriptionId = id }, cancellationToken: t),
                e => e.TryGetErrorListResponse1(out var b) ? ListText(b) : null), "pause");

    public Task<SubscriptionDto> Resume(ClaimsPrincipal p, int id, CancellationToken ct) =>
        Transition(p, id, ct, s => State(s, SubscriptionState.Active, SubscriptionState.Trialing, SubscriptionState.PastDue, SubscriptionState.SoftFailure, SubscriptionState.Assessing),
            async (s, t) =>
            {
                if (!State(s, SubscriptionState.OnHold, SubscriptionState.Paused))
                    throw new BillingException(409, $"Only a paused subscription can be resumed (this one is {StateText(s)}).");
                await Sdk<SubscriptionResponse, ResumeSubscriptionError>(
                    () => _client.SubscriptionStatus.ResumeSubscription(new ResumeSubscriptionRequest { SubscriptionId = id }, cancellationToken: t),
                    e => e.TryGetErrorListResponse1(out var b) ? ListText(b) : null);
            }, "resume");

    public Task<SubscriptionDto> Cancel(ClaimsPrincipal p, int id, CancellationToken ct) =>
        Transition(p, id, ct, s => State(s, SubscriptionState.Canceled),
            async (s, t) => await Sdk<SubscriptionResponse, CancelSubscriptionError>(
                () => _client.SubscriptionStatus.CancelSubscription(new CancelSubscriptionRequest
                {
                    SubscriptionId = id,
                    Body = new CancellationRequest { Subscription = new CancellationOptions() }
                }, cancellationToken: t),
                e => e.TryGetCancelSubscriptionErrorResponse(out var b) ? b.ToString() : null), "cancel");

    public Task<SubscriptionDto> Restart(ClaimsPrincipal p, int id, CancellationToken ct) =>
        Transition(p, id, ct, s => State(s, SubscriptionState.Active, SubscriptionState.Trialing),
            async (s, t) =>
            {
                if (!State(s, SubscriptionState.Canceled, SubscriptionState.Unpaid, SubscriptionState.TrialEnded, SubscriptionState.Expired))
                    throw new BillingException(409, $"Only a cancelled subscription can be restarted (this one is {StateText(s)}).");
                await Reactivate(id, t);
            }, "restart");

    private Task Reactivate(int id, CancellationToken ct) =>
        Sdk<SubscriptionResponse, ReactivateSubscriptionError>(
            () => _client.SubscriptionStatus.ReactivateSubscription(
                new ReactivateSubscriptionOperationRequest { SubscriptionId = id }, cancellationToken: ct),
            e => e.TryGetErrorListResponse1(out var b) ? ListText(b) : null);

    public Task<SubscriptionDto> Switch(ClaimsPrincipal principal, int id, string? planHandle, CancellationToken requestAborted) =>
        Bounded(true, requestAborted, async ct =>
        {
            var user = await CurrentUser(principal);
            var plan = await FindOfferedPlan(planHandle, ct);
            await ReadOwned(user, id, ct);
            var target = plan.Handle!;
            var dead = new[] { SubscriptionState.Canceled, SubscriptionState.Unpaid, SubscriptionState.TrialEnded, SubscriptionState.Expired };
            var result = await _converge.Once($"sub-switch:{id}",
                async t =>
                {
                    var s = await Read(id, t);
                    return s.Product?.Handle == target && !State(s, dead) ? s : null;
                },
                async t =>
                {
                    var s = await Read(id, t);
                    var wasDead = State(s, dead);
                    if (s.Product?.Handle != target)
                    {
                        if (State(s, SubscriptionState.Active, SubscriptionState.Trialing))
                        {
                            await Sdk<SubscriptionResponse, MigrateSubscriptionProductError>(
                                () => _client.SubscriptionProducts.MigrateSubscriptionProduct(new MigrateSubscriptionProductRequest
                                {
                                    SubscriptionId = id,
                                    Body = new SubscriptionProductMigrationRequest { Migration = new SubscriptionProductMigration { ProductHandle = target } }
                                }, cancellationToken: t),
                                e => e.TryGetErrorListResponse1(out var b) ? ListText(b) : null);
                        }
                        else
                        {
                            await Sdk<SubscriptionResponse, UpdateSubscriptionError>(
                                () => _client.Subscriptions.UpdateSubscription(new UpdateSubscriptionOperationRequest
                                {
                                    SubscriptionId = id,
                                    Body = new UpdateSubscriptionRequest { Subscription = new UpdateSubscription { ProductHandle = target, ProductChangeDelayed = false } }
                                }, cancellationToken: t),
                                e => e.TryGetErrorListResponse1(out var b) ? ListText(b) : null);
                        }
                    }
                    if (wasDead) await Reactivate(id, t); // switching puts a cancelled subscriber on the new plan, active
                    var after = await Read(id, t);
                    if (after.Product?.Handle != target || State(after, dead))
                        throw new BillingException(409, $"The subscription could not be put on plan '{target}' (it is {StateText(after)}).");
                    return after;
                }, ct);
            return await ToDto(result, ct);
        });

    // ───────────────────────── usage ─────────────────────────

    public Task<UsageResponse> Usage(ClaimsPrincipal principal, int id, string? dateText, CancellationToken requestAborted)
    {
        if (!DateOnly.TryParseExact(dateText, "yyyy-MM-dd", CultureInfo.InvariantCulture, DateTimeStyles.None, out var date))
            throw new BillingException(400, "date is required, formatted YYYY-MM-DD.");
        return Bounded(false, requestAborted, async ct =>
        {
            var user = await CurrentUser(principal);
            await ReadOwned(user, id, ct);
            var components = await Sdk(() => _client.SubscriptionComponents.ListSubscriptionComponents(
                new ListSubscriptionComponentsRequest { SubscriptionId = id }, cancellationToken: ct));
            var since = new DateTimeOffset(date.AddDays(-1).ToDateTime(TimeOnly.MinValue), TimeSpan.Zero);
            var until = new DateTimeOffset(date.AddDays(2).ToDateTime(TimeOnly.MinValue), TimeSpan.Zero);
            var truncated = false;
            var output = new List<ComponentUsageDto>();
            foreach (var c in components.Select(x => x.Component).Where(c => c?.ComponentId != null && c.ArchivedAt == null
                && (c.Kind == ComponentKind.MeteredComponent || c.Kind == ComponentKind.PrepaidUsageComponent)))
            {
                var entries = new List<UsageEntryDto>();
                for (var page = 1; ; page++)
                {
                    var batch = await Sdk(() => _client.SubscriptionComponents.ListUsages(new ListUsagesRequest
                    {
                        SubscriptionIdOrReference = id,
                        ComponentId = c!.ComponentId!.Value,
                        SinceDate = since,
                        UntilDate = until,
                        Page = page,
                        PerPage = PerPage,
                    }, cancellationToken: ct));
                    foreach (var u in batch.Select(b => b.Usage).Where(u => u != null))
                    {
                        // the usage's own calendar day (in the offset Maxio reports it in)
                        if (u!.CreatedAt is { } at && DateOnly.FromDateTime(at.DateTime) == date)
                            entries.Add(new UsageEntryDto(u.Id, u.Memo, QuantityOf(u.Quantity), at));
                    }
                    if (batch.Count < PerPage) break;
                    if (page >= MaxPages) { truncated = true; break; }
                }
                output.Add(new ComponentUsageDto(c!.ComponentId, c.ComponentHandle, c.Name, c.UnitName, entries.Sum(e => e.Quantity), entries));
            }
            return new UsageResponse(id, date.ToString("yyyy-MM-dd", CultureInfo.InvariantCulture), output, truncated);
        });
    }

    private static decimal QuantityOf(MaxioAdvancedBilling.Models.AnyOf.Quantity1? q)
    {
        if (q is null) return 0;
        if (q.TryGetInt(out var i)) return i;
        if (q.TryGetString(out var s) && decimal.TryParse(s, NumberStyles.Any, CultureInfo.InvariantCulture, out var d)) return d;
        return 0;
    }

    // ───────────────────────── staff ─────────────────────────

    private async Task EnsureFamily(CancellationToken ct) =>
        await _converge.Once("family:" + FamilyHandle,
            async t =>
            {
                var list = await Sdk(() => _client.ProductFamilies.ListProductFamilies(new ListProductFamiliesRequest(), cancellationToken: t));
                return list.Select(f => f.ProductFamily).FirstOrDefault(f => f?.Handle == FamilyHandle);
            },
            async t => (await Sdk<ProductFamilyResponse, CreateProductFamilyError>(() => _client.ProductFamilies.CreateProductFamily(
                new CreateProductFamilyOperationRequest
                {
                    Body = new CreateProductFamilyRequest { ProductFamily = new CreateProductFamily { Name = FamilyName, Handle = FamilyHandle } }
                }, cancellationToken: t), e => e.TryGetErrorListResponse1(out var b) ? ListText(b) : null)).ProductFamily!, ct);

    public Task<PlanDto> CreatePlan(CreatePlanRequest request, CancellationToken requestAborted) =>
        Bounded(true, requestAborted, async ct =>
        {
            if (string.IsNullOrWhiteSpace(request.Name)) throw new BillingException(400, "name is required.");
            if (request.MonthlyPrice <= 0) throw new BillingException(400, "monthlyPrice must be greater than zero.");
            var cents = request.MonthlyPrice * 100m;
            if (cents != decimal.Truncate(cents) || cents > long.MaxValue) throw new BillingException(400, "monthlyPrice cannot have more than two decimal places.");
            var brand = await _brands.GetByIdAsync(request.CatalogBrandId, ct)
                ?? throw new BillingException(400, $"Brand {request.CatalogBrandId} is not in the shop's catalog.");
            var name = request.Name.Trim();
            var handle = $"{PlanPrefix}{brand.Id}-{Slug(name)}";
            await EnsureFamily(ct);
            var product = await _converge.Once("plan:" + handle,
                async t =>
                {
                    try
                    {
                        return (await Sdk(() => _client.Products.ReadProductByHandle(new ReadProductByHandleRequest { ApiHandle = handle }, cancellationToken: t))).Product;
                    }
                    catch (BillingException ex) when (IsNotFound(ex)) { return null; }
                },
                async t => (await Sdk<ProductResponse, CreateProductError>(() => _client.Products.CreateProduct(new MaxioAdvancedBilling.Requests.Products.CreateProductRequest
                {
                    ProductFamilyId = "handle:" + FamilyHandle,
                    Body = new CreateOrUpdateProductRequest
                    {
                        Product = new CreateOrUpdateProduct
                        {
                            Name = name,
                            Handle = handle,
                            Description = name,
                            PriceInCents = (long)cents,
                            Interval = 1,
                            IntervalUnit = IntervalUnit.Month,
                            RequireCreditCard = false,
                        }
                    }
                }, cancellationToken: t), e => e.TryGetErrorListResponse1(out var b) ? ListText(b) : null)).Product!, ct);
            if (product.ProductFamily?.Handle != FamilyHandle || product.PriceInCents != (long)cents || product.Name != name)
                throw new BillingException(409, $"A plan '{handle}' already exists with a different name, price or product family.");
            return ToPlan(product, await BrandNames(ct));
        });

    public Task<IReadOnlyList<CurrencyPriceDto>> AddCurrencyPrice(int planId, CurrencyPriceRequest request, CancellationToken requestAborted) =>
        Bounded(true, requestAborted, async ct =>
        {
            var currency = request.Currency?.Trim().ToUpperInvariant();
            if (currency is null || !Regex.IsMatch(currency, "^[A-Z]{3}$")) throw new BillingException(400, "currency must be a 3-letter code such as EUR.");
            if (request.Price <= 0) throw new BillingException(400, "price must be greater than zero.");
            var (offered, _) = await OfferedProducts(ct);
            var plan = offered.FirstOrDefault(p => p.Id == planId) ?? throw new BillingException(404, $"Plan {planId} not found.");
            var pricePointId = plan.DefaultProductPricePointId ?? throw new BillingException(409, "The plan has no default price point.");
            return await CurrencyPrices(planId, pricePointId, currency, request.Price, ct);
        });

    private async Task<IReadOnlyList<CurrencyPriceDto>> CurrencyPrices(int planId, int pricePointId, string currency, decimal price, CancellationToken ct)
    {
        async Task<CurrencyPrice?> Existing(CancellationToken t)
        {
            var pp = (await Sdk(() => _client.ProductPricePoints.ReadProductPricePoint(new ReadProductPricePointRequest
            {
                ProductId = planId, PricePointId = pricePointId, CurrencyPrices = true
            }, cancellationToken: t))).PricePoint;
            return pp?.CurrencyPrices?.FirstOrDefault(c => string.Equals(c.Currency, currency, StringComparison.OrdinalIgnoreCase));
        }

        var found = await Existing(ct);
        if (found is null)
        {
            try
            {
                await Sdk<CurrencyPricesResponse, CreateProductCurrencyPricesError>(() => _client.ProductPricePoints.CreateProductCurrencyPrices(
                    new CreateProductCurrencyPricesOperationRequest
                    {
                        ProductPricePointId = pricePointId,
                        Body = new CreateProductCurrencyPricesRequest
                        {
                            CurrencyPrices = [new CreateProductCurrencyPrice { Currency = currency, Price = CurrencyPriceUnits(price), Role = CurrencyPriceRole.Baseline }]
                        }
                    }, cancellationToken: ct), e => e.TryGetErrorArrayMapResponse1(out var b) ? MapText(b) : null);
            }
            catch (BillingException ex) when (ex.StatusCode is 422 or 502 or 504)
            {
                found = await Existing(ct); // it landed, or it already existed
                if (found is null) throw;
            }
            found ??= await Existing(ct);
        }
        if (found is not null && found.Id is int cid && (decimal?)found.Price != price)
        {
            await Sdk<CurrencyPricesResponse, UpdateProductCurrencyPricesError>(() => _client.ProductPricePoints.UpdateProductCurrencyPrices(
                new UpdateProductCurrencyPricesRequest
                {
                    ProductPricePointId = pricePointId,
                    Body = new UpdateCurrencyPricesRequest { CurrencyPrices = [new UpdateCurrencyPrice { Id = cid, Price = (double)price }] }
                }, cancellationToken: ct), e => e.TryGetErrorArrayMapResponse1(out var b) ? MapText(b) : null);
        }
        var final = await Existing(ct);
        if (final is null) throw new BillingException(502, "The currency price could not be confirmed with the billing provider.");
        return [new CurrencyPriceDto(final.Id, final.Currency, final.Price, final.FormattedPrice)];
    }

    // Maxio's create takes an integer; whole units are created first and a fractional price is then set exactly via update.
    private static int CurrencyPriceUnits(decimal price) => (int)Math.Max(1, Math.Round(price, MidpointRounding.AwayFromZero));

    public Task<SubscriptionDto> SetNextBillingDate(int id, DateOnly? date, CancellationToken requestAborted) =>
        Bounded(true, requestAborted, async ct =>
        {
            if (date is null) throw new BillingException(400, "date is required, formatted YYYY-MM-DD.");
            var day = date.Value;
            if (day <= DateOnly.FromDateTime(DateTime.UtcNow)) throw new BillingException(400, "date must be in the future.");
            var sub = await ReadStaff(id, ct);
            if (State(sub, SubscriptionState.Canceled, SubscriptionState.Expired, SubscriptionState.Unpaid, SubscriptionState.TrialEnded, SubscriptionState.OnHold, SubscriptionState.Paused, SubscriptionState.AwaitingSignup, SubscriptionState.Pending, SubscriptionState.FailedToCreate))
                throw new BillingException(409, $"A {StateText(sub)} subscription has no upcoming billing to reschedule.");
            var offset = (sub.NextAssessmentAt ?? sub.CurrentPeriodEndsAt)?.Offset ?? TimeSpan.Zero;
            var at = new DateTimeOffset(day.ToDateTime(new TimeOnly(12, 0)), offset);
            bool Is(SdkSubscription s) => s.CurrentPeriodEndsAt is { } e && DateOnly.FromDateTime(e.DateTime) == day;
            var result = await _converge.Once($"sub-billing:{id}:{day:yyyyMMdd}",
                async t => { var s = await Read(id, t); return Is(s) ? s : null; },
                async t =>
                {
                    await Sdk<SubscriptionResponse, UpdateSubscriptionError>(() => _client.Subscriptions.UpdateSubscription(
                        new UpdateSubscriptionOperationRequest
                        {
                            SubscriptionId = id,
                            Body = new UpdateSubscriptionRequest { Subscription = new UpdateSubscription { NextBillingAt = at } }
                        }, cancellationToken: t), e => e.TryGetErrorListResponse1(out var b) ? ListText(b) : null);
                    var s = await Read(id, t);
                    if (!Is(s)) throw new BillingException(409, "The billing provider did not move the next billing date as requested.");
                    return s;
                }, ct);
            return await ToDto(result, ct);
        });
}
