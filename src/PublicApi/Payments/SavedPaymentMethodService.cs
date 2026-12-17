using System;
using System.Collections.Generic;
using System.Linq;
using System.Net;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.EntityFrameworkCore;
using Microsoft.eShopWeb.ApplicationCore.Entities.PaymentAggregate;
using Microsoft.eShopWeb.Infrastructure.Data;
using Microsoft.Extensions.Logging;

namespace Microsoft.eShopWeb.PublicApi.Payments;

public sealed class SavedPaymentMethodService
{
    private readonly CatalogContext _db;
    private readonly PayPalPaymentGateway _gateway;
    private readonly PaymentOperationGate _gate;
    private readonly ILogger<SavedPaymentMethodService> _logger;

    public SavedPaymentMethodService(
        CatalogContext db,
        PayPalPaymentGateway gateway,
        PaymentOperationGate gate,
        ILogger<SavedPaymentMethodService> logger)
    {
        _db = db;
        _gateway = gateway;
        _gate = gate;
        _logger = logger;
    }

    public async Task<SavedPaymentMethodResponse> SaveAsync(
        string ownerId,
        SavePaymentMethodRequest request,
        string? headerIdempotencyKey,
        CancellationToken cancellationToken)
    {
        var card = request.Card;
        var details = new PayPalCardDetails(
            card?.ResolvedNumber ?? request.CardNumber ?? request.Number ?? string.Empty,
            card?.ResolvedExpiry ?? request.Expiry ?? request.ExpiryDate ?? string.Empty,
            card?.ResolvedSecurityCode ?? request.SecurityCode ?? request.Cvv ?? request.Cvc ?? string.Empty,
            card?.ResolvedName ?? request.CardholderName ?? request.Name,
            OrderPaymentService.ToBillingAddress(card?.BillingAddress ?? request.BillingAddress));

        if (string.IsNullOrWhiteSpace(details.Number)
            || string.IsNullOrWhiteSpace(details.Expiry)
            || string.IsNullOrWhiteSpace(details.SecurityCode))
        {
            throw PaymentApiException.BadRequest("Card number, expiry and securityCode are required to save a card.");
        }

        var idempotencyKey = headerIdempotencyKey?.Trim();
        string? claimId = null;
        if (!string.IsNullOrWhiteSpace(idempotencyKey))
        {
            claimId = $"savecard:{ownerId}:{idempotencyKey}";
            if (!await TryClaimAsync(claimId, "savecard", cancellationToken))
            {
                var claim = await _db.PaymentOperationClaims.AsNoTracking().FirstOrDefaultAsync(c => c.Id == claimId, cancellationToken);
                if (claim is not null
                    && int.TryParse(claim.ResultReference, out var existingId)
                    && await _db.SavedPaymentMethods.AsNoTracking().AnyAsync(p => p.Id == existingId && p.OwnerId == ownerId, cancellationToken))
                {
                    var existing = await _db.SavedPaymentMethods.AsNoTracking().FirstAsync(p => p.Id == existingId, cancellationToken);
                    return Map(existing);
                }
                throw PaymentApiException.Conflict("Saving this card is already in progress for this idempotency key.");
            }
        }

        var attemptId = string.IsNullOrWhiteSpace(idempotencyKey)
            ? Guid.NewGuid().ToString("N")
            : StableHash(idempotencyKey, 32);
        var setupRequestId = $"setup-{attemptId}";
        var tokenRequestId = $"token-{attemptId}";

        try
        {
            PayPalSavedCardResult saved;
            try
            {
                saved = await _gateway.SaveCardAsync(ownerId, details, setupRequestId, tokenRequestId, cancellationToken);
            }
            catch (PayPalOperationException ex) when (ex.IsUnknownOutcome)
            {
                saved = await _gateway.SaveCardAsync(ownerId, details, setupRequestId, tokenRequestId, cancellationToken);
            }

            var entity = new SavedPaymentMethod(
                ownerId,
                saved.TokenId,
                saved.Brand,
                saved.Last4,
                saved.Expiry,
                saved.CardholderName ?? details.CardholderName);
            _db.SavedPaymentMethods.Add(entity);
            if (claimId is not null)
            {
                var claim = await _db.PaymentOperationClaims.FirstOrDefaultAsync(c => c.Id == claimId, cancellationToken);
                if (claim is not null)
                {
                    claim.Status = "Completed";
                    claim.UpdatedAt = DateTimeOffset.UtcNow;
                }
            }
            await _db.SaveChangesAsync(cancellationToken);

            if (claimId is not null)
            {
                var claim = await _db.PaymentOperationClaims.FirstOrDefaultAsync(c => c.Id == claimId, cancellationToken);
                if (claim is not null)
                {
                    claim.ResultReference = entity.Id.ToString();
                    await _db.SaveChangesAsync(cancellationToken);
                }
            }

            _logger.LogInformation("Saved card {PaymentMethodId} for {OwnerId}: {Brand} ending {Last4}.",
                entity.Id, ownerId, entity.Brand ?? "unknown", entity.Last4 ?? "****");
            return Map(entity);
        }
        catch (PayPalOperationException ex) when (ex.IsUnknownOutcome)
        {
            if (claimId is not null)
            {
                await MarkClaimUnknownAsync(claimId, cancellationToken);
            }
            throw new PaymentApiException((int)HttpStatusCode.BadGateway,
                "PayPal did not confirm whether the card was saved. Retry or reconcile before trying again.",
                ex.DebugId);
        }
        catch (PayPalOperationException ex)
        {
            if (claimId is not null)
            {
                await ReleaseClaimAsync(claimId, cancellationToken);
            }
            if (ex.RequiresBrowserApproval)
            {
                throw PaymentApiException.Unprocessable(ex.Message, ex.DebugId);
            }
            if (ex.ProviderStatusCode is { } providerStatus)
            {
                var code = (int)providerStatus;
                if (code is 400 or 404 or 409 or 422)
                {
                    throw new PaymentApiException(code, ex.Message, ex.DebugId);
                }
            }
            throw new PaymentApiException((int)HttpStatusCode.BadGateway,
                $"PayPal could not save the card: {ex.Message}",
                ex.DebugId);
        }
    }

    public async Task<SavedPaymentMethodListResponse> ListAsync(string ownerId, CancellationToken cancellationToken)
    {
        var methods = await _db.SavedPaymentMethods
            .AsNoTracking()
            .Where(p => p.OwnerId == ownerId)
            .OrderBy(p => p.CreatedAt)
            .ToListAsync(cancellationToken);

        return new SavedPaymentMethodListResponse
        {
            PaymentMethods = methods.Select(Map).ToList()
        };
    }

    public async Task<SavedPaymentMethodResponse> DeleteAsync(string ownerId, int paymentMethodId, CancellationToken cancellationToken)
    {
        using var gate = await _gate.AcquireAsync($"payment-method:{paymentMethodId}", cancellationToken);
        var method = await _db.SavedPaymentMethods.FirstOrDefaultAsync(
            p => p.Id == paymentMethodId && p.OwnerId == ownerId,
            cancellationToken);
        if (method is null)
        {
            throw PaymentApiException.NotFound($"Saved payment method {paymentMethodId} was not found.");
        }

        var response = Map(method);
        var tokenId = method.PayPalTokenId;
        _db.SavedPaymentMethods.Remove(method);
        await _db.SaveChangesAsync(cancellationToken);

        try
        {
            await _gateway.DeletePaymentTokenAsync(tokenId, cancellationToken);
        }
        catch (PayPalOperationException ex) when (ex.IsUnknownOutcome)
        {
            try
            {
                if (await _gateway.PaymentTokenExistsAsync(tokenId, cancellationToken))
                {
                    await _gateway.DeletePaymentTokenAsync(tokenId, cancellationToken);
                }
            }
            catch (PayPalOperationException settleEx)
            {
                _logger.LogWarning(settleEx, "Local saved card {PaymentMethodId} removed, but PayPal token deletion did not confirm.", paymentMethodId);
            }
        }
        catch (PayPalOperationException ex)
        {
            _logger.LogWarning(ex, "Local saved card {PaymentMethodId} removed, but PayPal token deletion did not confirm.", paymentMethodId);
        }

        return response;
    }

    private static SavedPaymentMethodResponse Map(SavedPaymentMethod method)
    {
        return new SavedPaymentMethodResponse
        {
            PaymentMethodId = method.Id,
            Brand = method.Brand,
            Last4 = method.Last4,
            Expiry = method.Expiry,
            CardholderName = method.CardholderName,
            CreatedAt = method.CreatedAt
        };
    }

    private async Task<bool> TryClaimAsync(string claimId, string operation, CancellationToken cancellationToken)
    {
        var claim = new PaymentOperationClaim(claimId, operation, "InProgress", DateTimeOffset.UtcNow);
        _db.PaymentOperationClaims.Add(claim);
        try
        {
            await _db.SaveChangesAsync(cancellationToken);
            return true;
        }
        catch (Exception ex) when (ex is DbUpdateException or InvalidOperationException or ArgumentException)
        {
            _db.Entry(claim).State = EntityState.Detached;
            return false;
        }
    }

    private async Task MarkClaimUnknownAsync(string claimId, CancellationToken cancellationToken)
    {
        var claim = await _db.PaymentOperationClaims.FirstOrDefaultAsync(c => c.Id == claimId, cancellationToken);
        if (claim is not null)
        {
            claim.Status = "Unknown";
            claim.UpdatedAt = DateTimeOffset.UtcNow;
            await _db.SaveChangesAsync(cancellationToken);
        }
    }

    private async Task ReleaseClaimAsync(string claimId, CancellationToken cancellationToken)
    {
        var claim = await _db.PaymentOperationClaims.FirstOrDefaultAsync(c => c.Id == claimId, cancellationToken);
        if (claim is not null)
        {
            _db.PaymentOperationClaims.Remove(claim);
            await _db.SaveChangesAsync(cancellationToken);
        }
    }

    private static string StableHash(string value, int length)
    {
        using var sha = System.Security.Cryptography.SHA256.Create();
        var bytes = sha.ComputeHash(System.Text.Encoding.UTF8.GetBytes(value));
        var hex = Convert.ToHexString(bytes).ToLowerInvariant();
        return hex[..Math.Min(length, hex.Length)];
    }
}
