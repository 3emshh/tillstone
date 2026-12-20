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
Console.WriteLine("  new-account <name>");
Console.WriteLine("  address <name>");
Console.WriteLine("  trust <name> USDC");
Console.WriteLine("  pay <from-name> <destination-G-address> <amount> <memo> [XLM|USDC]");
Console.WriteLine("  pay-path <from-name> <destination-G-address> <dest-amount> <memo> <dest-asset> <send-asset> <send-max>");
Console.WriteLine("  sign <name> <unsigned-transaction-xdr>");
return 1;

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
    // Circle USDC on Stellar testnet.
    "USDC" => new AssetTypeCreditAlphaNum4("USDC", "GBBD47IF6LWK7P7MDEVSCWR7DPUWV3NY3DTQEVFL4NAT4AQH3ZLLFLA5"),
    _ => throw new ArgumentException($"Unknown asset '{code}'. Use XLM or USDC.")
};
