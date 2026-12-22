using System.Globalization;
using System.Text.Json;
using StellarDotnetSdk;
using StellarDotnetSdk.Accounts;
using StellarDotnetSdk.Assets;
using StellarDotnetSdk.Memos;
using StellarDotnetSdk.Operations;
using StellarDotnetSdk.Transactions;

// Testnet-only helper for Tillstone demos: create funded test accounts and send test payments.
// Secret keys are stored outside the repository, in %LOCALAPPDATA%\Tillstone\testnet-keys.json.
const string HorizonUrl = "https://horizon-testnet.stellar.org";
const string FriendbotUrl = "https://friendbot.stellar.org";

var keysPath = Path.Combine(
    Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "Tillstone", "testnet-keys.json");

if (args.Length >= 1 && args[0] is "setup" or "pay-invoice")
{
    var demo = new DemoStore(
        Environment.GetEnvironmentVariable("BTCPAY_URL") ?? "http://localhost:14142",
        Path.Combine(Path.GetDirectoryName(keysPath)!, "demo-store.json"));
    try
    {
        if (args[0] == "setup")
            await SetUpDemo(demo, keysPath);
        else if (args.Length >= 2)
            await PayInvoice(demo, keysPath, args[1], args.Length >= 3 ? args[2].ToUpperInvariant() : "XLM");
        else
            throw new InvalidOperationException("Give the invoice id: pay-invoice <invoice-id> [XLM|USDC|EURC]");
        return 0;
    }
    catch (Exception e)
    {
        Console.WriteLine($"Failed: {e.Message}");
        return 1;
    }
}

if (args.Length >= 2 && args[0] == "new-account")
{
    var name = args[1];
    var keys = LoadKeys(keysPath);
    if (keys.TryGetValue(name, out var existing))
    {
        Console.WriteLine($"Account '{name}' already exists: {KeyPair.FromSecretSeed(existing).AccountId}");
        return 0;
    }

    var keyPair = KeyPair.Random();
    using var http = new HttpClient();
    var response = await http.GetAsync($"{FriendbotUrl}/?addr={keyPair.AccountId}");
    if (!response.IsSuccessStatusCode)
    {
        Console.WriteLine($"Friendbot failed: {(int)response.StatusCode} {await response.Content.ReadAsStringAsync()}");
        return 1;
    }

    keys[name] = keyPair.SecretSeed!;
    SaveKeys(keysPath, keys);
    Console.WriteLine($"Created and funded '{name}': {keyPair.AccountId}");
    return 0;
}

if (args.Length >= 2 && args[0] == "address")
{
    var keys = LoadKeys(keysPath);
    if (!keys.TryGetValue(args[1], out var seed))
    {
        Console.WriteLine($"Unknown account '{args[1]}'. Run new-account first.");
        return 1;
    }
    Console.WriteLine(KeyPair.FromSecretSeed(seed).AccountId);
    return 0;
}

if (args.Length >= 5 && args[0] == "pay")
{
    var fromName = args[1];
    var destination = args[2];
    var amount = args[3];
    var memo = args[4];
    var asset = args.Length >= 6 ? ParseAsset(args[5]) : new AssetTypeNative();
    var keys = LoadKeys(keysPath);
    if (!keys.TryGetValue(fromName, out var seed))
    {
        Console.WriteLine($"Unknown account '{fromName}'. Run new-account first.");
        return 1;
    }

    var source = KeyPair.FromSecretSeed(seed);
    var server = new Server(HorizonUrl);
    var account = await server.Accounts.Account(source.AccountId);
    var transaction = new TransactionBuilder(account)
        .AddOperation(new PaymentOperation(KeyPair.FromAccountId(destination), asset, amount))
        .AddMemo(Memo.Text(memo))
        .Build();
    transaction.Sign(source, Network.Test());
    var result = await server.SubmitTransaction(transaction);
    if (result is { IsSuccess: true })
    {
        Console.WriteLine($"Payment sent. Transaction hash: {result.Hash}");
        return 0;
    }

    Console.WriteLine($"Payment failed: {result?.ResultXdr}");
    return 1;
}

if (args.Length >= 3 && args[0] == "trust")
{
    var keys = LoadKeys(keysPath);
    if (!keys.TryGetValue(args[1], out var seed))
    {
        Console.WriteLine($"Unknown account '{args[1]}'. Run new-account first.");
        return 1;
    }

    var source = KeyPair.FromSecretSeed(seed);
    var server = new Server(HorizonUrl);
    var account = await server.Accounts.Account(source.AccountId);
    var transaction = new TransactionBuilder(account)
        .AddOperation(new ChangeTrustOperation(ParseAsset(args[2])))
        .Build();
    transaction.Sign(source, Network.Test());
    var result = await server.SubmitTransaction(transaction);
    if (result is { IsSuccess: true })
    {
        Console.WriteLine($"Trustline added. Transaction hash: {result.Hash}");
        return 0;
    }

    Console.WriteLine($"Trustline failed: {result?.ResultXdr}");
    return 1;
}
if (args.Length >= 8 && args[0] == "pay-path")
{
    // The customer sends <send-asset> (at most <send-max>) and the store receives exactly
    // <dest-amount> of <dest-asset>, converted on the Stellar DEX (direct trade, no path).
    var fromName = args[1];
    var destination = args[2];
    var destAmount = args[3];
    var memo = args[4];
    var destAsset = ParseAsset(args[5]);
    var sendAsset = ParseAsset(args[6]);
    var sendMax = args[7];
    var keys = LoadKeys(keysPath);
    if (!keys.TryGetValue(fromName, out var seed))
    {
        Console.WriteLine($"Unknown account '{fromName}'. Run new-account first.");
        return 1;
    }

    var source = KeyPair.FromSecretSeed(seed);
    var server = new Server(HorizonUrl);
    var account = await server.Accounts.Account(source.AccountId);
    var transaction = new TransactionBuilder(account)
        .AddOperation(new PathPaymentStrictReceiveOperation(sendAsset, sendMax, KeyPair.FromAccountId(destination), destAsset, destAmount, null))
        .AddMemo(Memo.Text(memo))
        .Build();
    transaction.Sign(source, Network.Test());
    var result = await server.SubmitTransaction(transaction);
    if (result is { IsSuccess: true })
    {
        Console.WriteLine($"Path payment sent. Transaction hash: {result.Hash}");
        return 0;
    }

    Console.WriteLine($"Path payment failed: {result?.ResultXdr}");
    return 1;
}
if (args.Length >= 3 && args[0] == "sign")
{
    // Signs an unsigned transaction (base64 XDR) the way a browser wallet would, and prints the signed XDR.
    var keys = LoadKeys(keysPath);
    if (!keys.TryGetValue(args[1], out var seed))
    {
        Console.WriteLine($"Unknown account '{args[1]}'. Run new-account first.");
        return 1;
    }

    var transaction = Transaction.FromEnvelopeXdr(args[2]);
    transaction.Sign(KeyPair.FromSecretSeed(seed), Network.Test());
    Console.WriteLine(transaction.ToEnvelopeXdrBase64());
    return 0;
}

Console.WriteLine("Usage:");
Console.WriteLine("  setup");
Console.WriteLine("  pay-invoice <invoice-id> [XLM|USDC|EURC]");
Console.WriteLine("  new-account <name>");
Console.WriteLine("  address <name>");
Console.WriteLine("  trust <name> <USDC|EURC>");
Console.WriteLine("  pay <from-name> <destination-G-address> <amount> <memo> [XLM|USDC|EURC]");
Console.WriteLine("  pay-path <from-name> <destination-G-address> <dest-amount> <memo> <dest-asset> <send-asset> <send-max>");
Console.WriteLine("  sign <name> <unsigned-transaction-xdr>");
return 1;

// Prepares a new demo server: two funded testnet accounts, a store that accepts XLM and USDC, and two invoices.
static async Task SetUpDemo(DemoStore demo, string keysPath)
{
    Console.WriteLine("Waiting for BTCPay Server...");
    await demo.WaitUntilReady();
    Console.WriteLine("Preparing two testnet accounts and the store...");
    var merchant = await GetOrCreateAccount(keysPath, "merchant");
    await GetOrCreateAccount(keysPath, "customer");

    var usdc = (AssetTypeCreditAlphaNum)ParseAsset("USDC");
    var account = await new Server(HorizonUrl).Accounts.Account(merchant.AccountId);
    if (!account.Balances.Any(b => b.AssetCode == usdc.Code && b.AssetIssuer == usdc.Issuer))
        await Submit(merchant, new ChangeTrustOperation(usdc), null);

    var login = await demo.Prepare(merchant.AccountId);
    var xlmInvoice = await demo.CreateInvoice(1, "USD", "XLM-STELLAR");
    var usdcInvoice = await demo.CreateInvoice(1, "USD", "USDC-STELLAR");

    var publicUrl = Environment.GetEnvironmentVariable("DEMO_PUBLIC_URL") ?? "http://localhost:14142";
    const string pay = "docker compose -f demo/docker-compose.yml run --rm testpayer pay-invoice";
    Console.WriteLine($"""

        The demo is ready: {publicUrl}
        Log in with {login.Email} and password {login.Password}

        1. An invoice to pay in XLM: {publicUrl}/i/{xlmInvoice}
           {pay} {xlmInvoice}

        2. An invoice in USDC, paid by a customer who only has XLM: {publicUrl}/i/{usdcInvoice}
           {pay} {usdcInvoice} USDC

        Open a checkout link, run the command below it, and watch the page change to paid.
        The invoices stay open for an hour. Run setup again for new ones.
        """);
}

// Pays an invoice the way a wallet does: with the address, amount and memo from its payment link.
// The customer pays from an XLM balance; for a USDC or EURC invoice the Stellar DEX converts it on the way.
// When the DEX has no route, the customer pays with the asset itself.
static async Task PayInvoice(DemoStore demo, string keysPath, string invoiceId, string assetCode)
{
    var status = await demo.GetInvoiceStatus(invoiceId);
    if (status != "New")
        throw new InvalidOperationException($"Invoice {invoiceId} is not open for payment, its status is {status}.");
    var customer = await GetOrCreateAccount(keysPath, "customer");
    var request = await demo.GetPaymentRequest(invoiceId, $"{assetCode}-STELLAR");
    var destination = KeyPair.FromAccountId(request.Destination);
    var asset = ParseAsset(assetCode);
    Operation operation;
    if (asset is AssetTypeNative)
    {
        operation = new PaymentOperation(destination, asset, request.Amount);
        Console.WriteLine($"Paying {request.Amount} XLM...");
    }
    else
    {
        var paths = await new Server(HorizonUrl).PathStrictReceive
            .SourceAssets(new Asset[] { new AssetTypeNative() })
            .DestinationAsset(asset)
            .DestinationAmount(request.Amount)
            .Execute();
        var best = paths.Records.MinBy(p => decimal.Parse(p.SourceAmount, CultureInfo.InvariantCulture));
        if (best != null)
        {
            // 2% above the quote, in case the price moves before the transaction is in a ledger.
            var sendMax = (decimal.Parse(best.SourceAmount, CultureInfo.InvariantCulture) * 1.02m).ToString("0.#######", CultureInfo.InvariantCulture);
            operation = new PathPaymentStrictReceiveOperation(new AssetTypeNative(), sendMax, destination, asset, request.Amount, best.Path.ToArray());
            Console.WriteLine($"Paying {request.Amount} {assetCode} with at most {sendMax} XLM...");
        }
        else if (await Balance(customer, (AssetTypeCreditAlphaNum)asset) >= decimal.Parse(request.Amount, CultureInfo.InvariantCulture))
        {
            operation = new PaymentOperation(destination, asset, request.Amount);
            Console.WriteLine($"Paying {request.Amount} {assetCode}...");
        }
        else
        {
            throw new InvalidOperationException($"{assetCode} cannot be bought with XLM on the testnet DEX right now, and the customer has less than {request.Amount} {assetCode}. "
                + $"Run trust customer {assetCode}, then get test {assetCode} for {customer.AccountId} from https://faucet.circle.com (choose Stellar Testnet).");
        }
    }

    var hash = await Submit(customer, operation, request.Memo);
    Console.WriteLine($"Sent: https://stellar.expert/explorer/testnet/tx/{hash}");
    for (var second = 0; second < 60; second++)
    {
        await Task.Delay(TimeSpan.FromSeconds(1));
        if (await demo.GetInvoiceStatus(invoiceId) == "Settled")
        {
            Console.WriteLine($"Invoice {invoiceId} is settled.");
            return;
        }
    }
    throw new InvalidOperationException($"The payment was sent, but invoice {invoiceId} was not settled within a minute.");
}

static async Task<decimal> Balance(KeyPair owner, AssetTypeCreditAlphaNum asset)
{
    var account = await new Server(HorizonUrl).Accounts.Account(owner.AccountId);
    var balance = account.Balances.FirstOrDefault(b => b.AssetCode == asset.Code && b.AssetIssuer == asset.Issuer);
    return balance is null ? 0 : decimal.Parse(balance.BalanceString, CultureInfo.InvariantCulture);
}

static async Task<KeyPair> GetOrCreateAccount(string keysPath, string name)
{
    var keys = LoadKeys(keysPath);
    if (keys.TryGetValue(name, out var seed))
        return KeyPair.FromSecretSeed(seed);
    var keyPair = KeyPair.Random();
    using var http = new HttpClient();
    using var response = await http.GetAsync($"{FriendbotUrl}/?addr={keyPair.AccountId}");
    if (!response.IsSuccessStatusCode)
        throw new InvalidOperationException($"Friendbot could not fund '{name}': {(int)response.StatusCode} {await response.Content.ReadAsStringAsync()}");
    keys[name] = keyPair.SecretSeed!;
    SaveKeys(keysPath, keys);
    return keyPair;
}

static async Task<string> Submit(KeyPair source, Operation operation, string? memo)
{
    var server = new Server(HorizonUrl);
    var builder = new TransactionBuilder(await server.Accounts.Account(source.AccountId)).AddOperation(operation);
    if (memo != null)
        builder.AddMemo(Memo.Text(memo));
    var transaction = builder.Build();
    transaction.Sign(source, Network.Test());
    var result = await server.SubmitTransaction(transaction);
    return result is { IsSuccess: true }
        ? result.Hash!
        : throw new InvalidOperationException($"Stellar refused the transaction: {result?.ResultXdr}");
}

static Dictionary<string, string> LoadKeys(string path) =>
    File.Exists(path)
        ? JsonSerializer.Deserialize<Dictionary<string, string>>(File.ReadAllText(path)) ?? new()
        : new();

static void SaveKeys(string path, Dictionary<string, string> keys)
{
    Directory.CreateDirectory(Path.GetDirectoryName(path)!);
    File.WriteAllText(path, JsonSerializer.Serialize(keys, new JsonSerializerOptions { WriteIndented = true }));
}

static Asset ParseAsset(string code) => code.ToUpperInvariant() switch
{
    "XLM" => new AssetTypeNative(),
    // Circle's USDC and EURC on Stellar testnet.
    "USDC" => new AssetTypeCreditAlphaNum4("USDC", "GBBD47IF6LWK7P7MDEVSCWR7DPUWV3NY3DTQEVFL4NAT4AQH3ZLLFLA5"),
    "EURC" => new AssetTypeCreditAlphaNum4("EURC", "GB3Q6QDZYTHWT7E5PVS3W7FUT5GVAFC5KSZFFLPU25GO7VTC3NM2ZTVO"),
    _ => throw new ArgumentException($"Unknown asset '{code}'. Use XLM, USDC or EURC.")
};
