using System;
using System.Collections.Generic;
using System.Linq;
using System.Text.RegularExpressions;
using Microsoft.eShopWeb.PublicApi.Spinwheel;

namespace Microsoft.eShopWeb.PublicApi.DebtEndpoints;

/// <summary>The account details given for a debt are not usable; <see cref="Exception.Message"/> says why.</summary>
public class DebtDetailsValidationException : Exception
{
    public DebtDetailsValidationException(string reason) : base(reason) { }
}

/// <summary>
/// Validates the account details a shopper gave and builds the Spinwheel update body for the debt's kind.
/// Per the Spinwheel reference:
/// credit cards take <c>cardProfile.accountNumber</c> (digits only) and <c>cardProfile.expirationDate {month, year}</c>;
/// student loans take <c>accountNumber</c> and <c>creditor.billingAddress</c>;
/// auto, home, personal and miscellaneous liabilities take <c>liabilityProfile.accountNumber</c>.
/// </summary>
public static partial class DebtDetailsTranslator
{
    private static readonly HashSet<string> States = new(StringComparer.Ordinal)
    {
        "AL", "AK", "AZ", "AR", "CA", "CO", "CT", "DC", "DE", "FL", "GA", "HI", "ID", "IL", "IN", "IA", "KS", "KY", "LA",
        "ME", "MD", "MA", "MI", "MN", "MS", "MO", "MT", "NE", "NV", "NH", "NJ", "NM", "NY", "NC", "ND", "OH", "OK", "OR",
        "PA", "RI", "SC", "SD", "TN", "TX", "UT", "VT", "VA", "WA", "WV", "WI", "WY"
    };

    private const int MaxAddressFieldLength = 50;
    private const int MaxAccountNumberLength = 64;

    [GeneratedRegex(@"^\s*(\d{1,2})\s*/\s*(\d{4})\s*$")]
    private static partial Regex ExpiryPattern();

    [GeneratedRegex(@"^(\d{5})(?:-?(\d{4}))?$")]
    private static partial Regex ZipPattern();

    public static bool HasAnyDetail(DebtDetailsRequest details) =>
        !string.IsNullOrWhiteSpace(details.AccountNumber)
        || details.BillingAddress is not null
        || !string.IsNullOrWhiteSpace(details.CardExpiry);

    /// <summary>Builds the body for Spinwheel's update call, or throws <see cref="DebtDetailsValidationException"/>.</summary>
    public static object BuildUpdateBody(SpinwheelLiabilityKind kind, DebtDetailsRequest details)
    {
        if (!HasAnyDetail(details))
        {
            throw new DebtDetailsValidationException(
                "Give at least one of accountNumber, billingAddress or cardExpiry.");
        }

        var typeName = DebtMapper.TypeName(kind);

        if (details.BillingAddress is not null && kind != SpinwheelLiabilityKind.StudentLoan)
        {
            throw new DebtDetailsValidationException(
                $"Spinwheel accepts a billing address only for student loans, so it cannot be saved for this {typeName} debt.");
        }

        if (!string.IsNullOrWhiteSpace(details.CardExpiry) && kind != SpinwheelLiabilityKind.CreditCard)
        {
            throw new DebtDetailsValidationException(
                $"A card expiry applies only to credit cards, so it cannot be saved for this {typeName} debt.");
        }

        var accountNumber = NormalizeAccountNumber(kind, details.AccountNumber);

        switch (kind)
        {
            case SpinwheelLiabilityKind.CreditCard:
                var expiry = ParseExpiry(details.CardExpiry);
                return new
                {
                    cardProfile = new
                    {
                        accountNumber,
                        expirationDate = expiry is null ? null : new { month = expiry.Value.Month, year = expiry.Value.Year }
                    }
                };

            case SpinwheelLiabilityKind.StudentLoan:
                var address = ParseAddress(details.BillingAddress);
                return new
                {
                    accountNumber,
                    creditor = address is null ? null : new { billingAddress = address }
                };

            default:
                if (accountNumber is null)
                {
                    throw new DebtDetailsValidationException(
                        $"Spinwheel accepts only an account number for this {typeName} debt.");
                }

                return new { liabilityProfile = new { accountNumber } };
        }
    }

    private static string? NormalizeAccountNumber(SpinwheelLiabilityKind kind, string? accountNumber)
    {
        if (string.IsNullOrWhiteSpace(accountNumber))
        {
            return null;
        }

        var value = accountNumber.Trim();
        if (kind == SpinwheelLiabilityKind.CreditCard)
        {
            // Card numbers are often typed with spaces or dashes; Spinwheel wants digits only.
            value = new string(value.Where(c => c != ' ' && c != '-').ToArray());
            if (!value.All(char.IsAsciiDigit))
            {
                throw new DebtDetailsValidationException("accountNumber for a credit card must contain digits only.");
            }
        }

        if (value.Length > MaxAccountNumberLength)
        {
            throw new DebtDetailsValidationException($"accountNumber must be at most {MaxAccountNumberLength} characters.");
        }

        return value;
    }

    private static (string Month, string Year)? ParseExpiry(string? cardExpiry)
    {
        if (string.IsNullOrWhiteSpace(cardExpiry))
        {
            return null;
        }

        var match = ExpiryPattern().Match(cardExpiry);
        if (!match.Success || !int.TryParse(match.Groups[1].Value, out var month) || month is < 1 or > 12)
        {
            throw new DebtDetailsValidationException("cardExpiry must be a month and year written MM/YYYY, for example 03/2028.");
        }

        return (month.ToString("00"), match.Groups[2].Value);
    }

    private static object? ParseAddress(BillingAddressDto? address)
    {
        if (address is null)
        {
            return null;
        }

        var line1 = Required(address.Line1, "billingAddress.line1");
        var line2 = string.IsNullOrWhiteSpace(address.Line2) ? null : Limit(address.Line2.Trim(), "billingAddress.line2");
        var city = Required(address.City, "billingAddress.city");

        var state = Required(address.State, "billingAddress.state").ToUpperInvariant();
        if (!States.Contains(state))
        {
            throw new DebtDetailsValidationException("billingAddress.state must be a two-letter US state code, for example CA.");
        }

        var zip = Required(address.Zip, "billingAddress.zip");
        var zipMatch = ZipPattern().Match(zip);
        if (!zipMatch.Success)
        {
            throw new DebtDetailsValidationException("billingAddress.zip must be a US ZIP code: 5 digits, optionally followed by -4 digits.");
        }

        return new
        {
            addressLine1 = line1,
            addressLine2 = line2,
            city,
            state,
            zip = zipMatch.Groups[1].Value,
            zipExtension = zipMatch.Groups[2].Success ? zipMatch.Groups[2].Value : null
        };
    }

    private static string Required(string? value, string name)
    {
        if (string.IsNullOrWhiteSpace(value))
        {
            throw new DebtDetailsValidationException($"{name} is required in a billing address.");
        }

        return Limit(value.Trim(), name);
    }

    private static string Limit(string value, string name)
    {
        if (value.Length > MaxAddressFieldLength)
        {
            throw new DebtDetailsValidationException($"{name} must be at most {MaxAddressFieldLength} characters.");
        }

        return value;
    }
}
