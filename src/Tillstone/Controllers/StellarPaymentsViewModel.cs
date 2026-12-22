using System.Collections.Generic;
using Tillstone.Services;

namespace Tillstone.Controllers;

// The page with the payments that are on no invoice, one list for each address of the store.
public class StellarPaymentsViewModel
{
    public string StoreId { get; set; }

    // Set when the page shows older payments, of one address.
    public bool IsOlder { get; set; }
    public List<AddressList> Addresses { get; set; } = new();

    // Page is null when Error says why the payments could not be read.
    public record AddressList(string Address, string Assets, StellarPaymentsPage Page, string Error);
}

// One payment, first to choose an invoice for it (Target is null) and then to confirm. Error says why it cannot be linked.
public class StellarLinkPaymentViewModel
{
    public string StoreId { get; set; }
    public string PaymentMethodId { get; set; }
    public string OperationId { get; set; }
    public string InvoiceId { get; set; }
    public string Error { get; set; }
    public StellarUnlinkedPayment Payment { get; set; }
    public List<StellarInvoiceToLink> Suggestions { get; set; } = new();
    public StellarInvoiceToLink Target { get; set; }
}
