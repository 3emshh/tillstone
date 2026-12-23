using System;
using System.Linq;
using System.Threading.Tasks;
using BTCPayServer;
using BTCPayServer.Client.Models;
using BTCPayServer.Data;
using BTCPayServer.Events;
using BTCPayServer.Services.Invoices;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Logging;
using Tillstone.Payments;

namespace Tillstone.Services;

public enum StellarRecordResult
{
    Recorded,
    AlreadyOnThisInvoice,
    OnAnotherInvoice,
    InvoiceIsGone
}

// Records a Stellar payment on an invoice, both for the listener and for a merchant who links one by hand.
// The operation id and the payment method are the primary key of BTCPay's Payments table, so the database
// refuses a payment that is already recorded, whoever was first.
public class StellarPaymentRecorder(
    InvoiceRepository invoiceRepository,
    PaymentService paymentService,
    PaymentMethodHandlerDictionary handlers,
    EventAggregator eventAggregator,
    ILogger<StellarPaymentRecorder> logger)
{
    // LinkedByUserId is the user who linked the payment by hand, or null for the listener. Throws when BTCPay did not save the payment.
    public async Task<StellarRecordResult> Record(StellarAsset asset, InvoiceEntity invoice, IncomingPayment incoming, string linkedByUserId)
    {
        var pmi = asset.PaymentMethodId;
        var details = new StellarPaymentData
        {
            TransactionHash = incoming.TransactionHash,
            From = incoming.From,
            FromMuxed = incoming.FromMuxed ?? "",
            PaidWith = incoming.PaidWith ?? "",
            LinkedByHand = linkedByUserId != null,
            LinkedByUserId = linkedByUserId ?? ""
        };
        var paymentData = new PaymentData
        {
            Id = incoming.Id,
            Status = PaymentStatus.Settled,
            Amount = incoming.Amount,
            Created = incoming.CreatedAt,
            Currency = asset.Code,
            InvoiceDataId = invoice.Id
        }.Set(invoice, handlers[pmi], details);

        var entity = await paymentService.AddPayment(paymentData, [incoming.TransactionHash]);
        if (entity is null)
        {
            // BTCPay answers null for a duplicate, but also when the database refused the write for
            // another reason. Only a payment that is really recorded may be skipped.
            var recordedOn = await FindInvoiceId(asset, incoming.Id);
            if (recordedOn != null && recordedOn != invoice.Id)
                return StellarRecordResult.OnAnotherInvoice;
            var current = await invoiceRepository.GetInvoice(invoice.Id);
            if (current is null)
                return StellarRecordResult.InvoiceIsGone;
            if (recordedOn is null)
                throw new InvalidOperationException($"BTCPay did not save payment {incoming.Id} for invoice {invoice.Id}");
            // BTCPay may have stopped after it saved the payment and before it updated the invoice. An expired
            // invoice needs this too, because BTCPay does not look at it again by itself.
            if (current.Status is InvoiceStatus.New or InvoiceStatus.Expired)
                eventAggregator.Publish(new InvoiceNeedUpdateEvent(invoice.Id));
            return StellarRecordResult.AlreadyOnThisInvoice;
        }

        logger.LogInformation("Tillstone: invoice {InvoiceId} received {Amount} {Currency}{PaidWith} in transaction {TransactionHash}{LinkedByHand}",
            invoice.Id, incoming.Amount, asset.Code, incoming.PaidWith is null ? "" : $" (customer paid {incoming.PaidWith})",
            incoming.TransactionHash, linkedByUserId is null ? "" : $", linked by hand by user {linkedByUserId}");
        eventAggregator.Publish(new InvoiceEvent(invoice, InvoiceEvent.ReceivedPayment) { Payment = entity });
        return StellarRecordResult.Recorded;
    }

    // The invoice this payment is recorded on, of any store on this server, or null.
    public async Task<string> FindInvoiceId(StellarAsset asset, string operationId)
    {
        var paymentMethodId = asset.PaymentMethodId.ToString();
        await using var context = invoiceRepository.DbContextFactory.CreateContext();
        return await context.Payments
            .Where(p => p.Id == operationId && p.PaymentMethodId == paymentMethodId)
            .Select(p => p.InvoiceDataId)
            .SingleOrDefaultAsync();
    }
}
