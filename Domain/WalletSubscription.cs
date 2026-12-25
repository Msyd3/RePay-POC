using System.Globalization;
using System.Text.Json.Serialization;
using System.Text.RegularExpressions;

namespace RePay.WhatsAppPoc.Services;

// Amounts are integer ISO 4217 minor units, never a mixed-currency total.
[JsonUnmappedMemberHandling(JsonUnmappedMemberHandling.Disallow)]
public sealed record WalletSubscriptionInput(string? ServiceId,string? Name,int? AmountMinor,string? Currency,
    string? Interval,string? StartedDate,string? NextPaymentDate,string? TrialEndDate);
[JsonUnmappedMemberHandling(JsonUnmappedMemberHandling.Disallow)]
public sealed record WalletSubscriptionSearchInput(string? Query);
public sealed record WalletSubscriptionData(string? ServiceId,string Name,int AmountMinor,string Currency,
    string Interval,string StartedDate,string NextPaymentDate,string? TrialEndDate);
public sealed record WalletSubscription(string Id,string? ServiceId,string Name,int AmountMinor,string Currency,
    string Interval,string StartedDate,string NextPaymentDate,string? TrialEndDate)
{
    // Wallet records themselves confer no external-agent authorization.
    public bool AgentAuthorized => false;
    public static WalletSubscription From(string id,WalletSubscriptionData d) =>
        new(id,d.ServiceId,d.Name,d.AmountMinor,d.Currency,d.Interval,d.StartedDate,d.NextPaymentDate,d.TrialEndDate);
}
public static class WalletSubscriptionValidator
{
    public const int MaxPerOwner=250;
    public const int MaxAmountMinor=999_999_999;
    public static DateOnly RiyadhToday(DateTimeOffset now)=>DateOnly.FromDateTime(now.ToOffset(TimeSpan.FromHours(3)).DateTime);
    public static int CurrencyMinorDigits(string? value)=>value switch
    {
        "JPY"=>0,
        "KWD" or "BHD" or "OMR" or "JOD"=>3,
        "SAR" or "USD" or "EUR" or "GBP" or "AED" or "QAR" or "CAD" or "AUD" or "CHF" or "INR" or "CNY" or "EGP"=>2,
        _=>-1
    };
    public static bool ValidName(string? s)=>s is {Length:>=1 and <=100}
        && s.Any(char.IsLetterOrDigit) && !s.Any(c=>char.IsControl(c)||char.GetUnicodeCategory(c)==UnicodeCategory.Format)
        && !s.Contains('<') && !s.Contains('>');
    private static bool ParseDate(string? text,out DateOnly date)=>
        DateOnly.TryParseExact(text,"yyyy-MM-dd",CultureInfo.InvariantCulture,DateTimeStyles.None,out date)
        && date.Year is >=1900 and <=2200;
    public static bool TryValidate(WalletSubscriptionInput input,DateOnly today,out WalletSubscriptionData? data,out string? field)
    {
        data=null;
        var serviceId=input.ServiceId?.Trim();
        if(serviceId==string.Empty)serviceId=null;
        if(serviceId is not null&&!Regex.IsMatch(serviceId,@"\A[a-z0-9][a-z0-9-]{0,63}\z")){field="serviceId";return false;}
        var name=input.Name?.Trim();
        if(!ValidName(name)){field="name";return false;}
        if(input.AmountMinor is not (>=0 and <=MaxAmountMinor)){field="amountMinor";return false;}
        if(CurrencyMinorDigits(input.Currency)<0){field="currency";return false;}
        if(input.Interval is not ("daily" or "weekly" or "monthly" or "yearly")){field="interval";return false;}
        var started=today;
        if(input.StartedDate is not null&&!ParseDate(input.StartedDate,out started)){field="startedDate";return false;}
        if(!ParseDate(input.NextPaymentDate,out var next)||next<started){field="nextPaymentDate";return false;}
        if(input.TrialEndDate is not null&&(!ParseDate(input.TrialEndDate,out var trial)||trial!=next))
        {field="trialEndDate";return false;}
        data=new(serviceId,name!,input.AmountMinor!.Value,input.Currency!,input.Interval!,
            started.ToString("yyyy-MM-dd",CultureInfo.InvariantCulture),
            next.ToString("yyyy-MM-dd",CultureInfo.InvariantCulture),input.TrialEndDate);
        field=null;
        return true;
    }
    // Search accepts a company name, not a URL, email address, card number,
    // phone number, free-form description, or search operator expression.
    public static bool TryCompanyQuery(string? input,out string query)
    {
        query=input?.Trim()??"";
        if(query.Length is <2 or >80||!query.Any(char.IsLetter)||Regex.IsMatch(query,@"[\p{Nd}][\p{Nd}\p{Zs}\-]{4,}[\p{Nd}]")
            ||!Regex.IsMatch(query,@"\A[\p{L}\p{M}\p{Nd}\p{Zs}&'’.\-]+\z"))return false;
        query=Regex.Replace(query,@"\p{Zs}+"," ");
        // Reject domain-like strings and conceal internal identifiers.
        return !Regex.IsMatch(query,@"\.[\p{L}]{2,24}\z");
    }
}
