using System.Globalization;
using System.Net;
using System.Security.Claims;
using System.Text.Json.Nodes;
using BTCPayServer;
using BTCPayServer.Abstractions.Constants;
using BTCPayServer.Abstractions.Extensions;
using BTCPayServer.Abstractions.Models;
using BTCPayServer.Client;
using BTCPayServer.Client.Models;
using BTCPayServer.Data;
using BTCPayServer.HostedServices;
using BTCPayServer.Logging;
using BTCPayServer.Security;
using BTCPayServer.Security.Greenfield;
using BTCPayServer.Services;
using BTCPayServer.Services.Invoices;
using BTCPayServer.Services.Stores;
using Dapper;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Mvc;
using Microsoft.AspNetCore.Mvc.ViewFeatures;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Caching.Memory;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;
using StellarDotnetSdk.Accounts;
using StellarDotnetSdk.Transactions;
using Tillstone.Controllers;
using Tillstone.Payments;
using Tillstone.Services;
using StoreData = BTCPayServer.Data.StoreData;

namespace Tillstone.Tests;

// The page with payments that are on no invoice, and linking one by hand. With BTCPay's own invoice, payment and
// status code on a real database. Only Horizon is a fake.
[Collection(nameof(OwnHorizonCollection))]
public sealed class LinkByHandTests(ListenerDatabase database) : IAsyncLifetime
{
    private const long Ledger = 66_000_000;
    private static readonly StellarNetwork Network = StellarNetwork.Testnet;
    private static readonly StellarAsset Xlm = Network.Xlm;
    private static readonly StellarAsset Usdc = Network.Usdc;
    private static readonly StellarAsset Eurc = Network.Eurc;
    private static readonly string Id = HorizonRecords.Id(Ledger);

    private readonly FakeHorizon horizon = new();
    private readonly ListLogger<StellarPaymentRecorder> recorderLog = new();
    private readonly PaymentMethodHandlerDictionary handlers = new(Network.Assets.Select(a => new StellarPaymentMethodHandler(a, NullLogger<StellarPaymentMethodHandler>.Instance)));
    private readonly DateTimeOffset paidAt = DateTimeOffset.UtcNow;
    private NicolasDorier.RateLimits.IRateLimitService rateLimits = null!;
    private EventAggregator events = null!;
    private InvoiceRepository invoices = null!;
    private InvoiceWatcher watcher = null!;
    private StoreData store = null!;
    private string address = null!;
    private string user = "user";
    private bool isServerAdmin;

    private static CancellationToken Cancellation => TestContext.Current.CancellationToken;

    public async ValueTask InitializeAsync()
    {
        Assert.SkipUnless(ListenerDatabase.IsAvailable, "TESTS_POSTGRES is not set.");
        await Execute("""
            ALTER TABLE "Payments" DROP CONSTRAINT IF EXISTS refused;
            DELETE FROM "Invoices";
            DELETE FROM "Stores";
            DELETE FROM "Settings";
            """);
        events = database.Tester.CreateEventAggregator();
        invoices = database.Tester.GetInvoiceRepository(events);
        // It only needs the notification sender after it changed the status, and BTCPay catches that error.
        watcher = new InvoiceWatcher(invoices, events, null!, null!, CreatePaymentService(), handlers, CreateLogs());
        await watcher.StartAsync(Cancellation);
        var services = new ServiceCollection().AddRateLimits().BuildServiceProvider();
        new Plugin().Execute(null!, services);
        rateLimits = services.GetRequiredService<NicolasDorier.RateLimits.IRateLimitService>();
        store = await database.CreateStore();
        address = horizon.CreateAccount();
        SetAddresses(address, address);
        await Save(store);
    }

    public async ValueTask DisposeAsync()
    {
        if (watcher != null)
            await watcher.StopAsync(CancellationToken.None);
    }

    // The list

    [Fact]
    public async Task ShowsWhyEachPaymentIsOnNoInvoice()
    {
        var invoice = await CreateInvoice();
        var elsewhere = await CreateInvoice(address: horizon.CreateAccount());
        var foreign = await CreateInvoice(store: await database.CreateStore(), address: horizon.CreateAccount());
        var onlyXlm = await CreateInvoice();
        await Execute($"""DELETE FROM "AddressInvoices" WHERE "InvoiceDataId" = '{onlyXlm.Id}' AND "PaymentMethodId" = 'USDC-STELLAR'""");
        var hashMemo = Payment(6, "6", null);
        hashMemo["transaction"]!["memo_type"] = "hash";
        hashMemo["transaction"]!["memo"] = "q83vq83vq83vq83vq83vq83vq83vq83vq83vq83vq80=";
        horizon.Add(address,
            Payment(1, "1", null),
            Payment(2, "2", "123"),
            Payment(3, "3", Memo(elsewhere)),
            Payment(4, "4", Memo(foreign)),
            Payment(5, "5", Memo(onlyXlm), Usdc),
            hashMemo,
            Payment(7, "7", Memo(invoice)),
            Contract(8, null, ("8", Xlm)),
            Contract(9, Memo(invoice), ("9", Usdc)),
            Contract(10, null, ("10", Xlm), ("11", Xlm)));

        var list = Assert.Single(await GetLists());

        Assert.Null(list.Error);
        Assert.Equal(
        [
            ("11", "Paid by a contract that made 2 XLM transfers to you in one operation. BTCPay Server keeps one payment per operation, so this one cannot be linked.", false),
            ("10", "Paid by a contract that made 2 XLM transfers to you in one operation. BTCPay Server keeps one payment per operation, so this one cannot be linked.", false),
            ("9", $"Paid by a contract, and Tillstone does not record those by itself. The memo is from invoice {invoice.Id}.", true),
            ("8", "Paid by a contract, and Tillstone does not record those by itself. No memo.", true),
            ("7", $"The memo is from invoice {invoice.Id}. Tillstone normally records this payment by itself, so wait a few minutes first.", true),
            ("6", "The memo has a type that Tillstone does not use (hash).", true),
            ("5", $"The memo is from invoice {onlyXlm.Id}, but that invoice cannot be paid in USDC.", true),
            ("4", "The memo matches no invoice of this store.", true),
            ("3", $"The memo is from invoice {elsewhere.Id}, but that invoice expects the payment on another address.", true),
            ("2", "The memo matches no invoice of this store.", true),
            ("1", "No memo.", true)
        ], list.Page.Payments.OrderByDescending(p => p.Received.Payment.Amount).Select(p => (Text(p), p.Reason.Value, p.CanLink)));
        Assert.Equal(["10", "11"], list.Page.Payments.Take(2).Select(Text).Order());
        Assert.Equal("9", Text(list.Page.Payments[2])); // the newest ones first
        Assert.Null(list.Page.Older);
        var first = list.Page.Payments[^1].Received;
        Assert.Equal((HorizonRecords.Customer, HorizonRecords.Hash(1), Truncated(paidAt)), (first.Payment.From, first.Payment.TransactionHash, first.Payment.CreatedAt));
        Assert.Equal(HorizonRecords.Contract, list.Page.Payments[3].Received.Payment.From);
        Assert.Single(horizon.Requests);
    }

    [Fact]
    public async Task ShowsOnlyReceivedPaymentsInTheAssetsOfTheStore()
    {
        var failed = Payment(1, "1", null);
        failed["transaction_successful"] = false;
        var outgoing = Payment(2, "2", null);
        (outgoing["from"], outgoing["to"]) = (address, HorizonRecords.Customer);
        var toMyself = Payment(3, "3", null);
        toMyself["from"] = address;
        var sentByContract = Contract(5, null, ("5", Xlm));
        sentByContract["asset_balance_changes"]![0]!["to"] = HorizonRecords.Customer;
        sentByContract["asset_balance_changes"]![0]!["amount"] = "ten"; // not a payment to this address, so it is not read
        var minted = Contract(6, null, ("6", Xlm));
        minted["asset_balance_changes"]![0]!["type"] = "mint";
        var failedContract = Contract(7, null, ("7", Xlm));
        failedContract["transaction_successful"] = false;
        horizon.Add(address, failed, outgoing, toMyself,
            Payment(4, "4", null, Usdc with { Issuer = HorizonRecords.Customer }),
            sentByContract, minted, failedContract,
            Contract(8, null, ("8", Usdc with { Issuer = HorizonRecords.Customer })),
            Contract(9, null, ("0.0000000", Xlm)),
            Payment(10, "10", null, Usdc),
            Payment(11, "11", null));
        SetAddresses(address, null);

        var page = await GetPage();
        Assert.Equal(["11"], page.Payments.Select(Text));
        Assert.Empty(page.Unreadable);

        SetAddresses(address, address);
        Assert.Equal(["11", "10"], (await GetPage()).Payments.Select(Text));
    }

    [Fact]
    public async Task LeavesOutPaymentsThatAreOnAnInvoiceOfAnyStoreInTheSameAsset()
    {
        var invoice = await CreateInvoice();
        var foreign = await CreateInvoice(store: await database.CreateStore());
        horizon.Add(address,
            Payment(Ledger + 1, "1", Memo(invoice)),
            Payment(Ledger + 2, "2", Memo(foreign)),
            Contract(Ledger + 3, null, ("3", Xlm), ("4", Usdc)));
        await CreateListener().PollOnce(Cancellation);
        Assert.Equal(["4", "3"], (await GetPage()).Payments.OrderByDescending(p => p.Received.Payment.Amount).Select(Text));

        await Link(HorizonRecords.Id(Ledger + 3), await CreateInvoice());

        Assert.Equal(["4"], (await GetPage()).Payments.Select(Text));
    }

    [Fact]
    public async Task ReadsOlderPagesOnRequest()
    {
        horizon.Add(address, Enumerable.Range(1, HorizonClient.PageSize + 1).Select(i => Payment(i, i.ToString(CultureInfo.InvariantCulture), null)).ToArray());

        var latest = await GetPage();
        Assert.Equal(HorizonClient.PageSize, latest.Payments.Count);
        Assert.Equal(("201", "2"), (Text(latest.Payments[0]), Text(latest.Payments[^1])));
        Assert.Equal(long.Parse(HorizonRecords.Id(2), CultureInfo.InvariantCulture), latest.Older);

        var older = await GetPage(latest.Older);
        Assert.Equal(["1"], older.Payments.Select(Text));
        Assert.Null(older.Older);
    }

    [Fact]
    public async Task ShowsBothAddressesWhenXlmAndUsdcDiffer()
    {
        var other = horizon.CreateAccount();
        SetAddresses(address, other);
        horizon.Add(address, Payment(1, "1", null), Payment(2, "2", null, Usdc));
        horizon.Add(other, Payment(3, "3", null, Usdc, other));

        var lists = await GetLists();

        Assert.Equal([(address, "XLM", "1"), (other, "USDC", "3")], lists.Select(l => (l.Address, l.Assets, Text(Assert.Single(l.Page.Payments)))));
        Assert.Equal([other], (await GetLists(other)).Select(l => l.Address));
    }

    [Fact]
    public async Task NamesEveryAssetOfAnAddress()
    {
        SetAddresses(address, address, address);
        Assert.Equal("XLM, USDC and EURC", Assert.Single(await GetLists()).Assets);

        var other = horizon.CreateAccount();
        SetAddresses(address, other, address);
        Assert.Equal([(address, "XLM and EURC"), (other, "USDC")], (await GetLists()).Select(l => (l.Address, l.Assets)));
    }

    [Fact]
    public async Task ShowsNoEurcWhenTheStoreNeverSetItUp()
    {
        horizon.Add(address, Payment(1, "1", null), Payment(2, "2", null, Usdc), Payment(3, "3", null, Eurc));

        var list = Assert.Single(await GetLists());

        Assert.Equal("XLM and USDC", list.Assets);
        Assert.Equal(["2", "1"], list.Page.Payments.Select(Text));
        Assert.Empty(list.Page.Unreadable);
        Assert.IsType<NotFoundResult>(await CreateController().ChooseInvoice(store.Id, "EURC-STELLAR", HorizonRecords.Id(3), Cancellation));
    }

    [Fact]
    public async Task OnlyShowsAndLinksCirclesEurc()
    {
        var invoice = await CreateInvoice(currency: "EUR");
        horizon.Add(address,
            Payment(Ledger, "10", null, Eurc with { Issuer = HorizonRecords.Customer }),
            Payment(Ledger + 1, "11", null, StellarNetwork.Mainnet.Eurc),
            Payment(Ledger + 2, "12", null, Eurc));
        SetAddresses(address, address, address);

        Assert.Equal(["12"], (await GetPage()).Payments.Select(Text));
        await AssertRefused(Id, invoice.Id, NotAPayment("EURC"), Eurc);
        await AssertRefused(HorizonRecords.Id(Ledger + 1), invoice.Id, NotAPayment("EURC"), Eurc);
    }

    [Fact]
    public async Task OnlyReadsTheAddressesOfThisStore()
    {
        var foreign = horizon.CreateAccount();

        Assert.IsType<NotFoundResult>(await CreateController().Payments(store.Id, foreign, null, Cancellation));
        Assert.IsType<NotFoundResult>(await CreateController().Payments(store.Id, foreign, 5, Cancellation));
        Assert.IsType<NotFoundResult>(await CreateController().Payments(store.Id, null, 5, Cancellation));
        Assert.IsType<NotFoundResult>(await CreateController().Payments(store.Id, address, -1, Cancellation));

        Assert.Empty(horizon.Requests);
    }

    [Fact]
    public async Task ShowsTheOtherPaymentsWhenOneCannotBeRead()
    {
        var broken = Payment(2, "2", null);
        broken["amount"] = "ten";
        horizon.Add(address, Payment(1, "1", null), broken, Payment(3, "3", null));

        var page = await GetPage();

        Assert.Equal(["3", "1"], page.Payments.Select(Text));
        Assert.Equal([HorizonRecords.Hash(2)], page.Unreadable);
    }

    // Suggestions

    [Fact]
    public async Task SuggestsInvoicesThatAskForExactlyThisAmount()
    {
        var match = await CreateInvoice();
        var expired = await CreateInvoice(status: InvoiceStatus.Expired);
        var partial = await CreateInvoice(price: 14m);
        await CreateInvoice(price: 10.0000001m);
        await CreateInvoice(status: InvoiceStatus.Settled);
        await CreateInvoice(status: InvoiceStatus.Invalid);
        await CreateInvoice(address: horizon.CreateAccount());
        await CreateInvoice(store: await database.CreateStore());
        await CreateInvoice(time: paidAt.AddMinutes(1));
        horizon.Add(address, Payment(Ledger, "10", null), Payment(Ledger + 1, "4", Memo(partial)));
        await CreateListener().PollOnce(Cancellation);

        var vm = await Choose(Id);

        Assert.Equal(new[] { match.Id, expired.Id, partial.Id }.Order(), vm.Suggestions.Select(s => s.Invoice.Id).Order());
        Assert.Null(vm.InvoiceId);
    }

    [Fact]
    public async Task FillsInTheInvoiceOfTheMemo()
    {
        var elsewhere = await CreateInvoice(address: horizon.CreateAccount());
        horizon.Add(address, Payment(Ledger, "10", Memo(elsewhere)));

        Assert.Equal(elsewhere.Id, (await Choose(Id)).InvoiceId);
    }

    // Linking

    [Theory]
    [InlineData(null)]
    [InlineData("123")]
    [InlineData("12\03")] // Postgres refuses this character
    public async Task LinksAPaymentWithoutOrWithAWrongMemo(string? memo)
    {
        var invoice = await CreateInvoice();
        horizon.Add(address, Payment(Ledger, "10.0000000", memo));

        Assert.Equal(memo is null ? "No memo." : "The memo matches no invoice of this store.", Assert.Single((await GetPage()).Payments).Reason.Value);
        var vm = await Confirm(Id, invoice.Id);
        Assert.Equal((invoice.Id, 10m, 10m), (vm.Target.Invoice.Id, vm.Target.Due, vm.Payment.Received.Payment.Amount));
        Assert.Empty(await PaymentsOf(invoice)); // nothing happens before the confirmation

        AssertLinked(invoice, StatusMessageModel.StatusSeverity.Success,
            "10 XLM is now linked to this invoice. BTCPay Server changed the status of the invoice to Settled.", await Post(Id, invoice.Id, user: "the user"));

        Assert.Equal("Settled", await StateOf(invoice));
        var payment = Assert.Single(await PaymentsOf(invoice));
        Assert.Equal((Id, Xlm.PaymentMethodId, 10m, "XLM", PaymentStatus.Settled, Truncated(paidAt), address),
            (payment.Id, payment.PaymentMethodId, payment.Value, payment.Currency, payment.Status, payment.ReceivedTime, payment.Destination));
        var details = Details(payment);
        Assert.Equal((HorizonRecords.Hash(Ledger), HorizonRecords.Customer, true, "the user"), (details.TransactionHash, details.From, details.LinkedByHand, details.LinkedByUserId));
        Assert.Equal($"Tillstone: invoice {invoice.Id} received 10.0000000 XLM in transaction {HorizonRecords.Hash(Ledger)}, linked by hand by user the user",
            Assert.Single(recorderLog.Of(LogLevel.Information)));
    }

    [Fact]
    public async Task APaymentTheListenerRecordsIsNotMarkedAsLinkedByHand()
    {
        var invoice = await CreateInvoice();
        horizon.Add(address, Payment(Ledger, "10", Memo(invoice)));

        await CreateListener().PollOnce(Cancellation);

        var details = Details(Assert.Single(await PaymentsOf(invoice)));
        Assert.Equal((false, ""), (details.LinkedByHand, details.LinkedByUserId));
        Assert.EndsWith($"in transaction {HorizonRecords.Hash(Ledger)}", Assert.Single(recorderLog.Of(LogLevel.Information)));
    }

    [Fact]
    public async Task LinksAPathPaymentWithWhatTheStoreReceived()
    {
        var invoice = await CreateInvoice();
        var payment = HorizonRecords.PathPayment("path_payment_strict_send", Ledger, address, "10", Usdc, "21.25", Xlm, "123");
        payment["created_at"] = Time(paidAt);
        horizon.Add(address, payment);

        await Link(Id, invoice, Usdc);

        var saved = Assert.Single(await PaymentsOf(invoice));
        Assert.Equal((10m, "USDC", "21.25 XLM"), (saved.Value, saved.Currency, Details(saved).PaidWith));
    }

    [Fact]
    public async Task LinksAContractPayment()
    {
        var invoice = await CreateInvoice();
        horizon.Add(address, Contract(Ledger, null, ("10", Usdc)));

        await Link(Id, invoice, Usdc);

        var payment = Assert.Single(await PaymentsOf(invoice));
        Assert.Equal((Id, 10m, "USDC", HorizonRecords.Contract), (payment.Id, payment.Value, payment.Currency, Details(payment).From));
        Assert.Equal("Settled", await StateOf(invoice));
    }

    [Fact]
    public async Task DoesNotLinkOneOfTwoTransfersInOneOperation()
    {
        var invoice = await CreateInvoice();
        horizon.Add(address, Contract(Ledger, null, ("10", Xlm), ("10", Xlm)));

        await AssertRefused(Id, invoice.Id, "Paid by a contract that made 2 XLM transfers to you in one operation. BTCPay Server keeps one payment per operation, so this one cannot be linked.");
    }

    [Fact]
    public async Task LinksOneTransferOfEachAssetInOneOperationToTwoInvoices()
    {
        var (first, second) = (await CreateInvoice(), await CreateInvoice());
        horizon.Add(address, Contract(Ledger, null, ("10", Xlm), ("10", Usdc)));
        await Link(Id, first);

        // BTCPay cannot read an invoice that has two payments with the same id.
        await AssertRefused(Id, first.Id, "The status of this invoice is Settled. Only a new or an expired invoice can get a payment.", Usdc, payments: 1);
        await invoices.UpdateInvoiceStatus(first.Id, new InvoiceState(InvoiceStatus.New, InvoiceExceptionStatus.PaidPartial));
        await AssertRefused(Id, first.Id, "This invoice already has a payment in another asset from the same operation. BTCPay Server cannot keep both on one invoice.", Usdc, payments: 1);

        await Link(Id, second, Usdc);
        Assert.Equal("USDC", Assert.Single(await PaymentsOf(second)).Currency);
    }

    [Fact]
    public async Task DoesNotLinkAFailedTransaction()
    {
        var invoice = await CreateInvoice();
        var failed = Payment(Ledger, "10", null);
        failed["transaction_successful"] = false;
        horizon.Add(address, failed);

        await AssertRefused(Id, invoice.Id, NotAPayment("XLM"));
    }

    [Fact]
    public async Task DoesNotLinkAnotherIssuer()
    {
        var invoice = await CreateInvoice();
        horizon.Add(address, Payment(Ledger, "10", null, Usdc with { Issuer = HorizonRecords.Customer }));

        await AssertRefused(Id, invoice.Id, NotAPayment("USDC"), Usdc);
    }

    [Fact]
    public async Task DoesNotLinkAnotherAsset()
    {
        var invoice = await CreateInvoice();
        horizon.Add(address, Payment(Ledger, "10", null, Usdc));

        await AssertRefused(Id, invoice.Id, NotAPayment("XLM"));
        Assert.IsType<NotFoundResult>(await CreateController().Link(store.Id, "BTC-CHAIN", Id, invoice.Id, Cancellation));
    }

    [Fact]
    public async Task DoesNotLinkAPaymentToAnotherAddressThanTheInvoiceExpects()
    {
        var expected = horizon.CreateAccount();
        var invoice = await CreateInvoice(address: expected);
        horizon.Add(address, Payment(Ledger, "10", null));

        await AssertRefused(Id, invoice.Id, $"This operation is not a successful XLM payment to the address of this invoice, {expected}.");
    }

    [Fact]
    public async Task DoesNotLinkAPaymentFromTheStoreItself()
    {
        var invoice = await CreateInvoice();
        var toMyself = Payment(Ledger, "10", null);
        toMyself["from"] = address;
        horizon.Add(address, toMyself);

        await AssertRefused(Id, invoice.Id, NotAPayment("XLM"));
    }

    [Fact]
    public async Task AnInvoiceOfAnotherStoreLooksLikeNoInvoice()
    {
        var foreign = await CreateInvoice(store: await database.CreateStore());
        horizon.Add(address, Payment(Ledger, "10", null));

        foreach (var id in new[] { foreign.Id, "doesnotexist", "", null })
            await AssertRefused(Id, id, "This store has no invoice with this id.");
        Assert.Empty(await PaymentsOf(foreign));
    }

    // Any store can fill in the address of another store. It must not get the payments that belong there.
    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task APaymentWithTheMemoOfAnotherStoreStaysForThatStore(bool throughContract)
    {
        var invoice = await CreateInvoice();
        var foreign = await CreateInvoice(store: await database.CreateStore());
        horizon.Add(address, throughContract ? Contract(Ledger, Memo(foreign), ("10", Xlm)) : Payment(Ledger, "10", Memo(foreign)));
        const string reason = "The memo matches no invoice of this store. It can belong to another store with the same address, so this payment cannot be linked here.";

        var shown = Assert.Single((await GetPage()).Payments);

        Assert.Equal((reason, null, false), (shown.Reason.Value, shown.InvoiceId, shown.CanLink));
        await AssertRefused(Id, invoice.Id, reason);
    }

    // Several stores with the same address

    private const string UsedByAnotherStore = "Another store on this server uses the same address, so Tillstone cannot tell which store this payment is for. Someone who can change the invoices of both stores can link it, or a server admin who can change the invoices of this store.";
    private const string MemoOfAnotherStore = "The memo matches no invoice of this store. It can belong to another store with the same address, so this payment cannot be linked here.";

    [Theory]
    [InlineData("XLM", true)]
    [InlineData("USDC", true)]
    [InlineData("EURC", true)]
    [InlineData("EURC", false)]
    public async Task APaymentWithoutAMemoStaysUnlinkedWhenAnotherStoreUsesTheAddress(string asset, bool switchedOn)
    {
        var invoice = await CreateInvoice();
        await CreateOtherStore(asset, switchedOn);
        horizon.Add(address, Payment(Ledger, "10", null));

        await AssertCannotLink(invoice, UsedByAnotherStore);
    }

    [Theory]
    [InlineData("a type that Tillstone does not use")]
    [InlineData("no invoice")]
    [InlineData("a store with another address")]
    public async Task AMemoThatSaysNothingAboutTheStoresWithThisAddressCountsAsNoMemo(string memoOf)
    {
        var invoice = await CreateInvoice();
        await CreateOtherStore("XLM");
        var stranger = await CreateInvoice(store: await database.CreateStore(), address: horizon.CreateAccount());
        var payment = Payment(Ledger, "10", memoOf == "a store with another address" ? Memo(stranger) : "123");
        if (memoOf == "a type that Tillstone does not use")
            payment["transaction"]!["memo_type"] = "id";
        horizon.Add(address, payment);

        await AssertCannotLink(invoice, UsedByAnotherStore);
    }

    [Fact]
    public async Task SomeoneWhoMayModifyTheInvoicesOfBothStoresLinksAPaymentWithoutAMemo()
    {
        var invoice = await CreateInvoice();
        await AddRole(await CreateOtherStore("XLM"), Policies.CanModifyInvoices);
        horizon.Add(address, Payment(Ledger, "10", null));

        var controller = CreateController();
        var vm = Assert.IsType<StellarPaymentsViewModel>(Assert.IsType<ViewResult>(await controller.Payments(store.Id, null!, null, Cancellation)).Model);
        var shown = Assert.Single(Assert.Single(vm.Addresses).Page.Payments);
        Assert.Equal(("No memo.", true), (shown.Reason.Value, shown.CanLink));
        // BTCPay takes the store for the page and the menu from here.
        Assert.Same(store, controller.HttpContext.Items[BuiltInPermissionHandler.StoreKey]);
        Assert.Same(store, controller.HttpContext.GetStoreData());

        Assert.True((await Choose(Id)).Payment.CanLink);
        await Confirm(Id, invoice.Id);
        await Link(Id, invoice);
        Assert.Single(await PaymentsOf(invoice));
    }

    // BTCPay does not give a server admin the permission to modify invoices in a store where they have no role.
    [Fact]
    public async Task AServerAdminLinksAPaymentWithoutAMemo()
    {
        var invoice = await CreateInvoice();
        await CreateOtherStore("XLM");
        horizon.Add(address, Payment(Ledger, "10", null));
        isServerAdmin = true;

        Assert.True(Assert.Single((await GetPage()).Payments).CanLink);
        Assert.True((await Choose(Id)).Payment.CanLink);
        await Confirm(Id, invoice.Id);
        await Link(Id, invoice);
        Assert.Single(await PaymentsOf(invoice));
    }

    [Fact]
    public async Task ThePermissionIsNeededInEveryStoreWithTheAddress()
    {
        var invoice = await CreateInvoice();
        await AddRole(await CreateOtherStore("XLM"), Policies.CanModifyInvoices);
        await AddRole(await CreateOtherStore("USDC"), Policies.CanViewInvoices);
        horizon.Add(address, Payment(Ledger, "10", null));

        await AssertCannotLink(invoice, UsedByAnotherStore);
    }

    // The memo shows that the payment is for the other store, so here it does not matter who asks.
    [Fact]
    public async Task APaymentStaysForTheInvoiceOfItsMemoWhenThatDoesNotOfferTheAsset()
    {
        var invoice = await CreateInvoice();
        var foreign = await database.CreateInvoice(invoices, new([handlers[Xlm.PaymentMethodId]]), address, paidAt.AddMinutes(-5));
        Assert.Null(foreign.GetPaymentPrompt(Usdc.PaymentMethodId));
        horizon.Add(address, Payment(Ledger, "10", Memo(foreign), Usdc));
        isServerAdmin = true;

        await AssertCannotLink(invoice, MemoOfAnotherStore, Usdc);
    }

    [Fact]
    public async Task APaymentStaysForTheStoreOfItsMemoWhenTheInvoiceStillExpectsAnEarlierAddress()
    {
        var invoice = await CreateInvoice();
        var other = await CreateOtherStore("XLM");
        var foreign = await CreateInvoice(store: new StoreData { Id = other.Id, StoreBlob = other.StoreBlob }, address: horizon.CreateAccount());
        horizon.Add(address, Payment(Ledger, "10", Memo(foreign)));
        isServerAdmin = true;

        await AssertCannotLink(invoice, MemoOfAnotherStore);
    }

    [Fact]
    public async Task APaymentWithAMemoOfThisStoreCanBeLinkedWhenAnotherStoreUsesTheAddress()
    {
        var invoice = await CreateInvoice();
        await CreateOtherStore("XLM");
        horizon.Add(address, Payment(Ledger, "10", Memo(invoice)));

        var shown = Assert.Single((await GetPage()).Payments);
        Assert.Equal((invoice.Id, true), (shown.InvoiceId, shown.CanLink));
        Assert.True((await Choose(Id)).Payment.CanLink);
        await Confirm(Id, invoice.Id);
        await Link(Id, invoice);
        Assert.Single(await PaymentsOf(invoice));
    }

    [Theory]
    [InlineData(InvoiceStatus.Processing)]
    [InlineData(InvoiceStatus.Settled)]
    [InlineData(InvoiceStatus.Invalid)]
    public async Task OnlyANewOrExpiredInvoiceCanGetAPayment(InvoiceStatus status)
    {
        var invoice = await CreateInvoice(status: status);
        horizon.Add(address, Payment(Ledger, "10", null));

        await AssertRefused(Id, invoice.Id, $"The status of this invoice is {status}. Only a new or an expired invoice can get a payment.");
    }

    [Fact]
    public async Task OnlyLinksTheOneIdOfAPayment()
    {
        var (first, second) = (await CreateInvoice(), await CreateInvoice());
        horizon.Add(address, Payment(Ledger, "10", null));
        await Link(Id, first);

        foreach (var id in new[] { "0" + Id, " " + Id, "+" + Id, Id + "?x=", "../ledgers/1", "99999999999999999999" })
            await AssertRefused(id, second.Id, NotAPayment("XLM"));
    }

    [Fact]
    public async Task DoesNotLinkAPaymentThatIsAlreadyRecorded()
    {
        var (first, second) = (await CreateInvoice(), await CreateInvoice());
        horizon.Add(address, Payment(Ledger, "10", Memo(first)));
        await CreateListener().PollOnce(Cancellation);

        await AssertRefused(Id, second.Id, $"This payment is already recorded on invoice {first.Id}.");
        Assert.Equal($"This payment is already recorded on invoice {first.Id}.", (await Choose(Id, 400)).Error);

        var otherStore = await database.CreateStore();
        var foreign = await CreateInvoice(store: otherStore);
        await AssertRefused(Id, foreign.Id, "This payment is already recorded on this server.", from: otherStore);
        // A store with another address does not hear that.
        var stranger = await CreateInvoice(store: otherStore, address: horizon.CreateAccount());
        await AssertRefused(Id, stranger.Id, NotAPayment("XLM"), from: otherStore);
    }

    [Fact]
    public async Task TheSecondClickShowsTheInvoiceAndRecordsNothing()
    {
        var invoice = await CreateInvoice();
        horizon.Add(address, Payment(Ledger, "10", null));
        await Link(Id, invoice);

        AssertLinked(invoice, StatusMessageModel.StatusSeverity.Info, "This payment is already recorded on this invoice. It was not recorded again.", await Post(Id, invoice.Id));

        Assert.Single(await PaymentsOf(invoice));
    }

    // Each request has a service of its own, so only the database can stop them.
    [Fact]
    public async Task RequestsAtTheSameTimeRecordAPaymentOnce()
    {
        for (var round = 1; round <= 5; round++)
        {
            var targets = new[] { await CreateInvoice(), await CreateInvoice() };
            horizon.Add(address, Payment(Ledger + round, "10", null));
            var start = new Barrier(8);

            var results = await Task.WhenAll(Enumerable.Range(0, 8).Select(i => Task.Run(async () =>
            {
                var controller = CreateController(user: $"user {round} {i}");
                start.SignalAndWait(Cancellation);
                return (Target: targets[i % 2], Controller: controller,
                    Result: await controller.Link(store.Id, "XLM-STELLAR", HorizonRecords.Id(Ledger + round), targets[i % 2].Id, Cancellation));
            })));

            var saved = Assert.Single((await PaymentsOf(targets[0])).Concat(await PaymentsOf(targets[1])));
            Assert.Equal(10m, saved.Value);
            var winner = (await PaymentsOf(targets[0])).Count == 1 ? targets[0] : targets[1];
            Assert.All(results.Where(r => r.Target == winner), r => Assert.IsType<RedirectToActionResult>(r.Result));
            Assert.All(results.Where(r => r.Target != winner), r =>
                Assert.Equal($"This payment is already recorded on invoice {winner.Id}.", ModelOf(r.Result).Error));
            Assert.Single(results, r => StatusOf(r.Controller)?.Severity == StatusMessageModel.StatusSeverity.Success);
        }
    }

    [Fact]
    public async Task RequestsAtTheSameTimeNeverPutMoreThanOneAssetOfAnOperationOnOneInvoice()
    {
        for (var round = 1; round <= 5; round++)
        {
            var invoice = await CreateInvoice(price: 100m);
            horizon.Add(address, Contract(Ledger + round, null, ("10", Xlm), ("10", Usdc), ("10", Eurc)));
            var service = CreateService();
            var start = new Barrier(3);

            var results = await Task.WhenAll(Network.Assets.Select(asset => Task.Run(async () =>
            {
                start.SignalAndWait(Cancellation);
                return await CreateController(service, $"user {round} {asset.Code}").Link(store.Id, asset.PaymentMethodId.ToString(), HorizonRecords.Id(Ledger + round), invoice.Id, Cancellation);
            })));

            Assert.Single(results.OfType<RedirectToActionResult>());
            Assert.All(results.OfType<ViewResult>(), r => Assert.StartsWith("This invoice already has a payment in another asset", ModelOf(r).Error));
            Assert.Single(await PaymentsOf(invoice));
        }
    }

    // The memo is from one invoice and the merchant links the payment to another one while the listener reads it.
    [Fact]
    public async Task TheListenerAndAMerchantAtTheSameTimeRecordAPaymentOnce()
    {
        var listener = CreateListener();
        for (var round = 1; round <= 5; round++)
        {
            var (ofMemo, chosen) = (await CreateInvoice(), await CreateInvoice());
            horizon.Add(address, Payment(Ledger + round, "10", Memo(ofMemo)));
            var start = new Barrier(2);

            await Task.WhenAll(
                Task.Run(async () =>
                {
                    start.SignalAndWait(Cancellation);
                    await listener.PollOnce(Cancellation);
                }, Cancellation),
                Task.Run(async () =>
                {
                    start.SignalAndWait(Cancellation);
                    await Post(HorizonRecords.Id(Ledger + round), chosen.Id, user: $"user {round}");
                }, Cancellation));

            Assert.Single((await PaymentsOf(ofMemo)).Concat(await PaymentsOf(chosen)));
        }
    }

    [Fact]
    public async Task TheListenerReadsPastAPaymentThatWasLinkedToAnotherInvoice()
    {
        var (ofMemo, chosen, next) = (await CreateInvoice(), await CreateInvoice(), await CreateInvoice());
        horizon.Add(address, Payment(Ledger, "10", Memo(ofMemo)));
        Assert.Equal(ofMemo.Id, (await Confirm(Id, chosen.Id)).Payment.InvoiceId); // the page warns about this
        await Link(Id, chosen);
        horizon.Add(address, Payment(Ledger + 1, "10", Memo(next)));

        await CreateListener().PollOnce(Cancellation);

        Assert.Empty(await PaymentsOf(ofMemo));
        Assert.Single(await PaymentsOf(chosen));
        Assert.Equal([HorizonRecords.Id(Ledger + 1)], (await PaymentsOf(next)).Select(p => p.Id));
    }

    [Theory]
    [InlineData("4", "New (paid partial)", "4 XLM is now linked to this invoice. BTCPay Server changed the status of the invoice to New (paid partial). The payment is less than the invoice asks for.")]
    [InlineData("12.5", "Settled (paid over)", "12.5 XLM is now linked to this invoice. BTCPay Server changed the status of the invoice to Settled (paid over).")]
    public async Task RecordsAnotherAmountAsHorizonReportsIt(string amount, string state, string message)
    {
        var invoice = await CreateInvoice();
        horizon.Add(address, Payment(Ledger, amount, null));
        var vm = await Confirm(Id, invoice.Id);
        Assert.NotEqual(vm.Target.Due, vm.Payment.Received.Payment.Amount); // the page warns about this

        AssertLinked(invoice, amount == "4" ? StatusMessageModel.StatusSeverity.Warning : StatusMessageModel.StatusSeverity.Success, message, await Post(Id, invoice.Id));

        Assert.Equal(state, await StateOf(invoice));
        Assert.Equal(amount, StellarTransactions.Format(Assert.Single(await PaymentsOf(invoice)).Value));
    }

    // The confirmation page showed another amount than Horizon reports when the merchant confirms.
    [Fact]
    public async Task ReadsThePaymentAgainWhenTheMerchantConfirms()
    {
        var invoice = await CreateInvoice();
        var payment = Payment(Ledger, "10", null);
        horizon.Add(address, payment);
        await Confirm(Id, invoice.Id);
        payment["amount"] = "3.0000000";

        await Link(Id, invoice);

        Assert.Equal(3m, Assert.Single(await PaymentsOf(invoice)).Value);
        Assert.Equal(2, horizon.Requests.Count(r => r == $"/operations/{Id}?join=transactions"));
    }

    [Fact]
    public async Task AnExpiredInvoiceIsPaidLate()
    {
        var invoice = await CreateInvoice(status: InvoiceStatus.Expired);
        horizon.Add(address, Payment(Ledger, "10", null));

        AssertLinked(invoice, StatusMessageModel.StatusSeverity.Warning,
            "10 XLM is now linked to this invoice. BTCPay Server changed the status of the invoice to Expired (paid late). That is because the invoice had expired before the payment was recorded. If you accept the payment, click the status below and choose \"Mark as settled\".",
            await Post(Id, invoice.Id));

        Assert.Equal("Expired (paid late)", await StateOf(invoice));
    }

    [Fact]
    public async Task SaysSoWhenBTCPayDidNotChangeTheStatus()
    {
        await watcher.StopAsync(Cancellation);
        var invoice = await CreateInvoice();
        horizon.Add(address, Payment(Ledger, "10", null));

        AssertLinked(invoice, StatusMessageModel.StatusSeverity.Warning,
            "10 XLM is now linked to this invoice. The status of the invoice is still New. If you expected another status, reload this page in a minute.", await Post(Id, invoice.Id, service: CreateService(0.3)));
    }

    [Fact]
    public async Task ReportsAPaymentThatBTCPayDidNotSave()
    {
        var invoice = await CreateInvoice();
        horizon.Add(address, Payment(Ledger, "10", null));
        await Execute("""ALTER TABLE "Payments" ADD CONSTRAINT refused CHECK ("Id" = '') NOT VALID""");

        await AssertRefused(Id, invoice.Id, "BTCPay Server did not confirm that it saved the payment. Look at the invoice before you try again.");

        await Execute("""ALTER TABLE "Payments" DROP CONSTRAINT refused""");
        await Link(Id, invoice);
        Assert.Single(await PaymentsOf(invoice));
    }

    // Horizon

    [Theory(Timeout = 10_000)]
    [InlineData("never", "Could not reach Stellar. Try again in a minute.")]
    [InlineData("error", "Could not reach Stellar. Try again in a minute.")]
    [InlineData("html", "Could not reach Stellar. Try again in a minute.")]
    [InlineData("busy", "Stellar gets too many requests from this server. Wait a few minutes and try again.")]
    public async Task SaysSoWhenHorizonDoesNotAnswer(string problem, string message)
    {
        var invoice = await CreateInvoice();
        horizon.Add(address, Payment(Ledger, "10", null));
        horizon.NeverAnswers = problem == "never";
        horizon.Intercept = _ => problem switch
        {
            "error" => FakeHorizon.Status(HttpStatusCode.BadGateway),
            "html" => new HttpResponseMessage(HttpStatusCode.OK) { Content = new StringContent("<html>") },
            "busy" => FakeHorizon.TooManyRequests(60),
            _ => null
        };

        Assert.Equal(message, Assert.Single(await GetLists()).Error);
        Assert.Equal(message, (await Choose(Id, 400)).Error);
        await AssertRefused(Id, invoice.Id, message);
    }

    // Horizon answers 410 for an operation from before the history it keeps.
    [Theory]
    [InlineData(HttpStatusCode.NotFound)]
    [InlineData(HttpStatusCode.Gone)]
    public async Task DoesNotLinkAnOperationThatHorizonDoesNotHave(HttpStatusCode status)
    {
        var invoice = await CreateInvoice();
        horizon.Intercept = _ => FakeHorizon.Status(status);

        await AssertRefused(Id, invoice.Id, NotAPayment("XLM"));
    }

    [Fact]
    public async Task SaysSoWhenTheAccountDoesNotExist()
    {
        SetAddresses(KeyPair.Random().AccountId, null);

        Assert.Equal("This account does not exist on Stellar testnet yet.", Assert.Single(await GetLists()).Error);
    }

    [Fact]
    public async Task EveryRequestToHorizonCountsForTheLimitOfTheUser()
    {
        var other = horizon.CreateAccount();
        SetAddresses(address, other);
        var invoice = await CreateInvoice();
        horizon.Add(address, Payment(Ledger, "10", null));
        for (var i = 0; i < 3; i++)
            Assert.All(await GetLists(), l => Assert.Null(l.Error)); // two addresses, so two requests
        await Choose(Id);
        await Confirm(Id, invoice.Id);
        await Confirm(Id, invoice.Id);
        Assert.Equal(9, horizon.Requests.Count);

        var controller = CreateController();
        var lists = Assert.IsType<StellarPaymentsViewModel>(Assert.IsType<ViewResult>(await controller.Payments(store.Id, null, null, Cancellation)).Model).Addresses;
        const string limited = "Too many requests to Stellar in a short time. Wait a minute and try again.";
        Assert.Equal([null, limited], lists.Select(l => l.Error));
        Assert.Equal(429, controller.Response.StatusCode);
        Assert.Equal(limited, (await Choose(Id, 429)).Error);
        Assert.Equal(limited, (await Confirm(Id, invoice.Id, 429)).Error);
        Assert.Equal(limited, ModelOf(await CreateController().Link(store.Id, "XLM-STELLAR", Id, invoice.Id, Cancellation)).Error);
        Assert.Equal(10, horizon.Requests.Count);
        Assert.Empty(await PaymentsOf(invoice));

        await Post(Id, invoice.Id, user: "someone else");
        Assert.Single(await PaymentsOf(invoice));
    }

    // The request is cancelled when the merchant closes the page. Here that happens right after the last check.
    [Fact]
    public async Task ClosingThePageDoesNotStopALinkThatPassedTheChecks()
    {
        var invoice = await CreateInvoice();
        horizon.Add(address, Payment(Ledger, "10", null));
        await CreateOtherStore("XLM");
        using var page = new CancellationTokenSource();

        var (_, state, changed) = await CreateService().Link(store.Id, Xlm, Id, invoice.Id, "user", _ =>
        {
            page.Cancel();
            return Task.FromResult(true);
        }, page.Token);

        Assert.True(page.IsCancellationRequested);
        Assert.Equal((InvoiceStatus.Settled, true), (state.Status, changed));
        Assert.Equal((Id, 10m), Assert.Single((await PaymentsOf(invoice)).Select(p => (p.Id, p.Value))));
    }

    // Refunds

    // One contract operation paid in two assets, so two payments have the same id.
    [Fact]
    public async Task ALinkedPaymentCanBeRefunded()
    {
        var (inXlm, inUsdc) = (await CreateInvoice(status: InvoiceStatus.Expired), await CreateInvoice());
        horizon.Add(address, Contract(Ledger, null, ("10", Xlm), ("10", Usdc)));
        await Link(Id, inXlm);
        await Link(Id, inUsdc, Usdc);
        var (merchant, customer) = (KeyPair.Random(), KeyPair.Random());
        var refundHorizon = new FakeRefundHorizon();
        refundHorizon.AddAccount(merchant.AccountId, "100", "100");
        refundHorizon.AddAccount(customer.AccountId, "100", "0");
        var refunds = CreateRefunds(refundHorizon);

        foreach (var (invoice, amount) in new[] { (inXlm, 4m), (inUsdc, 10m) })
        {
            Assert.Equal($"{amount} {(invoice == inXlm ? "XLM" : "USDC")}", await Refund(refunds, invoice, merchant, customer, amount));
            Assert.Equal(10m - amount, (await refunds.Find(new StellarRefundTarget(store.Id, invoice.Id, Id))).Refundable);
        }

        Assert.Equal(["XLM", "USDC"], new[] { Assert.Single(await PaymentsOf(inXlm)), Assert.Single(await PaymentsOf(inUsdc)) }.Select(p => Assert.Single(Details(p).Refunds).Currency));
        Assert.True(Details(Assert.Single(await PaymentsOf(inXlm))).LinkedByHand);

        // The address of a contract is not filled in: a refund cannot be sent there.
        var controller = new UIStellarRefundController(refunds, new TransactionLinkProviders([], null!), rateLimits, NullStringLocalizer.Instance) { ControllerContext = CreateContext("user") };
        Assert.Equal("", Assert.IsType<StellarRefundViewModel>(Assert.IsType<ViewResult>(await controller.Refund(store.Id, inXlm.Id, Id)).Model).From);
    }

    [Fact]
    public async Task AnEurcPaymentWithoutAMemoIsLinkedToAnInvoiceInEurAndRefunded()
    {
        var invoice = await CreateInvoice(currency: "EUR");
        await CreateInvoice(price: 11m, currency: "EUR");
        horizon.Add(address, Payment(Ledger, "10.0000000", null, Eurc));
        SetAddresses(address, address, address);

        var shown = Assert.Single((await GetPage()).Payments);
        Assert.Equal((Eurc, "10", "No memo.", true), (shown.Received.Asset, Text(shown), shown.Reason.Value, shown.CanLink));
        var suggestion = Assert.Single((await Choose(Id, asset: Eurc)).Suggestions);
        Assert.Equal((invoice.Id, "EUR", 10m), (suggestion.Invoice.Id, suggestion.Invoice.Currency, suggestion.Due));

        AssertLinked(invoice, StatusMessageModel.StatusSeverity.Success,
            "10 EURC is now linked to this invoice. BTCPay Server changed the status of the invoice to Settled.", await Post(Id, invoice.Id, Eurc));

        var payment = Assert.Single(await PaymentsOf(invoice));
        Assert.Equal((Id, "EURC-STELLAR", "EURC", 10m, true), (payment.Id, payment.PaymentMethodId.ToString(), payment.Currency, payment.Value, Details(payment).LinkedByHand));
        Assert.Empty((await GetPage()).Payments);

        var (merchant, customer) = (KeyPair.Random(), KeyPair.Random());
        var refundHorizon = new FakeRefundHorizon();
        refundHorizon.AddAccount(merchant.AccountId, "100", null, eurc: "100");
        refundHorizon.AddAccount(customer.AccountId, "100", null, eurc: "0");
        Assert.Equal("4 EURC", await Refund(CreateRefunds(refundHorizon), invoice, merchant, customer, 4m));

        var refund = Assert.Single(Details(Assert.Single(await PaymentsOf(invoice))).Refunds);
        Assert.Equal((4m, "EURC", StellarRefundStatus.Completed), (refund.Amount, refund.Currency, refund.Status));
        Assert.Equal("Settled", await StateOf(invoice));
    }

    // Helpers

    private StellarRefundService CreateRefunds(FakeRefundHorizon refundHorizon) => new(new StellarRefundStore(invoices), handlers, Network,
        new StellarDotnetSdk.Server(Network.HorizonUrl, new HttpClient(refundHorizon)), new HorizonClient(new HttpClient(refundHorizon), Network.HorizonUrl),
        new MemoryCache(new MemoryCacheOptions()), NullStringLocalizer.Instance, NullLogger<StellarRefundService>.Instance);

    // Signs and sends a refund of the payment with this Id. Returns what the merchant sends.
    private async Task<string> Refund(StellarRefundService refunds, InvoiceEntity invoice, KeyPair merchant, KeyPair customer, decimal amount)
    {
        var target = new StellarRefundTarget(store.Id, invoice.Id, Id);
        var proposal = await refunds.Build(target, new StellarRefundRequest
        {
            From = merchant.AccountId, Address = customer.AccountId, Amount = amount.ToString(CultureInfo.InvariantCulture)
        });
        var transaction = Transaction.FromEnvelopeXdr(proposal.Xdr);
        transaction.Sign(merchant, StellarDotnetSdk.Network.Test());
        Assert.Equal(StellarRefundStatus.Completed, (await refunds.Submit(target, transaction.ToEnvelopeXdrBase64(), "user")).Status);
        return proposal.Sends;
    }

    private static string NotAPayment(string code) => $"This operation is not a successful {code} payment to";

    private static string Memo(InvoiceEntity invoice) => StellarPaymentMethodHandler.MemoForInvoice(invoice.Id);

    private static string Text(StellarUnlinkedPayment payment) => StellarTransactions.Format(payment.Received.Payment.Amount);

    private static string Time(DateTimeOffset time) => time.UtcDateTime.ToString("yyyy-MM-ddTHH:mm:ssZ", CultureInfo.InvariantCulture);

    private static DateTimeOffset Truncated(DateTimeOffset time) => DateTimeOffset.FromUnixTimeSeconds(time.ToUnixTimeSeconds());

    private JsonObject Payment(long ledger, string amount, string? memo, StellarAsset? asset = null, string? to = null)
    {
        var record = HorizonRecords.Payment(ledger, to ?? address, amount, memo, asset);
        record["created_at"] = Time(paidAt);
        return record;
    }

    private JsonObject Contract(long ledger, string? memo, params (string, StellarAsset)[] transfers)
    {
        var record = HorizonRecords.ContractTransfers(ledger, address, memo, transfers);
        record["created_at"] = Time(paidAt);
        return record;
    }

    private void SetAddresses(string? xlm, string? usdc, string? eurc = null)
    {
        store.SetPaymentMethodConfig(handlers[Xlm.PaymentMethodId], xlm is null ? null : new StellarPaymentMethodConfig { Address = xlm });
        store.SetPaymentMethodConfig(handlers[Usdc.PaymentMethodId], usdc is null ? null : new StellarPaymentMethodConfig { Address = usdc });
        store.SetPaymentMethodConfig(handlers[Eurc.PaymentMethodId], eurc is null ? null : new StellarPaymentMethodConfig { Address = eurc });
    }

    private async Task Save(StoreData store)
    {
        await using var context = database.Tester.CreateContext();
        context.Stores.Update(store);
        await context.SaveChangesAsync(Cancellation);
    }

    // Another store on this server that has the same address in its settings, for one asset.
    private async Task<StoreData> CreateOtherStore(string asset, bool switchedOn = true)
    {
        var other = await database.CreateStore();
        var paymentMethodId = Network.Assets.Single(a => a.Code == asset).PaymentMethodId;
        other.SetPaymentMethodConfig(handlers[paymentMethodId], new StellarPaymentMethodConfig { Address = address });
        var blob = other.GetStoreBlob();
        blob.SetExcluded(paymentMethodId, !switchedOn);
        other.SetStoreBlob(blob);
        await Save(other);
        await using var context = database.Tester.CreateContext();
        var saved = await context.Stores.AsNoTracking().SingleAsync(s => s.Id == other.Id, Cancellation);
        Assert.Equal(address, saved.GetPaymentMethodConfig<StellarPaymentMethodConfig>(paymentMethodId, handlers)?.Address);
        return other;
    }

    // Gives the user of this test a role with one permission in this store.
    private async Task AddRole(StoreData store, string permission)
    {
        await using var context = database.Tester.CreateContext();
        if (user == "user")
            context.Users.Add(new ApplicationUser { Id = user = Guid.NewGuid().ToString() });
        var role = new StoreRole { Id = Guid.NewGuid().ToString(), StoreDataId = store.Id, Role = "Only " + permission, Permissions = [permission] };
        context.StoreRoles.Add(role);
        context.UserStore.Add(new UserStore { ApplicationUserId = user, StoreDataId = store.Id, StoreRoleId = role.Id });
        await context.SaveChangesAsync(Cancellation);
    }

    // From 5 minutes before the payments, or an hour when it has expired.
    private async Task<InvoiceEntity> CreateInvoice(StoreData? store = null, string? address = null, InvoiceStatus status = InvoiceStatus.New, DateTimeOffset? time = null, decimal price = 10m, string currency = "USD")
    {
        // Not the store of this test itself: creating the invoice also sets the address in the store.
        var copy = store ?? new StoreData { Id = this.store.Id, StoreName = "Test store" };
        if (store is null)
            copy.SetStoreBlob(new StoreBlob());
        var invoice = await database.CreateInvoice(invoices, handlers, address ?? this.address, time ?? paidAt.AddMinutes(status == InvoiceStatus.Expired ? -60 : -5), copy, price, currency);
        if (status != InvoiceStatus.New)
            await invoices.UpdateInvoiceStatus(invoice.Id, new InvoiceState(status, InvoiceExceptionStatus.None));
        return invoice;
    }

    private static Logs CreateLogs()
    {
        var logs = new Logs();
        logs.Configure(NullLoggerFactory.Instance);
        return logs;
    }

    private PaymentService CreatePaymentService() => new(events, database.Tester.CreateContextFactory(), handlers, invoices);

    private StellarPaymentRecorder CreateRecorder() => new(invoices, CreatePaymentService(), handlers, events, recorderLog);

    private StellarPaymentLinkService CreateService(double statusTimeout = 3) =>
        new(invoices, handlers, CreateRecorder(), Network, new HorizonClient(new HttpClient(horizon), Network.HorizonUrl), NullStringLocalizer.Instance, NullLogger<StellarPaymentLinkService>.Instance)
        {
            HorizonTimeout = TimeSpan.FromSeconds(1),
            StatusTimeout = TimeSpan.FromSeconds(statusTimeout)
        };

    private StellarListener CreateListener()
    {
        var http = new HttpClient(horizon);
        return new StellarListener(new SettingsRepository(database.Tester.CreateContextFactory(), events, new MemoryCache(new MemoryCacheOptions())), invoices,
            CreateRecorder(), Network, new HorizonClient(http, Network.HorizonUrl), new StellarDotnetSdk.Server(Network.HorizonUrl, http), NullLogger<StellarListener>.Instance);
    }

    // What BTCPay's login and permission check leave behind for a controller.
    private ControllerContext CreateContext(string user, StoreData? from = null)
    {
        var claims = new List<Claim> { new(ClaimTypes.NameIdentifier, user), new(GreenfieldConstants.ClaimTypes.Permission, Policies.Unrestricted) };
        if (isServerAdmin)
            claims.Add(new Claim(ClaimTypes.Role, Roles.ServerAdmin));
        var http = new DefaultHttpContext { User = new ClaimsPrincipal(new ClaimsIdentity(claims, BTCPayServer.Abstractions.Constants.AuthenticationSchemes.Cookie)) };
        http.SetStoreData(from ?? store);
        http.Items[BuiltInPermissionHandler.StoreKey] = from ?? store;
        return new ControllerContext { HttpContext = http };
    }

    // BTCPay's own permission check, with the roles in the database.
    private IAuthorizationService CreateAuthorization(HttpContext http)
    {
        var factory = database.Tester.CreateContextFactory();
        PolicyDefinition Define(string policy, params string[] included) => new(policy, new PermissionDisplay(policy, policy), null, included);
        return new ServiceCollection()
            .AddLogging()
            .AddAuthorization()
            .AddSingleton<IConfigureOptions<AuthorizationOptions>, PermissionAuthorizationOptionsSetup>()
            .AddSingleton(new PermissionService([Define(Policies.Unrestricted), Define(Policies.CanModifyInvoices, Policies.CanViewInvoices), Define(Policies.CanViewInvoices)]))
            .AddSingleton<IHttpContextAccessor>(new HttpContextAccessor { HttpContext = http })
            .AddSingleton(new StoreRepository(factory, new(), events, null))
            .AddSingleton(new APIKeyRepository(factory))
            .AddSingleton<IPermissionHandler, BuiltInPermissionHandler>()
            .AddSingleton<IAuthorizationHandler, PermissionAuthorizationHandler>()
            .BuildServiceProvider()
            .GetRequiredService<IAuthorizationService>();
    }

    private UIStellarPaymentsController CreateController(StellarPaymentLinkService? service = null, string? user = null, StoreData? from = null)
    {
        var context = CreateContext(user ?? this.user, from);
        return new(service ?? CreateService(), rateLimits, CreateAuthorization(context.HttpContext), NullStringLocalizer.Instance)
        {
            ControllerContext = context,
            TempData = new TempDataDictionary(new DefaultHttpContext(), new NoTempData())
        };
    }

    private sealed class NoTempData : ITempDataProvider
    {
        public IDictionary<string, object> LoadTempData(HttpContext context) => new Dictionary<string, object>();

        public void SaveTempData(HttpContext context, IDictionary<string, object> values)
        {
        }
    }

    private static StellarLinkPaymentViewModel ModelOf(IActionResult result) =>
        Assert.IsType<StellarLinkPaymentViewModel>(Assert.IsType<ViewResult>(result).Model);

    private static StatusMessageModel? StatusOf(Controller controller) => controller.TempData.GetStatusMessageModel();

    private async Task<List<StellarPaymentsViewModel.AddressList>> GetLists(string? of = null, long? before = null) =>
        Assert.IsType<StellarPaymentsViewModel>(Assert.IsType<ViewResult>(await CreateController().Payments(store.Id, of!, before, Cancellation)).Model).Addresses;

    private async Task<StellarPaymentsPage> GetPage(long? before = null) =>
        Assert.Single(await GetLists(before is null ? null : address, before)).Page;

    private async Task<StellarLinkPaymentViewModel> Choose(string id, int status = 200, StellarAsset? asset = null)
    {
        var controller = CreateController();
        var vm = ModelOf(await controller.ChooseInvoice(store.Id, (asset ?? Xlm).PaymentMethodId.ToString(), id, Cancellation));
        Assert.Equal((status, status == 200), (controller.Response.StatusCode, vm.Error is null));
        return vm;
    }

    private async Task<StellarLinkPaymentViewModel> Confirm(string id, string invoiceId, int status = 200)
    {
        var controller = CreateController();
        var vm = ModelOf(await controller.ConfirmLink(store.Id, "XLM-STELLAR", id, invoiceId, Cancellation));
        Assert.Equal((status, status == 200), (controller.Response.StatusCode, vm.Error is null));
        return vm;
    }

    private async Task<(IActionResult Result, StatusMessageModel? Status)> Post(string id, string invoiceId, StellarAsset? asset = null, string? user = null, StellarPaymentLinkService? service = null)
    {
        var controller = CreateController(service, user);
        var result = await controller.Link(store.Id, (asset ?? Xlm).PaymentMethodId.ToString(), id, invoiceId, Cancellation);
        return (result, StatusOf(controller));
    }

    private async Task Link(string id, InvoiceEntity invoice, StellarAsset? asset = null)
    {
        var (result, status) = await Post(id, invoice.Id, asset);
        Assert.IsType<RedirectToActionResult>(result);
        Assert.Contains("is now linked to this invoice", status!.Message);
    }

    private void AssertLinked(InvoiceEntity invoice, StatusMessageModel.StatusSeverity severity, string message, (IActionResult Result, StatusMessageModel? Status) actual)
    {
        var redirect = Assert.IsType<RedirectToActionResult>(actual.Result);
        Assert.Equal(("UIInvoice", "Invoice", store.Id, invoice.Id),
            (redirect.ControllerName, redirect.ActionName, redirect.RouteValues!["storeId"], redirect.RouteValues["invoiceId"]));
        Assert.Equal((severity, message), (actual.Status!.Severity, actual.Status.Message));
    }

    // Both the confirmation page and the form refuse it, and nothing is recorded. Each user gets 10 calls, so this takes a new one.
    private async Task AssertRefused(string id, string? invoiceId, string error, StellarAsset? asset = null, int payments = 0, StoreData? from = null)
    {
        foreach (var link in new[] { false, true })
        {
            var controller = CreateController(user: Guid.NewGuid().ToString(), from: from);
            var (storeId, pmi) = ((from ?? store).Id, (asset ?? Xlm).PaymentMethodId.ToString());
            var result = link
                ? await controller.Link(storeId, pmi, id, invoiceId!, Cancellation)
                : error.StartsWith("BTCPay Server did not confirm") ? null : await controller.ConfirmLink(storeId, pmi, id, invoiceId!, Cancellation);
            if (result is null)
                continue;
            Assert.StartsWith(error, ModelOf(result).Error);
            Assert.Equal(400, controller.Response.StatusCode);
        }
        if (!string.IsNullOrEmpty(invoiceId) && await invoices.GetInvoice(invoiceId) is { } invoice)
            Assert.Equal(payments, (await PaymentsOf(invoice)).Count);
    }

    // The list, choosing an invoice, the confirmation page and the form all say the same, for the user of this test.
    private async Task AssertCannotLink(InvoiceEntity invoice, string reason, StellarAsset? asset = null)
    {
        foreach (var payment in new[] { Assert.Single((await GetPage()).Payments), (await Choose(Id, asset: asset)).Payment })
            Assert.Equal((reason, null, false), (payment.Reason.Value, payment.InvoiceId, payment.CanLink));
        var pmi = (asset ?? Xlm).PaymentMethodId.ToString();
        foreach (var link in new[] { false, true })
        {
            var controller = CreateController();
            var result = link ? await controller.Link(store.Id, pmi, Id, invoice.Id, Cancellation) : await controller.ConfirmLink(store.Id, pmi, Id, invoice.Id, Cancellation);
            Assert.Equal((reason, 400), (ModelOf(result).Error, controller.Response.StatusCode));
        }
        Assert.Empty(await PaymentsOf(invoice));
    }

    private async Task<List<PaymentEntity>> PaymentsOf(InvoiceEntity invoice) => (await invoices.GetInvoice(invoice.Id)).GetPayments(false);

    private async Task<string> StateOf(InvoiceEntity invoice) => (await invoices.GetInvoice(invoice.Id)).GetInvoiceState().ToString();

    private StellarPaymentData Details(PaymentEntity payment) =>
        (StellarPaymentData)handlers[payment.PaymentMethodId].ParsePaymentDetails(payment.Details);

    private async Task Execute(string sql)
    {
        await using var context = database.Tester.CreateContext();
        await context.Database.GetDbConnection().ExecuteAsync(sql);
    }
}
