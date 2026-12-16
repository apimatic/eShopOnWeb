using System;
using System.Collections.Generic;
using System.Linq;
using System.Security.Claims;
using System.Text.Json.Serialization;
using System.Threading.Tasks;
using Microsoft.AspNetCore.Http;
using Microsoft.eShopWeb.ApplicationCore.Payments;
using Microsoft.eShopWeb.PublicApi;

namespace Microsoft.eShopWeb.PublicApi.Payments;

public class CreateOrderRequest : BaseRequest
{
    public List<CreateOrderItemRequest> Items { get; set; } = new();
    public List<CreateOrderItemRequest>? OrderItems { get; set; }
    public AddressRequest? ShippingAddress { get; set; }
}

public class CreateOrderItemRequest
{
    public int CatalogItemId { get; set; }
    public int? Id { get; set; }
    public int? ProductId { get; set; }
    public int Quantity { get; set; }
}

public class AddressRequest
{
    public string? Street { get; set; }
    public string? AddressLine1 { get; set; }
    public string? Line1 { get; set; }
    public string? Line2 { get; set; }
    public string? AddressLine2 { get; set; }
    public string? City { get; set; }
    public string? AdminArea2 { get; set; }
    public string? State { get; set; }
    public string? AdminArea1 { get; set; }
    public string? Country { get; set; }
    public string? CountryCode { get; set; }
    public string? ZipCode { get; set; }
    public string? Zip { get; set; }
    public string? PostalCode { get; set; }
}

public class CardRequest
{
    public string? Name { get; set; }
    public string? CardholderName { get; set; }
    public string? Number { get; set; }
    public string? CardNumber { get; set; }
    public string? Expiry { get; set; }
    public string? ExpiryDate { get; set; }
    public string? Expiration { get; set; }
    public string? SecurityCode { get; set; }
    public string? Cvc { get; set; }
    public string? Cvv { get; set; }
    public AddressRequest? BillingAddress { get; set; }
}

public class PayOrderRequest : BaseRequest
{
    public int? PaymentMethodId { get; set; }
    public int? SavedPaymentMethodId { get; set; }
    public CardRequest? Card { get; set; }
    public CardRequest? CardDetails { get; set; }
    public string? Name { get; set; }
    public string? CardholderName { get; set; }
    public string? Number { get; set; }
    public string? CardNumber { get; set; }
    public string? Expiry { get; set; }
    public string? ExpiryDate { get; set; }
    public string? Expiration { get; set; }
    public string? SecurityCode { get; set; }
    public string? Cvc { get; set; }
    public string? Cvv { get; set; }
    public AddressRequest? BillingAddress { get; set; }
    public int? OrderId { get; set; }
}

public class RefundOrderRequest : BaseRequest
{
    public decimal? Amount { get; set; }
    public string? IdempotencyKey { get; set; }
    [JsonPropertyName("idempotency_key")]
    public string? IdempotencyKeySnakeCase { get; set; }
    public string? Reason { get; set; }
    public string? Note { get; set; }
    public int? OrderId { get; set; }
}

public class SavePaymentMethodRequest : BaseRequest
{
    public CardRequest? Card { get; set; }
    public CardRequest? CardDetails { get; set; }
    public string? Name { get; set; }
    public string? CardholderName { get; set; }
    public string? Number { get; set; }
    public string? CardNumber { get; set; }
    public string? Expiry { get; set; }
    public string? ExpiryDate { get; set; }
    public string? Expiration { get; set; }
    public string? SecurityCode { get; set; }
    public string? Cvc { get; set; }
    public string? Cvv { get; set; }
    public AddressRequest? BillingAddress { get; set; }
    public string? Label { get; set; }
    public string? Alias { get; set; }
}

public class ReconciliationRequest : BaseRequest
{
    public string? From { get; set; }
    public string? To { get; set; }
}

public class DeletePaymentMethodRequest : BaseRequest
{
    public int PaymentMethodId { get; set; }
}

public class MyOrdersRequest : BaseRequest
{
}

public static class PaymentRequestMapper
{
    public static string GetBuyerId(HttpContext context)
    {
        var user = context.User;
        var name = user?.Identity?.Name;
        if (string.IsNullOrWhiteSpace(name))
        {
            name = user?.FindFirst(ClaimTypes.Name)?.Value;
        }
        if (string.IsNullOrWhiteSpace(name))
        {
            name = user?.FindFirst("unique_name")?.Value;
        }
        if (string.IsNullOrWhiteSpace(name))
        {
            throw new PaymentOperationException(401, "UNAUTHENTICATED", "A valid bearer token is required.");
        }
        return name!;
    }

    public static CreateOrderInput ToCreateOrderInput(CreateOrderRequest request)
    {
        var sourceItems = request.Items is { Count: > 0 } ? request.Items : (request.OrderItems ?? new List<CreateOrderItemRequest>());
        var items = sourceItems.Select(i => new CreateOrderItemInput(i.CatalogItemId > 0 ? i.CatalogItemId : (i.Id ?? i.ProductId ?? 0), i.Quantity)).ToList();
        return new CreateOrderInput(items, ToShippingAddress(request.ShippingAddress));
    }

    public static PayOrderInput ToPayOrderInput(PayOrderRequest request)
    {
        CardInput? card = null;
        var cardRequest = request.Card ?? request.CardDetails;
        if (cardRequest is not null)
        {
            card = ToCardInput(cardRequest);
        }
        else if (HasTopLevelCard(request.Name, request.CardholderName, request.Number, request.CardNumber, request.Expiry, request.ExpiryDate, request.Expiration, request.SecurityCode, request.Cvc, request.Cvv, request.BillingAddress))
        {
            card = ToCardInput(new CardRequest
            {
                Name = request.Name,
                CardholderName = request.CardholderName,
                Number = request.Number,
                CardNumber = request.CardNumber,
                Expiry = request.Expiry,
                ExpiryDate = request.ExpiryDate,
                Expiration = request.Expiration,
                SecurityCode = request.SecurityCode,
                Cvc = request.Cvc,
                Cvv = request.Cvv,
                BillingAddress = request.BillingAddress
            });
        }
        return new PayOrderInput(request.PaymentMethodId ?? request.SavedPaymentMethodId, card);
    }

    public static SaveCardInput ToSaveCardInput(SavePaymentMethodRequest request)
    {
        CardRequest cardRequest;
        var requestCard = request.Card ?? request.CardDetails;
        if (requestCard is not null)
        {
            cardRequest = requestCard;
        }
        else
        {
            cardRequest = new CardRequest
            {
                Name = request.Name,
                CardholderName = request.CardholderName,
                Number = request.Number,
                CardNumber = request.CardNumber,
                Expiry = request.Expiry,
                ExpiryDate = request.ExpiryDate,
                Expiration = request.Expiration,
                SecurityCode = request.SecurityCode,
                Cvc = request.Cvc,
                Cvv = request.Cvv,
                BillingAddress = request.BillingAddress
            };
        }
        return new SaveCardInput(ToCardInput(cardRequest), request.Label ?? request.Alias);
    }

    public static RefundInput ToRefundInput(RefundOrderRequest request, HttpContext context)
    {
        var key = request.IdempotencyKey ?? request.IdempotencyKeySnakeCase;
        if (string.IsNullOrWhiteSpace(key))
        {
            key = context.Request.Headers["Idempotency-Key"].FirstOrDefault();
        }
        if (string.IsNullOrWhiteSpace(key))
        {
            key = context.Request.Headers["X-Idempotency-Key"].FirstOrDefault();
        }
        return new RefundInput(request.Amount, key, request.Reason ?? request.Note);
    }

    private static CardInput ToCardInput(CardRequest card)
    {
        var name = FirstNonEmpty(card.Name, card.CardholderName) ?? string.Empty;
        var number = FirstNonEmpty(card.Number, card.CardNumber) ?? string.Empty;
        var expiry = FirstNonEmpty(card.Expiry, card.ExpiryDate, card.Expiration) ?? string.Empty;
        var securityCode = FirstNonEmpty(card.SecurityCode, card.Cvc, card.Cvv) ?? string.Empty;
        BillingAddressInput? billing = null;
        if (card.BillingAddress is not null)
        {
            var b = card.BillingAddress;
            billing = new BillingAddressInput(
                FirstNonEmpty(b.Street, b.AddressLine1, b.Line1),
                FirstNonEmpty(b.Line2, b.AddressLine2),
                FirstNonEmpty(b.City, b.AdminArea2),
                FirstNonEmpty(b.State, b.AdminArea1),
                FirstNonEmpty(b.ZipCode, b.Zip, b.PostalCode),
                FirstNonEmpty(b.CountryCode, b.Country));
        }
        return new CardInput(name, number, expiry, securityCode, billing);
    }

    private static ShippingAddressInput? ToShippingAddress(AddressRequest? address)
    {
        if (address is null)
        {
            return null;
        }
        return new ShippingAddressInput(
            FirstNonEmpty(address.Street, address.AddressLine1, address.Line1) ?? "N/A",
            FirstNonEmpty(address.City, address.AdminArea2) ?? "N/A",
            FirstNonEmpty(address.State, address.AdminArea1) ?? "N/A",
            FirstNonEmpty(address.Country, address.CountryCode) ?? "US",
            FirstNonEmpty(address.ZipCode, address.Zip, address.PostalCode) ?? "00000");
    }

    private static bool HasTopLevelCard(string? name, string? cardholderName, string? number, string? cardNumber, string? expiry, string? expiryDate, string? expiration, string? securityCode, string? cvc, string? cvv, AddressRequest? billingAddress)
    {
        return !string.IsNullOrWhiteSpace(FirstNonEmpty(name, cardholderName, number, cardNumber, expiry, expiryDate, expiration, securityCode, cvc, cvv))
            || billingAddress is not null;
    }

    private static string? FirstNonEmpty(params string?[] values)
    {
        foreach (var value in values)
        {
            if (!string.IsNullOrWhiteSpace(value))
            {
                return value;
            }
        }
        return null;
    }
}

public static class PaymentEndpointResults
{
    public static async Task<IResult> RunAsync(Func<Task<IResult>> action)
    {
        try
        {
            return await action();
        }
        catch (PaymentOperationException ex)
        {
            return Results.Json(new { error = ex.Code, message = ex.Message }, statusCode: ex.StatusCode);
        }
        catch (PayPalChallengeException ex)
        {
            return Results.Json(new { error = "PAYER_ACTION_REQUIRED", message = ex.Message }, statusCode: 422);
        }
        catch (PayPalApiException ex)
        {
            var status = ex.StatusCode is 400 or 422 ? 422 : 502;
            return Results.Json(new { error = ex.Name, message = ex.Message, issues = ex.Issues, debugId = ex.DebugId }, statusCode: status);
        }
        catch (InvalidOperationException ex)
        {
            return Results.Json(new { error = "CONFIGURATION_ERROR", message = ex.Message }, statusCode: 500);
        }
    }
}


