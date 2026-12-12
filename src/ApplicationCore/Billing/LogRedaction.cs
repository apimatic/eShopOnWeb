using System;
using System.Security.Cryptography;
using System.Text;

namespace Microsoft.eShopWeb.ApplicationCore.Billing;

/// <summary>
/// User keys and billing references embed the shopper's user name (an e-mail address). Logs carry a short
/// one-way fingerprint instead, which is stable enough to correlate log lines for one shopper.
/// </summary>
public static class LogRedaction
{
    public static string Fingerprint(string? value)
    {
        if (string.IsNullOrEmpty(value))
        {
            return "-";
        }
        var hash = SHA256.HashData(Encoding.UTF8.GetBytes(value));
        return Convert.ToHexString(hash, 0, 6).ToLowerInvariant();
    }
}
