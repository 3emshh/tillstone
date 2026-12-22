using System;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;
using System.Text.Json;
using Tillstone.Payments;

namespace Tillstone.Services;

// What Tillstone needs to know about a Stellar account. The SDK refuses the whole account when a field it never uses
// is empty: Horizon answers last_modified_time: null when the account did not change since the first ledger it has.
// Without the sequence number, the balances or their assets the account cannot be read. Any other missing number
// counts as 0: Stellar itself refuses a transaction that sends or holds too much.
public sealed record StellarAccount(long Sequence, long SubentryCount, long NumSponsoring, long NumSponsored, bool RequiresMemo,
    IReadOnlyList<StellarBalance> Balances)
{
    // Stellar's base reserve is 0.5 XLM (base_reserve_in_stroops in Horizon's ledgers). An account must keep
    // two of them, plus one for each entry it holds or sponsors.
    private const decimal BaseReserve = 0.5m;

    public static StellarAccount Read(JsonElement account)
    {
        var balances = HorizonJson.Field(account, "balances");
        if (balances.ValueKind != JsonValueKind.Array)
            throw HorizonJson.Unreadable("balances");
        var data = HorizonJson.Field(account, "data");
        return new StellarAccount(
            long.TryParse(HorizonJson.Required(account, "sequence"), NumberStyles.None, CultureInfo.InvariantCulture, out var sequence)
                ? sequence
                : throw HorizonJson.Unreadable("sequence"),
            Count(account, "subentry_count"),
            Count(account, "num_sponsoring"),
            Count(account, "num_sponsored"),
            // SEP-0029: an exchange can mark its account so that wallets refuse a payment without a memo.
            // Without data it is not known, and a missing memo can cost the customer the money.
            data.ValueKind != JsonValueKind.Object || HorizonJson.Optional(data, "config.memo_required") == "MQ==", // "1" in base64
            balances.EnumerateArray().Select(StellarBalance.Read).ToList());
    }

    public bool HasTrustline(StellarAsset asset) => Find(asset) != null;

    // What the account can send: not what open offers hold, nothing from a trustline that the issuer froze, and for XLM
    // not the reserve either.
    public decimal Spendable(StellarAsset asset)
    {
        var balance = Find(asset);
        if (balance is not { IsAuthorized: true })
            return 0;
        var amount = balance.Amount - balance.SellingLiabilities;
        if (asset.Issuer.Length == 0)
            amount -= BaseReserve * (2 + SubentryCount + NumSponsoring - NumSponsored);
        return Math.Max(0, amount);
    }

    // Every account can hold XLM. Another asset needs an authorized trustline with enough room.
    public bool CanReceive(StellarAsset asset, decimal amount)
    {
        if (asset.Issuer.Length == 0)
            return true;
        var trustline = Find(asset);
        return trustline is { IsAuthorized: true } && trustline.Limit - trustline.Amount - trustline.BuyingLiabilities >= amount;
    }

    private StellarBalance Find(StellarAsset asset) =>
        Balances.FirstOrDefault(b => asset.Matches(b.AssetType, b.AssetCode, b.AssetIssuer));

    private static long Count(JsonElement account, string name)
    {
        var value = HorizonJson.Field(account, name);
        return value.ValueKind == JsonValueKind.Number && value.TryGetInt64(out var count) ? count : 0;
    }
}

// The code and the issuer are null for XLM and for a share in a liquidity pool.
public sealed record StellarBalance(string AssetType, string AssetCode, string AssetIssuer, decimal Amount,
    decimal SellingLiabilities, decimal BuyingLiabilities, decimal Limit, bool IsAuthorized)
{
    public static StellarBalance Read(JsonElement balance) => new(
        HorizonJson.Required(balance, "asset_type"),
        HorizonJson.Optional(balance, "asset_code"),
        HorizonJson.Optional(balance, "asset_issuer"),
        Number(balance, "balance"),
        Number(balance, "selling_liabilities"),
        Number(balance, "buying_liabilities"),
        Number(balance, "limit"),
        HorizonJson.Field(balance, "is_authorized").ValueKind != JsonValueKind.False);

    private static decimal Number(JsonElement balance, string name) =>
        decimal.TryParse(HorizonJson.Optional(balance, name), NumberStyles.AllowDecimalPoint, CultureInfo.InvariantCulture, out var amount) ? amount : 0;
}
