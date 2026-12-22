using System.Globalization;
using StellarDotnetSdk;
using StellarDotnetSdk.Accounts;
using StellarDotnetSdk.Exceptions;
using StellarDotnetSdk.Memos;
using StellarDotnetSdk.Operations;
using StellarDotnetSdk.Requests;
using StellarDotnetSdk.Responses;
using StellarDotnetSdk.Transactions;
using TimeBounds = StellarDotnetSdk.Transactions.TimeBounds;

// Builds, signs and sends a transaction on Stellar testnet. The messages are written for whoever runs the demo.
static class TestnetPayments
{
    // In stroops (0.02 XLM), like Tillstone's wallet button. Stellar charges only what is needed at that moment.
    public const uint MaxFee = 200_000;

    private const int MinutesValid = 5;

    // The SDK would read "8,96" as 896.
    public static string ReadAmount(string text) =>
        decimal.TryParse(text, NumberStyles.AllowDecimalPoint, CultureInfo.InvariantCulture, out var amount)
        && amount > 0 && decimal.Round(amount, 7) == amount
            ? amount.ToString("0.#######", CultureInfo.InvariantCulture)
            : throw new InvalidOperationException($"'{text}' is not an amount. Use a dot for the decimals, at most 7 of them, for example 8.96.");

    public static Transaction Build(ITransactionBuilderAccount source, Operation operation, string? memo)
    {
        var builder = new TransactionBuilder(source)
            .SetFee(MaxFee)
            .AddOperation(operation)
            .AddTimeBounds(new TimeBounds(0, DateTimeOffset.UtcNow.AddMinutes(MinutesValid).ToUnixTimeSeconds()));
        if (memo != null)
            builder.AddMemo(Memo.Text(memo));
        return builder.Build();
    }

    // Returns the transaction hash.
    public static async Task<string> Send(Server server, KeyPair source, Operation operation, string? memo)
    {
        AccountResponse account;
        try
        {
            account = await server.Accounts.Account(source.AccountId);
        }
        catch (HttpResponseException e) when (e.StatusCode == 404)
        {
            throw new InvalidOperationException($"The account {source.AccountId} does not exist on Stellar testnet. Testnet is reset now and then, which removes every account.");
        }
        var transaction = Build(account, operation, memo);
        transaction.Sign(source, Network.Test());
        SubmitTransactionResponse? result;
        try
        {
            result = await server.SubmitTransaction(transaction);
        }
        catch (Exception e) when (e is SubmitTransactionTimeoutResponseException or TaskCanceledException or HttpRequestException)
        {
            var hash = Convert.ToHexStringLower(transaction.Hash(Network.Test()));
            throw new InvalidOperationException($"Stellar did not answer in time. The transaction can still arrive in the next {MinutesValid} minutes, so look at https://stellar.expert/explorer/testnet/tx/{hash} before you try again.");
        }
        return result is { IsSuccess: true } ? result.Hash! : throw new InvalidOperationException(ExplainRefusal(result));
    }

    private static string ExplainRefusal(SubmitTransactionResponse? result)
    {
        var codes = result?.SubmitTransactionResponseExtras?.ExtrasResultCodes;
        var all = new[] { codes?.TransactionResultCode }.Concat(codes?.OperationsResultCodes ?? []).Where(c => !string.IsNullOrEmpty(c)).ToList();
        if (all.Count == 0)
            return "Stellar refused the transaction without a reason.";
        var reason = all[^1] switch
        {
            "op_underfunded" or "tx_insufficient_balance" => "the account has too little to send this",
            "op_src_no_trust" => "the account has no trustline for the asset it sends",
            "op_no_trust" => "the receiver has no trustline for this asset",
            "op_no_destination" => "the receiver's account does not exist",
            "op_too_few_offers" => "nobody on the testnet exchange offers this conversion right now",
            "op_over_source_max" => "the conversion costs more than the highest amount you gave",
            "op_low_reserve" => "the account has too little XLM for the reserve",
            _ => "see the codes"
        };
        return $"Stellar refused the transaction: {reason} ({string.Join(", ", all)}).";
    }
}
