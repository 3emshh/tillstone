using System.Globalization;
using System.Linq;
using StellarDotnetSdk.Assets;
using StellarDotnetSdk.Responses;
using Tillstone.Payments;

namespace Tillstone.Services;

// What a payment in the checkout and a refund have in common.
internal static class StellarTransactions
{
    // The most someone can pay as network fee, in stroops (0.02 XLM). Stellar charges only what is
    // needed at that moment; the SDK default of 100 can be refused when the network is busy.
    public const uint MaxFee = 200_000;

    public static string Format(decimal value) => value.ToString("0.#######", CultureInfo.InvariantCulture);

    public static Asset ToSdkAsset(StellarAsset asset) =>
        asset.Issuer.Length == 0
            ? new AssetTypeNative()
            : new AssetTypeCreditAlphaNum4(asset.Code, asset.Issuer);

    // For example "tx_failed, op_underfunded". Null or empty when Stellar did not say why.
    public static string RefusalCodes(SubmitTransactionResponse result)
    {
        var codes = result?.SubmitTransactionResponseExtras?.ExtrasResultCodes;
        return codes is null
            ? null
            : string.Join(", ", new[] { codes.TransactionResultCode }
                .Concat(codes.OperationsResultCodes ?? new())
                .Where(c => !string.IsNullOrEmpty(c)));
    }
}
