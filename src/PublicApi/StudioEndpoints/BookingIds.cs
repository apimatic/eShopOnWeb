using System;
using System.Security.Cryptography;
using System.Text;

namespace Microsoft.eShopWeb.PublicApi.StudioEndpoints;

/// <summary>
/// The booking ids the app hands out. Mindbody stops listing a booking once it is cancelled, so after a cancel the
/// provider alone can no longer say "this was your booking"; a repeated cancel (the mobile app resends when it gets
/// no answer) has to succeed all the same. The id therefore carries Mindbody's id and a signature bound to the
/// studio client, which proves ownership without storing anything. Ids are opaque to the app.
/// </summary>
public sealed class BookingIds
{
    public const string ClassKind = "c";
    public const string AppointmentKind = "a";

    private readonly byte[] _key;

    public BookingIds(MindbodySettings settings)
    {
        _key = Encoding.UTF8.GetBytes("eshop-studio-booking:" + settings.ApiKey);
    }

    /// <summary>Id of a class booking: Mindbody's visit id and the class id.</summary>
    public string ForClass(string clientId, long visitId, int classId) => Make(ClassKind, clientId, $"{visitId}.{classId}");

    public string ForAppointment(string clientId, long appointmentId) => Make(AppointmentKind, clientId, appointmentId.ToString());

    public bool TryParseClass(string clientId, string? text, out long visitId, out int classId)
    {
        visitId = 0;
        classId = 0;
        return Verify(ClassKind, clientId, text, out var body)
               && body.Split('.') is { Length: 2 } parts
               && long.TryParse(parts[0], out visitId)
               && int.TryParse(parts[1], out classId);
    }

    public bool TryParseAppointment(string clientId, string? text, out long appointmentId)
    {
        appointmentId = 0;
        return Verify(AppointmentKind, clientId, text, out var body) && long.TryParse(body, out appointmentId);
    }

    private string Make(string kind, string clientId, string body) => $"{kind}{body}~{Sign(kind, clientId, body)}";

    private bool Verify(string kind, string clientId, string? text, out string body)
    {
        body = "";
        if (string.IsNullOrEmpty(text) || text.Length < 4 || !text.StartsWith(kind, StringComparison.Ordinal))
        {
            return false;
        }

        var cut = text.LastIndexOf('~');
        if (cut < 2)
        {
            return false;
        }

        body = text.Substring(kind.Length, cut - kind.Length);
        var given = text.Substring(cut + 1);
        return CryptographicOperations.FixedTimeEquals(
            Encoding.ASCII.GetBytes(given), Encoding.ASCII.GetBytes(Sign(kind, clientId, body)));
    }

    private string Sign(string kind, string clientId, string body)
    {
        var mac = HMACSHA256.HashData(_key, Encoding.UTF8.GetBytes($"{kind}|{clientId}|{body}"));
        return Convert.ToHexString(mac, 0, 12).ToLowerInvariant();
    }
}
