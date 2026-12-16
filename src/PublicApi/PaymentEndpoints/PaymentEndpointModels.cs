using System;
using System.Collections.Generic;
using System.Security.Claims;
using System.Text.Json.Serialization;
using System.Threading.Tasks;
using Microsoft.AspNetCore.Http;
using Microsoft.eShopWeb.ApplicationCore.Models.Payments;

namespace Microsoft.eShopWeb.PublicApi.PaymentEndpoints;

public static class PaymentEndpointHelpers
{
    public const string AdminRole = BlazorShared.Authorization.Constants.Roles.ADMINISTRATORS;

    public static string CallerId(ClaimsPrincipal user)
    {
        var id = user.Identity?.Name
            ?? user.FindFirst(ClaimTypes.Name)?.Value
            ?? user.FindFirst("unique_name")?.Value
            ?? user.FindFirst(ClaimTypes.NameIdentifier)?.Value;
        if (string.IsNullOrWhiteSpace(id))
            throw new PaymentOperationException(401, "A signed-in shopper is required.");
        return id;
    }

    public static bool IsAdmin(ClaimsPrincipal user) => user.IsInRole(AdminRole);

    public static async Task<IResult> GuardAsync(Func<Task<IResult>> action)
    {
        try
        {
            return await action();
        }
        catch (PaymentOperationException ex)
        {
            return Results.Json(new { error = ex.Message, code = ex.Code }, statusCode: ex.StatusCode);
        }
    }
}

public sealed class OrderItemInput
{
    public int? CatalogItemId { get; set; }
    public int? ProductId { get; set; }
    public int? ItemId { get; set; }
    public int? Quantity { get; set; }
    public int? Units { get; set; }

    public int ResolveCatalogItemId() => CatalogItemId ?? ProductId ?? ItemId ?? 0;
    public int ResolveQuantity() => Quantity ?? Units ?? 0;
}

public sealed class ShippingAddressInput
{
    public string? Street { get; set; }
    public string? City { get; set; }
    public string? State { get; set; }
    public string? Country { get; set; }
    public string? ZipCode { get; set; }
    public string? PostalCode { get; set; }
}

public sealed class PlaceOrderApiRequest
{
    public List<OrderItemInput>? Items { get; set; }
    public List<OrderItemInput>? OrderItems { get; set; }
    public int? CatalogItemId { get; set; }
    public int? ProductId { get; set; }
    public int? Quantity { get; set; }
    public int? Units { get; set; }
    public ShippingAddressInput? ShippingAddress { get; set; }
}

public sealed class BillingAddressInput
{
    public string? AddressLine1 { get; set; }
    public string? Street { get; set; }
    public string? AddressLine2 { get; set; }
    public string? AdminArea1 { get; set; }
    public string? State { get; set; }
    public string? AdminArea2 { get; set; }
    public string? City { get; set; }
    public string? PostalCode { get; set; }
    public string? ZipCode { get; set; }
    public string? CountryCode { get; set; }
    public string? Country { get; set; }

    public CardAddress ToCardAddress() => new()
    {
        AddressLine1 = AddressLine1 ?? Street,
        AddressLine2 = AddressLine2,
        AdminArea1 = AdminArea1 ?? State,
        AdminArea2 = AdminArea2 ?? City,
        PostalCode = PostalCode ?? ZipCode,
        CountryCode = CountryCode ?? Country
    };
}

public sealed class CardInput
{
    public string? Name { get; set; }
    public string? CardholderName { get; set; }
    public string? Number { get; set; }
    public string? CardNumber { get; set; }
    public string? Expiry { get; set; }
    public string? ExpiryDate { get; set; }
    public string? SecurityCode { get; set; }
    public string? Cvv { get; set; }
    public string? Cvc { get; set; }
    public BillingAddressInput? BillingAddress { get; set; }

    public CardDetails ToCardDetails() => new()
    {
        Name = Name ?? CardholderName,
        Number = Number ?? CardNumber,
        Expiry = Expiry ?? ExpiryDate,
        SecurityCode = SecurityCode ?? Cvv ?? Cvc,
        BillingAddress = BillingAddress?.ToCardAddress()
    };
}

public sealed class SaveCardApiRequest
{
    public CardInput? Card { get; set; }
    public string? Name { get; set; }
    public string? CardholderName { get; set; }
    public string? Number { get; set; }
    public string? CardNumber { get; set; }
    public string? Expiry { get; set; }
    public string? ExpiryDate { get; set; }
    public string? SecurityCode { get; set; }
    public string? Cvv { get; set; }
    public string? Cvc { get; set; }
    public BillingAddressInput? BillingAddress { get; set; }

    public CardDetails ToCardDetails()
    {
        if (Card is not null)
        {
            var nested = Card.ToCardDetails();
            return new CardDetails
            {
                Name = nested.Name ?? Name ?? CardholderName,
                Number = nested.Number ?? Number ?? CardNumber,
                Expiry = nested.Expiry ?? Expiry ?? ExpiryDate,
                SecurityCode = nested.SecurityCode ?? SecurityCode ?? Cvv ?? Cvc,
                BillingAddress = nested.BillingAddress ?? BillingAddress?.ToCardAddress()
            };
        }
        return new CardDetails
        {
            Name = Name ?? CardholderName,
            Number = Number ?? CardNumber,
            Expiry = Expiry ?? ExpiryDate,
            SecurityCode = SecurityCode ?? Cvv ?? Cvc,
            BillingAddress = BillingAddress?.ToCardAddress()
        };
    }
}

public sealed class SaveCardApiResponse
{
    public int PaymentMethodId { get; set; }
    public string? Brand { get; set; }
    public string? LastDigits { get; set; }
    public string? Expiry { get; set; }
    public string? CardholderName { get; set; }
    public string? CardType { get; set; }
    public DateTimeOffset CreatedAt { get; set; }
}

public sealed class SavedCardsApiResponse
{
    public List<SavedCardView> PaymentMethods { get; set; } = new();
}

public sealed class PayOrderApiRequest
{
    public CardInput? Card { get; set; }
    public string? Name { get; set; }
    public string? CardholderName { get; set; }
    public string? Number { get; set; }
    public string? CardNumber { get; set; }
    public string? Expiry { get; set; }
    public string? ExpiryDate { get; set; }
    public string? SecurityCode { get; set; }
    public string? Cvv { get; set; }
    public string? Cvc { get; set; }
    public BillingAddressInput? BillingAddress { get; set; }
    public int? PaymentMethodId { get; set; }
    public int? SavedCardId { get; set; }

    public PayOrderCommand ToCommand()
    {
        CardDetails? card = null;
        if (Card is not null)
        {
            card = Card.ToCardDetails();
        }
        else if (!string.IsNullOrWhiteSpace(Number ?? CardNumber))
        {
            card = new CardDetails
            {
                Name = Name ?? CardholderName,
                Number = Number ?? CardNumber,
                Expiry = Expiry ?? ExpiryDate,
                SecurityCode = SecurityCode ?? Cvv ?? Cvc,
                BillingAddress = BillingAddress?.ToCardAddress()
            };
        }
        return new PayOrderCommand
        {
            Card = card,
            PaymentMethodId = PaymentMethodId ?? SavedCardId
        };
    }
}

public sealed class RefundOrderApiRequest
{
    public decimal? Amount { get; set; }
    public string? IdempotencyKey { get; set; }
}

public sealed class MyOrdersApiResponse
{
    public List<OrderView> Orders { get; set; } = new();
}

public sealed class GetMyOrdersApiRequest
{
    public string BuyerId { get; set; } = string.Empty;
}

public sealed class GetReconciliationApiRequest
{
    public string? From { get; set; }
    public string? To { get; set; }
}
