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

namespace Tillstone.Services;

// Reads payments and ledger times from Horizon. The SDK refuses a whole page when one record has a form it does not know,
// so the listener gets the raw records here and reads them one by one, see IncomingPayment.
public class HorizonClient(HttpClient http, string horizonUrl)
{
    public const int PageSize = 200;

    // The payments after the cursor, oldest first.
    public async Task<List<JsonElement>> GetPayments(string address, string cursor, CancellationToken cancellationToken)
    {
        var page = await Get($"accounts/{address}/payments?join=transactions&order=asc&limit={PageSize}&cursor={cursor}", cancellationToken);
        return page.GetProperty("_embedded").GetProperty("records").EnumerateArray().ToList();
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
public sealed record IncomingPayment(string Id, string TransactionHash, bool TransactionSuccessful, DateTimeOffset CreatedAt,
    string From, string To, string AssetType, string AssetCode, string AssetIssuer, decimal Amount,
    string MemoType, string Memo, string PaidWith)
{
    // Returns null for an operation that is not a payment. Throws FormatException when a field the listener needs cannot be read.
    public static IncomingPayment Read(JsonElement record)
    {
        var type = Required(record, "type");
        if (type is not ("payment" or "path_payment_strict_receive" or "path_payment_strict_send"))
            return null;

        var assetType = Required(record, "asset_type");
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
            Required(record, "from"),
            Required(record, "to"),
            assetType,
            isNative ? null : Required(record, "asset_code"),
            isNative ? null : Required(record, "asset_issuer"),
            decimal.TryParse(Required(record, "amount"), NumberStyles.AllowDecimalPoint, CultureInfo.InvariantCulture, out var amount)
                ? amount
                : throw Unreadable("amount"),
            Required(Field(record, "transaction"), "memo_type"),
            Optional(Field(record, "transaction"), "memo"),
            type == "payment" ? null : ReadPaidWith(record));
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

    private static JsonElement Field(JsonElement parent, string name) =>
        parent.ValueKind == JsonValueKind.Object && parent.TryGetProperty(name, out var value) ? value : default;

    private static string Optional(JsonElement parent, string name)
    {
        var value = Field(parent, name);
        return value.ValueKind == JsonValueKind.String ? value.GetString() : null;
    }

    private static string Required(JsonElement parent, string name) => Optional(parent, name) ?? throw Unreadable(name);

    private static System.FormatException Unreadable(string name) => new($"Horizon's {name} is missing or not readable");
}
