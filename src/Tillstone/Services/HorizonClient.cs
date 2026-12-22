using System;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;
using System.Net;
using System.Net.Http;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;
using StellarDotnetSdk.Exceptions;
using StellarDotnetSdk.Requests;
using static Tillstone.Services.HorizonJson;

namespace Tillstone.Services;

// Reads payments, accounts and ledger times from Horizon. The SDK refuses a whole answer when one field has a form it does
// not know, so this gives payments as raw records, to read one by one, see IncomingPayment. StellarAccount reads an account.
public class HorizonClient(HttpClient http, string horizonUrl)
{
    public const int PageSize = 200;

    // The payments after the cursor, oldest first.
    public async Task<List<JsonElement>> GetPayments(string address, string cursor, CancellationToken cancellationToken)
    {
        var page = await Get($"accounts/{address}/payments?join=transactions&order=asc&limit={PageSize}&cursor={cursor}", cancellationToken);
        return page.GetProperty("_embedded").GetProperty("records").EnumerateArray().ToList();
    }

    // The latest payments, newest first. Before is the paging token of the last payment on the page before this one.
    public async Task<List<JsonElement>> GetLatestPayments(string address, long? before, CancellationToken cancellationToken)
    {
        var page = await Get($"accounts/{address}/payments?join=transactions&order=desc&limit={PageSize}" + (before is null ? "" : $"&cursor={before}"), cancellationToken);
        return page.GetProperty("_embedded").GetProperty("records").EnumerateArray().ToList();
    }

    // Returns null when Horizon does not have this operation, or no longer.
    public async Task<JsonElement?> GetOperation(long id, CancellationToken cancellationToken)
    {
        try
        {
            return await Get($"operations/{id}?join=transactions", cancellationToken);
        }
        catch (HttpResponseException e) when (e.StatusCode is (int)HttpStatusCode.NotFound or (int)HttpStatusCode.Gone)
        {
            return null;
        }
    }

    // Returns null when the account does not exist.
    public async Task<StellarAccount> GetAccount(string address, CancellationToken cancellationToken)
    {
        try
        {
            return StellarAccount.Read(await Get($"accounts/{address}", cancellationToken));
        }
        catch (HttpResponseException e) when (e.StatusCode == (int)HttpStatusCode.NotFound)
        {
            return null;
        }
    }

    // Returns null when the ledger is older than the history this Horizon keeps.
    public async Task<DateTimeOffset?> GetLedgerCloseTime(long ledger, CancellationToken cancellationToken)
    {
        try
        {
            return (await Get($"ledgers/{ledger}", cancellationToken)).GetProperty("closed_at").GetDateTimeOffset();
        }
        catch (HttpResponseException e) when (e.StatusCode == (int)HttpStatusCode.Gone)
        {
            return null;
        }
    }

    private async Task<JsonElement> Get(string path, CancellationToken cancellationToken)
    {
        using var response = await http.GetAsync($"{horizonUrl}/{path}", cancellationToken);
        if (response.StatusCode == HttpStatusCode.TooManyRequests)
            throw new TooManyRequestsException(response.Headers.TryGetValues("Retry-After", out var values) ? values.First() : null);
        if (!response.IsSuccessStatusCode)
            throw new HttpResponseException((int)response.StatusCode, response.ReasonPhrase);
        using var document = JsonDocument.Parse(await response.Content.ReadAsStringAsync(cancellationToken));
        return document.RootElement.Clone();
    }
}

// A payment as the listener sees it, whatever the Stellar operation type. PaidWith is set only for path payments.
// FromMuxed is set only when the customer paid from an address that starts with M: the account in From with a number for one of its users.
public sealed record IncomingPayment(string Id, string TransactionHash, bool TransactionSuccessful, DateTimeOffset CreatedAt,
    string From, string To, string AssetType, string AssetCode, string AssetIssuer, decimal Amount,
    string MemoType, string Memo, string PaidWith, string FromMuxed)
{
    // Returns null for an operation that is not a payment. Throws FormatException when a field the listener needs cannot be read.
    public static IncomingPayment Read(JsonElement record)
    {
        var type = Required(record, "type");
        return type is "payment" or "path_payment_strict_receive" or "path_payment_strict_send"
            ? Read(record, record, type == "payment" ? null : ReadPaidWith(record))
            : null;
    }

    // The transfers to this address by a contract, in any asset. Empty for any other operation.
    public static List<IncomingPayment> ReadContractTransfers(JsonElement record, string address)
    {
        var changes = Field(record, "asset_balance_changes");
        if (Required(record, "type") != "invoke_host_function" || changes.ValueKind != JsonValueKind.Array)
            return [];
        return changes.EnumerateArray()
            .Where(change => Optional(change, "type") == "transfer" && Optional(change, "to") == address)
            .Select(change => Read(record, change, null))
            .ToList();
    }

    // The transfer has the sender, the receiver, the asset and the amount. For a plain payment that is the operation itself.
    private static IncomingPayment Read(JsonElement record, JsonElement transfer, string paidWith)
    {
        var assetType = Required(transfer, "asset_type");
        var isNative = assetType == "native";
        return new IncomingPayment(
            Required(record, "id"),
            Required(record, "transaction_hash"),
            Field(record, "transaction_successful").ValueKind switch
            {
                JsonValueKind.True => true,
                JsonValueKind.False => false,
                _ => throw Unreadable("transaction_successful")
            },
            DateTimeOffset.TryParse(Required(record, "created_at"), CultureInfo.InvariantCulture, DateTimeStyles.AssumeUniversal | DateTimeStyles.AdjustToUniversal, out var createdAt)
                ? createdAt
                : throw Unreadable("created_at"),
            Required(transfer, "from"),
            Required(transfer, "to"),
            assetType,
            isNative ? null : Required(transfer, "asset_code"),
            isNative ? null : Required(transfer, "asset_issuer"),
            decimal.TryParse(Required(transfer, "amount"), NumberStyles.AllowDecimalPoint, CultureInfo.InvariantCulture, out var amount)
                ? amount
                : throw Unreadable("amount"),
            Required(Field(record, "transaction"), "memo_type"),
            Optional(Field(record, "transaction"), "memo"),
            paidWith,
            Optional(transfer, "from_muxed"));
    }

    // The place of a record in the list, also for operations that are not a payment.
    public static string ReadPagingToken(JsonElement record)
    {
        var token = Required(record, "paging_token");
        return long.TryParse(token, NumberStyles.None, CultureInfo.InvariantCulture, out _) ? token : throw Unreadable("paging_token");
    }

    public static string ReadTransactionHash(JsonElement record) => Optional(record, "transaction_hash") ?? "unknown";

    // Only shown to the merchant, so a payment without these fields still counts.
    private static string ReadPaidWith(JsonElement record)
    {
        var amount = Optional(record, "source_amount");
        var label = StellarListener.AssetLabel(Optional(record, "source_asset_type"), Optional(record, "source_asset_code"));
        return amount is null || label is null ? null : $"{amount} {label}";
    }
}

// Reads one field of Horizon's JSON.
internal static class HorizonJson
{
    public static JsonElement Field(JsonElement parent, string name) =>
        parent.ValueKind == JsonValueKind.Object && parent.TryGetProperty(name, out var value) ? value : default;

    public static string Optional(JsonElement parent, string name)
    {
        var value = Field(parent, name);
        return value.ValueKind == JsonValueKind.String ? value.GetString() : null;
    }

    public static string Required(JsonElement parent, string name) => Optional(parent, name) ?? throw Unreadable(name);

    public static System.FormatException Unreadable(string name) => new($"Horizon's {name} is missing or not readable");
}
