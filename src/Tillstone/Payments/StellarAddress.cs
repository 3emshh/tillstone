using System;

namespace Tillstone.Payments;

public static class StellarAddress
{
    // Returns an error message, or null when the address is a valid public Stellar address.
    public static string Validate(string address)
    {
        address = (address ?? "").Trim();
        if (address.StartsWith("S", StringComparison.Ordinal))
            return "This looks like a secret key. Never paste a secret key here. Enter your public Stellar address (starts with G).";
        if (!StellarDotnetSdk.StrKey.IsValidEd25519PublicKey(address))
            return "Enter a valid public Stellar address (starts with G).";
        return null;
    }
}
