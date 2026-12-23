using AngleSharp.Html.Parser;
using BTCPayServer;
using Microsoft.Extensions.Localization;
using Tillstone.Controllers;
using Tillstone.Payments;
using Tillstone.Services;

namespace Tillstone.Tests;

// What the merchant sees of a payment without an invoice, in the list and on the page to link it.
public class LinkPagesTests
{
    // Anyone can send a memo of only spaces. Shown as it is, the field would look empty.
    [Theory]
    [InlineData("none", null, "none")]
    [InlineData("text", "", "none")]
    [InlineData("text", "   ", "none")]
    [InlineData("text", "order 5", "order 5")]
    public async Task BothPagesShowTheMemoOrNone(string memoType, string? memo, string shown)
    {
        var xlm = StellarNetwork.Testnet.Xlm;
        var incoming = new IncomingPayment("1", "ab", true, DateTimeOffset.UtcNow, HorizonRecords.Customer, FakeStore.StoreAddress,
            "native", null!, null!, 10m, memoType, memo!, null!, null!);
        var payment = new StellarUnlinkedPayment(new StellarReceivedPayment(xlm, incoming, false, 1), new LocalizedString("reason", "reason"), null!, true);
        var list = new StellarPaymentsViewModel
        {
            StoreId = "store", Addresses = [new(FakeStore.StoreAddress, "XLM", new StellarPaymentsPage([payment], [], 1, null, null), null!)]
        };
        var link = new StellarLinkPaymentViewModel { StoreId = "store", PaymentMethodId = xlm.PaymentMethodId.ToString(), OperationId = "1", Payment = payment };

        Assert.Equal([shown, shown], [await MemoOn("StellarUnlinkedPayments", list), await MemoOn("StellarLinkPayment", link)]);
    }

    // The text right after the label "Memo".
    private static async Task<string> MemoOn(string view, object model)
    {
        var page = new HtmlParser().ParseDocument(await ViewRenderer.Render(view, model, NullStringLocalizer.Instance));
        return Assert.Single(page.QuerySelectorAll("span, dt"), e => e.TextContent == "Memo").NextElementSibling!.TextContent;
    }
}
