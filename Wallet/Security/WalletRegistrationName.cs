using System.Text.RegularExpressions;

namespace RePay.WhatsAppPoc.Services;

public static class WalletRegistrationName
{
    public static bool ValidLegalVersion(string? value)=>value is not null&&Regex.IsMatch(value,@"\A[a-zA-Z0-9._-]{1,80}\z");
    public static bool TryValidate(string? name,out string normalized)
    {
        normalized=Regex.Replace((name??"").Trim(),@"\s+"," ");
        if(normalized.Length>80)return false;
        var names=normalized.Split(' ');
        return names.Length==2&&names.All(n=>Regex.IsMatch(n,@"\A\p{L}[\p{L}\p{M}]*\z")&&Regex.Matches(n,@"\p{L}").Count>=3);
    }
}
