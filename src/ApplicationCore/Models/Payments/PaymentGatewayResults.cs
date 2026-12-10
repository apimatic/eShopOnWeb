using System;
using System.Collections.Generic;

namespace Microsoft.eShopWeb.ApplicationCore.Models.Payments;

public record AuthorizeResult(
    string PayPalOrderId,
    string AuthorizationId,
    string Status,
    DateTimeOffset? ExpiresAt);

public record CaptureResult(
    string CaptureId,
    string Status,
    decimal CapturedAmount,
    decimal PayPalFee,
    decimal NetAmount);

public record ReauthorizeResult(
    string AuthorizationId,
    string Status,
    DateTimeOffset? ExpiresAt);

public record VoidResult(string Status);

public record RefundResult(
    string RefundId,
    string Status,
    decimal Amount);

public record SavedCardResult(
    string VaultId,
    string? Brand,
    string? Last4,
    string? Expiry);

public record PayPalTransaction(
    string? TransactionId,
    string? ReferenceId,
    string? ReferenceType,
    string? EventCode,
    string? Status,
    decimal Amount,
    decimal Fee,
    string Currency,
    DateTimeOffset? InitiatedAt,
    string? InvoiceId,
    string? CustomId);

public record TransactionSearchResult(
    IReadOnlyList<PayPalTransaction> Transactions,
    bool Truncated,
    int PagesRead,
    int TotalPages);
