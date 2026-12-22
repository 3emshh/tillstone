using System;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;
using Microsoft.Extensions.Localization;
using StellarDotnetSdk.Responses;
using Tillstone.Controllers;
using Tillstone.Payments;

namespace Tillstone.Services;

// The calculations behind a refund, without a database or a network.
internal static class StellarRefundRules
{
    // Stellar's base reserve is 0.5 XLM (base_reserve_in_stroops in Horizon's ledgers). An account must keep
    // two of them, plus one for each entry it holds or sponsors.
    private const decimal BaseReserve = 0.5m;

    // How long after its time limit a transaction that cannot be found counts as never arrived.
    internal static readonly TimeSpan ExpiryMargin = TimeSpan.FromMinutes(5);

    // The payment minus every refund that arrived or may still arrive.
    public static decimal Refundable(decimal paid, IEnumerable<StellarRefund> refunds) =>
        Math.Max(0, paid - refunds.Where(r => r.Status != StellarRefundStatus.Failed).Sum(r => r.Amount));

    // Returns an error message, or null when the amount can be refunded.
    public static LocalizedString ReadAmount(string text, decimal refundable, string currency, IStringLocalizer localizer, out decimal amount)
    {
        if (!decimal.TryParse((text ?? "").Trim(), NumberStyles.AllowDecimalPoint, CultureInfo.InvariantCulture, out amount) || amount <= 0)
            return localizer["Enter an amount above 0, with a dot for the decimals."];
        if (decimal.Round(amount, 7) != amount)
            return localizer["Stellar amounts have at most 7 decimals."];
        if (amount > refundable)
            return localizer["At most {0} of this payment can still be refunded.", $"{UIStellarWalletController.Format(refundable)} {currency}"];
        return null;
    }

    // 2% below the quote, rounded down to a stroop.
    public static decimal MinimumReceived(decimal quote) => decimal.Floor(quote * 0.98m * 10_000_000m) / 10_000_000m;

    // What the account can send: not what open offers hold, and for XLM not the reserve either.
    public static decimal Spendable(AccountResponse account, StellarAsset asset)
    {
        var balance = Find(account, asset);
        if (balance is null)
            return 0;
        var amount = Parse(balance.BalanceString) - Parse(balance.SellingLiabilities);
        if (asset.Issuer.Length == 0)
            amount -= BaseReserve * (2 + account.SubentryCount + account.NumberSponsoring - account.NumberSponsored);
        return Math.Max(0, amount);
    }

    // Every account can hold XLM. Another asset needs an authorized trustline with enough room.
    public static bool CanReceive(AccountResponse account, StellarAsset asset, decimal amount)
    {
        if (asset.Issuer.Length == 0)
            return true;
        var trustline = Find(account, asset);
        return trustline != null && trustline.IsAuthorized != false
               && Parse(trustline.Limit) - Parse(trustline.BalanceString) - Parse(trustline.BuyingLiabilities) >= amount;
    }

    // SEP-0029: an exchange can mark its account so that wallets refuse a payment without a memo.
    public static bool RequiresMemo(AccountResponse account) =>
        account.Data.TryGetValue("config.memo_required", out var value) && value == "MQ=="; // "1" in base64

    // What Stellar's answer to a submitted transaction means. Without result codes nothing is certain. A used
    // sequence number is not certain either: this same transaction may be the one that used it.
    public static StellarRefundStatus StatusAfterSubmit(SubmitTransactionResponse response)
    {
        if (response is { IsSuccess: true })
            return StellarRefundStatus.Completed;
        var code = response?.SubmitTransactionResponseExtras?.ExtrasResultCodes?.TransactionResultCode;
        return string.IsNullOrEmpty(code) || code == "tx_bad_seq" ? StellarRefundStatus.Pending : StellarRefundStatus.Failed;
    }

    // Stellar does not know the transaction. That only proves it never arrived when Horizon has every
    // ledger from before the refund was made until well after its time limit.
    public static bool NeverArrived(StellarRefund refund, DateTimeOffset firstLedger, DateTimeOffset latestLedger) =>
        firstLedger < refund.CreatedAt && latestLedger > refund.ValidUntil + ExpiryMargin;

    public static decimal Parse(string amount) =>
        string.IsNullOrEmpty(amount) ? 0 : decimal.Parse(amount, CultureInfo.InvariantCulture);

    private static Balance Find(AccountResponse account, StellarAsset asset) =>
        account.Balances.FirstOrDefault(b => asset.Matches(b.AssetType, b.AssetCode, b.AssetIssuer));
}
