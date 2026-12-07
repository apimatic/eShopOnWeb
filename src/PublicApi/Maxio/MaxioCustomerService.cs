using System;
using System.Net;
using System.Threading;
using System.Threading.Tasks;
using MaxioAdvancedBilling;
using MaxioAdvancedBilling.Core.ErrorResponse;
using MaxioAdvancedBilling.Core.Exceptions;
using MaxioAdvancedBilling.Errors;
using MaxioAdvancedBilling.Models;
using MaxioAdvancedBilling.Requests.Customers;
using Microsoft.EntityFrameworkCore;
using Microsoft.eShopWeb.Infrastructure.Data;

namespace Microsoft.eShopWeb.PublicApi.Maxio;

public sealed class MaxioCustomerService
{
    private readonly MaxioAdvancedBillingClient _client;
    private readonly MaxioApiService _api;
    private readonly CatalogContext _db;

    public MaxioCustomerService(MaxioAdvancedBillingClient client, MaxioApiService api, CatalogContext db)
    {
        _client = client;
        _api = api;
        _db = db;
    }

    public async Task<int> GetOrCreateCustomerIdAsync(string userKey, CancellationToken ct)
    {
        var link = await _db.MaxioCustomerLinks.FindAsync(userKey);
        if (link is not null)
        {
            return link.CustomerId;
        }

        Customer? customer = null;

        try
        {
            var response = await _api.CallAsync(
                token => _client.Customers.ReadCustomerByReference(
                    new ReadCustomerByReferenceRequest { Reference = userKey },
                    cancellationToken: token),
                ct);
            customer = response.Customer;
        }
        catch (ApiException<RawError> ex) when (ex.StatusCode == HttpStatusCode.NotFound)
        {
            customer = null;
        }
        catch (ApiException<RawError> ex)
        {
            throw new MaxioProviderException(MaxioResults.RawMessage(ex.Error), (int)ex.StatusCode, ex);
        }

        if (customer?.Id is null)
        {
            var (firstName, lastName, email) = DeriveIdentity(userKey);

            try
            {
                var created = await _api.CallAsync(
                    token => _client.Customers.CreateCustomer(
                        new CreateCustomerOperationRequest
                        {
                            Body = new CreateCustomerRequest
                            {
                                Customer = new CreateCustomer
                                {
                                    FirstName = firstName,
                                    LastName = lastName,
                                    Email = email,
                                    Reference = userKey
                                }
                            }
                        },
                        cancellationToken: token),
                    ct);
                customer = created.Customer;
            }
            catch (ApiException<CreateCustomerError> ex)
            {
                if (ex.Error.TryGetCustomerErrorResponseModel(out var error))
                {
                    throw new MaxioProviderException(MaxioResults.Messages(error), (int)ex.StatusCode, ex);
                }

                if (ex.Error.TryGetRawError(out var raw))
                {
                    throw new MaxioProviderException(MaxioResults.RawMessage(raw), (int)ex.StatusCode, ex);
                }

                throw new MaxioProviderException("Maxio rejected the customer request.", (int)ex.StatusCode, ex);
            }
            catch (SdkTimeoutException)
            {
                customer = await TryReadCustomerAsync(userKey, ct);
                if (customer is null)
                {
                    throw;
                }
            }
            catch (SdkConnectionException)
            {
                customer = await TryReadCustomerAsync(userKey, ct);
                if (customer is null)
                {
                    throw;
                }
            }
        }

        if (customer?.Id is null)
        {
            throw new MaxioProviderException("Maxio did not return a customer id.", 502);
        }

        var customerId = customer.Id.Value;
        _db.MaxioCustomerLinks.Add(new MaxioCustomerLink
        {
            UserId = userKey,
            CustomerId = customerId
        });

        try
        {
            await _db.SaveChangesAsync(ct);
        }
        catch (DbUpdateException)
        {
            // Another request linked the same shopper first; the stored link is the source of truth.
        }

        return customerId;
    }

    private async Task<Customer?> TryReadCustomerAsync(string userKey, CancellationToken ct)
    {
        try
        {
            var response = await _api.CallAsync(
                token => _client.Customers.ReadCustomerByReference(
                    new ReadCustomerByReferenceRequest { Reference = userKey },
                    cancellationToken: token),
                ct);

            return response.Customer;
        }
        catch (ApiException<RawError> ex) when (ex.StatusCode == HttpStatusCode.NotFound)
        {
            return null;
        }
    }

    private static (string FirstName, string LastName, string Email) DeriveIdentity(string userKey)
    {
        var email = userKey.Contains('@') ? userKey : $"{userKey}@example.com";
        var localPart = email.Split('@')[0];
        var firstName = string.IsNullOrWhiteSpace(localPart) ? "eShop" : localPart;
        return (firstName, "Shopper", email);
    }
}
