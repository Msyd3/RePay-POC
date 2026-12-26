using System.Globalization;
using System.Text;
using System.Text.RegularExpressions;

namespace RePay.WhatsAppPoc.Services;

// Test-card display label only. It never changes card identity, network,
// masked digits, agent preferences, or payment authority. Do not collect
// secrets, card numbers, verification codes, or personal contact details.
public static class WalletCardNickname
{
    public const int MaxLength=40;
    public static bool TryNormalize(string? input,out string? nickname)
    {
        nickname=null;
        if(input is null)return true;
        // Bound work before normalization; no controls or format characters.
        if(input.Length>160||input.Any(c=>char.IsControl(c)||char.GetUnicodeCategory(c)==UnicodeCategory.Format))return false;
        string text;
        try{text=Regex.Replace(input.Normalize(NormalizationForm.FormC).Trim(),@"\p{Zs}+"," ");}
        catch(ArgumentException){return false;}
        if(text.Length==0)return true;
        if(text.Length>MaxLength||!text.Any(char.IsLetter)||text.Count(char.IsDigit)>4
            ||!Regex.IsMatch(text,@"\A[\p{L}\p{M}\p{Nd} &.'’_()\-]+\z")
            ||Regex.IsMatch(text,@"\b(?:cvv|cvc|pan|pin|otp|password|security code|card number|رمز التحقق|رقم البطاقة|الرقم السري|كلمة المرور)\b",RegexOptions.IgnoreCase|RegexOptions.CultureInvariant))return false;
        nickname=text;return true;
    }
}
