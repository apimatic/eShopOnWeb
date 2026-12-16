using System;
using System.Collections.Generic;
using Microsoft.eShopWeb.ApplicationCore.Entities.BuyerAggregate;
using Microsoft.eShopWeb.ApplicationCore.Entities.OrderAggregate;

namespace Microsoft.eShopWeb.PublicApi.Services;

public class PaymentAddressInput
{
    public string? Street { get; set; }
    public string? City { get; set; }
    public string? State { get; set; }
    public string? Country { get; set; }
    public string? ZipCode { get; set; }
    public string? AddressLine1 { get; set; }
    public string? AdminArea1 { get; set; }
    public string? AdminArea2 { get; set; }
    public string? PostalCode { get; set; }
    public string? CountryCode { get; set; }
}

public class PaymentCardInput
{
    public string? CardNumber { get; set; }
    public string? Number { get; set; }
    public string? Expiry { get; set; }
    public string? Cvv { get; set; }
    public string? SecurityCode { get; set; }
    public string? CardholderName { get; set; }
    public string? Name { get; set; }
    public PaymentAddressInput? BillingAddress { get; set; }

    public string? ResolvedNumber => !string.IsNullOrWhiteSpace(CardNumber) ? CardNumber : Number;
    public string? ResolvedCvv => !string.IsNullOrWhiteSpace(Cvv) ? Cvv : SecurityCode;
    public string? ResolvedName => !string.IsNullOrWhiteSpace(CardholderName) ? CardholderName : Name;
}

public class OrderLineInput
{
    public int CatalogItemId { get; set; }
    public int ProductId { get; set; }
    public int Quantity { get; set; }
}

public class CreateOrderCommand
{
    public List<OrderLineInput> Items { get; set; } = new();
    public PaymentAddressInput? ShippingAddress { get; set; }
}

public class PayOrderCommand
{
    public int? PaymentMethodId { get; set; }
    public int? SavedPaymentMethodId { get; set; }
    public int? SavedCardId { get; set; }
    public PaymentCardInput? Card { get; set; }
    public PaymentCardInput? CardDetails { get; set; }
    public string? CardNumber { get; set; }
    public string? Expiry { get; set; }
    public string? Cvv { get; set; }
    public string? SecurityCode { get; set; }
    public string? CardholderName { get; set; }
    public string? Name { get; set; }
    public PaymentAddressInput? BillingAddress { get; set; }

    public PaymentCardInput? ResolveCard()
    {
        var nested = Card ?? CardDetails;
        if (nested is not null)
        {
            return nested;
        }

        if (!string.IsNullOrWhiteSpace(CardNumber) || !string.IsNullOrWhiteSpace(Expiry) || !string.IsNullOrWhiteSpace(Cvv) || !string.IsNullOrWhiteSpace(SecurityCode))
        {
            return new PaymentCardInput
            {
                CardNumber = CardNumber,
                Expiry = Expiry,
                Cvv = Cvv,
                SecurityCode = SecurityCode,
                CardholderName = CardholderName,
                Name = Name,
                BillingAddress = BillingAddress
            };
        }

        return null;
    }
}

public class RefundOrderCommand
{
    public decimal? Amount { get; set; }
    public string? IdempotencyKey { get; set; }
    public string? Note { get; set; }
}

public class CreateSavedCardCommand
{
    public PaymentCardInput? Card { get; set; }
    public PaymentCardInput? CardDetails { get; set; }
    public string? CardNumber { get; set; }
    public string? Number { get; set; }
    public string? Expiry { get; set; }
    public string? Cvv { get; set; }
    public string? SecurityCode { get; set; }
    public string? CardholderName { get; set; }
    public string? Name { get; set; }
    public PaymentAddressInput? BillingAddress { get; set; }

    public PaymentCardInput ResolveCard()
    {
        var card = Card ?? CardDetails ?? new PaymentCardInput();
        return new PaymentCardInput
        {
            CardNumber = !string.IsNullOrWhiteSpace(card.CardNumber) ? card.CardNumber : (!string.IsNullOrWhiteSpace(CardNumber) ? CardNumber : Number),
            Number = card.Number,
            Expiry = !string.IsNullOrWhiteSpace(card.Expiry) ? card.Expiry : Expiry,
            Cvv = !string.IsNullOrWhiteSpace(card.Cvv) ? card.Cvv : Cvv,
            SecurityCode = !string.IsNullOrWhiteSpace(card.SecurityCode) ? card.SecurityCode : SecurityCode,
            CardholderName = !string.IsNullOrWhiteSpace(card.CardholderName) ? card.CardholderName : CardholderName,
            Name = !string.IsNullOrWhiteSpace(card.Name) ? card.Name : Name,
            BillingAddress = card.BillingAddress ?? BillingAddress
        };
    }
}

public class OrderView
{
    public OrderView(Order order, IReadOnlyList<RefundRecord> refunds)
    {
        Order = order;
        Refunds = refunds;
    }

    public Order Order { get; }
    public IReadOnlyList<RefundRecord> Refunds { get; }
}

public class ReconciliationReport
{
    public string From { get; set; } = string.Empty;
    public string To { get; set; } = string.Empty;
    public int PagesFetched { get; set; }
    public bool Partial { get; set; }
    public List<PayPalTransactionReportItem> PayPalTransactions { get; set; } = new();
    public List<ReconciliationMatchItem> Matched { get; set; } = new();
    public List<PayPalTransactionReportItem> PayPalOnly { get; set; } = new();
    public List<EshopOrderReportItem> EshopOnly { get; set; } = new();
}

public class PayPalTransactionReportItem
{
    public string? TransactionId { get; set; }
    public string? TransactionEventCode { get; set; }
    public string? TransactionStatus { get; set; }
    public string? TransactionInitiationDate { get; set; }
    public decimal? Amount { get; set; }
    public string? Currency { get; set; }
    public decimal? FeeAmount { get; set; }
    public string? InvoiceId { get; set; }
    public string? CustomField { get; set; }
    public string? PayPalReferenceId { get; set; }
    public string? PayPalReferenceIdType { get; set; }
    public string? InstrumentType { get; set; }
    public int? MatchedOrderId { get; set; }
}

public class ReconciliationMatchItem
{
    public int OrderId { get; set; }
    public string? OrderStatus { get; set; }
    public string? PaymentStatus { get; set; }
    public string? PayPalTransactionId { get; set; }
    public string? TransactionEventCode { get; set; }
    public decimal? Amount { get; set; }
    public string? Currency { get; set; }
    public string? OrderInvoiceId { get; set; }
    public string? OrderCaptureId { get; set; }
}

public class EshopOrderReportItem
{
    public int OrderId { get; set; }
    public string? BuyerId { get; set; }
    public string? Status { get; set; }
    public string? PaymentStatus { get; set; }
    public decimal Total { get; set; }
    public string? Currency { get; set; }
    public string? OrderDate { get; set; }
    public string? PayPalOrderId { get; set; }
    public string? AuthorizationId { get; set; }
    public string? CaptureId { get; set; }
}

