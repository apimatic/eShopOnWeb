using System;
using System.Collections.Generic;
using System.Linq;
using System.Net;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;
using Ardalis.Result;
using MaxioAdvancedBilling;
using MaxioAdvancedBilling.Core.ErrorResponse;
using MaxioAdvancedBilling.Core.Exceptions;
using MaxioAdvancedBilling.Errors;
using MaxioAdvancedBilling.Models;
using MaxioAdvancedBilling.Models.Enums;
using MaxioAdvancedBilling.Requests.Customers;
using MaxioAdvancedBilling.Requests.ProductFamilies;
using MaxioAdvancedBilling.Requests.Subscriptions;
using Microsoft.AspNetCore.Identity;
using Microsoft.EntityFrameworkCore;
using Microsoft.eShopWeb.ApplicationCore.Entities;
using Microsoft.eShopWeb.Infrastructure.Data;
using Microsoft.eShopWeb.ApplicationCore.Interfaces;
using Microsoft.eShopWeb.ApplicationCore.Services;
using Microsoft.eShopWeb.ApplicationCore.Specifications;
using Microsoft.eShopWeb.Infrastructure.Identity;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;

namespace Microsoft.eShopWeb.Infrastructure.Maxio;

/// <summary>
/// Maxio Advanced Billing subscription service.
///
/// Concurrency/duplicate design (see maxio-advanced-billing-plan.md):
///   claim → SDK call → record the result.
/// A <see cref="MaxioSubscriptionClaim"/> row (primary key = username) is inserted BEFORE any
/// Maxio write; the store's primary-key uniqueness is the refusal that stops a second caller
/// (catch: <see cref="DbUpdateException"/>). The claim's SubscriptionReference is the key sent on
/// CreateSubscription and the reference FindSubscription re-reads when a write's outcome is
/// unknown; the claim row is released when the provider refuses a call with a definite error.
/// </summary>
public class MaxioSubscriptionService : IMaxioSubscriptionService
{
    /// <summary>Error-code sentinel marking an unsettled (unknown) write outcome — endpoints map it to 503.</summary>
    public const string OutcomePendingErrorCode = "maxio_outcome_pending";

    private const int PageSize = 200;   // provider maximum per page (values above are clamped by the provider)
    private const int MaxPages = 10;    // page-loop backstop that does not depend on provider cooperation
    private const string DefaultPlanHandle = "eshop-pro";
    private const string NextBillingAtWireName = "next_billing_at";
    private static readonly TimeSpan RequestBudget = TimeSpan.FromSeconds(90);

    private readonly MaxioAdvancedBillingClient _client;
    private readonly IRepository<MaxioSubscriptionClaim> _claimRepository;
    private readonly CatalogContext _context;
    private readonly UserManager<ApplicationUser> _userManager;
    private readonly ILogger<MaxioSubscriptionService> _logger;
    private readonly MaxioBillingOptions _options;

    public MaxioSubscriptionService(
        MaxioAdvancedBillingClient client,
        IRepository<MaxioSubscriptionClaim> claimRepository,
        CatalogContext context,
        UserManager<ApplicationUser> userManager,
        ILogger<MaxioSubscriptionService> logger,
        IOptions<MaxioBillingOptions> options)
    {
        _client = client;
        _claimRepository = claimRepository;
        _context = context;
        _userManager = userManager;
        _logger = logger;
        _options = options.Value;
    }

    /// <summary>
    /// Total bound for one endpoint request, enforced in one place: every Maxio call below runs
    /// on this linked token, so calls-in-handler × attempts × per-attempt timeout stay under it.
    /// When the budget expires mid-write the outcome is unknown; the pending claim row is settled
    /// by the next attempt's reconciliation.
    /// </summary>
    private static async Task<T> Bounded<T>(Func<CancellationToken, Task<T>> call, CancellationToken cancellationToken)
    {
        using var cts = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        cts.CancelAfter(RequestBudget);
        return await call(cts.Token);
    }

    public Task<Result<SubscriptionPlanList>> ListSubscriptionPlansAsync(CancellationToken cancellationToken = default)
    {
        _logger.LogInformation("Listing subscription plans under product family {Handle}.", _options.ProductFamilyHandle);
        return Bounded(async ct =>
        {
            var plans = await FetchFamilyPlansAsync(ct);
            if (!plans.IsSuccess)
            {
                return Result<SubscriptionPlanList>.Error(plans.Errors.ToArray());
            }

            return Result<SubscriptionPlanList>.Success(
                new SubscriptionPlanList(plans.Value.Plans, plans.Value.Truncated));
        }, cancellationToken);
    }

    public Task<Result<IReadOnlyList<CustomerSubscriptionInfo>>> GetMySubscriptionsAsync(
        string username, CancellationToken cancellationToken = default)
    {
        _logger.LogInformation("Loading subscriptions for user {Username}.", username);
        return Bounded(async ct =>
        {
            int customerId;
            try
            {
                var response = await _client.Customers.ReadCustomerByReference(
                    new ReadCustomerByReferenceRequest { Reference = username },
                    cancellationToken: ct);

                if (response.Customer.Id is not int id)
                {
                    return Result<IReadOnlyList<CustomerSubscriptionInfo>>.Error(
                        "Maxio returned a customer payload without an id.");
                }

                customerId = id;
            }
            catch (ApiException<RawError> ex) when (ex.StatusCode == HttpStatusCode.NotFound)
            {
                // No Maxio customer exists yet for this user — therefore no subscriptions.
                return Result<IReadOnlyList<CustomerSubscriptionInfo>>.Success(
                    Array.Empty<CustomerSubscriptionInfo>());
            }
            catch (ApiException<RawError> ex)
            {
                _logger.LogWarning("Customer lookup for {Username} failed with HTTP {Status}.", username, (int)ex.StatusCode);
                return Result<IReadOnlyList<CustomerSubscriptionInfo>>.Error(
                    $"Looking up the Maxio customer failed (HTTP {(int)ex.StatusCode}).");
            }
            catch (ResponseDeserializationException ex)
            {
                _logger.LogError(ex, "Customer lookup for {Username} returned an unreadable body.", username);
                return Result<IReadOnlyList<CustomerSubscriptionInfo>>.Error(
                    "The Maxio customer lookup returned a response that could not be processed.");
            }
            catch (AuthSchemeException)
            {
                return Result<IReadOnlyList<CustomerSubscriptionInfo>>.Error(
                    "Maxio credentials are missing or were rejected.");
            }
            catch (SdkConnectionException ex)
            {
                _logger.LogError(ex, "Customer lookup for {Username} could not reach Maxio.", username);
                return Result<IReadOnlyList<CustomerSubscriptionInfo>>.Error("Maxio is unreachable.");
            }
            catch (SdkException ex)
            {
                _logger.LogError(ex, "Customer lookup for {Username} failed.", username);
                return Result<IReadOnlyList<CustomerSubscriptionInfo>>.Error($"The Maxio call failed: {ex.Message}");
            }

            try
            {
                var subscriptions = await _client.Customers.ListCustomerSubscriptions(
                    new ListCustomerSubscriptionsRequest { CustomerId = customerId },
                    cancellationToken: ct);

                var infos = new List<CustomerSubscriptionInfo>();
                foreach (var response in subscriptions)
                {
                    // The envelope member is nullable — check before reading.
                    if (response.Subscription is not null)
                    {
                        infos.Add(MapSubscription(response.Subscription));
                    }
                }

                return Result<IReadOnlyList<CustomerSubscriptionInfo>>.Success(infos);
            }
            catch (ApiException<RawError> ex)
            {
                _logger.LogWarning("Listing subscriptions for customer {CustomerId} failed with HTTP {Status}.", customerId, (int)ex.StatusCode);
                return Result<IReadOnlyList<CustomerSubscriptionInfo>>.Error(
                    $"Listing the subscriptions failed (HTTP {(int)ex.StatusCode}).");
            }
            catch (ResponseDeserializationException ex)
            {
                _logger.LogError(ex, "Listing subscriptions for customer {CustomerId} returned an unreadable body.", customerId);
                return Result<IReadOnlyList<CustomerSubscriptionInfo>>.Error(
                    "The Maxio subscription list returned a response that could not be processed.");
            }
            catch (AuthSchemeException)
            {
                return Result<IReadOnlyList<CustomerSubscriptionInfo>>.Error(
                    "Maxio credentials are missing or were rejected.");
            }
            catch (SdkConnectionException ex)
            {
                _logger.LogError(ex, "Listing subscriptions for customer {CustomerId} could not reach Maxio.", customerId);
                return Result<IReadOnlyList<CustomerSubscriptionInfo>>.Error("Maxio is unreachable.");
            }
            catch (SdkException ex)
            {
                _logger.LogError(ex, "Listing subscriptions for customer {CustomerId} failed.", customerId);
                return Result<IReadOnlyList<CustomerSubscriptionInfo>>.Error($"The Maxio call failed: {ex.Message}");
            }
        }, cancellationToken);
    }

    public Task<Result<CustomerSubscriptionInfo>> SubscribeAsync(
        string username, string? productHandle, CancellationToken cancellationToken = default)
    {
        var requestedHandle = string.IsNullOrWhiteSpace(productHandle) ? DefaultPlanHandle : productHandle.Trim();
        _logger.LogInformation("Subscribe requested: user {Username}, plan {Handle}.", username, requestedHandle);

        return Bounded(async ct =>
        {
            // Invariant: the plan handle must be one this application offers under the configured
            // family — the legal set is defined by the family list call, checked before any write.
            var familyResult = await FetchFamilyPlansAsync(ct);
            if (!familyResult.IsSuccess)
            {
                return familyResult.Status == ResultStatus.NotFound
                    ? Result<CustomerSubscriptionInfo>.NotFound(familyResult.Errors.ToArray())
                    : Result<CustomerSubscriptionInfo>.Error(familyResult.Errors.ToArray());
            }

            var plan = familyResult.Value.Plans.FirstOrDefault(p => p.Handle == requestedHandle);
            if (plan is null)
            {
                return InvalidResult<CustomerSubscriptionInfo>(
                    $"Plan '{requestedHandle}' is not offered under product family '{_options.ProductFamilyHandle}'.");
            }

            // Claim → SDK calls → record the result. The insert is the store-enforced refusal of
            // a second (double-clicked / concurrent) subscribe for this user.
            var claim = new MaxioSubscriptionClaim
            {
                UserId = username,
                SubscriptionReference = Guid.NewGuid().ToString("D"),
                CreatedAtUtc = DateTimeOffset.UtcNow
            };
            try
            {
                await _claimRepository.AddAsync(claim);
            }
            catch (Exception ex) when (ex is DbUpdateException or ArgumentException)
            {
                // The store refused the claim: this user already holds one. Reconcile instead of
                // re-entering the provider writes — a double-click never creates a second
                // customer or subscription.
                // Both exception types mean the same PK-uniqueness refusal here (the try block
                // contains nothing but the claim insert): relational providers wrap it in
                // DbUpdateException; the EF InMemory provider surfaces the store's raw
                // ArgumentException ("An item with the same key has already been added").
                _logger.LogWarning(ex, "Subscribe claim for {Username} already exists; reconciling the earlier attempt.", username);

                // The failed save leaves the refused entity tracked as Added. Detach it before
                // re-reading, or EF identity resolution hands back this request's phantom row
                // instead of the persisted claim.
                _context.Entry(claim).State = EntityState.Detached;

                return await HandleExistingClaimAsync(username, ct);
            }

            // Ensure the customer — its result is the only CustomerId source for the enrollment.
            var ensured = await EnsureCustomerAsync(claim, ct);
            if (!ensured.IsSuccess)
            {
                return ConvertOutcome(ensured);
            }

            var customerId = ensured.Value;

            try
            {
                var response = await _client.Subscriptions.CreateSubscription(
                    new CreateSubscriptionOperationRequest
                    {
                        Body = new CreateSubscriptionRequest
                        {
                            Subscription = new CreateSubscription
                            {
                                ProductHandle = plan.Handle,
                                CustomerId = customerId,
                                // Our claim-generated reference: the reconciliation key for this write.
                                Reference = claim.SubscriptionReference,
                                // Invoice collection: the plans require no payment method, so the
                                // subscription must not demand card capture at signup. The sandbox
                                // site rejects automatic-collection subscriptions with a balance
                                // ("No payment method was on file"); invoice collection creates the
                                // subscription active with no card on file (verified against the sandbox).
                                PaymentCollectionMethod = CollectionMethod.Invoice
                            }
                        }
                    },
                    cancellationToken: ct);

                if (response.Subscription is null)
                {
                    // Success status without a subscription payload — the outcome is unknown; settle it.
                    return await SettleSubscriptionAsync(claim, ct, "the create response carried no subscription");
                }

                claim.SubscriptionId = response.Subscription.Id;
                await _claimRepository.UpdateAsync(claim);
                _logger.LogInformation(
                    "Enrolled {Username} in subscription {SubscriptionId} (plan {Handle}).",
                    username, response.Subscription.Id, plan.Handle);
                return Result<CustomerSubscriptionInfo>.Success(MapSubscription(response.Subscription));
            }
            catch (ApiException<CreateSubscriptionError> ex)
            {
                if (IsDefiniteRejection(ex.StatusCode))
                {
                    var detail = ex.Error.Match(
                        onErrorListResponseModel: model => string.Join("; ", model.Errors),
                        otherwise: raw => $"HTTP {(int)raw.StatusCode}");
                    _logger.LogWarning(
                        "Maxio rejected the subscription for {Username} (plan {Handle}): {Detail}",
                        username, plan.Handle, detail);

                    // Definite provider refusal — release the claim so a later retry can proceed.
                    await ReleaseClaimAsync(claim);
                    return InvalidResult<CustomerSubscriptionInfo>($"Maxio rejected the subscription: {detail}");
                }

                // A 5xx/408/425/429/503 after acting is possible — the write may have landed.
                _logger.LogError(
                    ex, "Subscription create for {Username} ended with HTTP {Status}; settling.",
                    username, (int)ex.StatusCode);
                return await SettleSubscriptionAsync(claim, ct, $"HTTP {(int)ex.StatusCode}");
            }
            catch (SdkConnectionException ex)
            {
                // Connection failure on a write: the provider may have acted. Settle in this catch.
                _logger.LogError(ex, "Subscription create for {Username} ended with an unknown outcome; settling.", username);
                return await SettleSubscriptionAsync(claim, ct, ex.Message);
            }
            catch (ResponseDeserializationException ex) when ((int)ex.StatusCode is >= 200 and < 300)
            {
                // An unreadable 2xx body: the write may have landed. Settle in this catch.
                _logger.LogError(ex, "Subscription create for {Username} returned an unreadable success body; settling.", username);
                return await SettleSubscriptionAsync(claim, ct, "unreadable success body");
            }
            catch (ResponseDeserializationException ex)
            {
                // The provider rejected the request; only the error detail was lost. Keep the status.
                _logger.LogError(ex, "Subscription create for {Username} returned an unreadable error body (HTTP {Status}).", username, (int)ex.StatusCode);
                await ReleaseClaimAsync(claim);
                return InvalidResult<CustomerSubscriptionInfo>(
                    $"Maxio rejected the subscription (HTTP {(int)ex.StatusCode}).");
            }
            catch (AuthSchemeException ex)
            {
                // Nothing was sent — safe to release the claim.
                _logger.LogError(ex, "Subscription create for {Username} never left the app: credentials missing or rejected.", username);
                await ReleaseClaimAsync(claim);
                return Result<CustomerSubscriptionInfo>.Error("Maxio credentials are missing or were rejected.");
            }
            catch (SdkException ex)
            {
                _logger.LogError(ex, "Subscription create for {Username} failed.", username);
                await ReleaseClaimAsync(claim);
                return Result<CustomerSubscriptionInfo>.Error($"The Maxio call failed: {ex.Message}");
            }
        }, cancellationToken);
    }

    // ------------------------------------------------------------------ family plans

    private async Task<Result<(List<SubscriptionPlanInfo> Plans, bool Truncated)>> FetchFamilyPlansAsync(CancellationToken ct)
    {
        var plans = new List<SubscriptionPlanInfo>();
        var truncated = false;

        try
        {
            for (var page = 1; page <= MaxPages; page++)
            {
                var batch = await _client.ProductFamilies.ListProductsForProductFamily(
                    new ListProductsForProductFamilyRequest
                    {
                        // The family handle, prefixed as the operation's identifier expects.
                        ProductFamilyId = $"handle:{_options.ProductFamilyHandle}",
                        Page = page,
                        PerPage = PageSize,
                        IncludeArchived = false
                    },
                    cancellationToken: ct);

                foreach (var productResponse in batch)
                {
                    plans.Add(MapPlan(productResponse.Product));
                }

                if (batch.Count < PageSize)
                {
                    break; // short page — the list is complete
                }

                if (page == MaxPages)
                {
                    // Full page at the cap: the answer may be cut short — say so in the result.
                    truncated = true;
                    _logger.LogWarning(
                        "Plan listing for family {Handle} hit the page cap ({MaxPages} pages of {PageSize}).",
                        _options.ProductFamilyHandle, MaxPages, PageSize);
                }
            }
        }
        catch (ApiException<ListProductsForProductFamilyError> ex)
        {
            _logger.LogWarning(ex, "Listing the plans for family {Handle} failed.", _options.ProductFamilyHandle);
            return ex.Error.Match(
                onString: message => Result<(List<SubscriptionPlanInfo> Plans, bool Truncated)>.NotFound(
                    $"Product family '{_options.ProductFamilyHandle}' was not found: {message}"),
                otherwise: raw => Result<(List<SubscriptionPlanInfo> Plans, bool Truncated)>.Error(
                    $"Listing the plans failed (HTTP {(int)raw.StatusCode})."));
        }
        catch (ResponseDeserializationException ex)
        {
            _logger.LogError(ex, "Listing the plans returned an unreadable body.");
            return Result<(List<SubscriptionPlanInfo> Plans, bool Truncated)>.Error(
                "The Maxio plan listing returned a response that could not be processed.");
        }
        catch (AuthSchemeException ex)
        {
            _logger.LogError(ex, "Listing the plans failed: credentials missing or rejected.");
            return Result<(List<SubscriptionPlanInfo> Plans, bool Truncated)>.Error(
                "Maxio credentials are missing or were rejected.");
        }
        catch (SdkConnectionException ex)
        {
            _logger.LogError(ex, "Listing the plans could not reach Maxio.");
            return Result<(List<SubscriptionPlanInfo> Plans, bool Truncated)>.Error("Maxio is unreachable.");
        }
        catch (SdkException ex)
        {
            _logger.LogError(ex, "Listing the plans failed.");
            return Result<(List<SubscriptionPlanInfo> Plans, bool Truncated)>.Error($"The Maxio call failed: {ex.Message}");
        }

        return Result<(List<SubscriptionPlanInfo> Plans, bool Truncated)>.Success((plans, truncated));
    }

    private static SubscriptionPlanInfo MapPlan(Product product) => new(
        product.Id,
        product.Name,
        product.Handle,
        product.PriceInCents,
        product.Interval,
        product.IntervalUnit?.Value,
        product.InitialChargeInCents,
        product.TrialPriceInCents,
        product.TrialInterval,
        product.TrialIntervalUnit?.Value,
        product.ArchivedAt,
        product.RequireCreditCard,
        product.Taxable);

    // ------------------------------------------------------------------ customer ensure

    private async Task<Result<int>> EnsureCustomerAsync(MaxioSubscriptionClaim claim, CancellationToken ct)
    {
        if (claim.CustomerId is int alreadyRecorded)
        {
            return Result<int>.Success(alreadyRecorded);
        }

        var username = claim.UserId;

        // Fast path: look the customer up by the reference we always send.
        try
        {
            var response = await _client.Customers.ReadCustomerByReference(
                new ReadCustomerByReferenceRequest { Reference = username },
                cancellationToken: ct);

            if (response.Customer.Id is int id)
            {
                await RecordCustomerAsync(claim, id);
                return Result<int>.Success(id);
            }

            _logger.LogWarning("Customer lookup for {Username} returned a payload without an id.", username);
            return Result<int>.Error("Maxio returned a customer payload without an id.");
        }
        catch (ApiException<RawError> ex) when (ex.StatusCode == HttpStatusCode.NotFound)
        {
            // Absent — fall through to create. Only a 404 counts as "no such customer"; any other
            // error status is a failure, never an absence (see plan §6.6).
        }
        catch (ApiException<RawError> ex)
        {
            _logger.LogWarning("Customer lookup for {Username} failed with HTTP {Status}.", username, (int)ex.StatusCode);
            return Result<int>.Error($"Looking up the Maxio customer failed (HTTP {(int)ex.StatusCode}).");
        }
        catch (ResponseDeserializationException ex)
        {
            _logger.LogError(ex, "Customer lookup for {Username} returned an unreadable body.", username);
            return Result<int>.Error("The Maxio customer lookup returned a response that could not be processed.");
        }
        catch (AuthSchemeException ex)
        {
            _logger.LogError(ex, "Customer ensure for {Username}: credentials missing or rejected.", username);
            return Result<int>.Error("Maxio credentials are missing or were rejected.");
        }
        catch (SdkConnectionException ex)
        {
            // A read we could not complete: we cannot confirm absence — do not create on top of it.
            _logger.LogError(ex, "Customer lookup for {Username} could not reach Maxio.", username);
            return Result<int>.Error("Maxio is unreachable.");
        }
        catch (SdkException ex)
        {
            _logger.LogError(ex, "Customer lookup for {Username} failed.", username);
            return Result<int>.Error($"The Maxio call failed: {ex.Message}");
        }

        // Create the customer, always carrying the username as its reference.
        var profile = await ResolveProfileAsync(username);
        try
        {
            var created = await _client.Customers.CreateCustomer(
                new CreateCustomerOperationRequest
                {
                    Body = new CreateCustomerRequest
                    {
                        Customer = new CreateCustomer
                        {
                            FirstName = profile.FirstName,
                            LastName = profile.LastName,
                            Email = profile.Email,
                            Reference = username
                        }
                    }
                },
                cancellationToken: ct);

            if (created.Customer.Id is int id)
            {
                await RecordCustomerAsync(claim, id);
                return Result<int>.Success(id);
            }

            _logger.LogWarning("Customer create for {Username} returned a payload without an id.", username);
            return Result<int>.Error("Maxio returned a customer payload without an id.");
        }
        catch (ApiException<CreateCustomerError> ex)
        {
            var detail = ex.Error.Match(
                onCustomerErrorResponseModel: DescribeCustomerError,
                otherwise: raw => $"HTTP {(int)raw.StatusCode}");

            // Definite provider refusal (e.g. the reference-uniqueness backstop). Settle by
            // re-reading: a concurrent racer may have created the customer after all.
            _logger.LogWarning("Maxio rejected the customer create for {Username}: {Detail}", username, detail);
            return await SettleCustomerAsync(claim, ct, detail);
        }
        catch (SdkConnectionException ex)
        {
            // The write may have landed — settle in this catch by re-reading the reference sent.
            _logger.LogError(ex, "Customer create for {Username} ended with an unknown outcome; settling.", username);
            return await SettleCustomerAsync(claim, ct, ex.Message);
        }
        catch (ResponseDeserializationException ex) when ((int)ex.StatusCode is >= 200 and < 300)
        {
            _logger.LogError(ex, "Customer create for {Username} returned an unreadable success body; settling.", username);
            return await SettleCustomerAsync(claim, ct, "unreadable success body");
        }
        catch (ResponseDeserializationException ex)
        {
            _logger.LogError(ex, "Customer create for {Username} returned an unreadable error body (HTTP {Status}).", username, (int)ex.StatusCode);
            await ReleaseClaimAsync(claim);
            return InvalidResult<int>($"Maxio rejected the customer create (HTTP {(int)ex.StatusCode}).");
        }
        catch (AuthSchemeException ex)
        {
            _logger.LogError(ex, "Customer create for {Username} never left the app: credentials missing or rejected.", username);
            await ReleaseClaimAsync(claim);
            return Result<int>.Error("Maxio credentials are missing or were rejected.");
        }
        catch (SdkException ex)
        {
            _logger.LogError(ex, "Customer create for {Username} failed.", username);
            await ReleaseClaimAsync(claim);
            return Result<int>.Error($"The Maxio call failed: {ex.Message}");
        }
    }

    /// <summary>
    /// Settle an ambiguous customer-create outcome by re-reading the reference we sent.
    /// Found → record and succeed; confirmed absent → release the claim and report failure;
    /// settle read itself failed → keep the claim Pending (503) for a later attempt to reconcile.
    /// </summary>
    private async Task<Result<int>> SettleCustomerAsync(MaxioSubscriptionClaim claim, CancellationToken ct, string reason)
    {
        var username = claim.UserId;
        _logger.LogWarning("Settling unknown customer-create outcome for {Username} ({Reference}): {Reason}",
            username, claim.SubscriptionReference, reason);

        try
        {
            var response = await _client.Customers.ReadCustomerByReference(
                new ReadCustomerByReferenceRequest { Reference = username },
                cancellationToken: ct);

            if (response.Customer.Id is int id)
            {
                // The write landed (or a racer created it) — record and proceed.
                await RecordCustomerAsync(claim, id);
                return Result<int>.Success(id);
            }
        }
        catch (ApiException<RawError> ex) when (ex.StatusCode == HttpStatusCode.NotFound)
        {
            // The provider did not act — release the claim so a later retry can proceed.
            await ReleaseClaimAsync(claim);
            return Result<int>.Error("Creating the Maxio customer failed and the provider confirms it did not land; try again.");
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            _logger.LogError(ex, "Settling the customer-create outcome for {Username} failed; leaving the claim pending.", username);
            return PendingCustomerOutcome($"the customer-create outcome could not be settled; it will be reconciled on the next attempt");
        }

        // Settle read returned no id — cannot confirm; leave the claim pending.
        return PendingCustomerOutcome("the customer-create outcome could not be settled; it will be reconciled on the next attempt");
    }

    private async Task<(string FirstName, string LastName, string Email)> ResolveProfileAsync(string username)
    {
        // The JWT carries no profile data; Identity holds the email when the user signed up with one.
        var user = await _userManager.FindByNameAsync(username);
        var email = !string.IsNullOrWhiteSpace(user?.Email) ? user!.Email! : username;

        // Placeholder name parts — never sent to any payment gateway (the seeded plans require no
        // payment method). A signup-flow change is out of scope for real names (plan §6.2).
        return (FirstName: username, LastName: "Subscriber", Email: email);
    }

    private static string DescribeCustomerError(MaxioAdvancedBilling.Models.CustomerErrorResponseModel model)
    {
        var errors = model.Errors;
        if (errors is null)
        {
            return "unspecified error";
        }

        if (errors.TryGetListOfString(out var messages) && messages is { Count: > 0 })
        {
            return string.Join("; ", messages);
        }

        if (errors.TryGetCustomerError(out var customerError))
        {
            return customerError.Customer ?? "unspecified error";
        }

        if (errors.TryGetUnknown(out var unknown))
        {
            return unknown.GetRawText();
        }

        return "unspecified error";
    }

    // ------------------------------------------------------------------ claim lifecycle

    private async Task<Result<CustomerSubscriptionInfo>> HandleExistingClaimAsync(string username, CancellationToken ct)
    {
        var claim = await _claimRepository.FirstOrDefaultAsync(
            new MaxioSubscriptionClaimByUserSpecification(username));

        if (claim is null)
        {
            // The refusing insert implies the row exists; a read that misses it is a store fault.
            return Result<CustomerSubscriptionInfo>.Error(
                "The existing subscription claim could not be read; try again.");
        }

        if (claim.SubscriptionId is null)
        {
            // Pending row — the first attempt either is still in flight or died mid-write.
            // This is the settle-later path: reconcile from the provider using the stored reference.
            var settled = await FindSubscriptionAsync(claim.SubscriptionReference, ct);
            if (settled.IsSuccess && settled.Value is not null)
            {
                claim.SubscriptionId = settled.Value.Id;
                await _claimRepository.UpdateAsync(claim);
                return settled;
            }

            if (settled.Status == ResultStatus.NotFound)
            {
                // Not at the provider yet — the first attempt may still be in flight. Do NOT
                // release the claim (that would let a duplicate through); report pending.
                return PendingOutcome("a subscription for this user is still being processed; try again shortly");
            }

            // The settle read itself failed — keep the claim Pending; a later attempt reconciles.
            return PendingOutcome(
                "the subscription outcome could not be settled; it will be reconciled on the next attempt");
        }

        // Recorded — return the provider's current state for the existing subscription.
        var existing = await FindSubscriptionAsync(claim.SubscriptionReference, ct);
        if (!existing.IsSuccess)
        {
            _logger.LogWarning(
                "Subscription {SubscriptionId} recorded for {Username} but could not be re-read: {Errors}",
                claim.SubscriptionId, username, string.Join("; ", existing.Errors));
        }

        return existing;
    }

    private async Task<Result<CustomerSubscriptionInfo>> SettleSubscriptionAsync(
        MaxioSubscriptionClaim claim, CancellationToken ct, string reason)
    {
        _logger.LogWarning("Settling unknown subscription outcome for {Reference}: {Reason}",
            claim.SubscriptionReference, reason);

        try
        {
            var found = await FindSubscriptionAsync(claim.SubscriptionReference, ct);
            if (found.IsSuccess && found.Value is not null)
            {
                // The write landed — record it and report the subscription (idempotent success).
                claim.SubscriptionId = found.Value.Id;
                await _claimRepository.UpdateAsync(claim);
                return found;
            }

            if (found.Status == ResultStatus.NotFound)
            {
                // The provider did not act — release the claim so a later retry can proceed.
                await ReleaseClaimAsync(claim);
                return Result<CustomerSubscriptionInfo>.Error(
                    "The subscription create failed and the provider confirms it did not land; try again.");
            }

            // The settle read itself failed — keep the claim Pending; a later attempt reconciles.
            return PendingOutcome(
                "the subscription outcome could not be settled; it will be reconciled on the next attempt");
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            _logger.LogError(ex, "Settling the subscription outcome for {Reference} failed; leaving the claim pending.",
                claim.SubscriptionReference);
            return PendingOutcome("the subscription outcome could not be settled; it will be reconciled on the next attempt");
        }
    }

    private async Task<Result<CustomerSubscriptionInfo>> FindSubscriptionAsync(string reference, CancellationToken ct)
    {
        try
        {
            var response = await _client.Subscriptions.FindSubscription(
                new FindSubscriptionRequest { Reference = reference },
                cancellationToken: ct);

            if (response.Subscription is null)
            {
                return Result<CustomerSubscriptionInfo>.Error(
                    "Maxio returned a subscription payload without a subscription.");
            }

            return Result<CustomerSubscriptionInfo>.Success(MapSubscription(response.Subscription));
        }
        catch (ApiException<FindSubscriptionError> ex)
        {
            return ex.Error.Match(
                onNoContent: _ => Result<CustomerSubscriptionInfo>.NotFound(
                    $"No subscription found for reference '{reference}'."),
                otherwise: raw => Result<CustomerSubscriptionInfo>.Error(
                    $"Looking up the subscription failed (HTTP {(int)raw.StatusCode})."));
        }
        catch (ResponseDeserializationException ex)
        {
            _logger.LogError(ex, "Subscription lookup for reference {Reference} returned an unreadable body.", reference);
            return Result<CustomerSubscriptionInfo>.Error(
                "The Maxio subscription lookup returned a response that could not be processed.");
        }
        catch (AuthSchemeException)
        {
            return Result<CustomerSubscriptionInfo>.Error("Maxio credentials are missing or were rejected.");
        }
        catch (SdkConnectionException)
        {
            return Result<CustomerSubscriptionInfo>.Error("Maxio is unreachable.");
        }
        catch (SdkException ex)
        {
            return Result<CustomerSubscriptionInfo>.Error($"The Maxio call failed: {ex.Message}");
        }
    }

    private async Task RecordCustomerAsync(MaxioSubscriptionClaim claim, int customerId)
    {
        claim.CustomerId = customerId;
        await _claimRepository.UpdateAsync(claim);
    }

    /// <summary>
    /// Release a claim after a definite provider refusal so a later retry can proceed.
    /// Best-effort: a release failure is logged, never masks the caller-facing result.
    /// </summary>
    private async Task ReleaseClaimAsync(MaxioSubscriptionClaim claim)
    {
        try
        {
            await _claimRepository.DeleteAsync(claim);
        }
        catch (Exception ex)
        {
            _logger.LogError(ex, "Releasing the subscription claim {Reference} failed; it stays pending.",
                claim.SubscriptionReference);
        }
    }

    // ------------------------------------------------------------------ mapping & helpers

    private static CustomerSubscriptionInfo MapSubscription(Subscription subscription) => new(
        subscription.Id,
        subscription.State?.Value,
        subscription.Reference,
        subscription.CreatedAt,
        subscription.CurrentPeriodEndsAt,
        TryGetNextBillingAt(subscription),
        subscription.ProductPriceInCents,
        subscription.Product?.Handle,
        subscription.Product?.Name);

    /// <summary>
    /// The SDK's Subscription model declares no typed next_billing_at property; the value can only
    /// arrive through the extension-data bag (plan §6.5, UNVERIFIED against live traffic). Read it
    /// defensively and report null when the provider did not send it.
    /// </summary>
    private static DateTimeOffset? TryGetNextBillingAt(Subscription subscription)
    {
        if (subscription.AdditionalProperties.TryGetElement(NextBillingAtWireName, out var element) &&
            element.ValueKind == JsonValueKind.String &&
            DateTimeOffset.TryParse(element.GetString(), out var parsed))
        {
            return parsed;
        }

        return null;
    }

    /// <summary>
    /// Statuses on which the server says it did not process the request (these are also the only
    /// statuses the SDK resends on a POST): a refusal on any of them is definite. Everything 5xx,
    /// plus 408/425/429/503 when they surface here, leaves the write's outcome unknown.
    /// </summary>
    private static bool IsDefiniteRejection(HttpStatusCode status) =>
        (int)status is >= 400 and < 500
        and not (408 or 425 or 429);

    private static Result<CustomerSubscriptionInfo> PendingOutcome(string detail) =>
        Result<CustomerSubscriptionInfo>.Error(OutcomePendingErrorCode, detail);

    private static Result<int> PendingCustomerOutcome(string detail) =>
        Result<int>.Error(OutcomePendingErrorCode, detail);

    /// <summary>
    /// Caller-fault (400) failure carrying a plain message — Ardalis.Result's Invalid factory
    /// takes validation errors, so wrap the message.
    /// </summary>
    private static Result<T> InvalidResult<T>(string message) =>
        Result<T>.Invalid(new List<ValidationError>
        {
            new ValidationError { ErrorMessage = message }
        });

    private static Result<CustomerSubscriptionInfo> ConvertOutcome(Result<int> outcome) =>
        outcome.Status switch
        {
            ResultStatus.Invalid => Result<CustomerSubscriptionInfo>.Invalid(outcome.ValidationErrors),
            ResultStatus.NotFound => Result<CustomerSubscriptionInfo>.NotFound(outcome.Errors.ToArray()),
            _ => outcome.Errors.Contains(OutcomePendingErrorCode)
                ? PendingOutcome(string.Join("; ", outcome.Errors))
                : Result<CustomerSubscriptionInfo>.Error(outcome.Errors.ToArray())
        };
}