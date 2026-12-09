using System;
using System.Collections.Generic;
using System.Linq;
using System.Net;
using System.Threading;
using System.Threading.Tasks;
using MaxioAdvancedBilling.Core.ErrorResponse;
using MaxioAdvancedBilling.Core.Exceptions;
using MaxioAdvancedBilling.Errors;
using MaxioAdvancedBilling.Models;
using MaxioAdvancedBilling.Models.Enums;
using MaxioAdvancedBilling.Requests.Customers;
using Microsoft.AspNetCore.Http;
using Microsoft.EntityFrameworkCore;
using Microsoft.eShopWeb.Infrastructure.Data;

namespace Microsoft.eShopWeb.PublicApi.MaxioEndpoints;

/// <summary>
/// Subscribe flow: claim -> Maxio customer lookup/creation -> CreateSubscription -> release the claim.
/// </summary>
public class MaxioSubscribeService
{
    private static CollectionMethod? s_noCardMethod;

    private readonly MaxioGateway _gateway;
    private readonly CatalogContext _db;

    public MaxioSubscribeService(MaxioGateway gateway, CatalogContext db)
    {
        _gateway = gateway;
        _db = db;
    }

    public async Task<IResult> SubscribeAsync(string caller, string planHandle, CancellationToken requestAborted)
    {
        // Claim BEFORE the SDK call: a second identical request is stopped here, not at Maxio.
        _db.MaxioSubscribeClaims.Add(new MaxioSubscribeClaim
        {
            ShopperReference = caller,
            PlanHandle = planHandle,
            ClaimedAtUtc = DateTime.UtcNow
        });
        try
        {
            await _db.SaveChangesAsync(requestAborted);
        }
        catch (Exception ex) when (ex is DbUpdateException or InvalidOperationException or ArgumentException)
        {
            _db.ChangeTracker.Clear();
            return MaxioGateway.Error(409, "A subscription to this plan is already being created for you.");
        }

        try
        {
            IReadOnlyCollection<int> before = Array.Empty<int>();
            int? customerId = null;
            return await _gateway.RunAsync("subscribe", requestAborted,
                async ct =>
                {
                    customerId = await EnsureCustomerAsync(caller, ct);
                    before = await ListIdsAsync(customerId.Value, ct);
                    var method = await NoCardMethodAsync(ct);
                    var created = await _gateway.Client.Subscriptions.CreateSubscription(
                        new MaxioAdvancedBilling.Requests.Subscriptions.CreateSubscriptionOperationRequest
                        {
                            Body = new CreateSubscriptionRequest
                            {
                                Subscription = new CreateSubscription
                                {
                                    ProductHandle = planHandle,
                                    CustomerId = customerId.Value,
                                    PaymentCollectionMethod = method,
                                }
                            }
                        }, _gateway.Opts(true), ct);
                    var sub = created.Subscription ?? throw new InvalidOperationException("Maxio returned no subscription.");
                    var dto = SubscriptionDto.From(sub);
                    return dto == null
                        ? MaxioGateway.Error(502, "The billing provider did not report a balance.")
                        : Results.Created($"api/subscriptions/{dto.Id}", dto);
                },
                // the connection failed after Maxio may have acted: look for a subscription we did not know of
                async ct =>
                {
                    if (customerId == null) return null;
                    var resp = await _gateway.Client.Customers.ListCustomerSubscriptions(
                        new ListCustomerSubscriptionsRequest { CustomerId = customerId.Value }, _gateway.Opts(false), ct);
                    var found = resp.Select(r => r.Subscription)
                        .FirstOrDefault(s => s?.Id != null && !before.Contains(s.Id.Value) && s.Product?.Handle == planHandle);
                    var dto = found == null ? null : SubscriptionDto.From(found);
                    return dto == null ? null : Results.Created($"api/subscriptions/{dto.Id}", dto);
                });
        }
        finally
        {
            // release the claim once the outcome is known (accepted or refused)
            _db.ChangeTracker.Clear();
            var claim = await _db.MaxioSubscribeClaims.FindAsync(new object[] { caller, planHandle }, CancellationToken.None);
            if (claim != null)
            {
                _db.MaxioSubscribeClaims.Remove(claim);
                await _db.SaveChangesAsync(CancellationToken.None);
            }
        }
    }

    private async Task<IReadOnlyCollection<int>> ListIdsAsync(int customerId, CancellationToken ct)
    {
        var resp = await _gateway.Client.Customers.ListCustomerSubscriptions(
            new ListCustomerSubscriptionsRequest { CustomerId = customerId }, _gateway.Opts(false), ct);
        return resp.Select(r => r.Subscription?.Id).Where(i => i != null).Select(i => i!.Value).ToList();
    }

    private async Task<int> EnsureCustomerAsync(string caller, CancellationToken ct)
    {
        var existing = await TryReadCustomerAsync(caller, ct);
        if (existing != null) return existing.Value;

        var local = caller.Contains('@') ? caller.Substring(0, caller.IndexOf('@')) : caller;
        try
        {
            var created = await _gateway.Client.Customers.CreateCustomer(
                new CreateCustomerOperationRequest
                {
                    Body = new CreateCustomerRequest
                    {
                        Customer = new CreateCustomer
                        {
                            FirstName = local,
                            LastName = "-",
                            Email = caller.Contains('@') ? caller : caller + "@invalid.example",
                            Reference = caller
                        }
                    }
                }, _gateway.Opts(true), ct);
            return created.Customer.Id ?? throw new InvalidOperationException("Maxio returned no customer id.");
        }
        catch (ApiException<CreateCustomerError> ex) when ((int)ex.StatusCode == 422)
        {
            // the reference was taken meanwhile (another request of this shopper): use theirs
            var again = await TryReadCustomerAsync(caller, ct);
            if (again != null) return again.Value;
            throw;
        }
    }

    private async Task<int?> TryReadCustomerAsync(string caller, CancellationToken ct)
    {
        try
        {
            var found = await _gateway.Client.Customers.ReadCustomerByReference(
                new ReadCustomerByReferenceRequest { Reference = caller }, _gateway.Opts(false), ct);
            return found.Customer.Id;
        }
        catch (ApiException<RawError> ex) when (ex.StatusCode == HttpStatusCode.NotFound)
        {
            return null;
        }
    }

    /// <summary>A paid plan cannot be subscribed to without card details unless collection is not automatic.</summary>
    private async Task<CollectionMethod> NoCardMethodAsync(CancellationToken ct)
    {
        if (s_noCardMethod != null) return s_noCardMethod;
        var site = await _gateway.Client.Sites.ReadSite(_gateway.Opts(false), ct);
        var ri = site.Site.RelationshipInvoicingEnabled == true;
        return s_noCardMethod = ri ? CollectionMethod.Remittance : CollectionMethod.Invoice;
    }
}
