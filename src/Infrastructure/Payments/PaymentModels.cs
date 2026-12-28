using System.Threading.Tasks;
using System;
using System.Collections.Generic;

namespace Microsoft.eShopWeb.Infrastructure.Payments;

public record BillingAddressDto(string? AddressLine1, string? AddressLine2, string? City, string? State, string? PostalCode, string? CountryCode);

/// <summary>Card details are accepted, forwarded to PayPal, and never stored or logged.</summary>
public record CardDetailsDto(string? Name, string? Number, string? Expiry, string? SecurityCode, BillingAddressDto? BillingAddress)
{
    public override string ToString() => "CardDetails { redacted }";
}

public record OrderItemInput(int CatalogItemId, int Quantity);
public record ShipToAddressDto(string? Street, string? City, string? State, string? Country, string? ZipCode);
public record CreateOrderInput(List<OrderItemInput>? Items, ShipToAddressDto? ShipToAddress);

public record PayInput(CardDetailsDto? Card, string? PaymentMethodId);
public record RefundInput(string? IdempotencyKey, decimal? Amount, string? Reason);
public record SaveCardInput(CardDetailsDto? Card, string? IdempotencyKey);

public record OrderItemView(int CatalogItemId, string ProductName, decimal UnitPrice, int Units);
public record RefundView(string? RefundId, string? Status, decimal Amount, string IdempotencyKey, DateTimeOffset CreatedAt);
public record PaymentView(
    string? PaymentMethodId, string? PayPalOrderId, string? AuthorizationId, string? AuthorizationStatus, decimal AuthorizedAmount,
    DateTimeOffset? AuthorizationExpiresAt, string? CaptureId, string? CaptureStatus, decimal? CapturedAmount,
    decimal? PayPalFee, decimal? NetAmount, decimal RefundedAmount, List<RefundView> Refunds);
public record OrderView(int OrderId, string Status, decimal Total, string Currency, DateTimeOffset OrderDate,
    List<OrderItemView> Items, PaymentView? Payment);

public record SavedCardView(string PaymentMethodId, string? Brand, string? LastDigits, string? Expiry, string? CardholderName, string Description);

public record ReconciliationEntry(string Kind, string? PayPalTransactionId, string? PayPalReferenceId, string? InvoiceId,
    string? Status, string? EventCode, decimal? Amount, string? Currency, DateTimeOffset? InitiatedAt, int? OrderId, string? Note);
public record ReconciliationReport(
    DateTimeOffset From, DateTimeOffset To, bool Complete, int WindowsQueried, int PagesRead, int PayPalTransactions,
    string? LastRefreshedDatetime, List<string> Warnings,
    List<ReconciliationEntry> Matched, List<ReconciliationEntry> UnmatchedAtPayPal, List<ReconciliationEntry> MissingAtPayPal,
    List<ReconciliationEntry> PendingReporting);

public interface IOrderPaymentService
{
    Task<OrderView> CreateOrderAsync(string buyerId, CreateOrderInput input);
    Task<OrderView> PayAsync(int orderId, string buyerId, PayInput input);
    Task<OrderView> FulfilAsync(int orderId);
    Task<OrderView> CancelAsync(int orderId);
    Task<(OrderView Order, RefundView Refund)> RefundAsync(int orderId, string buyerId, RefundInput input);
    Task<List<OrderView>> MyOrdersAsync(string buyerId);
}

public interface ISavedCardService
{
    Task<SavedCardView> SaveAsync(string buyerId, SaveCardInput input);
    Task<List<SavedCardView>> ListAsync(string buyerId);
    Task DeleteAsync(string buyerId, string paymentMethodId);
}

public interface IReconciliationService
{
    Task<ReconciliationReport> ReconcileAsync(DateTimeOffset from, DateTimeOffset to);
}
