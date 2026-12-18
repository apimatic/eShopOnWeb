using System;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;
using System.Text.Json;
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
using MaxioAdvancedBilling.Requests.Products;
using MaxioAdvancedBilling.Requests.Subscriptions;
using MaxioAdvancedBilling.Requests.SubscriptionStatus;
using Microsoft.AspNetCore.Identity;
using Microsoft.eShopWeb.ApplicationCore.Entities;
using Microsoft.eShopWeb.ApplicationCore.Interfaces;
using Microsoft.eShopWeb.Infrastructure.Identity;
using Microsoft.Extensions.Logging;

namespace Microsoft.eShopWeb.PublicApi.BillingEndpoints;

/// <summary>A request the app cannot carry out: becomes a 4xx (or 5xx for provider trouble) with the reason.</summary>
public class BillingException : Exception
{
    public int Status { get; }
    public BillingException(int status, string message, Exception? inner = null) : base(message, inner) => Status = status;
}

public record PlanDto(int Id, string Handle, string Name, string? Description, decimal MonthlyPrice, int? BrandId, string? Brand);
public record PlansResponse(IReadOnlyList<PlanDto> Plans, bool Truncated);
public record SubscriptionDto(int Id, string? State, bool Paid, decimal BalanceDue, string PlanHandle, string? PlanName,
    DateTimeOffset? NextBillingDate, DateTimeOffset? CanceledAt);
public record UsageRowDto(long? Id, decimal Quantity, string? Memo, DateTimeOffset? RecordedAt);
public record ComponentUsageDto(int? ComponentId, string? Handle, string? Name, string? Unit, decimal TotalQuantity, IReadOnlyList<UsageRowDto> Usages);
public record UsageDto(int SubscriptionId, string Date, IReadOnlyList<ComponentUsageDto> Components, bool Truncated);
public record CurrencyPriceDto(int PlanId, string Currency, decimal Price, string? FormattedPrice);
public record BillingDateDto(int SubscriptionId, DateTimeOffset? NextBillingDate, DateTimeOffset? NextAssessmentAt);

public partial class BillingService
{
    public const string FamilyPrefix = "eshop-brand-";
    private static readonly SemaphoreSlim Gate = new(4, 4); // Maxio allows only a few concurrent calls per site
    private static readonly TimeSpan Budget = TimeSpan.FromSeconds(60);

    private readonly MaxioAdvancedBillingClient _client;
    private readonly Converge _converge;
    private readonly IReadRepository<CatalogBrand> _brands;
    private readonly UserManager<ApplicationUser> _users;
    private readonly ILogger<BillingService> _log;

    public BillingService(MaxioAdvancedBillingClient client, Converge converge, IReadRepository<CatalogBrand> brands,
        UserManager<ApplicationUser> users, ILogger<BillingService> log)
    {
        _client = client; _converge = converge; _brands = brands; _users = users; _log = log;
    }

    // ---------- error boundary ----------

    /// <summary>Runs a chain of Maxio calls under one total budget and translates SDK failures into BillingException.
    /// A write runs on the budget alone, so a caller hanging up never cuts it after Maxio may have acted.</summary>
    private async Task<T> Run<T>(Func<CancellationToken, Task<T>> work, CancellationToken requestAborted, bool write)
    {
        using var cts = write ? new CancellationTokenSource() : CancellationTokenSource.CreateLinkedTokenSource(requestAborted);
        cts.CancelAfter(Budget);
        try
        {
            await Gate.WaitAsync(cts.Token);
            try { return await work(cts.Token); }
            finally { Gate.Release(); }
        }
        catch (BillingException) { throw; }
        catch (ResponseDeserializationException ex)
        {
            _log.LogError(ex, "Maxio sent a response that could not be read");
            throw new BillingException(502, "The billing system returned a response that could not be processed.", ex);
        }
        catch (ApiException ex) { throw Translate(ex); }
        catch (SdkTimeoutException ex) { throw new BillingException(504, "The billing system did not answer in time.", ex); }
        catch (SdkConnectionException ex) { throw new BillingException(503, "The billing system is unreachable.", ex); }
        catch (AuthSchemeException ex)
        {
            _log.LogError(ex, "Maxio credentials are missing or rejected");
            throw new BillingException(502, "The billing system is not available.", ex);
        }
        catch (OperationCanceledException ex) when (!requestAborted.IsCancellationRequested)
        {
            throw new BillingException(504, "The billing system did not answer in time.", ex);
        }
    }

    private BillingException Translate(ApiException ex)
    {
        var status = (int)ex.StatusCode;
        var detail = Describe(ex);
        _log.LogWarning("Maxio answered {Status} for {Method} {Uri}: {Detail}", status, ex.Method, ex.RequestUri, detail);
        return status switch
        {
            404 => new BillingException(404, "Not found in the billing system.", ex),
            400 or 422 => new BillingException(422, string.IsNullOrEmpty(detail) ? "The billing system refused the request." : detail, ex),
            429 => new BillingException(503, "The billing system is busy, try again shortly.", ex),
            _ => new BillingException(502, "The billing system is not available.", ex),
        };
    }

    private static string Describe(ApiException ex)
    {
        static string Trim(string s) => s.Length > 400 ? s[..400] : s;
        static string Raw(ApiError e) => e.TryGetRawError(out var r) ? Trim(r.ReadAsString()) : "";
        static string Flat(object m)
        {
            // {"errors":{"field":["msg", ...]}} -> "field: msg; msg" with repeats removed
            using var doc = JsonDocument.Parse(JsonSerializer.Serialize(m));
            var parts = new List<string>();
            var root = doc.RootElement.TryGetProperty("errors", out var e) ? e : doc.RootElement;
            if (root.ValueKind == JsonValueKind.Object)
                foreach (var f in root.EnumerateObject())
                {
                    var msgs = f.Value.ValueKind == JsonValueKind.Array
                        ? f.Value.EnumerateArray().Select(x => x.ToString()).Distinct() : new[] { f.Value.ToString() };
                    parts.Add($"{f.Name}: {string.Join(", ", msgs)}");
                }
            return Trim(parts.Count > 0 ? string.Join("; ", parts) : doc.RootElement.ToString());
        }
        static string List(ErrorListResponseModel? m, ApiError e) => m != null ? string.Join("; ", m.Errors) : Raw(e);
        try
        {
            return ex switch
            {
                ApiException<RawError> a => Trim(a.Error.ReadAsString()),
                ApiException<CreateSubscriptionError> a => List(a.Error.TryGetErrorListResponseModel(out var m) ? m : null, a.Error),
                ApiException<UpdateSubscriptionError> a => List(a.Error.TryGetErrorListResponseModel(out var m) ? m : null, a.Error),
                ApiException<PauseSubscriptionError> a => List(a.Error.TryGetErrorListResponseModel(out var m) ? m : null, a.Error),
                ApiException<ResumeSubscriptionError> a => List(a.Error.TryGetErrorListResponseModel(out var m) ? m : null, a.Error),
                ApiException<ReactivateSubscriptionError> a => List(a.Error.TryGetErrorListResponseModel(out var m) ? m : null, a.Error),
                ApiException<CreateProductError> a => List(a.Error.TryGetErrorListResponseModel(out var m) ? m : null, a.Error),
                ApiException<CreateProductFamilyError> a => List(a.Error.TryGetErrorListResponseModel(out var m) ? m : null, a.Error),
                ApiException<CreateCustomerError> a => a.Error.TryGetCustomerErrorResponseModel(out var m) ? Flat(m) : Raw(a.Error),
                ApiException<CreateProductCurrencyPricesError> a => a.Error.TryGetErrorArrayMapResponseModel(out var m) ? Flat(m) : Raw(a.Error),
                ApiException<UpdateProductCurrencyPricesError> a => a.Error.TryGetErrorArrayMapResponseModel(out var m) ? Flat(m) : Raw(a.Error),
                ApiException<CancelSubscriptionError> a => Raw(a.Error),
                _ => "",
            };
        }
        catch { return ""; }
    }

    private static bool Status(Exception ex, params int[] codes) => ex is ApiException a && codes.Contains((int)a.StatusCode);

    // ---------- plans ----------

    private async Task<(List<Product> Products, bool Truncated)> ReadProducts(CancellationToken ct)
    {
        const int perPage = 200, maxPages = 50;
        var all = new List<Product>();
        for (var page = 1; page <= maxPages; page++)
        {
            var batch = await _client.Products.ListProducts(new ListProductsRequest { Page = page, PerPage = perPage }, cancellationToken: ct);
            all.AddRange(batch.Select(b => b.Product).Where(p => p.ArchivedAt == null));
            if (batch.Count < perPage) return (all, false);
        }
        return (all, true);
    }

    private static PlanDto ToPlan(Product p, IReadOnlyDictionary<int, string> brands)
    {
        int? brandId = null; string? brand = null;
        var fh = p.ProductFamily?.Handle;
        if (fh != null && fh.StartsWith(FamilyPrefix, StringComparison.Ordinal) &&
            int.TryParse(fh[FamilyPrefix.Length..], out var id) && brands.TryGetValue(id, out var name))
        { brandId = id; brand = name; }
        return new PlanDto(p.Id ?? 0, p.Handle ?? "", p.Name ?? "", p.Description, (p.PriceInCents ?? 0) / 100m, brandId, brand);
    }

    private async Task<Dictionary<int, string>> BrandMap() =>
        (await _brands.ListAsync()).ToDictionary(b => b.Id, b => b.Brand);

    public Task<PlansResponse> ListPlans(CancellationToken ct) => Run(async c =>
    {
        var brands = await BrandMap();
        var (products, truncated) = await ReadProducts(c);
        return new PlansResponse(products.Select(p => ToPlan(p, brands)).ToList(), truncated);
    }, ct, false);

    /// <summary>The plan list is the legal set of handles for subscribe and switch.</summary>
    private async Task<string> RequireOfferedPlan(string? handle, CancellationToken c)
    {
        if (string.IsNullOrWhiteSpace(handle)) throw new BillingException(400, "planHandle is required.");
        var (products, truncated) = await ReadProducts(c);
        if (products.Any(p => string.Equals(p.Handle, handle, StringComparison.Ordinal))) return handle;
        if (truncated) throw new BillingException(503, "The plan list could not be read in full; try again.");
        throw new BillingException(400, $"'{handle}' is not one of the plans on offer.");
    }

    // ---------- customer + ownership ----------

    private Task<Customer> EnsureCustomer(string user, CancellationToken c) =>
        _converge.Once("customer:" + user,
            async t =>
            {
                try { return (await _client.Customers.ReadCustomerByReference(new ReadCustomerByReferenceRequest { Reference = user }, cancellationToken: t)).Customer; }
                catch (Exception ex) when (Status(ex, 404)) { return null; }
            },
            async t =>
            {
                var appUser = await _users.FindByNameAsync(user);
                var email = string.IsNullOrWhiteSpace(appUser?.Email) ? user : appUser!.Email!;
                var first = email.Split('@')[0];
                var created = await _client.Customers.CreateCustomer(new CreateCustomerOperationRequest
                {
                    Body = new CreateCustomerRequest
                    {
                        Customer = new CreateCustomer
                        {
                            FirstName = string.IsNullOrWhiteSpace(first) ? "Shopper" : first,
                            LastName = "Customer",
                            Email = email,
                            Reference = user
                        }
                    }
                }, cancellationToken: t);
                return created.Customer;
            }, c);

    private async Task<Subscription> ReadSub(int id, CancellationToken c)
    {
        try
        {
            var s = (await _client.Subscriptions.ReadSubscription(new ReadSubscriptionRequest { SubscriptionId = id }, cancellationToken: c)).Subscription;
            return s ?? throw new BillingException(404, "Subscription not found.");
        }
        catch (Exception ex) when (Status(ex, 404)) { throw new BillingException(404, "Subscription not found."); }
    }

    /// <summary>Ownership: the subscription's customer reference must be the JWT name. Anything else is a 404.</summary>
    private async Task<Subscription> OwnedSub(string user, int id, CancellationToken c)
    {
        var s = await ReadSub(id, c);
        if (!string.Equals(s.Customer?.Reference, user, StringComparison.Ordinal))
            throw new BillingException(404, "Subscription not found.");
        return s;
    }

    private static bool IsDead(Subscription s) =>
        s.State == SubscriptionState.Canceled || s.State == SubscriptionState.Expired || s.State == SubscriptionState.FailedToCreate;

    // ---------- subscribe ----------

    public Task<(SubscriptionDto Sub, bool Created)> Subscribe(string user, string? planHandle, CancellationToken ct) => Run(async c =>
    {
        var handle = await RequireOfferedPlan(planHandle, c);
        var customer = await EnsureCustomer(user, c);
        var created = false;
        var sub = await _converge.Once($"subscribe:{user}:{handle}",
            async t =>
            {
                var list = await _client.Customers.ListCustomerSubscriptions(new ListCustomerSubscriptionsRequest { CustomerId = customer.Id!.Value }, cancellationToken: t);
                return list.Select(x => x.Subscription).FirstOrDefault(s => s != null && s.Product?.Handle == handle && !IsDead(s));
            },
            async t =>
            {
                created = true;
                try { return await CreateSub(customer.Id!.Value, handle, CollectionMethod.Remittance, t); }
                catch (ApiException ex) when ((int)ex.StatusCode == 422 && Describe(ex).Contains("collection", StringComparison.OrdinalIgnoreCase))
                { return await CreateSub(customer.Id!.Value, handle, CollectionMethod.Invoice, t); }
            }, c);
        _log.LogInformation("{User} subscribed to {Plan} (sub {Id})", user, handle, sub.Id);
        return (await ToDto(sub, c), created);
    }, ct, true);

    private async Task<Subscription> CreateSub(int customerId, string handle, CollectionMethod method, CancellationToken t) =>
        (await _client.Subscriptions.CreateSubscription(new CreateSubscriptionOperationRequest
        {
            Body = new CreateSubscriptionRequest
            {
                Subscription = new CreateSubscription { ProductHandle = handle, CustomerId = customerId, PaymentCollectionMethod = method }
            }
        }, cancellationToken: t)).Subscription!;

    // ---------- read ----------

    private async Task<SubscriptionDto> ToDto(Subscription s, CancellationToken c)
    {
        var owed = await AmountOwed(s, c);
        var paid = owed <= 0 && !OweingState(s);
        return new SubscriptionDto(s.Id ?? 0, s.State?.Value, paid, owed, s.Product?.Handle ?? "", s.Product?.Name,
            s.CurrentPeriodEndsAt, s.CanceledAt);
    }

    private static bool OweingState(Subscription s) =>
        s.State == SubscriptionState.PastDue || s.State == SubscriptionState.Unpaid || s.State == SubscriptionState.SoftFailure;

    /// <summary>Money still owed: the subscription balance, or open invoices' due amounts, whichever shows more.</summary>
    private async Task<decimal> AmountOwed(Subscription s, CancellationToken c)
    {
        var balance = (s.BalanceInCents ?? 0) / 100m;
        decimal open = 0;
        for (var page = 1; page <= 10; page++)
        {
            var r = await _client.Invoices.ListInvoices(new ListInvoicesRequest { SubscriptionId = s.Id, Status = InvoiceStatus.Open, Page = page, PerPage = 200 }, cancellationToken: c);
            foreach (var inv in r.Invoices)
                if (decimal.TryParse(inv.DueAmount, NumberStyles.Any, CultureInfo.InvariantCulture, out var d) && d > 0) open += d;
            if (open > 0 || r.Invoices.Count < 200) break;
        }
        return Math.Max(Math.Max(balance, 0), open);
    }

    public Task<SubscriptionDto> GetSubscription(string user, int id, CancellationToken ct) => Run(async c =>
        await ToDto(await OwnedSub(user, id, c), c), ct, false);

    // ---------- status transitions ----------

    private Task<SubscriptionDto> Transition(string user, int id, string verb, Func<Subscription, bool> done,
        Func<Subscription, string?> refuse, Func<CancellationToken, Task> write, CancellationToken ct) => Run(async c =>
    {
        var current = await OwnedSub(user, id, c);
        var reason = refuse(current);
        if (reason != null) throw new BillingException(409, reason);
        var result = await _converge.Once($"{verb}:{id}",
            async t => { var s = await ReadSub(id, t); return done(s) ? s : null; },
            async t => { await write(t); return await ReadSub(id, t); }, c);
        if (!done(result)) throw new BillingException(422, $"The billing system did not {verb} the subscription (state: {result.State}).");
        _log.LogInformation("Subscription {Id} {Verb} by {User}", id, verb, user);
        return await ToDto(result, c);
    }, ct, true);

    public Task<SubscriptionDto> Pause(string user, int id, CancellationToken ct) =>
        Transition(user, id, "pause", s => s.State == SubscriptionState.OnHold,
            s => s.State == SubscriptionState.OnHold || s.State == SubscriptionState.Active || s.State == SubscriptionState.Trialing || OweingState(s)
                ? null : $"A subscription that is {s.State} cannot be paused.",
            t => _client.SubscriptionStatus.PauseSubscription(new PauseSubscriptionRequest { SubscriptionId = id }, cancellationToken: t), ct);

    public Task<SubscriptionDto> Resume(string user, int id, CancellationToken ct) =>
        Transition(user, id, "resume", s => s.State == SubscriptionState.Active || s.State == SubscriptionState.Trialing,
            s => s.State == SubscriptionState.OnHold || s.State == SubscriptionState.Active || s.State == SubscriptionState.Trialing
                ? null : $"A subscription that is {s.State} cannot be resumed.",
            t => _client.SubscriptionStatus.ResumeSubscription(new ResumeSubscriptionRequest { SubscriptionId = id }, cancellationToken: t), ct);

    public Task<SubscriptionDto> Cancel(string user, int id, CancellationToken ct) =>
        Transition(user, id, "cancel", s => s.State == SubscriptionState.Canceled,
            s => s.State == SubscriptionState.Expired || s.State == SubscriptionState.FailedToCreate ? $"A subscription that is {s.State} cannot be cancelled." : null,
            t => _client.SubscriptionStatus.CancelSubscription(new CancelSubscriptionRequest { SubscriptionId = id }, cancellationToken: t), ct);

    public Task<SubscriptionDto> Restart(string user, int id, CancellationToken ct) =>
        Transition(user, id, "restart", s => !IsDead(s) && s.State != SubscriptionState.OnHold,
            s => s.State == SubscriptionState.OnHold ? "The subscription is paused; resume it instead."
                : s.State == SubscriptionState.FailedToCreate ? "This subscription never started and cannot be restarted." : null,
            t => _client.SubscriptionStatus.ReactivateSubscription(new ReactivateSubscriptionOperationRequest { SubscriptionId = id }, cancellationToken: t), ct);

    // ---------- switch ----------

    public Task<SubscriptionDto> Switch(string user, int id, string? planHandle, CancellationToken ct) => Run(async c =>
    {
        var handle = await RequireOfferedPlan(planHandle, c);
        await OwnedSub(user, id, c);
        var result = await _converge.Once($"switch:{id}:{handle}",
            async t => { var s = await ReadSub(id, t); return s.Product?.Handle == handle ? s : null; },
            async t =>
            {
                await _client.Subscriptions.UpdateSubscription(new UpdateSubscriptionOperationRequest
                {
                    SubscriptionId = id,
                    Body = new UpdateSubscriptionRequest { Subscription = new UpdateSubscription { ProductHandle = handle } }
                }, cancellationToken: t);
                return await ReadSub(id, t);
            }, c);
        if (result.Product?.Handle != handle)
            throw new BillingException(422, "The billing system did not move the subscription to the new plan.");
        _log.LogInformation("Subscription {Id} switched to {Plan} by {User}", id, handle, user);
        return await ToDto(result, c);
    }, ct, true);
}
