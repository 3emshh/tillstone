using AngleSharp.Html.Dom;
using AngleSharp.Html.Parser;
using BTCPayServer;
using Jint;
using Tillstone.Controllers;

namespace Tillstone.Tests;

// Runs the script of the refund page with a fake page, a fake wallet and a fake server.
public class RefundScriptTests
{
    private const string FakePage = """
        var window = { location: { reload() { reloaded = true; } } }, elements = {}, requests = [], signed = 0, reloaded = false;
        var document = {
            getElementById: id => elements[id] = elements[id] || {
                value: "", hidden: false, disabled: false, dataset: { url: "refund" }, on: {},
                addEventListener(name, listener) { this.on[name] = listener; },
                querySelector: () => ({ value: "token" }),
                focus() { }
            }
        };
        window.freighterApi = {
            isConnected: async () => ({ isConnected: true }),
            requestAccess: async () => ({ address: "GMERCHANT" }),
            getNetworkDetails: async () => ({ network: "TESTNET", networkPassphrase: "test" }),
            signTransaction: async xdr => { signed++; return { signedTxXdr: "signed " + xdr }; }
        };
        var fetch = async url => {
            requests.push(url.split("/").pop());
            return { ok: true, status: 200, json: async () => ({ xdr: "xdr", networkPassphrase: "test", from: "GMERCHANT", address: "GCUSTOMER", sends: "10 XLM" }) };
        };
        """;

    private static async Task<Engine> Open()
    {
        var model = new StellarRefundViewModel { StoreId = "store", InvoiceId = "invoice", PaymentId = "1", Currency = "XLM", Paid = "10", Refundable = "10", CanRefund = true };
        var html = new HtmlParser().ParseDocument(await ViewRenderer.Render("StellarRefund", model, NullStringLocalizer.Instance));
        var page = new Engine();
        page.Execute(FakePage);
        page.Execute(Assert.Single(html.Scripts, s => s.Text.Length > 0).Text);
        // As the page starts, see the view.
        page.Execute("elements.TillstoneRefundReview.hidden = true;");
        return page;
    }

    // The store is on the network "test". A wallet that does not say which network it uses can still sign.
    [Theory]
    [InlineData("({ network: 'TESTNET', networkPassphrase: 'test' })", true, "")]
    [InlineData("({ error: { message: 'Unknown method' } })", true, "")]
    [InlineData("({ network: 'PUBLIC', networkPassphrase: 'main' })", false, "Your wallet is on PUBLIC. Switch it to the network of this store and try again.")]
    public async Task AWalletOnAnotherNetworkGetsNoRefundToSign(string details, bool canSign, string expectedMessage)
    {
        var page = await Open();
        page.Execute($"window.freighterApi.getNetworkDetails = async () => {details}");

        page.Evaluate("elements.TillstoneRefundForm.on.submit({ preventDefault() { } })").UnwrapIfPromise();

        Assert.Equal("build", page.Evaluate("requests.join()").AsString());
        // The button to sign is in the review.
        Assert.Equal((!canSign, expectedMessage), (page.Evaluate("elements.TillstoneRefundReview.hidden").AsBoolean(), page.Evaluate("elements.TillstoneRefundMessage.textContent").AsString()));

        if (canSign)
            page.Evaluate("elements.TillstoneRefundSign.on.click()").UnwrapIfPromise();
        Assert.Equal(canSign ? (1, "build,submit", true) : (0, "build", false),
            ((int)page.Evaluate("signed").AsNumber(), page.Evaluate("requests.join()").AsString(), page.Evaluate("reloaded").AsBoolean()));
    }
}
