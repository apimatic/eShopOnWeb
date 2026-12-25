using System;
using System.Globalization;
using System.Linq;
using System.Security.Claims;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Identity;
using Microsoft.eShopWeb.ApplicationCore.Entities;
using Microsoft.eShopWeb.ApplicationCore.Interfaces;
using Microsoft.eShopWeb.Infrastructure.Identity;
using Microsoft.eShopWeb.PublicApi.Maxio;
using Microsoft.Extensions.Logging;

namespace Microsoft.eShopWeb.PublicApi.SubscriptionEndpoints;

public sealed record SubscriptionPlan(string Handle, string? Name, string? Description, long? PriceInCents, int? Interval, string? IntervalUnit, bool? RequiresPaymentMethod, string PaymentCollectionMethod);
public sealed record SubscriptionView(long Id, string? PlanHandle, string? PlanName, long? PriceInCents, string? Currency, string? State, DateTimeOffset? NextBillingDate, string? PaymentCollectionMethod);
public sealed record SubscribeRequest(string ProductHandle);

public sealed class SubscriptionService
{
    private readonly IMaxioClient _maxio;
    private readonly ISubscriptionOperationLedger _ledger;
    private readonly UserManager<ApplicationUser> _users;
    private readonly ILogger<SubscriptionService> _logger;

    public SubscriptionService(IMaxioClient maxio, ISubscriptionOperationLedger ledger, UserManager<ApplicationUser> users, ILogger<SubscriptionService> logger)
    {
        _maxio = maxio;
        _ledger = ledger;
        _users = users;
        _logger = logger;
    }

    public async Task<IResult> ListPlansAsync(CancellationToken cancellationToken)
    {
        try
        {
            var products = await _maxio.ListActiveProductsAsync(cancellationToken);
            return Results.Ok(new { plans = products.Where(p => !string.IsNullOrWhiteSpace(p.Handle)).Select(ToPlan).ToArray() });
        }
        catch (MaxioApiException ex)
        {
            return UpstreamError(ex);
        }
    }

    public async Task<IResult> ListMineAsync(ClaimsPrincipal principal, CancellationToken cancellationToken)
    {
        var user = await _users.GetUserAsync(principal);
        if (user == null) return Results.Unauthorized();
        try
        {
            var customer = await _maxio.LookupCustomerAsync(CustomerReference(user), cancellationToken);
            if (customer == null) return Results.Ok(new { subscriptions = Array.Empty<SubscriptionView>() });
            var subscriptions = await _maxio.ListCustomerSubscriptionsAsync(customer.Id, cancellationToken);
            return Results.Ok(new { subscriptions = subscriptions.Select(ToView).ToArray() });
        }
        catch (MaxioApiException ex)
        {
            return UpstreamError(ex);
        }
    }

    public async Task<IResult> SubscribeAsync(ClaimsPrincipal principal, SubscribeRequest? request, CancellationToken cancellationToken)
    {
        var user = await _users.GetUserAsync(principal);
        if (user == null) return Results.Unauthorized();
        if (request == null || string.IsNullOrWhiteSpace(request.ProductHandle) || request.ProductHandle.Length > 128 || request.ProductHandle != request.ProductHandle.Trim())
            return Results.BadRequest(new { error = "A valid productHandle is required." });
        if (string.IsNullOrWhiteSpace(user.Email))
            return Results.BadRequest(new { error = "The account must have an email address to subscribe." });

        try
        {
            // Never trust a client-supplied price or a product from a different family.
            var products = await _maxio.ListActiveProductsAsync(cancellationToken);
            var product = products.SingleOrDefault(p => string.Equals(p.Handle, request.ProductHandle, StringComparison.Ordinal));
            if (product == null) return Results.NotFound(new { error = "Subscription plan not found." });

            var customer = await EnsureCustomerAsync(user, cancellationToken);
            var site = _maxio.BaseUri.AbsoluteUri;
            var claim = await _ledger.ClaimAsync(site, user.Id, request.ProductHandle, cancellationToken);
            if (!claim.Acquired)
            {
                if (claim.Operation.Status == SubscriptionOperationStatus.Completed &&
                    long.TryParse(claim.Operation.RemoteSubscriptionId, NumberStyles.None, CultureInfo.InvariantCulture, out var subscriptionId))
                {
                    var existing = await _maxio.GetSubscriptionAsync(subscriptionId, cancellationToken);
                    if (existing.Customer?.Id != customer.Id || !string.Equals(existing.Product?.Handle, request.ProductHandle, StringComparison.Ordinal))
                        return Results.Problem(statusCode: 502, title: "Subscription could not be verified.");
                    return Results.Ok(ToView(existing));
                }
                return Pending(claim.Operation.Id);
            }

            // Persisting the claim precedes this call. Never replay a create after an uncertain outcome.
            try
            {
                var subscription = await _maxio.CreateSubscriptionAsync(customer.Id, request.ProductHandle,
                    $"eshop-sub-{claim.Operation.Id:N}", cancellationToken);
                if (subscription.Customer?.Id != customer.Id ||
                    !string.Equals(subscription.Product?.Handle, request.ProductHandle, StringComparison.Ordinal))
                    throw new InvalidOperationException("The subscription response could not be verified.");
                await _ledger.CompleteAsync(claim.Operation.Id, subscription.Id.ToString(CultureInfo.InvariantCulture), CancellationToken.None);
                return Results.Ok(ToView(subscription));
            }
            catch (Exception ex)
            {
                // Even cancellation, malformed responses, and process/database failures can follow a successful remote commit.
                try { await _ledger.MarkOutcomeUnknownAsync(claim.Operation.Id, CancellationToken.None); }
                catch (Exception) { _logger.LogError("Could not persist uncertain subscription operation {OperationId}.", claim.Operation.Id); }
                if (ex is MaxioApiException maxioError)
                    _logger.LogWarning("Subscription operation {OperationId} has uncertain outcome; Maxio error {Kind}, status {Status}.", claim.Operation.Id, maxioError.Kind, maxioError.StatusCode);
                else
                    _logger.LogWarning("Subscription operation {OperationId} has uncertain outcome.", claim.Operation.Id);
                return Pending(claim.Operation.Id);
            }
        }
        catch (MaxioApiException ex)
        {
            return UpstreamError(ex);
        }
    }

    private async Task<MaxioCustomer> EnsureCustomerAsync(ApplicationUser user, CancellationToken cancellationToken)
    {
        var reference = CustomerReference(user);
        var customer = await _maxio.LookupCustomerAsync(reference, cancellationToken);
        if (customer != null) return customer;
        try
        {
            return await _maxio.CreateCustomerAsync(new MaxioCreateCustomer
            {
                FirstName = "eShop", LastName = "Customer", Email = user.Email!, Reference = reference
            }, cancellationToken);
        }
        catch (MaxioApiException)
        {
            // Customer references are unique in the contract. A concurrent create or lost response
            // may have succeeded; find the exact reference, but never assume a failed lookup proves absence.
            customer = await _maxio.LookupCustomerAsync(reference, cancellationToken);
            if (customer != null) return customer;
            throw;
        }
    }

    private static string CustomerReference(ApplicationUser user) => $"eshop-user-{user.Id}";
    private static SubscriptionPlan ToPlan(MaxioProduct p) => new(p.Handle!, p.Name, p.Description, p.PriceInCents, p.Interval, p.IntervalUnit, p.RequireCreditCard, "remittance");
    private static SubscriptionView ToView(MaxioSubscription s) => new(s.Id, s.Product?.Handle, s.Product?.Name, s.ProductPriceInCents, s.Currency, s.State, s.CurrentPeriodEndsAt ?? s.NextAssessmentAt, s.PaymentCollectionMethod);
    private static IResult Pending(Guid id) => Results.Json(new { operationId = id, status = "pending_review", message = "This enrollment is in progress or its outcome is uncertain. Do not retry with a different account; contact support for reconciliation." }, statusCode: StatusCodes.Status202Accepted);
    private IResult UpstreamError(MaxioApiException ex)
    {
        _logger.LogWarning("Maxio API request failed: {Kind}, status {Status}.", ex.Kind, ex.StatusCode);
        return Results.Problem(statusCode: StatusCodes.Status502BadGateway, title: "Subscription billing is temporarily unavailable.");
    }
}
