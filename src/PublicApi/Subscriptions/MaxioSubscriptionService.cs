using System.Net;
using MaxioAdvancedBilling;
using MaxioAdvancedBilling.Core.ErrorResponse;
using MaxioAdvancedBilling.Core.Exceptions;
using MaxioAdvancedBilling.Errors;
using MaxioAdvancedBilling.Models;
using MaxioAdvancedBilling.Models.Enums;
using MaxioAdvancedBilling.Requests.Customers;
using MaxioAdvancedBilling.Requests.ProductFamilies;
using MaxioAdvancedBilling.Requests.Subscriptions;
using MaxioAdvancedBilling.Requests.SubscriptionProducts;
using MaxioAdvancedBilling.Requests.SubscriptionStatus;
using Microsoft.AspNetCore.Identity;
using Microsoft.eShopWeb.Infrastructure.Identity;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;
using MaxioSubscription = MaxioAdvancedBilling.Models.Subscription;

namespace Microsoft.eShopWeb.PublicApi.Subscriptions;

/// <summary>
/// Fronts the Maxio SDK for the subscription capability. Maxio is the system of record: nothing is stored locally;
/// repeats are settled against Maxio's records via <see cref="Converge"/>.
/// </summary>
public class MaxioSubscriptionService
{
    private const int PlansPerPage = 200;
    private const int MaxPlanPages = 10;
    private static readonly TimeSpan Budget = TimeSpan.FromSeconds(40);
    // Maxio allows at most 4 concurrent calls per site.
    private static readonly SemaphoreSlim Gate = new(4, 4);

    private static readonly SubscriptionState[] ActiveStates =
    {
        SubscriptionState.Active, SubscriptionState.Trialing, SubscriptionState.PastDue,
        SubscriptionState.SoftFailure, SubscriptionState.Assessing, SubscriptionState.Pending
    };

    private static readonly SubscriptionState[] EndedStates =
    {
        SubscriptionState.Canceled, SubscriptionState.Expired, SubscriptionState.FailedToCreate,
        SubscriptionState.Unpaid, SubscriptionState.TrialEnded
    };

    private readonly MaxioAdvancedBillingClient _client;
    private readonly MaxioSettings _settings;
    private readonly UserManager<ApplicationUser> _userManager;
    private readonly Converge _converge;
    private readonly ILogger<MaxioSubscriptionService> _logger;

    public MaxioSubscriptionService(MaxioAdvancedBillingClient client, IOptions<MaxioSettings> settings,
        UserManager<ApplicationUser> userManager, Converge converge, ILogger<MaxioSubscriptionService> logger)
    {
        _client = client;
        _settings = settings.Value;
        _userManager = userManager;
        _converge = converge;
        _logger = logger;
    }

    // ---------------------------------------------------------------- public operations

    public Task<SubscriptionPlansResult> ListPlansAsync(CancellationToken requestAborted) =>
        Run(ct => LoadPlans(ct), write: false, requestAborted);

    public Task<List<SubscriptionDto>> ListMySubscriptionsAsync(string userName, CancellationToken requestAborted) =>
        Run(async ct =>
        {
            var userKey = await ResolveUserKey(userName);
            var customer = await FindCustomer(userKey, ct);
            if (customer?.Id is null) return new List<SubscriptionDto>();
            var subs = await ListSubscriptions(customer.Id.Value, ct);
            return subs.Where(InConfiguredFamily).Select(ToDto).ToList();
        }, write: false, requestAborted);

    public Task<SubscriptionDto> SubscribeAsync(string userName, string planHandle, CancellationToken requestAborted) =>
        Run(async ct =>
        {
            var plan = await RequirePlan(planHandle, ct);
            var user = await ResolveUser(userName);
            var userKey = user.Id;

            var customer = await _converge.Once($"customer:{userKey}",
                c => FindCustomer(userKey, c),
                c => CreateCustomer(user, c), ct);
            var customerId = customer.Id ?? throw new SubscriptionException(502, "Billing provider returned an unreadable customer.");

            var key = $"subscription:{userKey}:{plan.Handle}";
            var sub = await _converge.Once($"subscribe:{userKey}:{plan.Handle}",
                async c => (await ListSubscriptions(customerId, c)).FirstOrDefault(s => MatchesKey(s, key) && IsActive(s)),
                c => CreateSubscription(customerId, plan.Handle, key, c), ct);

            _logger.LogInformation("Subscription {SubscriptionId} for user {UserKey} on plan {Plan} is {State}",
                sub.Id, userKey, plan.Handle, sub.State?.Value);
            return ToDto(sub);
        }, write: true, requestAborted);

    public Task<SubscriptionDto> SwitchAsync(string userName, int subscriptionId, string planHandle, CancellationToken requestAborted) =>
        Run(async ct =>
        {
            var userKey = await ResolveUserKey(userName);
            await RequireOwnership(userKey, subscriptionId, ct);
            var plan = await RequirePlan(planHandle, ct);

            var sub = await _converge.Once($"switch:{subscriptionId}:{plan.Handle}",
                async c =>
                {
                    var current = (await _client.Subscriptions.ReadSubscription(
                        new ReadSubscriptionRequest { SubscriptionId = subscriptionId }, cancellationToken: c)).Subscription;
                    return current is not null && current.Product?.Handle == plan.Handle && IsActive(current) ? current : null;
                },
                async c =>
                {
                    var res = await _client.SubscriptionProducts.MigrateSubscriptionProduct(
                        new MigrateSubscriptionProductRequest
                        {
                            SubscriptionId = subscriptionId,
                            Body = new SubscriptionProductMigrationRequest
                            {
                                Migration = new SubscriptionProductMigration { ProductHandle = plan.Handle }
                            }
                        }, cancellationToken: c);
                    return res.Subscription ?? throw new SubscriptionException(502, "Billing provider returned an unreadable subscription.");
                }, ct);

            _logger.LogInformation("Subscription {SubscriptionId} of user {UserKey} switched to {Plan}", subscriptionId, userKey, plan.Handle);
            return ToDto(sub);
        }, write: true, requestAborted);

    public Task<SubscriptionDto> CancelAsync(string userName, int subscriptionId, CancellationToken requestAborted) =>
        Run(async ct =>
        {
            var userKey = await ResolveUserKey(userName);
            await RequireOwnership(userKey, subscriptionId, ct);

            var sub = await _converge.Once($"cancel:{subscriptionId}",
                async c =>
                {
                    var current = (await _client.Subscriptions.ReadSubscription(
                        new ReadSubscriptionRequest { SubscriptionId = subscriptionId }, cancellationToken: c)).Subscription;
                    return current is not null && IsEnded(current) ? current : null;
                },
                async c =>
                {
                    var res = await _client.SubscriptionStatus.CancelSubscription(
                        new CancelSubscriptionRequest { SubscriptionId = subscriptionId }, cancellationToken: c);
                    return res.Subscription ?? throw new SubscriptionException(502, "Billing provider returned an unreadable subscription.");
                }, ct);

            _logger.LogInformation("Subscription {SubscriptionId} of user {UserKey} is {State}", subscriptionId, userKey, sub.State?.Value);
            return ToDto(sub);
        }, write: true, requestAborted);

    // ---------------------------------------------------------------- Maxio calls

    private async Task<SubscriptionPlansResult> LoadPlans(CancellationToken ct)
    {
        var result = new SubscriptionPlansResult();
        for (var page = 1; page <= MaxPlanPages; page++)
        {
            var items = await _client.ProductFamilies.ListProductsForProductFamily(
                new ListProductsForProductFamilyRequest
                {
                    ProductFamilyId = "handle:" + _settings.ProductFamilyHandle,
                    Page = page,
                    PerPage = PlansPerPage
                }, cancellationToken: ct);

            foreach (var p in items.Select(i => i.Product))
            {
                if (p?.Handle is null || p.ArchivedAt is not null) continue;
                result.Plans.Add(new SubscriptionPlanDto
                {
                    Handle = p.Handle,
                    Name = p.Name ?? p.Handle,
                    Description = p.Description,
                    PriceInCents = p.PriceInCents ?? 0,
                    Interval = p.Interval,
                    IntervalUnit = p.IntervalUnit?.Value
                });
            }

            if (items.Count < PlansPerPage) return result;
        }

        result.IsComplete = false;
        result.NextPage = MaxPlanPages + 1;
        return result;
    }

    private async Task<SubscriptionPlanDto> RequirePlan(string? handle, CancellationToken ct)
    {
        if (string.IsNullOrWhiteSpace(handle))
            throw new SubscriptionException(400, "A plan handle is required.");
        var plans = await LoadPlans(ct);
        var plan = plans.Plans.FirstOrDefault(p => string.Equals(p.Handle, handle.Trim(), StringComparison.Ordinal));
        if (plan is not null) return plan;
        if (!plans.IsComplete)
            throw new SubscriptionException(502, "The plan list could not be loaded completely; try again later.");
        throw new SubscriptionException(400, $"Unknown subscription plan '{handle}'.");
    }

    private async Task<Customer?> FindCustomer(string userKey, CancellationToken ct)
    {
        try
        {
            var res = await _client.Customers.ReadCustomerByReference(
                new ReadCustomerByReferenceRequest { Reference = userKey }, cancellationToken: ct);
            return res.Customer.Reference == userKey ? res.Customer : null;
        }
        catch (ApiException<RawError> ex) when (ex.StatusCode == HttpStatusCode.NotFound)
        {
            return null;
        }
    }

    private async Task<Customer> CreateCustomer(ApplicationUser user, CancellationToken ct)
    {
        var email = user.Email ?? user.UserName ?? throw new SubscriptionException(400, "The user has no e-mail address.");
        var local = email.Split('@')[0];
        var res = await _client.Customers.CreateCustomer(new CreateCustomerOperationRequest
        {
            Body = new CreateCustomerRequest
            {
                Customer = new CreateCustomer
                {
                    FirstName = string.IsNullOrWhiteSpace(local) ? "Shopper" : local,
                    LastName = "Customer",
                    Email = email,
                    Reference = user.Id
                }
            }
        }, cancellationToken: ct);
        return res.Customer;
    }

    private async Task<IReadOnlyList<MaxioSubscription>> ListSubscriptions(int customerId, CancellationToken ct)
    {
        var res = await _client.Customers.ListCustomerSubscriptions(
            new ListCustomerSubscriptionsRequest { CustomerId = customerId }, cancellationToken: ct);
        return res.Select(r => r.Subscription).OfType<MaxioSubscription>().ToList();
    }

    private async Task<MaxioSubscription> CreateSubscription(int customerId, string planHandle, string key, CancellationToken ct)
    {
        async Task<MaxioSubscription> Create(string reference)
        {
            var res = await _client.Subscriptions.CreateSubscription(new CreateSubscriptionOperationRequest
            {
                Body = new CreateSubscriptionRequest
                {
                    Subscription = new CreateSubscription
                    {
                        ProductHandle = planHandle,
                        CustomerId = customerId,
                        Reference = reference,
                        PaymentCollectionMethod = CollectionMethod.Remittance
                    }
                }
            }, cancellationToken: ct);
            return res.Subscription ?? throw new SubscriptionException(502, "Billing provider returned an unreadable subscription.");
        }

        try
        {
            return await Create(key);
        }
        catch (ApiException<CreateSubscriptionError> ex) when ((int)ex.StatusCode == 422)
        {
            // A re-subscribe after an earlier subscription with the same reference ended: use a numbered reference.
            var existing = (await ListSubscriptions(customerId, ct)).Count(s => MatchesKey(s, key));
            if (existing == 0) throw;
            _logger.LogWarning("Subscription reference {Key} already used {Count} time(s); retrying with a numbered reference", key, existing);
            return await Create($"{key}:{existing}");
        }
    }

    private async Task RequireOwnership(string userKey, int subscriptionId, CancellationToken ct)
    {
        var customer = await FindCustomer(userKey, ct);
        if (customer?.Id is not null)
        {
            var subs = await ListSubscriptions(customer.Id.Value, ct);
            if (subs.Any(s => s.Id == subscriptionId)) return;
        }
        // Same answer for foreign and unknown ids: no existence leak.
        throw new SubscriptionException(404, "Subscription not found.");
    }

    // ---------------------------------------------------------------- identity

    private async Task<ApplicationUser> ResolveUser(string? userName)
    {
        var user = string.IsNullOrWhiteSpace(userName) ? null : await _userManager.FindByNameAsync(userName);
        return user ?? throw new SubscriptionException(401, "Unknown user.");
    }

    private async Task<string> ResolveUserKey(string? userName) => (await ResolveUser(userName)).Id;

    // ---------------------------------------------------------------- helpers

    private static bool MatchesKey(MaxioSubscription s, string key) =>
        s.Reference is { } r && (r == key || r.StartsWith(key + ":", StringComparison.Ordinal));

    private static bool IsActive(MaxioSubscription s) => s.State is { } st && ActiveStates.Any(a => a == st);
    private static bool IsEnded(MaxioSubscription s) => s.State is { } st && EndedStates.Any(a => a == st);

    private bool InConfiguredFamily(MaxioSubscription s) =>
        string.Equals(s.Product?.ProductFamily?.Handle, _settings.ProductFamilyHandle, StringComparison.Ordinal);

    private static SubscriptionDto ToDto(MaxioSubscription s) => new()
    {
        Id = s.Id ?? 0,
        State = s.State?.Value ?? "unknown",
        PlanHandle = s.Product?.Handle,
        PlanName = s.Product?.Name,
        PriceInCents = s.ProductPriceInCents ?? s.Product?.PriceInCents,
        NextBillingDate = s.NextAssessmentAt ?? s.CurrentPeriodEndsAt,
        CanceledAt = s.CanceledAt
    };

    /// <summary>
    /// The one home of the total budget and the SDK-failure translation. Reads stop when the caller hangs up;
    /// writes run on the budget alone so a hang-up never cuts a write the provider may already be carrying out.
    /// </summary>
    private async Task<T> Run<T>(Func<CancellationToken, Task<T>> call, bool write, CancellationToken requestAborted)
    {
        using var cts = write ? new CancellationTokenSource() : CancellationTokenSource.CreateLinkedTokenSource(requestAborted);
        cts.CancelAfter(Budget);
        await Gate.WaitAsync(cts.Token);
        try
        {
            return await call(cts.Token);
        }
        catch (SubscriptionException)
        {
            throw;
        }
        catch (ApiException<CreateSubscriptionError> ex) when (ex.Error.TryGetErrorListResponseModel(out var m))
        {
            throw Reject(ex, string.Join("; ", m.Errors));
        }
        catch (ApiException<MigrateSubscriptionProductError> ex) when (ex.Error.TryGetErrorListResponseModel(out var m))
        {
            throw Reject(ex, string.Join("; ", m.Errors));
        }
        catch (ResponseDeserializationException ex)
        {
            _logger.LogError(ex, "Unreadable Maxio response ({Status})", (int)ex.StatusCode);
            throw new SubscriptionException(502, "The billing provider returned a response that could not be processed.", ex);
        }
        catch (ApiException ex)
        {
            throw Reject(ex, "The billing provider rejected the request.");
        }
        catch (SdkTimeoutException ex)
        {
            _logger.LogWarning(ex, "Maxio call timed out");
            throw new SubscriptionException(504, "The billing provider did not answer in time. The operation may or may not have completed; retrying is safe.", ex);
        }
        catch (SdkConnectionException ex)
        {
            _logger.LogWarning(ex, "Maxio unreachable");
            throw new SubscriptionException(502, "The billing provider is unreachable. The operation may or may not have completed; retrying is safe.", ex);
        }
        catch (AuthSchemeException ex)
        {
            _logger.LogError(ex, "Maxio credentials missing or unusable");
            throw new SubscriptionException(502, "Billing is temporarily unavailable.", ex);
        }
        catch (OperationCanceledException) when (!requestAborted.IsCancellationRequested || write)
        {
            throw new SubscriptionException(504, "The billing operation exceeded its time budget. Retrying is safe.");
        }
        finally
        {
            Gate.Release();
        }
    }

    private SubscriptionException Reject(ApiException ex, string message)
    {
        var status = (int)ex.StatusCode;
        _logger.LogWarning("Maxio answered {Status} for {Method} {Uri}: {Message}", status, ex.Method, ex.RequestUri?.AbsolutePath, message);
        // Our credentials/quota are not the caller's fault; unknown statuses are not caller errors either.
        return status switch
        {
            401 or 403 => new SubscriptionException(502, "Billing is temporarily unavailable.", ex),
            429 => new SubscriptionException(503, "Billing is temporarily busy; retry shortly.", ex),
            404 => new SubscriptionException(404, "Subscription not found.", ex),
            >= 400 and < 500 => new SubscriptionException(422, message, ex),
            _ => new SubscriptionException(502, "The billing provider failed to process the request.", ex)
        };
    }
}
