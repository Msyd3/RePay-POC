using System.Text.RegularExpressions;

namespace RePay.WhatsAppPoc.Services;

public static class WalletRegistrationName
{
    public static bool ValidLegalVersion(string? value)=>value is not null&&Regex.IsMatch(value,@"\A[a-zA-Z0-9._-]{1,80}\z");
    public static bool TryValidateEmail(string? email,out string normalized)
    {
        normalized=(email??"").Trim();
        var parts=normalized.Split('@');
        if(normalized.Length>254||parts.Length!=2||parts[0].Length>64)return false;
        var labels=parts[1].Split('.');
        if(!Regex.IsMatch(parts[0],@"\A[A-Za-z0-9!#$%&'*+/=?^_`{|}~-]+(?:\.[A-Za-z0-9!#$%&'*+/=?^_`{|}~-]+)*\z")||labels.Length<2||labels.Any(label=>!Regex.IsMatch(label,@"\A[A-Za-z0-9](?:[A-Za-z0-9-]{0,61}[A-Za-z0-9])?\z")))return false;
        // Canonical form is the whole address lowercased: it is the unique
        // identity key for verified/contact emails, so case variants of the
        // local part must not become distinct accounts.
        normalized=normalized.ToLowerInvariant();
        return true;
    }
    public static bool TryValidate(string? name,out string normalized)
    {
        normalized=Regex.Replace((name??"").Trim(),@"\s+"," ");
        if(normalized.Length>80)return false;
        var names=normalized.Split(' ');
        return names.Length==2&&names.All(n=>Regex.IsMatch(n,@"\A\p{L}[\p{L}\p{M}]*\z")&&Regex.Matches(n,@"\p{L}").Count>=3);
    }
}
