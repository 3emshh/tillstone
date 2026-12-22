namespace Tillstone.Payments;

// The Stellar network Tillstone works on. Plugin.Execute picks it from BTCPay Server's own network,
// the way BTCPay's Bitcoin support and the Monero plugin pick their block explorer:
// Stellar mainnet when BTCPay runs on mainnet, Stellar testnet for every other BTCPay network.
public record StellarNetwork(string Name, string HorizonUrl, string ExplorerTxUrl, string UsdcIssuer, string EurcIssuer, string Passphrase)
{
    // Circle's issuers, from developers.circle.com/stablecoins/usdc-contract-addresses and
    // developers.circle.com/stablecoins/eurc-contract-addresses. Other issuers use the same codes.
    public static readonly StellarNetwork Mainnet = new("mainnet",
        "https://horizon.stellar.org",
        "https://stellar.expert/explorer/public/tx/{0}",
        "GA5ZSEJYB37JRC5AVCIA5MOP4RHTM335X2KGX3IHOJAPP5RE34K4KZVN",
        "GDHU6WRG4IEQXM5NZ4BMPKOXHW76MZM4Y2IEMFDVXBSDP6SJY4ITNPP2",
        StellarDotnetSdk.Network.PublicPassphrase);

    public static readonly StellarNetwork Testnet = new("testnet",
        "https://horizon-testnet.stellar.org",
        "https://stellar.expert/explorer/testnet/tx/{0}",
        "GBBD47IF6LWK7P7MDEVSCWR7DPUWV3NY3DTQEVFL4NAT4AQH3ZLLFLA5",
        "GB3Q6QDZYTHWT7E5PVS3W7FUT5GVAFC5KSZFFLPU25GO7VTC3NM2ZTVO",
        StellarDotnetSdk.Network.TestnetPassphrase);

    public StellarAsset Xlm { get; } = new("XLM", "Stellar Lumens", "", 7, "Stellar (XLM)");

    public StellarAsset Usdc { get; } = new("USDC", "USD Coin", UsdcIssuer, 7, "Stellar (USDC)");

    public StellarAsset Eurc { get; } = new("EURC", "EURC", EurcIssuer, 7, "Stellar (EURC)");

    public StellarAsset[] Assets => new[] { Xlm, Usdc, Eurc };
}
