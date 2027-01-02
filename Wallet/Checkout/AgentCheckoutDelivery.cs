using System.Text.Json;
using System.Net.Mail;

namespace RePay.WhatsAppPoc.Services;

// Private, one-request delivery input. Deliberately not a record: never put
// customer address values in generated ToString(), payment metadata or logs.
public sealed class AgentCheckoutDelivery
{
    private AgentCheckoutDelivery(Dictionary<string, string> fields) => Fields = fields;
    internal IReadOnlyDictionary<string, string> Fields { get; }
    private static readonly Dictionary<string, int> Limits = new(StringComparer.Ordinal)
    {
        ["fullName"] = 120, ["email"] = 254, ["phone"] = 20,
        ["street"] = 200, ["city"] = 100, ["postalCode"] = 20, ["country"] = 2
    };

    public static bool TryParse(JsonElement input, out AgentCheckoutDelivery? delivery)
    {
        delivery = null;
        if (input.ValueKind != JsonValueKind.Object) return false;
        var fields = new Dictionary<string, string>(StringComparer.Ordinal);
        var consent = false;
        var seen = new HashSet<string>(StringComparer.Ordinal);
        foreach (var p in input.EnumerateObject())
        {
            if (!seen.Add(p.Name)) return false;
            if (p.Name == "consentToShareWithMerchant")
            {
                if (p.Value.ValueKind != JsonValueKind.True) return false;
                consent = true;
                continue;
            }
            if (!Limits.TryGetValue(p.Name, out var max) || p.Value.ValueKind != JsonValueKind.String) return false;
            var value = p.Value.GetString()?.Trim();
            if (string.IsNullOrWhiteSpace(value) || value.Length > max || value.Any(char.IsControl)) return false;
            fields.Add(p.Name, value);
        }
        if (!consent || fields.Count != Limits.Count) return false;
        if (!MailAddress.TryCreate(fields["email"], out var email) || email.Address != fields["email"]) return false;
        if (!fields["phone"].StartsWith('+') || fields["phone"].Length is < 8 or > 16 || !fields["phone"][1..].All(char.IsAsciiDigit)) return false;
        if (fields["country"].Length != 2 || !fields["country"].All(c => c is >= 'A' and <= 'Z')) return false;
        delivery = new AgentCheckoutDelivery(fields);
        return true;
    }

    // Pilot uses ONLY the documented loopback fixture and obviously fictional data.
    // A real merchant needs a reviewed, explicit adapter and a verified issuer
    // challenge integration. Do not replace this with generic form scraping.
    public bool IsSyntheticFixture(string? url)
    {
        return Uri.TryCreate(url, UriKind.Absolute, out var uri)
            && uri.Scheme == Uri.UriSchemeHttp && uri.IdnHost == "127.0.0.1"
            && uri.UserInfo.Length == 0 && uri.Query.Length == 0 && uri.Fragment.Length == 0
            && (uri.AbsolutePath is "/sandbox/delivery-product" or "/sandbox/delivery-checkout")
            && Fields["email"] == "buyer@example.test"
            && Fields["phone"] == "+966500000000"
            && Fields["fullName"] == "Test Customer"
            && Fields["street"] == "1 Demo Street"
            && Fields["city"] == "Demo City"
            && Fields["postalCode"] == "00000" && Fields["country"] == "SA";
    }

    public override string ToString() => "[redacted delivery]";
}
