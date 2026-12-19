using BTCPayServer.Payments;

namespace Tillstone.Payments;

public record StellarAsset(string Code, string Name, string Issuer, int Divisibility, string PrettyName)
{
    public PaymentMethodId PaymentMethodId => new($"{Code}-STELLAR");

    public static readonly StellarAsset Xlm = new("XLM", "Stellar Lumens", "", 7, "Stellar (XLM)");

    // Circle USDC on Stellar TESTNET (issuer from developers.circle.com). Mainnet comes later.
    public static readonly StellarAsset Usdc = new("USDC", "USD Coin", "GBBD47IF6LWK7P7MDEVSCWR7DPUWV3NY3DTQEVFL4NAT4AQH3ZLLFLA5", 7, "Stellar (USDC)");

    public static readonly StellarAsset[] All = { Xlm, Usdc };
}
