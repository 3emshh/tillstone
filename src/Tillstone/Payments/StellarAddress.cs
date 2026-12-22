using System.Text.RegularExpressions;
using Microsoft.Extensions.Localization;

namespace Tillstone.Payments;

public static partial class StellarAddress
{
    // Returns an error message, or null when the address is a valid public Stellar address.
    public static LocalizedString Validate(string address, IStringLocalizer localizer)
    {
        address = (address ?? "").Trim();
        if (StellarDotnetSdk.StrKey.IsValidEd25519PublicKey(address))
            return null;
        if (LooksLikeSecretKey(address))
            return localizer["This looks like a secret key. Never paste a secret key here. Enter your public Stellar address (starts with G)."];
        return localizer["Enter a valid public Stellar address (starts with G)."];
    }

    // True when the text is or contains a secret key: an S and 55 more characters. Text that only starts
    // with an S counts too, because it can be a part of a key.
    public static bool LooksLikeSecretKey(string text) => text.StartsWith('S') || SecretKey().IsMatch(text);

    [GeneratedRegex(@"S(\s*[A-Z2-7]){55}", RegexOptions.IgnoreCase | RegexOptions.CultureInvariant)]
    private static partial Regex SecretKey();
}
