using System;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;
using System.Net;
using System.Text;
using System.Text.RegularExpressions;
using System.Threading;
using System.Threading.Tasks;
using MaxioAdvancedBilling;
using MaxioAdvancedBilling.Core.Exceptions;
using MaxioAdvancedBilling.Errors;
using MaxioAdvancedBilling.Models;
using MaxioAdvancedBilling.Models.Enums;
using Microsoft.EntityFrameworkCore;
using Microsoft.eShopWeb.ApplicationCore.Entities;
using Microsoft.eShopWeb.Infrastructure.Data;
using Microsoft.Extensions.Logging;
using MaxioAdvancedBilling.Core.ErrorResponse;
using Reqs = MaxioAdvancedBilling.Requests;

namespace Microsoft.eShopWeb.PublicApi.MaxioEndpoints;

/// <summary>
/// All billing logic of the public API. Maxio is the system of record; the only local state is the
/// claim table (<see cref="MaxioClaim"/>) that stops a write being requested twice.
/// </summary>
public class MaxioBillingService
{
    public const string FamilyHandlePrefix = "eshop-brand-";
    private const int MaxCataloguePages = 10;
    private const int MaxUsagePages = 25;
    private static readonly TimeSpan StaleClaim = TimeSpan.FromSeconds(120);

    private readonly MaxioAdvancedBillingClient _client;
    private readonly CatalogContext _db;
    private readonly ILogger<MaxioBillingService> _logger;

    public MaxioBillingService(MaxioAdvancedBillingClient client, CatalogContext db, ILogger<MaxioBillingService> logger)
    {
        _client = client;
        _db = db;
        _logger = logger;
    }

    // ------------------------------------------------------------------ error boundary

    private static string Join(IEnumerable<string>? errors) =>
        errors is null ? string.Empty : string.Join("; ", errors);

    private static BillingException Refused(int status, string? detail)
    {
        var reason = string.IsNullOrWhiteSpace(detail) ? $"Maxio refused the request (HTTP {status})." : detail!;
        return status switch
        {
            401 or 403 => new BillingException(502, "The billing system rejected the application's credentials."),
            404 => new BillingException(404, reason),
            422 => new BillingException(422, reason),
            >= 400 and < 500 => new BillingException(status, reason),
            _ => new BillingException(502, "The billing system failed to process the request.")
        };
    }

    /// <summary>
    /// Runs one SDK call. A typed (Case A) error body is described through <paramref name="describe"/>.
    /// A connection failure on a write is raised as <see cref="MaxioUnknownOutcomeException"/>.
    /// </summary>
    private async Task<T> Run<T, TError>(Func<Task<T>> call, Func<TError, string?>? describe, bool write)
        where TError : ApiError
    {
        try
        {
            return await call();
        }
        catch (ApiException<TError> ex)
        {
            string? detail = describe?.Invoke(ex.Error);
            if (detail is null && ex.Error.TryGetRawError(out var raw))
            {
                detail = null;
                _logger.LogWarning("Maxio {Method} {Uri} answered {Status}", ex.Method, ex.RequestUri, (int)raw.StatusCode);
            }
            _logger.LogWarning("Maxio refused {Method} {Uri}: HTTP {Status} {Detail}", ex.Method, ex.RequestUri, (int)ex.StatusCode, detail);
            throw Refused((int)ex.StatusCode, detail);
        }
        catch (Exception ex) when (ex is not BillingException)
        {
            throw Translate(ex, write);
        }
    }

    private async Task<T> RunRaw<T>(Func<Task<T>> call, bool write = false)
    {
        try
        {
            return await call();
        }
        catch (ApiException<RawError> ex)
        {
            _logger.LogWarning("Maxio refused {Method} {Uri}: HTTP {Status}", ex.Method, ex.RequestUri, (int)ex.StatusCode);
            throw Refused((int)ex.StatusCode, null);
        }
        catch (Exception ex) when (ex is not BillingException)
        {
            throw Translate(ex, write);
        }
    }

    private Exception Translate(Exception ex, bool write)
    {
        switch (ex)
        {
            case ResponseDeserializationException rde:
                _logger.LogError(rde, "Maxio answered with a body that could not be read (HTTP {Status})", (int)rde.StatusCode);
                if ((int)rde.StatusCode is >= 400 and < 500 && (int)rde.StatusCode is not (401 or 403))
                    return Refused((int)rde.StatusCode, null);
                return new BillingException(502, "The billing system returned a response that could not be processed.");
            case ApiException api:
                _logger.LogWarning("Maxio answered HTTP {Status} for {Method} {Uri}", (int)api.StatusCode, api.Method, api.RequestUri);
                return Refused((int)api.StatusCode, null);
            case SdkConnectionException conn:
                _logger.LogError(conn, "Maxio could not be reached");
                return write
                    ? new MaxioUnknownOutcomeException("outcome unknown", conn)
                    : new BillingException(conn is SdkTimeoutException ? 504 : 502, "The billing system could not be reached.");
            case AuthSchemeException auth:
                _logger.LogError(auth, "Maxio credentials are missing or could not be applied");
                return new BillingException(502, "The billing system credentials are not usable.");
            case OperationCanceledException:
                return ex;
            default:
                return ex;
        }
    }

    private static BillingException UnknownOutcome() =>
        new(504, "The billing system did not answer in time; the outcome of this request is unknown. Check the subscription before retrying.");

    /// <summary>The whole-call budget: one deadline for everything a request does against Maxio.</summary>
    private static async Task<T> Bounded<T>(CancellationToken ct, Func<CancellationToken, Task<T>> body)
    {
        using var cts = CancellationTokenSource.CreateLinkedTokenSource(ct);
        cts.CancelAfter(MaxioServiceCollectionExtensions.CallBudget);
        try
        {
            return await body(cts.Token);
        }
        catch (OperationCanceledException) when (!ct.IsCancellationRequested)
        {
            throw new BillingException(504, "The billing system did not answer within the allowed time.");
        }
    }

    // ------------------------------------------------------------------ claims

    private async Task<bool> TryInsertClaim(string key)
    {
        _db.MaxioClaims.Add(new MaxioClaim { Key = key, CreatedUtc = DateTime.UtcNow });
        try
        {
            await _db.SaveChangesAsync();
            return true;
        }
        catch (Exception ex) when (ex is DbUpdateException or InvalidOperationException or ArgumentException)
        {
            _db.ChangeTracker.Clear();
            return false;
        }
    }

    private async Task<MaxioClaim?> FindClaim(string key)
    {
        _db.ChangeTracker.Clear();
        return await _db.MaxioClaims.AsNoTracking().FirstOrDefaultAsync(c => c.Key == key);
    }

    private async Task ReleaseClaim(string key)
    {
        var claim = await _db.MaxioClaims.FirstOrDefaultAsync(c => c.Key == key);
        if (claim is null) return;
        _db.MaxioClaims.Remove(claim);
        try { await _db.SaveChangesAsync(); }
        catch (DbUpdateException) { _db.ChangeTracker.Clear(); }
    }

    private async Task SetClaimValue(string key, string value)
    {
        var claim = await _db.MaxioClaims.FirstOrDefaultAsync(c => c.Key == key);
        if (claim is null)
        {
            _db.MaxioClaims.Add(new MaxioClaim { Key = key, Value = value, CreatedUtc = DateTime.UtcNow });
        }
        else
        {
            claim.Value = value;
        }
        await _db.SaveChangesAsync();
    }

    /// <summary>
    /// Takes the claim. Returns null when taken; otherwise the existing claim. An unfinished claim older than
    /// the stale window is removed so the operation is not blocked for good by a crashed request.
    /// </summary>
    private async Task<MaxioClaim?> Claim(string key)
    {
        if (await TryInsertClaim(key)) return null;
        var existing = await FindClaim(key);
        if (existing is not null && string.IsNullOrEmpty(existing.Value) && DateTime.UtcNow - existing.CreatedUtc > StaleClaim)
        {
            await ReleaseClaim(key);
            if (await TryInsertClaim(key)) return null;
            existing = await FindClaim(key);
        }
        return existing ?? new MaxioClaim { Key = key, CreatedUtc = DateTime.UtcNow };
    }

    private async Task<T> WithLease<T>(int subscriptionId, Func<Task<T>> work)
    {
        var key = $"lease:sub:{subscriptionId}";
        if (await Claim(key) is not null)
            throw new BillingException(409, "Another change to this subscription is in progress.");
        try
        {
            return await work();
        }
        finally
        {
            await ReleaseClaim(key);
        }
    }

    // ------------------------------------------------------------------ plan catalogue

    private async Task<(List<Product> Products, bool Truncated)> LoadProducts(CancellationToken ct)
    {
        var products = new List<Product>();
        for (int page = 1; page <= MaxCataloguePages; page++)
        {
            var batch = await RunRaw(() => _client.Products.ListProducts(
                new Reqs.Products.ListProductsRequest { Page = page, PerPage = 200 }, cancellationToken: ct));
            products.AddRange(batch.Select(b => b.Product).Where(p => p is not null && p.ArchivedAt is null)!);
            if (batch.Count < 200) return (products, false);
        }
        return (products, true);
    }

    private async Task<(List<PlanDto> Plans, bool Truncated)> LoadPlans(CancellationToken ct)
    {
        var (products, truncated) = await LoadProducts(ct);
        var brands = await _db.CatalogBrands.AsNoTracking().ToListAsync(ct);
        var plans = products.Select(p => ToPlan(p, brands)).ToList();
        return (plans, truncated);
    }

    private static PlanDto ToPlan(Product p, List<CatalogBrand> brands)
    {
        int? brandId = null;
        string? brand = p.ProductFamily?.Name;
        var familyHandle = p.ProductFamily?.Handle;
        if (familyHandle is not null && familyHandle.StartsWith(FamilyHandlePrefix, StringComparison.Ordinal)
            && int.TryParse(familyHandle.AsSpan(FamilyHandlePrefix.Length), out var id))
        {
            brandId = id;
            brand = brands.FirstOrDefault(b => b.Id == id)?.Brand ?? brand;
        }
        return new PlanDto
        {
            PlanId = p.Id ?? 0,
            Handle = p.Handle,
            Name = p.Name,
            MonthlyPrice = (p.PriceInCents ?? 0) / 100m,
            BrandId = brandId,
            Brand = brand
        };
    }

    public Task<ListPlansResponse> ListPlans(CancellationToken ct) => Bounded(ct, async token =>
    {
        var (plans, truncated) = await LoadPlans(token);
        return new ListPlansResponse { Plans = plans, Truncated = truncated };
    });

    /// <summary>A plan handle taken from a caller must be one the shop offers (a non-archived product).</summary>
    private async Task<PlanDto> RequireOfferedPlan(string? handle, CancellationToken ct)
    {
        if (string.IsNullOrWhiteSpace(handle))
            throw new BillingException(400, "planHandle is required.");
        var (plans, truncated) = await LoadPlans(ct);
        var plan = plans.FirstOrDefault(p => string.Equals(p.Handle, handle.Trim(), StringComparison.OrdinalIgnoreCase));
        if (plan is null)
        {
            if (truncated) throw new BillingException(503, "The plan catalogue is too large to check right now.");
            throw new BillingException(404, $"There is no plan with handle '{handle}'.");
        }
        return plan;
    }

    // ------------------------------------------------------------------ customers

    private async Task<int?> FindCustomerId(string reference, CancellationToken ct)
    {
        try
        {
            var found = await _client.Customers.ReadCustomerByReference(
                new Reqs.Customers.ReadCustomerByReferenceRequest { Reference = reference }, cancellationToken: ct);
            return found.Customer.Id;
        }
        catch (ApiException<RawError> ex) when ((int)ex.StatusCode == 404)
        {
            return null;
        }
        catch (Exception ex) when (ex is not BillingException and not OperationCanceledException)
        {
            throw Translate(ex, false);
        }
    }

    private async Task<int> EnsureCustomer(string identity, CancellationToken ct)
    {
        var existing = await FindCustomerId(identity, ct);
        if (existing is not null) return existing.Value;

        var at = identity.IndexOf('@');
        if (at <= 0 || at == identity.Length - 1)
            throw new BillingException(422, "The account name is not an email address, so a billing customer cannot be created for it.");

        var key = $"customer:{identity.ToLowerInvariant()}";
        var taken = await Claim(key);
        if (taken is not null)
        {
            var again = await FindCustomerId(identity, ct);
            if (again is not null) return again.Value;
            throw new BillingException(409, "Billing account setup for this shopper is in progress; try again shortly.");
        }

        try
        {
            var created = await Run<CustomerResponse, CreateCustomerError>(
                () => _client.Customers.CreateCustomer(new Reqs.Customers.CreateCustomerOperationRequest
                {
                    Body = new CreateCustomerRequest
                    {
                        Customer = new CreateCustomer
                        {
                            FirstName = identity[..at],
                            LastName = "Shopper",
                            Email = identity,
                            Reference = identity
                        }
                    }
                }, cancellationToken: ct),
                e => e.TryGetCustomerErrorResponse1(out var b) ? DescribeCustomer(b) : null,
                write: true);
            var id = created.Customer.Id ?? throw new BillingException(502, "The billing system did not return the new customer.");
            await SetClaimValue(key, id.ToString(CultureInfo.InvariantCulture));
            return id;
        }
        catch (MaxioUnknownOutcomeException)
        {
            // unknown outcome: settle by re-reading the customer by the reference we sent
            var settled = await FindCustomerId(identity, ct);
            if (settled is not null)
            {
                await SetClaimValue(key, settled.Value.ToString(CultureInfo.InvariantCulture));
                return settled.Value;
            }
            throw UnknownOutcome();
        }
        catch (BillingException)
        {
            await ReleaseClaim(key);
            throw;
        }
    }

    private static string? DescribeCustomer(CustomerErrorResponse1 body) => Text(body);

    /// <summary>Flattens an error body into readable text: "field: message; message" for keyed bodies.</summary>
    private static string? Text(object? body)
    {
        if (body is null) return null;
        var parts = new List<string>();
        void Walk(System.Text.Json.JsonElement e, string? name)
        {
            switch (e.ValueKind)
            {
                case System.Text.Json.JsonValueKind.String:
                    parts.Add(name is null ? e.GetString()! : $"{name}: {e.GetString()}");
                    break;
                case System.Text.Json.JsonValueKind.Array:
                    foreach (var item in e.EnumerateArray()) Walk(item, name);
                    break;
                case System.Text.Json.JsonValueKind.Object:
                    foreach (var prop in e.EnumerateObject())
                        Walk(prop.Value, prop.Name is "errors" or "error" ? name : prop.Name);
                    break;
            }
        }
        try
        {
            Walk(System.Text.Json.JsonSerializer.SerializeToElement(body, body.GetType()), null);
        }
        catch (Exception ex) when (ex is System.Text.Json.JsonException or NotSupportedException)
        {
            return null;
        }
        return parts.Count == 0 ? null : string.Join("; ", parts.Distinct());
    }

    // ------------------------------------------------------------------ subscriptions

    private static bool State(Subscription s, SubscriptionState state) => s.State is not null && s.State == state;

    private SubscriptionDto ToDto(Subscription s)
    {
        return new SubscriptionDto
        {
            SubscriptionId = s.Id ?? 0,
            State = s.State?.ToString(),
            PlanHandle = s.Product?.Handle,
            PlanName = s.Product?.Name,
            Paid = (s.BalanceInCents ?? 0) <= 0,
            BalanceDue = Math.Max(0, (s.BalanceInCents ?? 0)) / 100m,
            CurrentPeriodEndsAt = s.CurrentPeriodEndsAt,
            NextBillingAt = s.NextAssessmentAt,
            CanceledAt = s.CanceledAt
        };
    }

    private async Task<Subscription> ReadSubscription(int id, CancellationToken ct)
    {
        var response = await RunRaw(() => _client.Subscriptions.ReadSubscription(
            new Reqs.Subscriptions.ReadSubscriptionRequest { SubscriptionId = id }, cancellationToken: ct));
        return response.Subscription;
    }

    /// <summary>Reads a subscription the caller owns; any other subscription answers 404.</summary>
    private async Task<Subscription> ReadOwned(string identity, int id, CancellationToken ct)
    {
        Subscription sub;
        try
        {
            sub = await ReadSubscription(id, ct);
        }
        catch (BillingException ex) when (ex.StatusCode == 404)
        {
            throw NotYours(id);
        }
        if (!string.Equals(sub.Customer?.Reference, identity, StringComparison.OrdinalIgnoreCase))
            throw NotYours(id);
        return sub;
    }

    private static BillingException NotYours(int id) => new(404, $"There is no subscription {id} on this account.");

    private bool? _relationshipInvoicing;

    private async Task<CollectionMethod> ReadCollectionMethod(CancellationToken ct)
    {
        if (_relationshipInvoicing is null)
        {
            var site = await RunRaw(() => _client.Sites.ReadSite(cancellationToken: ct));
            _relationshipInvoicing = site.Site.RelationshipInvoicingEnabled ?? false;
        }
        return _relationshipInvoicing.Value ? CollectionMethod.Remittance : CollectionMethod.Invoice;
    }

    public Task<SubscriptionDto> Subscribe(string identity, string? planHandle, CancellationToken ct) => Bounded(ct, async token =>
    {
        var plan = await RequireOfferedPlan(planHandle, token);
        var customerId = await EnsureCustomer(identity, token);
        var method = await ReadCollectionMethod(token);

        var key = $"subscribe:{identity.ToLowerInvariant()}:{plan.Handle!.ToLowerInvariant()}";
        var taken = await Claim(key);
        if (taken is not null)
        {
            if (!string.IsNullOrEmpty(taken.Value))
                throw new BillingException(409, $"You are already subscribed to this plan (subscription {taken.Value}).");
            throw new BillingException(409, "A subscription to this plan is being created; try again shortly.");
        }

        var started = DateTimeOffset.UtcNow.AddMinutes(-1);
        try
        {
            var created = await Run<SubscriptionResponse, CreateSubscriptionError>(
                () => _client.Subscriptions.CreateSubscription(new Reqs.Subscriptions.CreateSubscriptionOperationRequest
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
                }, cancellationToken: token),
                e => e.TryGetErrorListResponse1(out var b) ? Join(b.Errors) : null,
                write: true);
            await SetClaimValue(key, (created.Subscription.Id ?? 0).ToString(CultureInfo.InvariantCulture));
            return await Describe(created.Subscription.Id ?? 0, created.Subscription, token);
        }
        catch (MaxioUnknownOutcomeException)
        {
            // unknown outcome: re-read the customer's subscriptions looking for the plan
            var list = await RunRaw(() => _client.Customers.ListCustomerSubscriptions(
                new Reqs.Customers.ListCustomerSubscriptionsRequest { CustomerId = customerId }, cancellationToken: token));
            var match = list.Select(l => l.Subscription)
                .FirstOrDefault(s => s is not null && string.Equals(s.Product?.Handle, plan.Handle, StringComparison.OrdinalIgnoreCase)
                                     && s.CreatedAt >= started);
            if (match is null) throw UnknownOutcome();
            await SetClaimValue(key, (match.Id ?? 0).ToString(CultureInfo.InvariantCulture));
            return ToDto(match);
        }
        catch (BillingException)
        {
            await ReleaseClaim(key);
            throw;
        }
    });

    /// <summary>Re-reads so the answer always carries the balance Maxio holds now.</summary>
    private async Task<SubscriptionDto> Describe(int id, Subscription? fallback, CancellationToken ct)
    {
        try
        {
            return ToDto(await ReadSubscription(id, ct));
        }
        catch (BillingException) when (fallback is not null)
        {
            return ToDto(fallback);
        }
    }

    public Task<SubscriptionDto> GetSubscription(string identity, int id, CancellationToken ct) => Bounded(ct, async token =>
    {
        var sub = await ReadOwned(identity, id, token);
        if (sub.BalanceInCents is null)
            throw new BillingException(502, "The billing system did not report the subscription balance.");
        return ToDto(sub);
    });

    public Task<SubscriptionDto> Pause(string identity, int id, CancellationToken ct) => Bounded(ct, async token =>
    {
        var sub = await ReadOwned(identity, id, token);
        if (State(sub, SubscriptionState.OnHold) || State(sub, SubscriptionState.Paused))
            throw new BillingException(409, "The subscription is already paused.");
        if (State(sub, SubscriptionState.Canceled) || State(sub, SubscriptionState.Expired))
            throw new BillingException(409, $"A {sub.State} subscription cannot be paused.");
        return await WithLease(id, () => ChangeState(id, token,
            () => Run<SubscriptionResponse, PauseSubscriptionError>(
                () => _client.SubscriptionStatus.PauseSubscription(new Reqs.SubscriptionStatus.PauseSubscriptionRequest { SubscriptionId = id }, cancellationToken: token),
                e => e.TryGetErrorListResponse1(out var b) ? Join(b.Errors) : null, write: true),
            s => State(s, SubscriptionState.OnHold) || State(s, SubscriptionState.Paused)));
    });

    public Task<SubscriptionDto> Resume(string identity, int id, CancellationToken ct) => Bounded(ct, async token =>
    {
        var sub = await ReadOwned(identity, id, token);
        if (!State(sub, SubscriptionState.OnHold) && !State(sub, SubscriptionState.Paused))
            throw new BillingException(409, $"Only a paused subscription can be resumed (this one is {sub.State}).");
        return await WithLease(id, () => ChangeState(id, token,
            () => Run<SubscriptionResponse, ResumeSubscriptionError>(
                () => _client.SubscriptionStatus.ResumeSubscription(new Reqs.SubscriptionStatus.ResumeSubscriptionRequest { SubscriptionId = id }, cancellationToken: token),
                e => e.TryGetErrorListResponse1(out var b) ? Join(b.Errors) : null, write: true),
            s => !State(s, SubscriptionState.OnHold) && !State(s, SubscriptionState.Paused)));
    });

    public Task<SubscriptionDto> Cancel(string identity, int id, CancellationToken ct) => Bounded(ct, async token =>
    {
        var sub = await ReadOwned(identity, id, token);
        if (State(sub, SubscriptionState.Canceled) || State(sub, SubscriptionState.Expired))
            throw new BillingException(409, "The subscription is already cancelled.");
        return await WithLease(id, () => ChangeState(id, token,
            () => Run<SubscriptionResponse, CancelSubscriptionError>(
                () => _client.SubscriptionStatus.CancelSubscription(new Reqs.SubscriptionStatus.CancelSubscriptionRequest { SubscriptionId = id }, cancellationToken: token),
                e => e.Match(
                    onCancelSubscriptionErrorResponse: b => Text(b),
                    onNoContent: _ => null,
                    otherwise: _ => null), write: true),
            s => State(s, SubscriptionState.Canceled)));
    });

    public Task<SubscriptionDto> Restart(string identity, int id, CancellationToken ct) => Bounded(ct, async token =>
    {
        var sub = await ReadOwned(identity, id, token);
        if (!State(sub, SubscriptionState.Canceled))
            throw new BillingException(409, $"Only a cancelled subscription can be restarted (this one is {sub.State}).");
        return await WithLease(id, () => ChangeState(id, token,
            () => Run<SubscriptionResponse, ReactivateSubscriptionError>(
                () => _client.SubscriptionStatus.ReactivateSubscription(new Reqs.SubscriptionStatus.ReactivateSubscriptionOperationRequest
                {
                    SubscriptionId = id,
                    Body = new ReactivateSubscriptionRequest { PreserveBalance = true, IncludeTrial = false }
                }, cancellationToken: token),
                e => e.TryGetErrorListResponse1(out var b) ? Join(b.Errors) : null, write: true),
            s => !State(s, SubscriptionState.Canceled)));
    });

    /// <summary>Runs a state-changing write; if the outcome is unknown, settles it by reading the subscription.</summary>
    private async Task<SubscriptionDto> ChangeState(int id, CancellationToken ct, Func<Task<SubscriptionResponse>> write, Func<Subscription, bool> done)
    {
        try
        {
            var response = await write();
            return await Describe(id, response.Subscription, ct);
        }
        catch (MaxioUnknownOutcomeException)
        {
            var sub = await ReadSubscription(id, ct);
            if (done(sub)) return ToDto(sub);
            throw UnknownOutcome();
        }
    }

    public Task<SubscriptionDto> SwitchPlan(string identity, int id, string? planHandle, CancellationToken ct) => Bounded(ct, async token =>
    {
        var sub = await ReadOwned(identity, id, token);
        var plan = await RequireOfferedPlan(planHandle, token);
        if (string.Equals(sub.Product?.Handle, plan.Handle, StringComparison.OrdinalIgnoreCase))
            throw new BillingException(409, "The subscription is already on this plan.");

        return await WithLease(id, async () =>
        {
            try
            {
                if (State(sub, SubscriptionState.Active) || State(sub, SubscriptionState.Trialing))
                {
                    try
                    {
                        await Run<SubscriptionResponse, MigrateSubscriptionProductError>(
                            () => _client.SubscriptionProducts.MigrateSubscriptionProduct(new Reqs.SubscriptionProducts.MigrateSubscriptionProductRequest
                            {
                                SubscriptionId = id,
                                Body = new SubscriptionProductMigrationRequest
                                {
                                    Migration = new SubscriptionProductMigration { ProductHandle = plan.Handle, PreservePeriod = true }
                                }
                            }, cancellationToken: token),
                            e => e.TryGetErrorListResponse1(out var b) ? Join(b.Errors) : null, write: true);
                    }
                    catch (BillingException ex) when (ex.StatusCode == 422)
                    {
                        await UpdateProduct(id, plan.Handle!, token);
                    }
                }
                else
                {
                    await UpdateProduct(id, plan.Handle!, token);
                }
            }
            catch (MaxioUnknownOutcomeException)
            {
                // settled below by the read
            }

            var after = await ReadSubscription(id, token);
            if (!string.Equals(after.Product?.Handle, plan.Handle, StringComparison.OrdinalIgnoreCase))
                throw new BillingException(502, "The billing system did not move the subscription to the new plan.");
            return ToDto(after);
        });
    });

    private Task<SubscriptionResponse> UpdateProduct(int id, string handle, CancellationToken ct) =>
        Run<SubscriptionResponse, UpdateSubscriptionError>(
            () => _client.Subscriptions.UpdateSubscription(new Reqs.Subscriptions.UpdateSubscriptionOperationRequest
            {
                SubscriptionId = id,
                Body = new UpdateSubscriptionRequest { Subscription = new UpdateSubscription { ProductHandle = handle } }
            }, cancellationToken: ct),
            e => e.TryGetErrorListResponse1(out var b) ? Join(b.Errors) : null, write: true);

    public Task<UsageResponse> GetUsage(string identity, int id, string? date, CancellationToken ct) => Bounded(ct, async token =>
    {
        if (!DateOnly.TryParseExact(date, "yyyy-MM-dd", CultureInfo.InvariantCulture, DateTimeStyles.None, out var day))
            throw new BillingException(400, "date must be a real calendar date in the form YYYY-MM-DD.");
        await ReadOwned(identity, id, token);

        var components = await RunRaw(() => _client.SubscriptionComponents.ListSubscriptionComponents(
            new Reqs.SubscriptionComponents.ListSubscriptionComponentsRequest { SubscriptionId = id }, cancellationToken: token));
        var metered = components.Select(c => c.Component)
            .Where(c => c is not null && c.ArchivedAt is null && c.Kind is not null && c.Kind == ComponentKind.MeteredComponent && c.ComponentId is not null)
            .ToList();

        // Maxio filters by UTC day (until_date is exclusive) but reports each usage's created_at in the site's
        // time zone. Ask for the day either side, then keep the usages whose own calendar date is the requested day.
        var since = new DateTimeOffset(day.ToDateTime(TimeOnly.MinValue), TimeSpan.Zero).AddDays(-1);
        var until = since.AddDays(3);
        var response = new UsageResponse { SubscriptionId = id, Date = day.ToString("yyyy-MM-dd", CultureInfo.InvariantCulture) };
        foreach (var component in metered)
        {
            decimal total = 0;
            bool complete = false;
            for (int page = 1; page <= MaxUsagePages; page++)
            {
                var pageItems = await RunRaw(() => _client.SubscriptionComponents.ListUsages(new Reqs.SubscriptionComponents.ListUsagesRequest
                {
                    SubscriptionIdOrReference = id,
                    ComponentId = component!.ComponentId!.Value,
                    SinceDate = since,
                    UntilDate = until,
                    Page = page,
                    PerPage = 200
                }, cancellationToken: token));
                foreach (var u in pageItems.Select(x => x.Usage))
                {
                    if (u?.CreatedAt is { } createdAt && DateOnly.FromDateTime(createdAt.Date) == day)
                        total += ReadQuantity(u.Quantity);
                }
                if (pageItems.Count < 200) { complete = true; break; }
            }
            if (!complete) response.Truncated = true;
            response.Components.Add(new UsageComponentDto
            {
                ComponentId = component!.ComponentId!.Value,
                Handle = component.ComponentHandle,
                Name = component.Name,
                UnitName = component.UnitName,
                Quantity = total
            });
            response.TotalQuantity += total;
        }
        return response;
    });

    private static decimal ReadQuantity(MaxioAdvancedBilling.Models.AnyOf.Quantity1? q)
    {
        if (q is null) return 0;
        if (q.TryGetInt(out var i)) return i;
        if (q.TryGetString(out var s) && decimal.TryParse(s, NumberStyles.Number, CultureInfo.InvariantCulture, out var d)) return d;
        return 0;
    }

    // ------------------------------------------------------------------ staff

    private static string Slug(string name)
    {
        var s = Regex.Replace(name.Trim().ToLowerInvariant(), "[^a-z0-9]+", "-").Trim('-');
        return s.Length == 0 ? "plan" : s;
    }

    public Task<PlanDto> CreatePlan(CreatePlanRequest request, CancellationToken ct) => Bounded(ct, async token =>
    {
        if (string.IsNullOrWhiteSpace(request.Name))
            throw new BillingException(400, "name is required.");
        var price = request.MonthlyPrice ?? request.Price;
        if (price is null)
            throw new BillingException(400, "monthlyPrice is required.");
        if (price < 0 || decimal.Round(price.Value, 2) != price.Value)
            throw new BillingException(422, "monthlyPrice must not be negative and may have at most two decimals.");

        // the brand must be one of the shop's catalog brands
        var brands = await _db.CatalogBrands.AsNoTracking().ToListAsync(token);
        CatalogBrand? brand = null;
        if (request.BrandId is not null)
            brand = brands.FirstOrDefault(b => b.Id == request.BrandId);
        else if (!string.IsNullOrWhiteSpace(request.Brand))
            brand = brands.FirstOrDefault(b => string.Equals(b.Brand, request.Brand.Trim(), StringComparison.OrdinalIgnoreCase))
                    ?? (int.TryParse(request.Brand, out var bid) ? brands.FirstOrDefault(b => b.Id == bid) : null);
        else
            throw new BillingException(400, "brand is required.");
        if (brand is null)
            throw new BillingException(422, "The brand is not one of the brands in the catalog.");

        var familyHandle = FamilyHandlePrefix + brand.Id;
        await EnsureFamily(brand, familyHandle, token);

        var handle = $"{Slug(request.Name)}-{brand.Id}";
        var claimKey = $"plan:{handle}";
        if (await Claim(claimKey) is not null)
            throw new BillingException(409, $"A plan with handle '{handle}' already exists.");

        try
        {
            var created = await Run<ProductResponse, CreateProductError>(
                () => _client.Products.CreateProduct(new Reqs.Products.CreateProductRequest
                {
                    ProductFamilyId = "handle:" + familyHandle,
                    Body = new CreateOrUpdateProductRequest
                    {
                        Product = new CreateOrUpdateProduct
                        {
                            Name = request.Name.Trim(),
                            Handle = handle,
                            Description = $"{request.Name.Trim()} ({brand.Brand})",
                            PriceInCents = (long)decimal.Round(price.Value * 100m),
                            Interval = 1,
                            IntervalUnit = IntervalUnit.Month,
                            RequireCreditCard = false
                        }
                    }
                }, cancellationToken: token),
                e => e.TryGetErrorListResponse1(out var b) ? Join(b.Errors) : null, write: true);
            await SetClaimValue(claimKey, (created.Product.Id ?? 0).ToString(CultureInfo.InvariantCulture));
            return ToPlan(created.Product, brands);
        }
        catch (MaxioUnknownOutcomeException)
        {
            try
            {
                var found = await RunRaw(() => _client.Products.ReadProductByHandle(
                    new Reqs.Products.ReadProductByHandleRequest { ApiHandle = handle }, cancellationToken: token));
                await SetClaimValue(claimKey, (found.Product.Id ?? 0).ToString(CultureInfo.InvariantCulture));
                return ToPlan(found.Product, brands);
            }
            catch (BillingException ex) when (ex.StatusCode == 404)
            {
                await ReleaseClaim(claimKey);
                throw UnknownOutcome();
            }
        }
        catch (BillingException)
        {
            await ReleaseClaim(claimKey);
            throw;
        }
    });

    private async Task EnsureFamily(CatalogBrand brand, string familyHandle, CancellationToken ct)
    {
        async Task<bool> Exists()
        {
            var families = await RunRaw(() => _client.ProductFamilies.ListProductFamilies(
                new Reqs.ProductFamilies.ListProductFamiliesRequest(), cancellationToken: ct));
            return families.Any(f => string.Equals(f.ProductFamily?.Handle, familyHandle, StringComparison.OrdinalIgnoreCase));
        }

        if (await Exists()) return;

        var key = $"family:{brand.Id}";
        if (await Claim(key) is not null)
        {
            // someone else is creating it: wait for it to show up, once
            if (await Exists()) return;
            throw new BillingException(409, "The brand's plan family is being set up; try again shortly.");
        }
        try
        {
            await Run<ProductFamilyResponse, CreateProductFamilyError>(
                () => _client.ProductFamilies.CreateProductFamily(new Reqs.ProductFamilies.CreateProductFamilyOperationRequest
                {
                    Body = new CreateProductFamilyRequest
                    {
                        ProductFamily = new CreateProductFamily { Name = brand.Brand, Handle = familyHandle }
                    }
                }, cancellationToken: ct),
                e => e.TryGetErrorListResponse1(out var b) ? Join(b.Errors) : null, write: true);
            await SetClaimValue(key, familyHandle);
        }
        catch (MaxioUnknownOutcomeException)
        {
            if (await Exists()) { await SetClaimValue(key, familyHandle); return; }
            throw UnknownOutcome();
        }
        catch (BillingException)
        {
            await ReleaseClaim(key);
            throw;
        }
    }

    public Task<PlanCurrencyPricesResponse> SetCurrencyPrice(int planId, CurrencyPriceRequest request, CancellationToken ct) => Bounded(ct, async token =>
    {
        var currency = request.Currency?.Trim().ToUpperInvariant();
        if (string.IsNullOrEmpty(currency))
            throw new BillingException(400, "currency is required.");
        if (request.Price is null)
            throw new BillingException(400, "price is required.");
        if (request.Price < 0 || decimal.Round(request.Price.Value, 2) != request.Price.Value)
            throw new BillingException(422, "price must not be negative and may have at most two decimals.");

        // the plan must be one the shop offers
        var product = (await RunRaw(() => _client.Products.ReadProduct(
            new Reqs.Products.ReadProductRequest { ProductId = planId }, cancellationToken: token))).Product;
        if (product.ArchivedAt is not null)
            throw new BillingException(404, $"There is no plan {planId}.");

        var site = (await RunRaw(() => _client.Sites.ReadSite(cancellationToken: token))).Site;
        if (string.Equals(site.Currency, currency, StringComparison.OrdinalIgnoreCase))
            throw new BillingException(422, $"{currency} is the site's own currency; the plan's price is already in it.");
        // whether any other currency is defined on the site is Maxio's call: its 422 is relayed as the reason

        var pricePointId = product.DefaultProductPricePointId
                           ?? throw new BillingException(502, "The plan has no default price point.");

        var lease = $"lease:price:{planId}:{currency}";
        if (await Claim(lease) is not null)
            throw new BillingException(409, "Another price change for this plan and currency is in progress.");
        try
        {
            var point = await ReadPricePoint(planId, pricePointId, token);
            var existing = point.CurrencyPrices?.FirstOrDefault(c => string.Equals(c.Currency, currency, StringComparison.OrdinalIgnoreCase));
            var wanted = request.Price.Value;
            try
            {
                if (existing?.Id is int existingId)
                {
                    await UpdatePrice(pricePointId, existingId, wanted, token);
                }
                else
                {
                    // creation takes whole units; a fractional price is then set with an update
                    await Run<CurrencyPricesResponse, CreateProductCurrencyPricesError>(
                        () => _client.ProductPricePoints.CreateProductCurrencyPrices(new Reqs.ProductPricePoints.CreateProductCurrencyPricesOperationRequest
                        {
                            ProductPricePointId = pricePointId,
                            Body = new CreateProductCurrencyPricesRequest
                            {
                                CurrencyPrices = new[]
                                {
                                    new CreateProductCurrencyPrice { Currency = currency, Price = (int)Math.Floor(wanted), Role = CurrencyPriceRole.Baseline }
                                }
                            }
                        }, cancellationToken: token),
                        e => e.TryGetErrorArrayMapResponse1(out var b) ? Text(b) : null, write: true);
                }
            }
            catch (MaxioUnknownOutcomeException)
            {
                // settled by the read below
            }

            point = await ReadPricePoint(planId, pricePointId, token);
            var created = point.CurrencyPrices?.FirstOrDefault(c => string.Equals(c.Currency, currency, StringComparison.OrdinalIgnoreCase));
            if (created is null) throw UnknownOutcome();
            if ((decimal)(created.Price ?? 0) != wanted && created.Id is int createdId)
            {
                try { await UpdatePrice(pricePointId, createdId, wanted, token); }
                catch (MaxioUnknownOutcomeException) { }
                point = await ReadPricePoint(planId, pricePointId, token);
            }
            var final = point.CurrencyPrices?.FirstOrDefault(c => string.Equals(c.Currency, currency, StringComparison.OrdinalIgnoreCase));
            if (final is null || (decimal)(final.Price ?? 0) != wanted)
                throw new BillingException(502, "The billing system did not record the requested price.");

            return new PlanCurrencyPricesResponse
            {
                PlanId = planId,
                Handle = product.Handle,
                CurrencyPrices = point.CurrencyPrices!.Select(c => new CurrencyPriceDto { Currency = c.Currency, Price = (decimal)(c.Price ?? 0) }).ToList()
            };
        }
        finally
        {
            await ReleaseClaim(lease);
        }
    });

    private async Task<ProductPricePoint> ReadPricePoint(int productId, int pricePointId, CancellationToken ct)
    {
        var point = (await RunRaw(() => _client.ProductPricePoints.ReadProductPricePoint(new Reqs.ProductPricePoints.ReadProductPricePointRequest
        {
            ProductId = productId,
            PricePointId = pricePointId,
            CurrencyPrices = true
        }, cancellationToken: ct))).PricePoint;
        return point;
    }

    private Task<CurrencyPricesResponse> UpdatePrice(int pricePointId, int currencyPriceId, decimal price, CancellationToken ct) =>
        Run<CurrencyPricesResponse, UpdateProductCurrencyPricesError>(
            () => _client.ProductPricePoints.UpdateProductCurrencyPrices(new Reqs.ProductPricePoints.UpdateProductCurrencyPricesRequest
            {
                ProductPricePointId = pricePointId,
                Body = new UpdateCurrencyPricesRequest
                {
                    CurrencyPrices = new[] { new UpdateCurrencyPrice { Id = currencyPriceId, Price = (double)price } }
                }
            }, cancellationToken: ct),
            e => e.TryGetErrorArrayMapResponse1(out var b) ? Text(b) : null, write: true);

    public Task<SubscriptionDto> SetNextBillingDate(int id, NextBillingDateRequest request, CancellationToken ct) => Bounded(ct, async token =>
    {
        var text = request.Date ?? request.NextBillingDate;
        if (!DateOnly.TryParseExact(text, "yyyy-MM-dd", CultureInfo.InvariantCulture, DateTimeStyles.None, out var date))
            throw new BillingException(400, "date must be a real calendar date in the form YYYY-MM-DD.");
        if (date < DateOnly.FromDateTime(DateTime.UtcNow))
            throw new BillingException(422, "The next billing date cannot be in the past.");

        var sub = await ReadSubscription(id, token);
        if (State(sub, SubscriptionState.Canceled) || State(sub, SubscriptionState.Expired) || State(sub, SubscriptionState.OnHold)
            || State(sub, SubscriptionState.Paused) || State(sub, SubscriptionState.Pending) || State(sub, SubscriptionState.FailedToCreate)
            || State(sub, SubscriptionState.AwaitingSignup))
            throw new BillingException(409, $"The next billing date of a {sub.State} subscription cannot be changed.");

        var when = new DateTimeOffset(date.ToDateTime(new TimeOnly(12, 0)), TimeSpan.Zero);
        return await WithLease(id, async () =>
        {
            try
            {
                await Run<SubscriptionResponse, UpdateSubscriptionError>(
                    () => _client.Subscriptions.UpdateSubscription(new Reqs.Subscriptions.UpdateSubscriptionOperationRequest
                    {
                        SubscriptionId = id,
                        Body = new UpdateSubscriptionRequest { Subscription = new UpdateSubscription { NextBillingAt = when } }
                    }, cancellationToken: token),
                    e => e.TryGetErrorListResponse1(out var b) ? Join(b.Errors) : null, write: true);
            }
            catch (MaxioUnknownOutcomeException)
            {
                var check = await ReadSubscription(id, token);
                if (check.NextAssessmentAt is null || DateOnly.FromDateTime(check.NextAssessmentAt.Value.UtcDateTime) != date)
                    throw UnknownOutcome();
            }
            return ToDto(await ReadSubscription(id, token));
        });
    });
}
