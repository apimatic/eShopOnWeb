using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.EntityFrameworkCore;
using Microsoft.eShopWeb.ApplicationCore.Entities.PaymentAggregate;
using Microsoft.eShopWeb.Infrastructure.Data;
using Microsoft.eShopWeb.PublicApi.Errors;
using Microsoft.eShopWeb.PublicApi.PayPal;
using Microsoft.Extensions.Logging;
using PayPalServerSdk;
using PayPalServerSdk.Core;
using PayPalServerSdk.Core.ErrorResponse;
using PayPalServerSdk.Core.Exceptions;
using PayPalServerSdk.Errors;
using PayPalServerSdk.Models;
using PayPalServerSdk.Models.Enums;
using PayPalServerSdk.Requests.Vault;

namespace Microsoft.eShopWeb.PublicApi.Payments;

public interface ISavedCardService
{
    Task<PaymentMethodResponse> SaveAsync(string buyerId, SavePaymentMethodRequest request, CancellationToken cancellationToken);
    Task<List<PaymentMethodResponse>> ListAsync(string buyerId, CancellationToken cancellationToken);
    Task DeleteAsync(string buyerId, int paymentMethodId, CancellationToken cancellationToken);
}

public sealed class SavedCardService : ISavedCardService
{
    private static readonly RequestOptions NoRetry = new() { MaxRetries = 0 };
    private readonly CatalogContext _db;
    private readonly PayPalServerSdkClient _client;
    private readonly ILogger<SavedCardService> _logger;

    public SavedCardService(CatalogContext db, PayPalServerSdkClient client, ILogger<SavedCardService> logger)
    {
        _db = db;
        _client = client;
        _logger = logger;
    }

    public async Task<PaymentMethodResponse> SaveAsync(string buyerId, SavePaymentMethodRequest request, CancellationToken cancellationToken)
    {
        var normalized = CardInputNormalizer.Normalize(request.Card, request.GetFlatCard());
        var requestId = "esw-card-" + Guid.NewGuid().ToString("N");
        var body = new PaymentTokenRequest
        {
            PaymentSource = new PaymentTokenRequestPaymentSource
            {
                Card = new PaymentTokenRequestCard
                {
                    Name = normalized.Name,
                    Number = normalized.Number,
                    Expiry = normalized.Expiry,
                    SecurityCode = normalized.SecurityCode,
                    BillingAddress = new Address
                    {
                        AddressLine1 = normalized.BillingAddress.AddressLine1,
                        AddressLine2 = normalized.BillingAddress.AddressLine2,
                        AdminArea2 = normalized.BillingAddress.AdminArea2,
                        AdminArea1 = normalized.BillingAddress.AdminArea1,
                        PostalCode = normalized.BillingAddress.PostalCode,
                        CountryCode = normalized.BillingAddress.CountryCode
                    }
                }
            }
        };

        PaymentTokenResponse response;
        using var budget = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        budget.CancelAfter(TimeSpan.FromSeconds(60));
        try
        {
            response = await CreatePaymentTokenWithOneSettlementRetryAsync(body, requestId, budget.Token);
        }
        catch (ApiException<CreatePaymentTokenError> ex)
        {
            if (ex.Error.TryGetErrorPaymentMethodTokens(out var error))
            {
                throw PayPalErrorMapper.FromErrorPaymentMethodTokens("CreatePaymentToken", error, (int)ex.StatusCode);
            }
            if (ex.Error.TryGetRawError(out var raw))
            {
                throw PayPalErrorMapper.FromRaw("CreatePaymentToken", raw);
            }
            throw PayPalErrorMapper.FromErrorPaymentMethodTokens("CreatePaymentToken", new ErrorPaymentMethodTokens { Name = "error", Message = ex.Message, DebugId = "" }, (int)ex.StatusCode);
        }
        catch (SdkException ex)
        {
            throw PayPalErrorMapper.FromTransport("CreatePaymentToken", ex);
        }

        if (string.IsNullOrWhiteSpace(response.Id))
        {
            throw new AppProviderException("CreatePaymentToken succeeded but PayPal did not return a payment token id.", "missing_token_id", 502);
        }

        var card = response.PaymentSource?.Card;
        var method = new SavedPaymentMethod(
            buyerId,
            response.Id,
            card?.Brand?.Value ?? DetectBrand(normalized.Number),
            card?.LastDigits ?? normalized.Last4,
            card?.Expiry ?? normalized.Expiry,
            card?.Name ?? normalized.Name);
        _db.SavedPaymentMethods.Add(method);
        await _db.SaveChangesAsync(cancellationToken);

        _logger.LogInformation("Saved payment method {PaymentMethodId} for buyer {BuyerId} (brand {Brand}, last4 {Last4})",
            method.Id, buyerId, method.Brand, method.Last4);

        return Map(method);
    }

    private async Task<PaymentTokenResponse> CreatePaymentTokenWithOneSettlementRetryAsync(PaymentTokenRequest body, string requestId, CancellationToken ct)
    {
        try
        {
            return await _client.Vault.CreatePaymentToken(
                new CreatePaymentTokenRequest { Body = body, PayPalRequestId = requestId },
                NoRetry,
                ct);
        }
        catch (SdkException ex) when (PayPalErrorMapper.IsUnknownWriteFailure(ex))
        {
            try
            {
                return await _client.Vault.CreatePaymentToken(
                    new CreatePaymentTokenRequest { Body = body, PayPalRequestId = requestId },
                    NoRetry,
                    ct);
            }
            catch (ApiException<CreatePaymentTokenError>)
            {
                throw;
            }
            catch (Exception retryEx) when (retryEx is SdkException)
            {
                throw new AppUnknownOutcomeException("CreatePaymentToken outcome is unknown after a transport failure; the saved card was not recorded locally.");
            }
        }
    }

    public async Task<List<PaymentMethodResponse>> ListAsync(string buyerId, CancellationToken cancellationToken)
    {
        var methods = await _db.SavedPaymentMethods
            .AsNoTracking()
            .Where(m => m.BuyerId == buyerId)
            .OrderBy(m => m.Id)
            .ToListAsync(cancellationToken);
        return methods.Select(Map).ToList();
    }

    public async Task DeleteAsync(string buyerId, int paymentMethodId, CancellationToken cancellationToken)
    {
        var method = await _db.SavedPaymentMethods
            .FirstOrDefaultAsync(m => m.Id == paymentMethodId && m.BuyerId == buyerId, cancellationToken);
        if (method is null)
        {
            throw new AppNotFoundException("Saved payment method was not found.");
        }

        using var budget = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        budget.CancelAfter(TimeSpan.FromSeconds(60));
        try
        {
            await _client.Vault.DeletePaymentToken(
                new DeletePaymentTokenRequest { Id = method.PayPalPaymentTokenId },
                NoRetry,
                budget.Token);
        }
        catch (ApiException<DeletePaymentTokenError> ex)
        {
            if (ex.Error.TryGetErrorPaymentMethodTokens(out var error))
            {
                throw PayPalErrorMapper.FromErrorPaymentMethodTokens("DeletePaymentToken", error, (int)ex.StatusCode);
            }
            if (ex.Error.TryGetRawError(out var raw) && raw.StatusCode != System.Net.HttpStatusCode.NotFound)
            {
                throw PayPalErrorMapper.FromRaw("DeletePaymentToken", raw);
            }
        }
        catch (SdkException ex) when (PayPalErrorMapper.IsUnknownWriteFailure(ex))
        {
            var exists = await TokenExistsAsync(method.PayPalPaymentTokenId, budget.Token);
            if (exists)
            {
                throw new AppProviderException("DeletePaymentToken outcome is unknown; PayPal still reports the token as present.", "delete_token_unknown", 502);
            }
        }
        catch (SdkException ex)
        {
            throw PayPalErrorMapper.FromTransport("DeletePaymentToken", ex);
        }

        _db.SavedPaymentMethods.Remove(method);
        await _db.SaveChangesAsync(cancellationToken);
        _logger.LogInformation("Deleted payment method {PaymentMethodId} for buyer {BuyerId}", method.Id, buyerId);
    }

    private async Task<bool> TokenExistsAsync(string tokenId, CancellationToken ct)
    {
        try
        {
            await _client.Vault.GetPaymentToken(new GetPaymentTokenRequest { Id = tokenId }, NoRetry, ct);
            return true;
        }
        catch (ApiException<GetPaymentTokenError> ex)
        {
            if ((int)ex.StatusCode == (int)System.Net.HttpStatusCode.NotFound)
            {
                return false;
            }
            if (ex.Error.TryGetErrorPaymentMethodTokens(out var error))
            {
                throw PayPalErrorMapper.FromErrorPaymentMethodTokens("GetPaymentToken", error, (int)ex.StatusCode);
            }
            if (ex.Error.TryGetRawError(out var raw))
            {
                throw PayPalErrorMapper.FromRaw("GetPaymentToken", raw);
            }
            throw PayPalErrorMapper.FromTransport("GetPaymentToken", ex);
        }
        catch (ApiException<RawError> ex)
        {
            if (ex.Error.StatusCode == System.Net.HttpStatusCode.NotFound)
            {
                return false;
            }
            throw PayPalErrorMapper.FromRaw("GetPaymentToken", ex.Error);
        }
        catch (SdkException ex)
        {
            throw PayPalErrorMapper.FromTransport("GetPaymentToken", ex);
        }
    }

    private static PaymentMethodResponse Map(SavedPaymentMethod method) => new()
    {
        PaymentMethodId = method.Id,
        Brand = method.Brand,
        Last4 = method.Last4,
        Expiry = method.Expiry,
        CardholderName = method.CardholderName,
        CreatedAt = method.CreatedAt
    };

    private static string DetectBrand(string number)
    {
        if (number.StartsWith('4')) return CardBrand.Visa.Value;
        if (number.StartsWith("34") || number.StartsWith("37")) return CardBrand.Amex.Value;
        if (number.StartsWith("6011") || number.StartsWith("65")) return CardBrand.Discover.Value;
        if (number.Length >= 2 && int.TryParse(number[..2], out var prefix) && prefix is >= 51 and <= 55) return CardBrand.Mastercard.Value;
        if (number.Length >= 4 && int.TryParse(number[..4], out var prefix4) && prefix4 is >= 2221 and <= 2720) return CardBrand.Mastercard.Value;
        return CardBrand.Unknown.Value;
    }
}
