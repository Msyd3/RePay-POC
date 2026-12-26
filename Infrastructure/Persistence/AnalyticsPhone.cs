using System.Globalization;
using System.Text.RegularExpressions;
using PhoneNumbers;

namespace RePay.WhatsAppPoc.Services;

// Analytics only. The raw number remains inside the gateway; callers receive a
// masked label and a country only when the number is valid for a unique region.
// This metadata is not an identity, proof of ownership, nationality or location.
public sealed record AnalyticsPhoneDetails(string? Masked,string? Country,string? DialCode);
public static class AnalyticsPhone
{
    private static readonly PhoneNumberUtil Numbers=PhoneNumberUtil.GetInstance();
    public static AnalyticsPhoneDetails Describe(string? input)
    {
        if(string.IsNullOrWhiteSpace(input))return new(null,null,null);
        var digits=ConversationLifecycle.EnglishDigits(input).Trim().TrimStart('+');
        if(Regex.IsMatch(digits,@"^05[0-9]{8}$"))digits="966"+digits[1..];
        if(!Regex.IsMatch(digits,@"^[1-9][0-9]{7,14}$"))return new("XXXX",null,null);
        // Keep the existing masked Saudi format. All other typed numbers
        // are also visible in masked form, even if validation fails.
        var fallback=Regex.IsMatch(digits,@"^9665[0-9]{8}$")
            ?ConversationLifecycle.MaskPhone(digits):"XXXX "+digits[^4..];
        try
        {
            var number=Numbers.Parse("+"+digits,"ZZ");
            if(!Numbers.IsValidNumber(number))return new(fallback,null,null);
            var dial=number.CountryCode.ToString(CultureInfo.InvariantCulture);
            var regions=Numbers.GetRegionCodesForCountryCode(number.CountryCode);
            var country=regions.Count==1&&Regex.IsMatch(regions[0],@"^[A-Z]{2}$")?regions[0]:null;
            if(country=="SA"&&Regex.IsMatch(digits,@"^9665[0-9]{8}$"))return new(fallback,country,dial);
            // Never reveal the entire national number. Keep at least four
            // national digits concealed, even for short numbering plans.
            var national=Numbers.GetNationalSignificantNumber(number);
            var visible=Math.Min(4,Math.Max(0,national.Length-4));
            var masked=visible>=2?"+"+dial+" XXXX "+national[^visible..]:"+"+dial+" XXXX";
            return new(masked,country,dial);
        }
        catch(NumberParseException){return new(fallback,null,null);}
    }
}
