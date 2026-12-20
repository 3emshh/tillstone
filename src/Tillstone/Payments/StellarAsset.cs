using BTCPayServer.Payments;

namespace Tillstone.Payments;

// One Stellar asset Tillstone accepts. StellarNetwork holds the assets of the network in use.
public record StellarAsset(string Code, string Name, string Issuer, int Divisibility, string PrettyName)
{
    public PaymentMethodId PaymentMethodId => new($"{Code}-STELLAR");

    // True when a payment Horizon reports (asset_type, asset_code, asset_issuer) is in this asset:
    // native for XLM, otherwise the code and the issuer must both match.
    public bool Matches(string assetType, string assetCode, string assetIssuer) =>
        Issuer.Length == 0
            ? assetType == "native"
            : assetCode == Code && assetIssuer == Issuer;
}
