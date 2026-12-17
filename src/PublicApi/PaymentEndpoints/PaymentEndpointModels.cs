using System;
using System.Collections.Generic;
using System.Security.Claims;
using Microsoft.AspNetCore.Http;
using Microsoft.eShopWeb.ApplicationCore.Exceptions;
using Microsoft.eShopWeb.ApplicationCore.Models;

namespace Microsoft.eShopWeb.PublicApi.PaymentEndpoints;

public class PaymentBillingAddressRequest
{
    public string? AddressLine1 { get; set; }
    public string? AddressLine2 { get; set; }
    public string? AdminArea1 { get; set; }
    public string? AdminArea2 { get; set; }
    public string? State { get; set; }
    public string? City { get; set; }
    public string? PostalCode { get; set; }
    public string? ZipCode { get; set; }
    public string? CountryCode { get; set; }
    public string? Country { get; set; }
}

public class PaymentCardRequest : BaseRequest
{
    public string? Name { get; set; }
    public string? CardholderName { get; set; }
    public string? Number { get; set; }
    public string? CardNumber { get; set; }
    public string? Expiry { get; set; }
    public string? Expiration { get; set; }
    public string? SecurityCode { get; set; }
    public string? Cvv { get; set; }
    public string? Cvc { get; set; }
    public PaymentBillingAddressRequest? BillingAddress { get; set; }
}

public class SavePaymentMethodRequest : PaymentCardRequest
{
    public PaymentCardRequest? Card { get; set; }
}

public class PayOrderRequest : PaymentCardRequest
{
    public int OrderId { get; set; }
    public PaymentCardRequest? Card { get; set; }
    public int? PaymentMethodId { get; set; }
    public int? SavedPaymentMethodId { get; set; }
}

public class CreateOrderAddressRequest
{
    public string? Street { get; set; }
    public string? AddressLine1 { get; set; }
    public string? City { get; set; }
    public string? State { get; set; }
    public string? Country { get; set; }
    public string? ZipCode { get; set; }
    public string? PostalCode { get; set; }
}

public class CreateOrderItemRequest
{
    public int CatalogItemId { get; set; }
    public int? Id { get; set; }
    public int Quantity { get; set; } = 1;
}

public class CreateOrderRequest : BaseRequest
{
    public List<CreateOrderItemRequest>? Items { get; set; }
    public int? CatalogItemId { get; set; }
    public int? Quantity { get; set; }
    public CreateOrderAddressRequest? ShipToAddress { get; set; }
    public CreateOrderAddressRequest? ShippingAddress { get; set; }
}

public class FulfilOrderRequest : BaseRequest
{
    public FulfilOrderRequest() { }
    public FulfilOrderRequest(int orderId) { OrderId = orderId; }
    public int OrderId { get; set; }
}

public class CancelOrderRequest : BaseRequest
{
    public CancelOrderRequest() { }
    public CancelOrderRequest(int orderId) { OrderId = orderId; }
    public int OrderId { get; set; }
}

public class RefundOrderRequest : BaseRequest
{
    public int OrderId { get; set; }
    public decimal? Amount { get; set; }
    public string? IdempotencyKey { get; set; }
    public string? Reason { get; set; }
    public string? NoteToPayer { get; set; }
}

public class DeletePaymentMethodRequest : BaseRequest
{
    public DeletePaymentMethodRequest() { }
    public DeletePaymentMethodRequest(int paymentMethodId) { PaymentMethodId = paymentMethodId; }
    public int PaymentMethodId { get; set; }
}

public class ReconciliationRequest : BaseRequest
{
    public string? From { get; set; }
    public string? To { get; set; }
}

public static class PaymentEndpointHelpers
{
    public static string GetRequiredUsername(this ClaimsPrincipal? user)
    {
        var username = user?.Identity?.Name;
        if (string.IsNullOrWhiteSpace(username))
        {
            username = user?.FindFirstValue(ClaimTypes.Name);
        }
        if (string.IsNullOrWhiteSpace(username))
        {
            throw new ForbiddenException("A signed-in shopper identity is required.");
        }
        return username!;
    }

    public static string? GetHeaderValue(this HttpContext? context, string name)
    {
        if (context?.Request.Headers.TryGetValue(name, out var values) == true)
        {
            var value = values.ToString();
            if (!string.IsNullOrWhiteSpace(value)) return value;
        }
        return null;
    }

    public static PayPalCardDetails? ToPayPalCard(this PaymentCardRequest? request,
        PaymentBillingAddressRequest? fallbackBillingAddress = null)
    {
        if (request == null) return null;

        var name = request.Name ?? request.CardholderName;
        var number = request.Number ?? request.CardNumber;
        var expiry = request.Expiry ?? request.Expiration;
        var securityCode = request.SecurityCode ?? request.Cvv ?? request.Cvc;

        if (string.IsNullOrWhiteSpace(name)
            && string.IsNullOrWhiteSpace(number)
            && string.IsNullOrWhiteSpace(expiry)
            && string.IsNullOrWhiteSpace(securityCode))
        {
            return null;
        }

        return new PayPalCardDetails
        {
            Name = name ?? string.Empty,
            Number = number ?? string.Empty,
            Expiry = expiry ?? string.Empty,
            SecurityCode = securityCode ?? string.Empty,
            BillingAddress = ToPayPalBillingAddress(request.BillingAddress ?? fallbackBillingAddress)
        };
    }

    public static PayPalBillingAddress? ToPayPalBillingAddress(PaymentBillingAddressRequest? address)
    {
        if (address == null) return null;
        return new PayPalBillingAddress
        {
            AddressLine1 = address.AddressLine1,
            AddressLine2 = address.AddressLine2,
            AdminArea1 = address.AdminArea1 ?? address.State,
            AdminArea2 = address.AdminArea2 ?? address.City,
            PostalCode = address.PostalCode ?? address.ZipCode,
            CountryCode = address.CountryCode ?? address.Country
        };
    }

    public static CreateOrderInput ToCreateOrderInput(this CreateOrderRequest request)
    {
        var items = new List<CreateOrderItemInput>();
        if (request.Items != null)
        {
            foreach (var item in request.Items)
            {
                var catalogItemId = item.CatalogItemId > 0 ? item.CatalogItemId : (item.Id ?? 0);
                items.Add(new CreateOrderItemInput
                {
                    CatalogItemId = catalogItemId,
                    Quantity = item.Quantity
                });
            }
        }
        if (items.Count == 0 && request.CatalogItemId.HasValue)
        {
            items.Add(new CreateOrderItemInput
            {
                CatalogItemId = request.CatalogItemId.Value,
                Quantity = request.Quantity ?? 1
            });
        }

        var address = request.ShipToAddress ?? request.ShippingAddress;
        return new CreateOrderInput
        {
            Items = items,
            ShipToAddress = address == null ? null : new AddressInput
            {
                Street = address.Street ?? address.AddressLine1,
                City = address.City,
                State = address.State,
                Country = address.Country,
                ZipCode = address.ZipCode ?? address.PostalCode
            }
        };
    }
}
