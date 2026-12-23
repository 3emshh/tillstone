using System.Text.Json.Nodes;
using BTCPayServer;
using BTCPayServer.Data;
using BTCPayServer.Services.Invoices;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Mvc;
using Microsoft.Extensions.Caching.Memory;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging.Abstractions;
using Newtonsoft.Json.Linq;
using NicolasDorier.RateLimits;
using StellarDotnetSdk.Accounts;
using Tillstone.Controllers;
using Tillstone.Payments;
using Tillstone.Services;
using StoreData = BTCPayServer.Data.StoreData;

namespace Tillstone.Tests;

// Horizon answers last_modified_time: null for an account that did not change since the first ledger it still has.
// On mainnet that is common for accounts that only receive USDC or EURC.
[Collection(nameof(OwnHorizonCollection))]
public class AccountReadingTests(ListenerDatabase database)
{
    private static readonly StellarNetwork Network = StellarNetwork.Testnet;

    private readonly FakeRefundHorizon horizon = new();
    private readonly PaymentMethodHandlerDictionary handlers = new(Network.Assets.Select(a => new StellarPaymentMethodHandler(a, NullLogger<StellarPaymentMethodHandler>.Instance)));
    private readonly string address = KeyPair.Random().AccountId;
    private readonly string other = KeyPair.Random().AccountId;

    private static void WithoutLastModifiedTime(string path, JsonObject answer)
    {
        if (path.StartsWith("/accounts/"))
            answer["last_modified_time"] = null;
    }

    private HttpClient CreateHttp() => new(new ChangedAnswers(horizon, WithoutLastModifiedTime));

    private async Task<StellarSettingsViewModel> OpenSettings()
    {
        var store = new StoreData { Id = "store" };
        store.SetStoreBlob(new StoreBlob());
        store.SetPaymentMethodConfig(handlers[Network.Xlm.PaymentMethodId], new StellarPaymentMethodConfig { Address = address });
        var controller = new UIStellarStoreController(null!, handlers, Network, new HorizonClient(CreateHttp(), Network.HorizonUrl),
            WalletRateLimitTests.CreateRateLimits(), NullStringLocalizer.Instance, NullLogger<UIStellarStoreController>.Instance)
        {
            ControllerContext = new ControllerContext { HttpContext = new DefaultHttpContext() }
        };
        controller.HttpContext.SetStoreData(store);
        return Assert.IsType<StellarSettingsViewModel>(Assert.IsType<ViewResult>(await controller.Settings()).Model);
    }

    [Fact]
    public async Task TheSettingsScreenChecksTheAccount()
    {
        horizon.AddAccount(address, "100", "0");

        var settings = await OpenSettings();

        Assert.Equal((true, false), (settings.AccountFound, settings.AccountCheckFailed));
        Assert.Equal([("USDC", true), ("EURC", false)], settings.Assets.Where(a => a.Code != "XLM").Select(a => (a.Code, a.HasTrustline)));
    }

    [Fact]
    public async Task TheSettingsScreenTellsAnUnknownAccountFromAHorizonThatIsDown()
    {
        var unknown = await OpenSettings();
        horizon.Down = true;
        var down = await OpenSettings();

        Assert.Equal((false, false), (unknown.AccountFound, unknown.AccountCheckFailed));
        Assert.Equal((null, true), (down.AccountFound, down.AccountCheckFailed));
    }

    [Theory]
    [InlineData(true, false, 200, null)]
    [InlineData(false, false, 400, "translated: This wallet account does not exist on Stellar testnet.")]
    [InlineData(true, true, 400, "translated: Could not reach Stellar to prepare the payment. Try again.")]
    public async Task TheWalletButtonReadsTheAccountOfTheCustomer(bool exists, bool down, int expectedStatus, string? error)
    {
        Assert.SkipUnless(ListenerDatabase.IsAvailable, "TESTS_POSTGRES is not set.");
        if (exists)
            horizon.AddAccount(address, "100", "10");
        horizon.Down = down;
        var invoices = database.Tester.GetInvoiceRepository();
        var invoice = await database.CreateInvoice(invoices, handlers, other);
        var rateLimits = new ServiceCollection().AddRateLimits().BuildServiceProvider();
        new Plugin().Execute(null!, rateLimits);
        var controller = new UIStellarWalletController(invoices, Network, new StellarDotnetSdk.Server(Network.HorizonUrl, CreateHttp()),
            new HorizonClient(CreateHttp(), Network.HorizonUrl), rateLimits.GetRequiredService<IRateLimitService>(), new TestLocalizer(text => "translated: " + text))
        {
            ControllerContext = new ControllerContext { HttpContext = new DefaultHttpContext() }
        };

        var result = Assert.IsAssignableFrom<ObjectResult>(await controller.Build(invoice.Id, new UIStellarWalletController.BuildRequest
        {
            PaymentMethodId = Network.Usdc.PaymentMethodId.ToString(), From = address
        }));

        var answer = JObject.FromObject(result.Value!);
        Assert.Equal((expectedStatus, error), (result.StatusCode, answer.Value<string>("error")));
        if (exists && !down)
        {
            // The account has used sequence number 41.
            var transaction = StellarDotnetSdk.Transactions.Transaction.FromEnvelopeXdr(answer.Value<string>("xdr")!);
            Assert.Equal((address, 42L), (transaction.SourceAccount.AccountId, transaction.SequenceNumber));
        }
    }

    [Fact]
    public async Task ARefundReadsTheAccountsOfTheMerchantAndTheCustomer()
    {
        horizon.AddAccount(address, "100", "100");
        horizon.AddAccount(other, "100", "0");
        var store = new FakeStore();
        store.Add("1", Network.Usdc, 5m, $$"""{"transactionHash":"ab","from":"{{other}}"}""");
        var refunds = new StellarRefundService(store, handlers, Network, new StellarDotnetSdk.Server(Network.HorizonUrl, CreateHttp()),
            new HorizonClient(CreateHttp(), Network.HorizonUrl), new MemoryCache(new MemoryCacheOptions()), NullStringLocalizer.Instance, NullLogger<StellarRefundService>.Instance);

        var proposal = await refunds.Build(new StellarRefundTarget("store", "invoice", "1"),
            new StellarRefundRequest { From = address, Address = other, Amount = "5", MemoType = "text", Memo = "" });

        Assert.Equal(("5 USDC", "5 USDC"), (proposal.Sends, proposal.Receives));
    }

    private async Task<StellarAccount> Read(Action<JsonObject> change)
    {
        horizon.AddAccount(address, "100", "7", requiresMemo: true, eurc: "3");
        var http = new HttpClient(new ChangedAnswers(horizon, (_, answer) => change(answer)));
        return await new HorizonClient(http, Network.HorizonUrl).GetAccount(address, TestContext.Current.CancellationToken);
    }

    [Fact]
    public async Task ReadsOnlyWhatTillstoneNeeds()
    {
        var account = await Read(answer =>
        {
            string[] needed = ["sequence", "subentry_count", "num_sponsoring", "num_sponsored", "data", "balances"];
            foreach (var name in answer.Select(field => field.Key).Except(needed).ToList())
                answer.Remove(name);
            answer["balances"]!.AsArray().Add(JsonNode.Parse("""{"balance":"5.0000000","asset_type":"liquidity_pool_shares","liquidity_pool_id":"ab"}"""));
        });

        Assert.Equal((41L, 2L, true), (account.Sequence, account.SubentryCount, account.RequiresMemo));
        Assert.Equal([98m, 7m, 3m], Network.Assets.Select(account.Spendable)); // 100 XLM minus a reserve of 4 times 0.5
        Assert.All(Network.Assets, asset => Assert.True(account.HasTrustline(asset)));
    }

    [Theory]
    [InlineData("sequence", null)]
    [InlineData("sequence", "\"many\"")]
    [InlineData("balances", null)]
    [InlineData("balances", "{}")]
    [InlineData("balances", "[{}]")]
    public async Task AnAccountWithoutTheseFieldsCannotBeRead(string field, string? value)
    {
        await Assert.ThrowsAsync<FormatException>(() => Read(answer => answer[field] = value is null ? null : JsonNode.Parse(value)));
    }

    [Theory]
    [InlineData("{}", false)]
    [InlineData(null, true)] // not known, so better ask for a memo
    public async Task AsksForAMemoUnlessTheAccountIsKnownToAcceptPaymentsWithoutOne(string? data, bool expected)
    {
        Assert.Equal(expected, (await Read(answer => answer["data"] = data is null ? null : JsonNode.Parse(data))).RequiresMemo);
    }
}
