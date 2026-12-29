using System;
using System.Collections.Generic;
using System.Linq;
using System.Text.RegularExpressions;
using System.Threading.Tasks;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Logging;
using Microsoft.eShopWeb.ApplicationCore.Entities.OrderAggregate;
using PP = PayPalServerSdk.Models;
using PPE = PayPalServerSdk.Models.Enums;

namespace Microsoft.eShopWeb.PublicApi.Payments;

public partial class PaymentService
{
    // ================================================================================================ saved cards

    public async Task<PaymentMethodDto> SaveCardAsync(string buyerId, CardInput input)
    {
        var card = ValidateCard(input);
        var setupCard = new PP.SetupTokenRequestCard
        {
            Name = card.Name, Number = card.Number, Expiry = card.Expiry, SecurityCode = card.SecurityCode,
            BillingAddress = card.BillingAddress
        };
        var last4 = card.Number![^4..];

        using var _ = await _locks.AcquireAsync($"buyer:{buyerId}");

        // The same card saved twice is still one saved card (a double-click must not vault it twice).
        var dup = await _db.SavedPaymentMethods.AsNoTracking()
            .FirstOrDefaultAsync(c => c.BuyerId == buyerId && c.LastDigits == last4 && c.Expiry == card.Expiry);
        if (dup is not null) return ToDto(dup);

        var customer = await _db.PaymentCustomers.FirstOrDefaultAsync(c => c.BuyerId == buyerId);
        var setup = await _paypal.CreateSetupToken(setupCard, customer?.PayPalCustomerId, MerchantCustomerId(buyerId));
        if (setup.Status == PPE.PaymentTokenStatus.PayerActionRequired)
            throw new PaymentException(409, "payer_action_required",
                "PayPal requires the shopper to approve saving this card in a browser (payer action); that flow is not supported by this API.");

        var token = await _paypal.CreatePaymentToken(setup.Id!);
        var customerId = token.Customer?.Id ?? setup.Customer?.Id;
        if (string.IsNullOrEmpty(token.Id))
            throw new PaymentException(502, "paypal_unreadable_response", "PayPal saved the card but returned no token id.", outcomeUnknown: true);
        if (!string.IsNullOrEmpty(customerId))
        {
            if (customer is null) _db.PaymentCustomers.Add(new PaymentCustomer { BuyerId = buyerId, PayPalCustomerId = customerId });
            else customer.PayPalCustomerId = customerId;
        }
        var saved = new SavedPaymentMethod
        {
            BuyerId = buyerId,
            PayPalTokenId = token.Id,
            // Only the masked description PayPal returns; fall back to what the shopper typed (last 4 / expiry), never the number.
            Brand = token.PaymentSource?.Card?.Brand?.Value ?? setup.PaymentSource?.Card?.Brand?.Value,
            LastDigits = token.PaymentSource?.Card?.LastDigits ?? last4,
            Expiry = token.PaymentSource?.Card?.Expiry ?? card.Expiry,
            CardholderName = token.PaymentSource?.Card?.Name ?? card.Name
        };
        _db.SavedPaymentMethods.Add(saved);
        await _db.SaveChangesAsync();
        _logger.LogInformation("Saved card {PaymentMethodId} for {Buyer}", token.Id, buyerId);
        return ToDto(saved);
    }

    public async Task<PaymentMethodListDto> ListCardsAsync(string buyerId)
    {
        var cards = await _db.SavedPaymentMethods.AsNoTracking().Where(c => c.BuyerId == buyerId).OrderBy(c => c.Id).ToListAsync();
        return new PaymentMethodListDto(cards.Select(ToDto).ToList(), false, cards.Count);
    }

    public async Task DeleteCardAsync(string buyerId, string paymentMethodId)
    {
        using var _ = await _locks.AcquireAsync($"buyer:{buyerId}");
        var card = await _db.SavedPaymentMethods.FirstOrDefaultAsync(c => c.BuyerId == buyerId && c.PayPalTokenId == paymentMethodId)
            ?? throw PaymentException.NotFound("Saved card");
        try
        {
            await _paypal.DeletePaymentToken(paymentMethodId);
        }
        catch (PaymentException ex) when (ex.Code == "paypal_not_found")
        {
            // Already gone at PayPal: removing our record is the whole job.
        }
        _db.SavedPaymentMethods.Remove(card);
        await _db.SaveChangesAsync();
        _logger.LogInformation("Deleted saved card {PaymentMethodId} for {Buyer}", paymentMethodId, buyerId);
    }

    /// <summary>A saved card is usable only when it is one this shopper saved.</summary>
    private async Task RequireOwnedSavedCard(string buyerId, string paymentMethodId)
    {
        if (!await _db.SavedPaymentMethods.AnyAsync(c => c.BuyerId == buyerId && c.PayPalTokenId == paymentMethodId))
            throw PaymentException.NotFound("Saved card");
    }

    private static PaymentMethodDto ToDto(SavedPaymentMethod c) => new(c.PayPalTokenId, c.Brand, c.LastDigits, c.Expiry, c.CardholderName);

    /// <summary>
    /// A fresh, unguessable merchant customer reference: the PayPal customer must belong to exactly one shopper of
    /// this deployment, so it is never derived from the user name (two deployments on one PayPal account would share cards).
    /// </summary>
    private static string MerchantCustomerId(string buyerId) => "eshop_" + Guid.NewGuid().ToString("N")[..24];

    // ================================================================================================ card input

    private record ValidCard(string? Name, string? Number, string? Expiry, string? SecurityCode, PP.Address BillingAddress);

    private static ValidCard ValidateCard(CardInput c)
    {
        var number = Regex.Replace(c.Number ?? string.Empty, @"[\s-]", "");
        if (!Regex.IsMatch(number, @"^\d{13,19}$")) throw new PaymentException(400, "invalid_card", "Card number must be 13-19 digits.");
        var code = (c.SecurityCode ?? string.Empty).Trim();
        if (!Regex.IsMatch(code, @"^\d{3,4}$")) throw new PaymentException(400, "invalid_card", "Security code must be 3 or 4 digits.");
        if (string.IsNullOrWhiteSpace(c.Name)) throw new PaymentException(400, "invalid_card", "Cardholder name is required.");
        var b = c.BillingAddress;
        if (b is null || string.IsNullOrWhiteSpace(b.CountryCode) || b.CountryCode.Trim().Length != 2)
            throw new PaymentException(400, "invalid_card", "billingAddress.countryCode (2 letters) is required.");
        return new ValidCard(c.Name.Trim(), number, NormalizeExpiry(c.Expiry), code, new PP.Address
        {
            CountryCode = b.CountryCode.Trim().ToUpperInvariant(),
            AddressLine1 = b.AddressLine1, AddressLine2 = b.AddressLine2, AdminArea2 = b.City, AdminArea1 = b.State, PostalCode = b.PostalCode
        });
    }

    private static PP.CardRequest BuildCard(CardInput c)
    {
        var v = ValidateCard(c);
        return new PP.CardRequest { Name = v.Name, Number = v.Number, Expiry = v.Expiry, SecurityCode = v.SecurityCode, BillingAddress = v.BillingAddress };
    }

    /// <summary>Accepts YYYY-MM, MM/YY, MM/YYYY and returns YYYY-MM.</summary>
    private static string NormalizeExpiry(string? e)
    {
        e = (e ?? string.Empty).Trim();
        Match m;
        if ((m = Regex.Match(e, @"^(\d{4})-(\d{2})$")).Success) return Check(m.Groups[1].Value, m.Groups[2].Value);
        if ((m = Regex.Match(e, @"^(\d{2})\s*/\s*(\d{4})$")).Success) return Check(m.Groups[2].Value, m.Groups[1].Value);
        if ((m = Regex.Match(e, @"^(\d{2})\s*/\s*(\d{2})$")).Success) return Check("20" + m.Groups[2].Value, m.Groups[1].Value);
        throw new PaymentException(400, "invalid_card", "Expiry must be YYYY-MM, MM/YY or MM/YYYY.");

        static string Check(string year, string month)
        {
            var mo = int.Parse(month);
            if (mo is < 1 or > 12) throw new PaymentException(400, "invalid_card", "Expiry month is invalid.");
            return $"{year}-{month}";
        }
    }
}
