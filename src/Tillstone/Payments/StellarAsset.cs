using BTCPayServer.Payments;

namespace Tillstone.Payments;

public record StellarAsset(string Code, string Name, string Issuer, int Divisibility, string PrettyName)
{
    public PaymentMethodId PaymentMethodId => new($"{Code}-STELLAR");

    // True when a payment Horizon reports (asset_type, asset_code, asset_issuer) is in this asset:
    // native for XLM, otherwise the code and the issuer must both match.
    public bool Matches(string assetType, string assetCode, string assetIssuer) =>
        Issuer.Length == 0
            ? assetType == "native"
            : assetCode == Code && assetIssuer == Issuer;

    public static readonly StellarAsset Xlm = new("XLM", "Stellar Lumens", "", 7, "Stellar (XLM)");

    // Circle USDC on Stellar TESTNET (issuer from developers.circle.com). Mainnet comes later.
    public static readonly StellarAsset Usdc = new("USDC", "USD Coin", "GBBD47IF6LWK7P7MDEVSCWR7DPUWV3NY3DTQEVFL4NAT4AQH3ZLLFLA5", 7, "Stellar (USDC)");

    public static readonly StellarAsset[] All = { Xlm, Usdc };
}
