using System;
using System.Collections.Generic;
using System.Linq;
using System.Security.Cryptography;
using System.Text;
using System.Text.RegularExpressions;
using System.Threading.Tasks;
using Microsoft.EntityFrameworkCore;
using Microsoft.eShopWeb.ApplicationCore.Entities.PaymentAggregate;
using Microsoft.eShopWeb.Infrastructure.Data;
using Microsoft.Extensions.Logging;
using PayPalServerSdk;
using PayPalServerSdk.Models;
using PayPalServerSdk.Models.Enums;
using PayPalServerSdk.Requests.Vault;

namespace Microsoft.eShopWeb.PublicApi.Payments;

public record CardInput(string? Number, string? Expiry, string? SecurityCode, string? Name);

public record SavedCardDto(int PaymentMethodId, string? Brand, string? Last4, string? Expiry, string Description);

public class SavedCardService
{
    private static readonly Regex ExpiryPattern = new(@"^\d{4}-(0[1-9]|1[0-2])$", RegexOptions.Compiled);
    private readonly CatalogContext _db;
    private readonly PayPalServerSdkClient _paypal;
    private readonly PayPalSettings _settings;
    private readonly KeyedTurns _turns;
    private readonly ILogger<SavedCardService> _logger;

    public SavedCardService(CatalogContext db, PayPalServerSdkClient paypal, PayPalSettings settings, KeyedTurns turns, ILogger<SavedCardService> logger)
    {
        _db = db; _paypal = paypal; _settings = settings; _turns = turns; _logger = logger;
    }

    public static void ValidateCard(CardInput? card)
    {
        if (card is null) throw new PaymentException(400, "Card details are required.");
        var digits = card.Number?.Replace(" ", "").Replace("-", "") ?? "";
        if (digits.Length is < 12 or > 19 || !digits.All(char.IsDigit))
            throw new PaymentException(400, "Card number is invalid.");
        if (card.Expiry is null || !ExpiryPattern.IsMatch(card.Expiry))
            throw new PaymentException(400, "Card expiry must be formatted YYYY-MM.");
        if (card.SecurityCode is { Length: > 0 } cvc && (cvc.Length is < 3 or > 4 || !cvc.All(char.IsDigit)))
            throw new PaymentException(400, "Security code is invalid.");
    }

    public static string Normalize(string number) => number.Replace(" ", "").Replace("-", "");

    private static SavedCardDto ToDto(SavedPaymentMethod m) =>
        new(m.Id, m.Brand, m.Last4, m.Expiry, $"{m.Brand ?? "Card"} ending in {m.Last4} (exp {m.Expiry})");

    public async Task<List<SavedCardDto>> ListAsync(string buyer)
    {
        var rows = await _db.SavedPaymentMethods.AsNoTracking().Where(m => m.BuyerId == buyer).OrderBy(m => m.Id).ToListAsync();
        return rows.Select(ToDto).ToList();
    }

    public async Task<SavedPaymentMethod> GetOwnedAsync(string buyer, int id) =>
        await _db.SavedPaymentMethods.FirstOrDefaultAsync(m => m.Id == id && m.BuyerId == buyer)
        ?? throw new PaymentException(404, "Saved card not found.");

    public Task<SavedCardDto> SaveAsync(string buyer, CardInput input)
    {
        ValidateCard(input);
        return _turns.RunAsync("vault-" + buyer, async () =>
        {
            var profile = await _db.ShopperVaultProfiles.FirstOrDefaultAsync(p => p.BuyerId == buyer);
            if (profile is null)
            {
                profile = new ShopperVaultProfile { BuyerId = buyer };
                _db.ShopperVaultProfiles.Add(profile);
                await _db.SaveChangesAsync();
            }

            // Deterministic request id: the shopper + the card they asked to save (+ generation so a re-save after
            // delete is a new vaulting). Keyed digest; neither the number nor a digest of it is stored or logged.
            var keyMaterial = $"{buyer}|{Normalize(input.Number!)}|{input.Expiry}|{profile.Generation}|{profile.KeySalt}";
            using var hmac = new HMACSHA256(Encoding.UTF8.GetBytes(_settings.ClientSecret!));
            var setupKey = "eshop-sv-" + Convert.ToHexString(hmac.ComputeHash(Encoding.UTF8.GetBytes(keyMaterial))).ToLowerInvariant();

            var customer = profile.PayPalCustomerId is { Length: > 0 } cid
                ? new Customer { Id = cid }
                : new Customer { MerchantCustomerId = Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(buyer))).ToLowerInvariant()[..40] };

            var setup = await PayPalCall.RunAsync(_logger, "CreateSetupToken", true, ct => _paypal.Vault.CreateSetupToken(
                new CreateSetupTokenRequest
                {
                    PayPalRequestId = setupKey,
                    Body = new SetupTokenRequest
                    {
                        Customer = customer,
                        PaymentSource = new SetupTokenRequestPaymentSource
                        {
                            Card = new SetupTokenRequestCard
                            {
                                Number = Normalize(input.Number!),
                                Expiry = input.Expiry,
                                SecurityCode = string.IsNullOrEmpty(input.SecurityCode) ? null : input.SecurityCode,
                                Name = string.IsNullOrWhiteSpace(input.Name) ? null : input.Name,
                            },
                        },
                    },
                }, cancellationToken: ct));

            if (setup.Status is { } st && st == PaymentTokenStatus.PayerActionRequired)
                throw new PaymentException(422, "PayPal requires the shopper to approve this card in a browser (PAYER_ACTION_REQUIRED); this API does not support an approval round-trip.", "PAYER_ACTION_REQUIRED");
            if (string.IsNullOrEmpty(setup.Id))
                throw new PaymentException(502, "PayPal returned no setup token.");

            var token = await PayPalCall.RunAsync(_logger, "CreatePaymentToken", true, ct => _paypal.Vault.CreatePaymentToken(
                new CreatePaymentTokenRequest
                {
                    PayPalRequestId = "eshop-pt-" + setup.Id,
                    Body = new PaymentTokenRequest
                    {
                        PaymentSource = new PaymentTokenRequestPaymentSource
                        {
                            Token = new VaultTokenRequest { Id = setup.Id, Type = VaultTokenRequestType.SetupToken },
                        },
                    },
                }, cancellationToken: ct));


            var existing = await _db.SavedPaymentMethods.FirstOrDefaultAsync(m => m.BuyerId == buyer && m.PayPalTokenId == token.Id);
            if (existing is not null) return ToDto(existing);   // a repeat of the same save: same card, same success

            var card = token.PaymentSource?.Card;
            var row = new SavedPaymentMethod
            {
                BuyerId = buyer,
                PayPalTokenId = token.Id!,
                Brand = card?.Brand?.ToString() ?? setup.PaymentSource?.Card?.Brand?.ToString(),
                Last4 = card?.LastDigits ?? setup.PaymentSource?.Card?.LastDigits ?? Normalize(input.Number!)[^4..],
                Expiry = card?.Expiry ?? input.Expiry,
            };
            _db.SavedPaymentMethods.Add(row);
            if (token.Customer?.Id is { Length: > 0 } newCid && profile.PayPalCustomerId != newCid)
                profile.PayPalCustomerId = newCid;
            await _db.SaveChangesAsync();
            _logger.LogInformation("Saved card {PaymentMethodId} for buyer (PayPal token {TokenId})", row.Id, row.PayPalTokenId);
            return ToDto(row);
        });
    }

    public Task DeleteAsync(string buyer, int id) => _turns.RunAsync("vault-" + buyer, async () =>
    {
        var row = await GetOwnedAsync(buyer, id);
        try
        {
            await PayPalCall.RunAsync(_logger, "DeletePaymentToken", true, async ct =>
            {
                await _paypal.Vault.DeletePaymentToken(new DeletePaymentTokenRequest { Id = row.PayPalTokenId }, cancellationToken: ct);
                return true;
            });
        }
        catch (PaymentException ex) when (ex.StatusCode == 404)
        {
            // already gone at PayPal: the delete is done
        }
        _db.SavedPaymentMethods.Remove(row);
        var profile = await _db.ShopperVaultProfiles.FirstOrDefaultAsync(p => p.BuyerId == buyer);
        if (profile is not null) profile.Generation++;
        await _db.SaveChangesAsync();
        return true;
    });
}
