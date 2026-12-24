# How it works

The details behind the [README](../README.md).

- [Networks and assets](#networks-and-assets)
- [Payment methods and memos](#payment-methods-and-memos)
- [Checkout](#checkout)
- [Varial button](#varial-button)
- [Listener](#listener)
- [Many stores on one server](#many-stores-on-one-server)
- [Settings screen](#settings-screen)
- [Payments without an invoice](#payments-without-an-invoice)
- [Refunds](#refunds)
- [Rate rules](#rate-rules)
- [Tests and builds](#tests-and-builds)
- [Not done yet](#not-done-yet)

## Networks and assets

Tillstone follows BTCPay Server's own network. When BTCPay runs on mainnet it uses Stellar mainnet. For every other BTCPay network it uses Stellar testnet. The demo runs BTCPay on regtest, so it uses testnet.

On mainnet it uses:

- Horizon at `horizon.stellar.org`
- Circle's USDC issuer `GA5ZSEJYB37JRC5AVCIA5MOP4RHTM335X2KGX3IHOJAPP5RE34K4KZVN`
- Circle's EURC issuer `GDHU6WRG4IEQXM5NZ4BMPKOXHW76MZM4Y2IEMFDVXBSDP6SJY4ITNPP2`

USDC and EURC only count when they are issued by Circle. 1 EURC counts as 1 EUR, so an invoice of 10 EUR asks for exactly 10 EURC. EURC is off until the merchant turns it on.

Tillstone works in English, Dutch and French and follows the language of BTCPay.

## Payment methods and memos

- Tillstone adds three payment methods to BTCPay Server 2.5.1: `XLM-STELLAR`, `USDC-STELLAR` and `EURC-STELLAR`. Each one is a regular BTCPay payment method (`IPaymentMethodHandler`), registered like the Tether and Monero plugins do it.
- A store uses one Stellar address for all its invoices. Each invoice gets its own memo, derived from the invoice id and the same for every asset, so payments can be told apart.
- BTCPay tracks the memo for each invoice, not the shared store address. If two invoices tracked the same address, BTCPay would switch the payment method off for the second one.
- Each payment is stored with its Stellar operation id, so BTCPay refuses duplicates.
- Stellar payments are final once they are in a ledger, so the invoice is marked paid right away. Partial and late payments are handled by BTCPay as usual. BTCPay uses the moment Tillstone records a payment, not its time on Stellar, so a payment sent just before the invoice expires and read just after it counts as paid late.
- The invoice page in BTCPay lists each Stellar payment with the sender, a link to the transaction on StellarExpert, and what the customer paid with.

## Checkout

The checkout shows a QR code with a SEP-0007 payment link, plus the address, the memo and the amount, each with a copy button that also works from the keyboard.

Customers can also pay with another asset through a Stellar path payment. They send, for example, XLM, and the store receives the exact USDC amount. Tillstone records the USDC and notes what the customer sent. This needs a route on Stellar from XLM to the asset of the invoice. On 22 December 2026 there was one for EURC on mainnet, but not on testnet.

## Varial button

- Customers with the Varial browser wallet (formerly Freighter) can pay with one button and approve the payment in the wallet. Tillstone builds the transaction on the server, and the wallet signs it in the browser. Tillstone never sees a secret key.
- It becomes a path payment from XLM when the customer cannot send enough of the USDC or EURC that the invoice asks for. What the customer's open offers hold and what the issuer froze does not count as available. Refunds use the same calculation.
- Tillstone sends the signed transaction to Stellar only if it is one payment in the right asset, to the store's address and with this invoice's memo. The amount is not checked there: BTCPay counts a smaller payment as a partial payment.
- When it is not certain that the payment was sent, for example because Stellar did not confirm it in time, the button stays off until the customer reloads the page. The payment may still arrive.
- The button offers a network fee of at most 0.02 XLM. Stellar charges only what is needed at that moment, with a minimum of 0.00001 XLM.
- The two public endpoints behind the button use BTCPay's own rate limiter: 10 calls at once from one visitor and 30 from all visitors together, both followed by one every 6 seconds. All IPv6 addresses in the same /64 count as one visitor. The limit for the whole server protects the Horizon requests the listener needs. A customer who is refused can still pay with the QR code or by hand.
- The limit per visitor needs a reverse proxy that passes on the real address, like BTCPay's own limits per IP address. Without one, a visitor can get around it with a made-up X-Forwarded-For header, and can then use up the limit for everyone.

## Listener

A background listener polls Horizon, every 5 seconds on a small server. It matches each payment to its invoice by memo and asset, and records it in BTCPay.

- It keeps one Horizon cursor per store address, so it continues where it left off and keeps watching addresses after their invoices expire. If it reads a payment again after an error, BTCPay refuses the duplicate, and the listener asks BTCPay to update the invoice if it is still new or already expired.
- A new address is saved before the first request to Horizon, so it is not forgotten when Horizon is down. Its first read starts at a ledger that closed at least 5 minutes before its oldest open invoice, or at the oldest ledger Horizon still has.
- It reads each Horizon record on its own. A payment record it cannot read is logged once with its transaction hash and skipped, so the payments after it are still recorded.
- If one store address cannot be read (for example an account that is not funded yet), it logs a warning once and keeps handling every other address.
- An XLM, USDC or EURC payment that reaches the store address but matches no invoice is written to the server log as a warning. This covers plain payments and path payments. Other assets, account merges and payments made by a contract are skipped without a log line. A memo with a NUL character counts as a memo without an invoice, because the database refuses that character.
- If BTCPay cannot save a payment, for example because the database refuses the write, the listener stops before that payment and tries again on the next poll. It only skips a payment that is really recorded, also when a merchant linked it to another invoice than its memo says.
- At most once a minute it compares the time of Horizon's latest ledger with the clock of the server. When that ledger is more than 2 minutes old, it writes a warning to the log, again every 10 minutes while it lasts, and a line when it is over. Horizon is then behind, or the clock of the server is wrong. If this check fails, it is skipped without a log line and the listener goes on reading payments.
- Stellar testnet is reset now and then. The listener checks for that once an hour and then reads each address from the start, because Horizon gives an empty page instead of an error for an old cursor.

## Many stores on one server

Horizon allows 3600 requests per hour per IP address by default, so the listener stays at 2400 or less. That is one request per 1.5 seconds.

- Each round it reads at most 3 addresses with an open invoice per store. The address that waited longest goes first, so a store with more addresses has them read in turn and does not hold up other stores. An address that several stores use is read when it is the turn of any of them.
- Each round it also reads at least one older address, for late payments. It reads more of them as long as the round has made fewer than three requests.
- An address with more than 200 new operations is read in pages, up to 5 per round.
- A round takes 5 seconds for up to three requests and gets longer after that: 1.5 seconds for each request.
- The check on Horizon's latest ledger is one of the requests of a round, unless the round already asked for it.
- If Horizon answers 429, the listener waits as long as Horizon asks, up to 2 minutes.

An address the listener already knows usually needs one request. With 50 stores that have an open invoice at the same time, each on its own address, a round takes about 75 seconds.

A new address costs about three requests the first time. One of them is shared when several new addresses come in the same round. These times were measured in a test with a fake Horizon, with every store on its own new address:

| Stores with an open invoice | Wait after the first round | Wait after the second round |
|---|---|---|
| 100 | 301.5 s | 150 s |
| 400 | 1201.5 s | 600 s |

With 400 stores the first wait is longer than the 15 minutes an invoice is open by default. A payment is then recorded as paid late. If the invoice expired before the listener first saw a new address, the payment is not recorded and only shows on the page with payments without an invoice.

With more than about 100 stores that have an open invoice at the same moment, you need your own Horizon server with a higher limit. That number is a choice based on the table: a customer would wait up to 5 minutes for the first payment to an address, and 2.5 minutes after that. Tillstone has no setting for it yet. You would have to change the address in `src/Tillstone/Payments/StellarNetwork.cs` and the pace in `PauseAfter` in `src/Tillstone/Services/StellarListener.cs`. Running with an own Horizon has not been tested.

## Settings screen

- Merchants set Tillstone up in BTCPay under Wallets > Stellar: one address and a switch per asset.
- The screen checks that the account exists on the Stellar network in use and whether it has a trustline for USDC and for EURC. It refuses anything that looks like a secret key.
- It only turns USDC or EURC on when the store account has a trustline for that asset from Circle. Without it Stellar refuses every payment in that asset to the account. The check is skipped when Horizon cannot be reached, and BTCPay's API does not do it.
- If the assets were given different addresses through BTCPay's API, the screen shows that and only replaces them after a confirmation.
- Opening and saving ask Horizon at most 10 times at once per user, followed by one every 6 seconds, like the refund page. Above that the screen still opens, but it says that the account was not checked. Saving is refused with status 429 and changes nothing, so the check for a trustline cannot be avoided that way.
- When an address changes, Tillstone writes a warning to the server log for each asset, with the store, the id of the user, the old address and the new address. BTCPay's API saves an address without this screen. Tillstone then writes a line that the change was asked for, because it does not see whether BTCPay saved it. Removing a payment method through the API leaves no line, and the owner of the store gets no notification.

## Payments without an invoice

Merchants can see the payments that are on no invoice under Wallets > Payments without an invoice, with the reason, and link one to an invoice by hand. The page suggests unpaid invoices that ask for exactly that amount, and shows the payment and the invoice next to each other before anything is linked. The invoice page marks the payment as "linked by hand". Tillstone keeps the BTCPay id of the user who linked it with the payment and writes it to the server log. It keeps no name or email address, and no screen shows the id.

- The page stores nothing. It asks Horizon for the latest 200 payment records of the store address, and 200 older ones with each click on "Older", and leaves out what is in BTCPay's Payments table.
- Viewing needs the permission to view invoices, linking the permission to modify them. BTCPay hides its Wallets menu from users who may not view wallets, such as the Employee and Guest roles, so they need the link `/stores/<store id>/tillstone/stellar/payments`.
- When the merchant confirms a link, only the ids come from the browser. Tillstone reads the operation from Horizon again and checks that it succeeded, that the asset and issuer are right, that it arrived at the address in the invoice, that the invoice belongs to this store and is new or expired, and that the payment is on no invoice yet. It then records the amount Horizon reports with the same code as the listener. Two clicks at once, or the listener at the same moment, still record it once.
- A payment linked to an expired invoice becomes "Expired (paid late)" in BTCPay. The merchant can mark that invoice as settled on the invoice page.
- A payment made by a contract can be linked when the operation has exactly one transfer in that asset to the store. BTCPay keeps one payment per operation and payment method, so two transfers in the same asset are shown but cannot be linked.
- The page and the link steps ask Horizon at most 10 times at once per user, followed by one every 6 seconds, like the refund page.

Two stores can use the same address:

- A payment with a memo of the other store's invoice cannot be linked when that invoice expects this address or that store uses it now.
- A payment without a memo of your own store can only be linked by someone who can modify the invoices of every store that uses the address, or by a server admin who can modify the invoices of your store.
- Only the addresses that a store has in its settings now count, also for an asset that is switched off.
- A store that fills in your address can therefore block the linking of your payments without a memo until a server admin helps.

## Refunds

- Merchants can refund a payment in full or in part from the invoice page and sign the refund themselves with Varial.
- If the customer has no trustline for the USDC or EURC, the customer can get XLM instead, as long as Stellar can convert it.
- BTCPay's own "Issue Refund" button does not send a Stellar refund, and the invoice stays settled after a refund.
- A refund is saved with its payment before it is sent to Stellar. If the answer gets lost, the refund stays pending and its amount cannot be refunded again until Stellar shows what happened.
- With each refund Tillstone keeps the BTCPay id of the user who sent it and the public address of the wallet that paid it. The log line of the refund has the id too. No screen shows them, and refunds from before this version do not have them.
- A refund cannot go back to a contract, so the refund page asks for another address of the customer.
- A payment can come from a shared account, for example of an exchange. The sender then has an address that starts with M. The refund page leaves the address empty and tells the merchant to ask the customer for the right address and memo. This does not work for payments that were recorded before Tillstone kept that address: there the page still fills in the address of the shared account.

## Rate rules

BTCPay gets these rules from Tillstone, so most stores have nothing to do. XLM uses the market rate from Kraken, 1 USDC counts as 1 USD and 1 EURC as 1 EUR.

A store with its own rate script needs them in that script. BTCPay fills them in when you turn scripting on while Tillstone is installed. If your script is older, or you replaced it, add these lines under Store Settings > Rates:

```
XLM_X = XLM_BTC * BTC_X;
XLM_BTC = kraken(XLM_BTC);
USDC_USD = 1;
USDC_BTC = USD_BTC;
USDC_X = USDC_BTC * BTC_X;
EURC_EUR = 1;
EURC_BTC = EUR_BTC;
EURC_X = EURC_BTC * BTC_X;
```

They need a rate for BTC in your own rules. This was tested on 22 December 2026 in BTCPay Server 2.5.1, with a script that had only `X_X = kraken(X_X);`:

| Invoice | Without the lines | With the lines |
|---|---|---|
| 10 EUR | cannot be made | 93.4003444 XLM, 10.69572 USDC or 10 EURC |
| 10 USD | 87.2866932 XLM or 10.0040017 USDC, no EURC | 87.3251554 XLM, 10 USDC or 9.3495749 EURC |

## Tests and builds

The build and the tests need the .NET 10 SDK and the BTCPay Server submodule. The commands are in the [README](../README.md#development). To load the plugin into a local BTCPay checkout for debugging, follow the plugin guide in `submodules/btcpayserver/docs/developers/plugins/`.

The listener tests, and the tests that link a payment, save settings, or build or submit a payment for the wallet button, use a real Postgres and are skipped when `TESTS_POSTGRES` is not set. To run them too, start a temporary server and run the tests in the same shell:

```sh
docker run --rm -d --name tillstone-tests -p 127.0.0.1:55432:5432 -e POSTGRES_HOST_AUTH_METHOD=trust postgres:18.1
export TESTS_POSTGRES="User ID=postgres;Include Error Detail=true;Host=127.0.0.1;Port=55432;Database=btcpayserver"
```

The tests make their own database and drop it at the end. Remove the server with `docker stop tillstone-tests`.

On every push to main, GitHub Actions runs all tests and builds `Tillstone.btcpay` the same way BTCPay's Plugin Builder does it (`dotnet publish`, then `BTCPayServer.PluginPacker`). The file can be downloaded from the run's artifacts. After that it builds the demo images for amd64 and arm64 and publishes them under the commit hash. It starts the demo on both and checks that the plugin is loaded. `latest` moves to the new images after that. The demo runs the plugin inside the official `btcpayserver/btcpayserver:2.5.1` image.

## Not done yet

- A security review.
- A real payment on mainnet. Mainnet was checked against mainnet Horizon (the settings screen and the listener), but no real money has gone through it yet.
- A refund in USDC or EURC signed with the real Varial extension, and a refund on mainnet. Neither has been tested.
- Paying a EURC invoice with XLM, refunding EURC as XLM, and EURC with the real Varial extension. None of these has been tested with a real transaction.
- Scanning the QR code with a mobile wallet has not been tested. The Varial mobile app does not read this QR code (checked in its source code on 24 December 2026).
- Recording payments made by a contract automatically, for example from a contract wallet. The money arrives, but the invoice stays open and nothing is logged until the merchant links the payment by hand.
- Unlinking a payment. A payment that was linked to the wrong invoice stays there.
- Showing everything that reaches an address. The page with payments that are on no invoice leaves out the XLM that created the account, account merges, claimable balances, and contract calls that Horizon reports as a mint instead of a transfer. It only reads the address in the store's settings now, not an address the store used before.
- A payment that BTCPay keeps refusing to save. The listener retries it forever, and every later payment to that address waits behind it, also for other stores with the same address.
- Protection for the former address of a store. When a store moves to a new address, another store on the same server can fill in the old one, link a payment without a memo that arrived there, and get its own invoice settled that way. No money moves, but the first store can no longer record that payment.
- Protection against paying a refund twice when Horizon's servers disagree. If one server is more than 5 minutes behind another, a refund that did arrive can show as failed. A merchant who then prepares and signs it again pays the customer twice. This was only seen with a simulated Horizon. When a refund shows as failed, look up its transaction before you make a new one.
- A limit per user. The 3 addresses per round are counted per store, so someone who makes many stores on the same server can still slow the listener down.
- A setting for your own Horizon server, see [Many stores on one server](#many-stores-on-one-server).
- Reading payments through Stellar RPC (`getEvents`). Horizon is used for now, and Stellar's docs say that it is [nearing end-of-life](https://developers.stellar.org/docs/data/apis).
- Payouts, and other wallets (for example through Stellar Wallets Kit).
