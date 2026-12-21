using System.Collections.Generic;

namespace Microsoft.eShopWeb.PublicApi.Spinwheel;

/// <summary>The debt kinds the debt manager reports, by the names features 1-4 use.</summary>
public static class DebtType
{
    public const string CreditCard = "creditCard";
    public const string StudentLoan = "studentLoan";
    public const string AutoLoan = "autoLoan";
    public const string HomeLoan = "homeLoan";
    public const string PersonalLoan = "personalLoan";
    public const string Other = "other";
}

/// <summary>The account-detail field names the debt manager uses (feature 2's keys).</summary>
public static class DetailField
{
    public const string AccountNumber = "accountNumber";
    public const string BillingAddress = "billingAddress";
    public const string CardExpiry = "cardExpiry";
}

/// <summary>A single debt as feature 1 (and the refresh in feature 4) present it.</summary>
public sealed record DebtView
{
    public required string DebtId { get; init; }
    public required string Type { get; init; }
    public required decimal Balance { get; init; }
    public required bool CanBePaid { get; init; }
    public required IReadOnlyList<string> Missing { get; init; }
}

/// <summary>A billing address a shopper can save against a debt.</summary>
public sealed record BillingAddressInput
{
    public string? Line1 { get; init; }
    public string? Line2 { get; init; }
    public string? City { get; init; }
    public string? State { get; init; }
    public string? Zip { get; init; }
}

/// <summary>
/// The account details a shopper saves for one debt (features 2 and 3). Any subset may be present.
/// <c>CardExpiry</c> is "MM/YYYY".
/// </summary>
public sealed record DebtDetailsInput
{
    public string? AccountNumber { get; init; }
    public BillingAddressInput? BillingAddress { get; init; }
    public string? CardExpiry { get; init; }

    public bool IsEmpty =>
        string.IsNullOrWhiteSpace(AccountNumber)
        && BillingAddress is null
        && string.IsNullOrWhiteSpace(CardExpiry);
}

/// <summary>One debt's outcome in the feature-3 "make payable" answer.</summary>
public sealed record PayableResultItem
{
    public required string DebtId { get; init; }
    public required bool Saved { get; init; }
    public string? Reason { get; init; }
    public required bool CanBePaid { get; init; }
}
