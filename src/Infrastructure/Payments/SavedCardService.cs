using System;
using System.Collections.Generic;
using System.Linq;
using System.Security.Cryptography;
using System.Text;
using System.Threading.Tasks;
using Microsoft.EntityFrameworkCore;
using Microsoft.eShopWeb.ApplicationCore.Entities.PaymentAggregate;
using Microsoft.eShopWeb.Infrastructure.Data;
using Microsoft.Extensions.Logging;
using PayPalServerSdk;
using PayPalServerSdk.Core.ErrorResponse;
using PayPalServerSdk.Core.Exceptions;
using PayPalServerSdk.Errors;
using PayPalServerSdk.Models;
using PayPalServerSdk.Requests.Vault;
using static Microsoft.eShopWeb.Infrastructure.Payments.PayPalCalls;
using static Microsoft.eShopWeb.Infrastructure.Payments.Readers;

namespace Microsoft.eShopWeb.Infrastructure.Payments;

/// <summary>
/// Saved cards. PayPal's vault holds the card; the app keeps only (shopper, vault id) ownership
/// plus brand / last digits / expiry for display.
/// </summary>
public class SavedCardService : ISavedCardService
{
    private readonly CatalogContext _db;
    private readonly PayPalServerSdkClient _paypal;
    private readonly KeyedLocks _locks;
    private readonly ILogger<SavedCardService> _log;

    public SavedCardService(CatalogContext db, PayPalServerSdkClient paypal, KeyedLocks locks, ILogger<SavedCardService> log)
    {
        _db = db; _paypal = paypal; _locks = locks; _log = log;
    }

    public Task<SavedCardView> SaveAsync(string buyerId, SaveCardInput input)
    {
        var c = input.Card;
        if (c is null || string.IsNullOrWhiteSpace(c.Number) || string.IsNullOrWhiteSpace(c.Expiry))
            throw new PaymentException(400, "card_required", "Card number and expiry (YYYY-MM) are required.");
        // Without a caller key every call is a new intent (documented); with one, a repeat converges.
        var clientKey = string.IsNullOrWhiteSpace(input.IdempotencyKey) ? Guid.NewGuid().ToString("N") : input.IdempotencyKey!.Trim();
        if (clientKey.Length > 40 || !clientKey.All(ch => char.IsLetterOrDigit(ch) || ch is '-' or '_' or '.'))
            throw new PaymentException(400, "bad_idempotency_key", "idempotencyKey must be 1-40 chars: letters, digits, - _ .");

        return _locks.RunAsync($"vault-{buyerId}-{clientKey}", async () =>
        {
            var done = await _db.SavedPaymentMethods.FirstOrDefaultAsync(m => m.BuyerId == buyerId && m.ClientKey == clientKey);
            if (done is not null) return ToView(done);

            var buyerHash = Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(buyerId))).ToLowerInvariant()[..24];
            var customerRef = "eshop-" + buyerHash; // stable, non-PII
            var b = c.BillingAddress;
            var setupKey = $"eshop-setup-{buyerHash}-{clientKey}";

            var setup = await Replayable<SetupTokenResponse, CreateSetupTokenError>(_log, "CreateSetupToken",
                () => _paypal.Vault.CreateSetupToken(new CreateSetupTokenRequest
                {
                    PayPalRequestId = setupKey,
                    Body = new SetupTokenRequest
                    {
                        Customer = new Customer { MerchantCustomerId = customerRef },
                        PaymentSource = new SetupTokenRequestPaymentSource
                        {
                            Card = new SetupTokenRequestCard
                            {
                                Name = c.Name,
                                Number = c.Number,
                                Expiry = c.Expiry,
                                SecurityCode = c.SecurityCode,
                                BillingAddress = new Address
                                {
                                    AddressLine1 = b?.AddressLine1,
                                    AddressLine2 = b?.AddressLine2,
                                    AdminArea2 = b?.City,
                                    AdminArea1 = b?.State,
                                    PostalCode = b?.PostalCode,
                                    CountryCode = string.IsNullOrWhiteSpace(b?.CountryCode) ? "US" : b!.CountryCode!
                                }
                            }
                        }
                    }
                }), R);

            if (setup.Status?.Is("PAYER_ACTION_REQUIRED") == true)
                throw new PaymentException(422, "payer_action_required",
                    "PayPal requires the shopper to approve saving this card in a browser (payer action required). That approval round-trip is not supported by this integration.");
            if (setup.Id is null)
                throw new PaymentException(502, "paypal_unavailable", "PayPal returned no setup token.");

            var setupId = setup.Id;
            var token = await Replayable<PaymentTokenResponse, CreatePaymentTokenError>(_log, "CreatePaymentToken",
                () => _paypal.Vault.CreatePaymentToken(new CreatePaymentTokenRequest
                {
                    PayPalRequestId = $"eshop-ptok-{buyerHash}-{clientKey}",
                    Body = new PaymentTokenRequest
                    {
                        PaymentSource = new PaymentTokenRequestPaymentSource
                        {
                            Token = new VaultTokenRequest { Id = setupId, Type = PayPalServerSdk.Models.Enums.VaultTokenRequestType.SetupToken }
                        }
                    }
                }), R);
            if (token.Id is null)
                throw new PaymentException(502, "paypal_unavailable", "PayPal returned no payment token.");

            var card = token.PaymentSource?.Card;
            var row = new SavedPaymentMethod
            {
                BuyerId = buyerId,
                ClientKey = clientKey,
                PaymentMethodId = token.Id,
                PayPalCustomerId = token.Customer?.Id,
                Brand = card?.Brand?.Value,
                LastDigits = card?.LastDigits,
                Expiry = card?.Expiry,
                CardholderName = card?.Name ?? c.Name
            };
            _db.SavedPaymentMethods.Add(row);
            await _db.SaveChangesAsync();
            _log.LogInformation("Card saved: paymentMethod={Id} brand={Brand} last4={Last4}", row.PaymentMethodId, row.Brand, row.LastDigits);
            return ToView(row);
        });
    }

    public async Task<List<SavedCardView>> ListAsync(string buyerId) =>
        (await _db.SavedPaymentMethods.Where(m => m.BuyerId == buyerId).OrderBy(m => m.Id).ToListAsync()).Select(ToView).ToList();

    public Task DeleteAsync(string buyerId, string paymentMethodId) =>
        _locks.RunAsync($"vault-del-{paymentMethodId}", async () =>
        {
            // Ownership first: another shopper's card is reported as absent and never reaches PayPal.
            var row = await _db.SavedPaymentMethods.FirstOrDefaultAsync(m => m.BuyerId == buyerId && m.PaymentMethodId == paymentMethodId);
            if (row is null)
                throw new PaymentException(404, "payment_method_not_found", "No such saved card.");

            try
            {
                await Call<bool, DeletePaymentTokenError>(_log, "DeletePaymentToken", async () =>
                {
                    await _paypal.Vault.DeletePaymentToken(new DeletePaymentTokenRequest { Id = paymentMethodId });
                    return true;
                }, R);
            }
            catch (PaymentException ex) when (ex.StatusCode == 404)
            {
                // Already gone at PayPal (a repeat): that is the success we want.
            }
            _db.SavedPaymentMethods.Remove(row);
            await _db.SaveChangesAsync();
            _log.LogInformation("Saved card {Id} removed", paymentMethodId);
            return true;
        });

    private static SavedCardView ToView(SavedPaymentMethod m) => new(
        m.PaymentMethodId, m.Brand, m.LastDigits, m.Expiry, m.CardholderName,
        $"{m.Brand ?? "Card"} ending in {m.LastDigits ?? "????"}{(m.Expiry is null ? "" : $", expires {m.Expiry}")}");
}
