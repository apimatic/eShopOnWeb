using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.EntityFrameworkCore;
using Microsoft.eShopWeb.ApplicationCore.Entities.OrderAggregate;
using Microsoft.eShopWeb.Infrastructure.Data;
using Microsoft.Extensions.Logging;

namespace Microsoft.eShopWeb.PublicApi.Payments;

/// <summary>Saved cards (PayPal vault). Only the vault id and a masked description are stored; every query is scoped to the shopper.</summary>
public class PaymentMethodService
{
    private readonly CatalogContext _db;
    private readonly IPayPalGateway _paypal;
    private readonly Turns _turns;
    private readonly ILogger<PaymentMethodService> _logger;

    public PaymentMethodService(CatalogContext db, IPayPalGateway paypal, Turns turns, ILogger<PaymentMethodService> logger)
    {
        _db = db;
        _paypal = paypal;
        _turns = turns;
        _logger = logger;
    }

    public Task<PaymentMethodView> SaveAsync(string userId, CardInput card, CancellationToken ct)
    {
        CardValidator.Validate(card);
        // One customer mapping per shopper, so saves by the same shopper take turns.
        return _turns.TakeAsync($"customer:{userId}", async () =>
        {
            var customer = await _db.PayPalCustomers.FirstOrDefaultAsync(c => c.UserId == userId, ct);
            // Saving another card is always a new act: no lookup in front of it.
            var vaulted = await _paypal.SaveCardAsync(MerchantCustomerId(userId), customer?.CustomerId, card, ct);

            if (customer == null && !string.IsNullOrEmpty(vaulted.CustomerId))
                _db.PayPalCustomers.Add(new PayPalCustomer { UserId = userId, CustomerId = vaulted.CustomerId });

            var method = new SavedPaymentMethod
            {
                UserId = userId,
                VaultId = vaulted.VaultId,
                Brand = vaulted.Brand,
                LastDigits = vaulted.LastDigits,
                Expiry = vaulted.Expiry
            };
            _db.SavedPaymentMethods.Add(method);
            await _db.SaveChangesAsync(ct);
            _logger.LogInformation("User {User} saved a {Brand} card ending {Last4} as {VaultId}", userId, method.Brand, method.LastDigits, method.VaultId);
            return ToView(method);
        }, ct);
    }

    public async Task<IReadOnlyList<PaymentMethodView>> ListAsync(string userId, CancellationToken ct) =>
        (await _db.SavedPaymentMethods.Where(m => m.UserId == userId).OrderBy(m => m.Id).ToListAsync(ct)).Select(ToView).ToList();

    public async Task DeleteAsync(string userId, string paymentMethodId, CancellationToken ct)
    {
        var method = await _db.SavedPaymentMethods.FirstOrDefaultAsync(m => m.UserId == userId && m.VaultId == paymentMethodId, ct)
            ?? throw PaymentException.NotFound("Payment method");
        try
        {
            await _paypal.DeleteSavedCardAsync(method.VaultId, ct);
        }
        catch (PayPalException ex) when (ex.ProviderStatus == 404)
        {
            // Already gone at PayPal: that is the state we wanted.
        }
        _db.SavedPaymentMethods.Remove(method);
        await _db.SaveChangesAsync(ct);
        _logger.LogInformation("User {User} removed saved card {VaultId}", userId, method.VaultId);
    }

    // A stable per-shopper reference that is not the login name.
    private static string MerchantCustomerId(string userId) =>
        "eshop-" + Convert.ToHexString(System.Security.Cryptography.SHA256.HashData(System.Text.Encoding.UTF8.GetBytes(userId))).ToLowerInvariant()[..24];

    private static PaymentMethodView ToView(SavedPaymentMethod m) =>
        new(m.VaultId, m.Brand, m.LastDigits, m.Expiry, $"{m.Brand} ending {m.LastDigits}" + (m.Expiry != null ? $" (exp {m.Expiry})" : ""), m.CreatedAt);
}
