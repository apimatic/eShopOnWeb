using System;
using System.Linq;
using System.Text.RegularExpressions;

namespace Microsoft.eShopWeb.PublicApi.PayPal;

/// <summary>Card fields as a caller sends them. Never logged, never persisted.</summary>
public class CardPayload
{
    public string? Number { get; set; }
    /// <summary>"YYYY-MM" (also accepts "MM/YY" or "MM/YYYY").</summary>
    public string? Expiry { get; set; }
    public int? ExpiryMonth { get; set; }
    public int? ExpiryYear { get; set; }
    public string? SecurityCode { get; set; }
    public string? Cvv { get; set; }
    public string? Name { get; set; }

    public override string ToString() => "CardPayload(redacted)";

    public bool HasAnyField => Number is not null || Expiry is not null || SecurityCode is not null || Cvv is not null;

    public CardInput ToCardInput()
    {
        var digits = new string((Number ?? "").Where(char.IsDigit).ToArray());
        if (digits.Length is < 12 or > 19) throw new PaymentException(400, "INVALID_CARD", "Card number is invalid.");

        string? expiry = null;
        if (ExpiryMonth is int m && ExpiryYear is int y)
            expiry = $"{(y < 100 ? 2000 + y : y):D4}-{m:D2}";
        else if (!string.IsNullOrWhiteSpace(Expiry))
        {
            var e = Expiry.Trim();
            var iso = Regex.Match(e, @"^(\d{4})-(\d{1,2})$");
            var us = Regex.Match(e, @"^(\d{1,2})\s*/\s*(\d{2}|\d{4})$");
            if (iso.Success) expiry = $"{iso.Groups[1].Value}-{int.Parse(iso.Groups[2].Value):D2}";
            else if (us.Success)
            {
                var yy = int.Parse(us.Groups[2].Value);
                expiry = $"{(yy < 100 ? 2000 + yy : yy):D4}-{int.Parse(us.Groups[1].Value):D2}";
            }
        }
        if (expiry is null || !Regex.IsMatch(expiry, @"^\d{4}-(0[1-9]|1[0-2])$"))
            throw new PaymentException(400, "INVALID_CARD", "Card expiry is invalid; use YYYY-MM.");

        var cvv = SecurityCode ?? Cvv;
        return new CardInput(digits, expiry, cvv ?? "", string.IsNullOrWhiteSpace(Name) ? null : Name.Trim());
    }

    /// <summary>The CVV is required to pay with a one-off card but is never part of saving one (it must not be stored).</summary>
    public CardInput ToPayableCard()
    {
        var c = ToCardInput();
        if (!Regex.IsMatch(c.SecurityCode, @"^\d{3,4}$")) throw new PaymentException(400, "INVALID_CARD", "Card security code is invalid.");
        return c;
    }
}
