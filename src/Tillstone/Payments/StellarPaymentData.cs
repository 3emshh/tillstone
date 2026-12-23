using System.Collections.Generic;

namespace Tillstone.Payments;

public class StellarPaymentData
{
    public string TransactionHash { get; set; } = "";
    public string From { get; set; } = "";
    // The address that starts with M, when the customer paid from one: the account in From with a number for one of its
    // users. Empty for payments that were stored before this was kept.
    public string FromMuxed { get; set; } = "";
    // Set for path payments: what the customer actually sent, for example "0.4516373 XLM".
    public string PaidWith { get; set; } = "";
    // Set when the merchant linked the payment to the invoice, instead of the listener by its memo.
    public bool LinkedByHand { get; set; }
    // The id of the BTCPay user who linked it. Empty for payments that were linked before this was kept.
    public string LinkedByUserId { get; set; } = "";
    // Empty for payments that were stored before refunds existed.
    public List<StellarRefund> Refunds { get; set; } = new();
}
