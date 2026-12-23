using System.Globalization;
using System.Net;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json.Nodes;
using System.Web;
using StellarDotnetSdk.Accounts;
using Tillstone.Payments;

namespace Tillstone.Tests;

// The Stellar SDK keeps its HttpClient in a static field per request type, so tests with their own
// Horizon cannot run at the same time.
[CollectionDefinition(nameof(OwnHorizonCollection), DisableParallelization = true)]
public class OwnHorizonCollection : ICollectionFixture<ListenerDatabase>;

// Answers the listener's requests from memory, the way Horizon does.
internal sealed class FakeHorizon : HttpMessageHandler
{
    private readonly Dictionary<string, List<JsonObject>> accounts = new();

    // Path and query of every request, in order.
    public List<string> Requests { get; } = new();

    public long LatestLedger { get; set; } = 66_000_050;

    // The oldest ledger this Horizon still has.
    public long ElderLedger { get; set; } = 60_000_000;

    public double SecondsPerLedger { get; set; } = 5;

    // When the latest ledger closed, by the clock of the test.
    public Func<DateTimeOffset> LatestLedgerClosedAt { get; set; } = () => DateTimeOffset.UtcNow;

    // Return a response to answer a request in another way, or null for the normal answer.
    public Func<Uri, HttpResponseMessage?> Intercept { get; set; } = _ => null;

    // Set to let every request wait until the caller gives up.
    public bool NeverAnswers { get; set; }

    public long LedgerAt(DateTimeOffset time) => LatestLedger - (long)((DateTimeOffset.UtcNow - time).TotalSeconds / SecondsPerLedger);

    public string CreateAccount()
    {
        var address = KeyPair.Random().AccountId;
        accounts[address] = new List<JsonObject>();
        return address;
    }

    public void Add(string address, params JsonObject[] records) => accounts[address].AddRange(records);

    protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
    {
        var uri = request.RequestUri!;
        lock (Requests)
            Requests.Add(uri.PathAndQuery);
        if (NeverAnswers)
            await Task.Delay(Timeout.Infinite, cancellationToken);
        return Intercept(uri) ?? Answer(uri);
    }

    private HttpResponseMessage Answer(Uri uri) => uri.AbsolutePath.Split('/', StringSplitOptions.RemoveEmptyEntries) switch
    {
        ["accounts", var address, "payments"] when accounts.TryGetValue(address, out var records) => Payments(records, uri),
        ["operations", var id] => Operation(id, uri),
        ["ledgers", var ledger] => Ledger(long.Parse(ledger, CultureInfo.InvariantCulture)),
        [] => Root(),
        _ => Status(HttpStatusCode.NotFound)
    };

    // Like Horizon, this also finds an operation when the id has zeros in front.
    private HttpResponseMessage Operation(string id, Uri uri)
    {
        var record = accounts.Values.SelectMany(records => records).FirstOrDefault(r => (string)r["id"]! == id.TrimStart('0'));
        return record is null ? Status(HttpStatusCode.NotFound)
            : uri.Query != "?join=transactions" ? Status(HttpStatusCode.BadRequest)
            : Json(record.DeepClone());
    }

    private HttpResponseMessage Ledger(long ledger)
    {
        if (ledger > LatestLedger)
            return Status(HttpStatusCode.NotFound);
        if (ledger < ElderLedger)
            return Status(HttpStatusCode.Gone);
        var closedAt = DateTimeOffset.UtcNow.AddSeconds(-SecondsPerLedger * (LatestLedger - ledger));
        return Json(new JsonObject { ["sequence"] = ledger, ["closed_at"] = closedAt.ToString("yyyy-MM-ddTHH:mm:ssZ", CultureInfo.InvariantCulture) });
    }

    private HttpResponseMessage Root() => Json(new JsonObject
    {
        ["_links"] = Links("account", "accounts", "account_transactions", "assets", "claimable_balances", "effects", "fee_stats",
            "ledger", "ledgers", "liquidity_pools", "offer", "offers", "operation", "operations", "order_book", "payments", "self",
            "strict_receive_paths", "strict_send_paths", "trade_aggregations", "trades", "transaction", "transactions"),
        ["horizon_version"] = "test",
        ["core_version"] = "test",
        ["history_latest_ledger"] = LatestLedger,
        ["history_latest_ledger_closed_at"] = LatestLedgerClosedAt().ToString("yyyy-MM-ddTHH:mm:ssZ", CultureInfo.InvariantCulture),
        ["history_elder_ledger"] = ElderLedger,
        ["core_latest_ledger"] = LatestLedger,
        ["network_passphrase"] = "test",
        ["current_protocol_version"] = 30,
        ["core_supported_protocol_version"] = 30,
        ["supported_protocol_version"] = 30
    });

    private static HttpResponseMessage Payments(List<JsonObject> records, Uri uri)
    {
        var query = HttpUtility.ParseQueryString(uri.Query);
        if (query["join"] != "transactions")
            return Status(HttpStatusCode.BadRequest);
        var ascending = query["order"] == "asc";
        var cursor = long.Parse(query["cursor"] ?? (ascending ? "0" : long.MaxValue.ToString(CultureInfo.InvariantCulture)), CultureInfo.InvariantCulture);
        // The id and the paging token are the same number. A test can break one of them, so the other gives the place in the list.
        long Position(JsonObject record) => long.TryParse((string?)record["paging_token"], CultureInfo.InvariantCulture, out var position)
            ? position
            : long.Parse((string)record["id"]!, CultureInfo.InvariantCulture);
        var page = ascending
            ? records.Where(r => Position(r) > cursor).OrderBy(Position)
            : records.Where(r => Position(r) < cursor).OrderByDescending(Position);
        var selected = page.Take(int.Parse(query["limit"]!, CultureInfo.InvariantCulture)).Select(r => r.DeepClone()).ToArray();
        return Json(new JsonObject { ["_links"] = Links("self", "next", "prev"), ["_embedded"] = new JsonObject { ["records"] = new JsonArray(selected) } });
    }

    public static JsonObject Links(params string[] names) =>
        new(names.Select(name => KeyValuePair.Create<string, JsonNode?>(name, new JsonObject { ["href"] = "https://horizon.test/" + name })));

    public static HttpResponseMessage Json(JsonNode body) =>
        new(HttpStatusCode.OK) { Content = new StringContent(body.ToJsonString(), Encoding.UTF8, "application/hal+json") };

    public static HttpResponseMessage Status(HttpStatusCode status) =>
        new(status) { Content = new StringContent("{}", Encoding.UTF8, "application/problem+json") };

    public static HttpResponseMessage TooManyRequests(int retryAfterSeconds)
    {
        var response = Status(HttpStatusCode.TooManyRequests);
        response.Headers.Add("Retry-After", retryAfterSeconds.ToString(CultureInfo.InvariantCulture));
        return response;
    }
}

// Operations in the form Horizon returns them with join=transactions. The links and the XDR fields are placeholders.
internal static class HorizonRecords
{
    public static readonly string Customer = KeyPair.Random().AccountId;

    // The id Horizon gives the first operation of a transaction, also its paging token.
    public static string Id(long ledger, int transaction = 1) =>
        (ledger << 32 | (long)transaction << 12 | 1).ToString(CultureInfo.InvariantCulture);

    public static string Hash(long ledger, int transaction = 1) =>
        Convert.ToHexStringLower(SHA256.HashData(Encoding.UTF8.GetBytes(Id(ledger, transaction))));

    public static JsonObject Payment(long ledger, string to, string amount, string? memo, StellarAsset? asset = null, int transaction = 1)
    {
        var record = Operation("payment", ledger, memo, transaction);
        SetAsset(record, "", asset ?? StellarNetwork.Mainnet.Xlm);
        record["from"] = Customer;
        record["to"] = to;
        record["amount"] = amount;
        return record;
    }

    public static JsonObject PathPayment(string type, long ledger, string to, string amount, StellarAsset asset,
        string sourceAmount, StellarAsset sourceAsset, string memo)
    {
        var record = Operation(type, ledger, memo, 1);
        SetAsset(record, "", asset);
        record["from"] = Customer;
        record["to"] = to;
        record["amount"] = amount;
        record["path"] = new JsonArray();
        record[type == "path_payment_strict_send" ? "destination_min" : "source_max"] = "1.0000000";
        record["source_amount"] = sourceAmount;
        SetAsset(record, "source_", sourceAsset);
        return record;
    }

    // A contract call that mints or burns an asset. Horizon leaves out "from" for a mint and "to" for a burn.
    public static JsonObject ContractCall(long ledger, string balanceChange, string address, string? memo = null)
    {
        var record = Operation("invoke_host_function", ledger, memo, 1);
        record["function"] = "HostFunctionTypeHostFunctionTypeInvokeContract";
        record["parameters"] = new JsonArray();
        record["address"] = "";
        record["salt"] = "";
        var change = new JsonObject { ["type"] = balanceChange, [balanceChange == "mint" ? "to" : "from"] = address, ["amount"] = "10.0000000" };
        SetAsset(change, "", StellarNetwork.Mainnet.Usdc);
        record["asset_balance_changes"] = new JsonArray(change);
        return record;
    }

    public const string Contract = "CDLZFC3SYJYDZT7K67VZ75HPJVIEUVNIXF47ZG2FB2RMQQVU2HHGCYSC";

    // A contract call that sends assets to this address, for example from a contract wallet.
    public static JsonObject ContractTransfers(long ledger, string to, string? memo, params (string Amount, StellarAsset Asset)[] transfers)
    {
        var record = ContractCall(ledger, "transfer", to, memo);
        record["asset_balance_changes"] = new JsonArray(transfers.Select(t =>
        {
            var change = new JsonObject { ["type"] = "transfer", ["from"] = Contract, ["to"] = to, ["amount"] = t.Amount };
            SetAsset(change, "", t.Asset);
            return (JsonNode)change;
        }).ToArray());
        return record;
    }

    private static JsonObject Operation(string type, long ledger, string? memo, int transaction)
    {
        var id = Id(ledger, transaction);
        var hash = Hash(ledger, transaction);
        var joined = new JsonObject
        {
            ["_links"] = FakeHorizon.Links("self", "account", "ledger", "operations", "effects", "precedes", "succeeds", "transaction"),
            ["id"] = hash,
            ["paging_token"] = id,
            ["successful"] = true,
            ["hash"] = hash,
            ["ledger"] = ledger,
            ["created_at"] = "2026-12-22T15:01:00Z",
            ["source_account"] = Customer,
            ["source_account_sequence"] = "279004889479133581",
            ["fee_account"] = Customer,
            ["fee_charged"] = "100",
            ["max_fee"] = "1000000",
            ["operation_count"] = 1,
            ["envelope_xdr"] = "",
            ["result_xdr"] = "",
            ["fee_meta_xdr"] = "",
            ["memo_type"] = memo is null ? "none" : "text",
            ["signatures"] = new JsonArray()
        };
        if (memo != null)
            joined["memo"] = memo;
        return new JsonObject
        {
            ["_links"] = FakeHorizon.Links("self", "transaction", "effects", "succeeds", "precedes"),
            ["id"] = id,
            ["paging_token"] = id,
            ["transaction_successful"] = true,
            ["source_account"] = Customer,
            ["type"] = type,
            ["type_i"] = type switch { "payment" => 1, "path_payment_strict_receive" => 2, "path_payment_strict_send" => 13, _ => 24 },
            ["created_at"] = "2026-12-22T15:01:00Z",
            ["transaction_hash"] = hash,
            ["transaction"] = joined
        };
    }

    private static void SetAsset(JsonObject record, string prefix, StellarAsset asset)
    {
        record[prefix + "asset_type"] = asset.Issuer.Length == 0 ? "native" : "credit_alphanum4";
        if (asset.Issuer.Length == 0)
            return;
        record[prefix + "asset_code"] = asset.Code;
        record[prefix + "asset_issuer"] = asset.Issuer;
    }
}
