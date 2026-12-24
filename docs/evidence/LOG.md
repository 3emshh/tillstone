# Tillstone evidence log

Weekly record of what was built and measured. Most entries name the transaction, the commit or the script behind them.

## Week 1 (2026-12-14 to 2026-12-20)

### 2026-12-19: project start and three risk checks

- Started from the official BTCPay Server plugin template, pinned to BTCPay Server v2.5.1 (`d77917cc4dc7c67e7be0a2f1694b9c606013209e`). Commit `fe9ee38`.
- Check 1, payment detection. Stellar RPC `getEvents` returned a `transfer` event for classic payments (USDC on mainnet, XLM on testnet), matched by transaction hash. On mainnet, Gateway, sorobanrpc.com, Lightsail, Lightsail archive, Ankr archive and Tatum returned the expected events. OnFinality found one of the three payments and answered HTTP 429 without an API key. On testnet, SDF, Gateway and Tatum returned the event. Nodies (HTTP 404) and Liquify (timeout) did not work. Liquify was later removed from the script, so that part cannot be rerun. Script: `spikes/rpc-probe/probe.mjs`, in this repository up to commit `bda27fc`.
- Check 2, the plugin loads. The Debug build of the plugin project has 0 warnings and 0 errors (the Release build shows warnings from BTCPay Server's own code), and BTCPay Server 2.5.1 logs `Running plugin Tillstone - 0.0.1`.
- Check 3, the Stellar SDK inside a packaged plugin. `stellar-dotnet-sdk` 17.0.0 was built with `dotnet publish` and packed with `BTCPayServer.PluginPacker`, the same two steps as the Plugin Builder build script (btcpayserver-plugin-builder commit `5adb980`). The package was installed into the official `btcpayserver/btcpayserver:2.5.1` Docker image, and at startup it created, signed and verified an Ed25519 signature (`rid=linux-x64`). BTCPay shares its own NSec.Cryptography 25.4.0 and libsodium 1.0.20.1 with plugins, so the versions inside the package were not the ones used. This has to be retested on every new BTCPay release. Code: branch `spike/proof3-nsec`, commit `d7ec436`.

### 2026-12-19: first payment detected on testnet

- New payment method `XLM-STELLAR`. Every invoice gets its own random 64-bit memo on the store's single Stellar address, and a SEP-0007 payment link.
- A listener polls Horizon testnet for payments to the store address, matches the memo to the invoice and records the payment in BTCPay Server.
- Test: a 10 XLM invoice was paid on testnet in transaction `1a705c866af5b1c5d3de7e13c5061b65788748e33a7446919b1333585b2a0d61` and BTCPay marked it Settled. A payment with an unknown memo was ignored. An invoice paid only partly (2 of 5 XLM) stayed New with the additional status PaidPartial and 3 XLM due.
- Test accounts and payments were made with `tools/Tillstone.TestPayer`.

### 2026-12-19: Stellar checkout screen and late payments

- The checkout now has its own Stellar screen: QR code (SEP-0007 link), store address, memo marked as required, amount, copy buttons that work with the keyboard, a warning about the memo, and an "Open in wallet" button.
- The listener keeps watching every store address it has seen, so payments that arrive after an invoice expired are still recorded. Test: an invoice with a 1 minute expiry expired, was then paid 3 XLM in transaction `5a8399bd684939052672f52511933df71fdd953db755385275c53f922758873b`, and BTCPay showed Expired (PaidLate).

### 2026-12-19: store settings screen

- Merchants now set up Stellar in BTCPay itself: a "Stellar (XLM)" item under Wallets opens a settings screen with the store address and an on/off switch.
- The screen checks on Horizon testnet that the account exists, refuses anything that looks like a secret key and never shows it back, and uses the same address check as the Greenfield API.
- Tested: turning the switch off removes XLM from new invoices, turning it back on adds it again.

### 2026-12-19: USDC on testnet

- Circle USDC on Stellar testnet is the second payment method (`USDC-STELLAR`), priced at 1 USDC = 1 USD.
- The listener now reads each store address once and matches every payment to its asset (XLM or USDC), so the two assets never skip each other's payments.
- The settings screen has a switch per asset and tells the merchant whether the account has a USDC trustline.
- Test: a 1 USDC invoice was paid in transaction `8fbf52585bac93c6951cf3ef2762188aa1a4d5a3be987b807a739df64f67c017` and was marked Settled. An XLM invoice still settles after the change.

### 2026-12-19: one memo per invoice, and unmatched payments are logged

- Every invoice now has a single memo, derived from its invoice id, for all Stellar assets. A customer who copies the memo shown for XLM and pays in USDC is still matched to the right invoice. Test: a 1 USD invoice paid with 1 USDC in transaction `5e2aed1a8be10ff85f47f16bddde233a9f4976fb091af2df7f01f85b8918adc3` was marked Settled.
- A payment to the store address that matches no invoice (no memo, an unknown memo, or a hash/return memo) is written to the log as a warning, so the merchant can see money that arrived without an invoice.

### 2026-12-19: one-command demo

- `docker compose -f demo/docker-compose.yml up -d --build` builds the plugin the way Plugin Builder does and runs it inside the official `btcpayserver/btcpayserver:2.5.1` image with Postgres.
- The test helper runs in a container too, so a judge needs only Docker: `docker compose -f demo/docker-compose.yml run --rm testpayer new-account <name>` and `... pay <from> <to> <amount> <memo> [XLM|USDC]`.
- Test from a clean start with new testnet accounts: a 5 XLM invoice was paid in transaction `819403e4a5129f30bc9ec87696609911597e06c1e5b3a5fb028d0a50da68741e` and marked Settled.

### 2026-12-19: pay with another asset (path payments)

- The listener now also reads path payments (`path_payment_strict_receive` and `path_payment_strict_send`), which Horizon includes in an account's payments. The store is credited with what it received; what the customer sent is stored with the payment and written to the log.
- Test: a 1 USD invoice was paid with USDC that the customer bought with XLM in the same transaction, `2219b69af02652800208d5bd5fc8a5e019d8e62fbe51ac1d374a893f081267f8` (customer sent 0.4516597 XLM, store received 1.0000000 USDC). BTCPay marked it Settled.

### 2026-12-19: Stellar payments on the invoice page

- The invoice details page now has a "Stellar payments" table: payment method, sender, transaction (linked to StellarExpert testnet), what the customer paid with for path payments, and the amount. Checked on the path payment invoice from the previous entry: it shows 0.4516597 XLM paid for 1 USDC.

### 2026-12-20: one unreadable address no longer blocks other stores

- Before this change, one store address that Horizon could not read (an unfunded account gives 404) stopped the whole polling round, so payments to other stores were not picked up. Now that address is skipped with one warning, and the other addresses are still handled.
- Checked in the demo with a second store set to an unfunded testnet address: one warning in the log, and an XLM invoice in the demo store still settled. Invoice and transaction: `WALF1YDJf2FKVJ2VR7yt2Q`, `b82dd465b712efb82998958f88fd896e164160f9b82b5caa9187e1005aa3cf87`.

### 2026-12-20: Stellar network follows BTCPay's network

- Tillstone now uses Stellar mainnet when BTCPay runs on mainnet and Stellar testnet otherwise, the same way BTCPay's Bitcoin support and the Monero plugin pick their block explorer. Horizon URL, StellarExpert link and the Circle USDC issuer come from that choice.
- Testnet, in the demo (BTCPay on regtest): invoice Gj5MHJFpfHLi4E2UG9fcic paid in transaction 472d198425ad97e00620d0ebbab659f21a0c16007a0470c435e596926d75b992, with a testnet StellarExpert link.
- Mainnet, in a separate temporary BTCPay with BTCPAY_NETWORK=mainnet, no money sent: GAOMZIKBKHYOBRMUHT3AU7GAG3SVF47BJM25DGKSGMSXYWRUW65CSHQX (exists only on mainnet) was found, GCDXOEKVYVDAKNYSUI4AE6HSPFLOUUEZ64OLDOAMCOD5DFY6ZQ2HXZPW (exists only on testnet) was not, and the listener got Not Found for it from mainnet Horizon.

### 2026-12-20: paying from a browser wallet, server side

- Two public endpoints for the checkout: build makes the unsigned transaction for the customer's wallet (a plain payment, or a path payment from XLM when the customer holds none of the invoice asset), and submit relays the signed transaction to Stellar only if it pays this invoice: one operation, the store address, the invoice asset and the invoice memo. Tillstone never sees a secret key.
- Tested in the demo with the test tool signing in place of a wallet. XLM invoice Fs6mqaBe83fK4sx1FCrjPh paid in transaction 315f4d66b16a98f88cfdeecdbaf6d40f969ce020699426917ba867a7dedff6ed. USDC invoice 6VyAXR8otRKr1sK8fYaj1G paid with XLM through a path payment in transaction 27af4deb7ce6bca50e07b58b5e87ff61a0a40e5e183a94f2d0699bc95eb0dcb4.
- Refused as expected: a signed payment for another invoice, a build for a settled invoice, and a wallet account that does not exist on testnet.

### 2026-12-21: Pay with Varial, tested with the real extension

- Varial Wallet 5.54.0 (formerly Freighter) from the Chrome Web Store, with a new testnet account funded by Friendbot. The "Pay with Varial" button appeared in the checkout, the wallet asked to connect and then to approve the payment, and both invoices settled.
- XLM invoice QF7HZ5nTNuAXhsZm1zP34h: 8.9907927 XLM paid in transaction d82c9e870d21b0b79b1d7dbcc016f0286ce6bce194784f2f7cd844b851bf58dd.
- USDC invoice B56DNxXZyowEb8PKoghVaU: the wallet held no USDC, so Tillstone built a path payment. The store received 1.0000000 USDC for 0.4601507 XLM (send max 0.4693538) in transaction ac40f63f625f30e42164b49c9796f6f1309892d0ac0630f232fc5386171d0e46.

### 2026-12-21: a payment the database refuses is no longer lost

- BTCPay's AddPayment returns null for a duplicate, but also when the database refuses the write. The listener treated both as a duplicate and moved on, so such a payment never reached the invoice.
- Reproduced in the demo with a temporary database trigger that refuses new payments. Before the fix, invoice DuQe2QRZvwCoWj6XtrDMyC stayed New after the trigger was removed, although transaction ba83edc4fea67b534d2c0f526756c0a453909e55b62a8184c48354d13b69e626 had arrived. After the fix, invoice JDydK5tWDqHyJRS2P38V1b was marked Settled once the trigger was gone, transaction 1c739e9a36f98491d0625423d87469b9d8de8bd5f44b80d0baf00412f40c9c63.

### 2026-12-21: testnet resets and Horizon's rate limit

- After a testnet reset the saved cursor points to a ledger that does not exist yet, and Horizon answers with an empty page. This was simulated in the demo by moving the cursor of demo-merchant 50 million ledgers ahead. Before the fix, invoice DRhXgQEZ8eKYMt3QcqzVVe stayed New, although transaction 610ecd15dcc4b61992345cfdccff2d7514a7ca0531c2a1273a6672a9c5d532d0 had arrived. After the fix, the listener read the address from the start and recorded the payment (invoice status: Settled).
- The same read also recorded transaction ba83edc4fea67b534d2c0f526756c0a453909e55b62a8184c48354d13b69e626 on invoice DuQe2QRZvwCoWj6XtrDMyC, the payment that was lost before the previous fix (invoice status: Expired, paid late). No payment was recorded twice.
- The listener now waits longer when more addresses have an open invoice. Unit tests check that it stays at 2400 requests per hour or less and still reads every address.
- After these changes, invoices RVaLLHjn5zdE9ZvPikLsGh and HDde99nmGe8TbokVLD7p6M were paid and marked Settled, transactions 1c180cd4ee2ada5b8dab99acf2db1a54c75ba988eed37afb2350f0f091dc8daf and 788fd2a3f0d06724f24efa36dc01157c76d169eab2253ef1e503727f28cfdff8.
- Not tested: a real 429 answer from Horizon, and a real testnet reset.

### 2026-12-21: network fee, USDC trustline and one Horizon client

- The wallet transaction offered the minimum fee of 100 stroops, which Stellar can refuse when the network is busy. It now offers at most 200000 stroops (0.02 XLM). On 2026-12-21, Horizon's fee_stats for mainnet showed a 99th percentile of 172926 stroops charged per operation over the last 5 ledgers (ledger 66119071). A few minutes later it was 16325 (ledger 66119163).
- XLM invoice 6vuNFsNTJqFNQB8tj8tV6P paid in transaction 14663b62bf3b3152881f98b39fbc1c8f65c2f37d78a447501e455ad7e1bb5078: max_fee 200000, fee_charged 100. USDC invoice JWdBhQRCDRCLffVhXcRD2X paid with XLM through a path payment in transaction 08f6baba5b4d506bc1425705497a18aca8d059b28aab3cdfe32dbe34269d35ad: max_fee 200000, fee_charged 100.
- The settings page refused USDC for an account without a trustline, saved the same account with only XLM, and accepted USDC after the trustline was added.
- The plugin now uses one Horizon client instead of a new one per request.
- Not tested: saving the settings while Horizon cannot be reached, and turning USDC on through BTCPay's API without a trustline.

### 2026-12-21: rate limit on the wallet endpoints, and an invoice in EUR

- 30 quick calls to the build endpoint from one address: 10 were handled and 20 were refused with status 429. After a minute the wallet flow worked again: invoice MGvaaHwrkoEaKpavTh8Yjb paid in transaction 123c562d0671d8518e36b43b17e36786a6dfa6e39169e9c875517dd9668ff29c.
- BTCPay takes the address from the X-Forwarded-For header. In the demo, which has no reverse proxy, 12 calls with a different made-up address each were all handled. With the real address added at the end, as a proxy does, the limit held.
- First test with an invoice in EUR. A 1 EUR invoice asked for 9.6703701 XLM or 1.0693913 USDC, a 1 USD invoice made right after it asked for 9.0428935 XLM or 1 USDC. The EUR invoice G5KhHnuYhgd7Va6trhpTy2 was paid in USDC through a path payment from XLM, transaction a58631f7389e1881f0cc36aa6a46d4b73437dfacac410b872b46f1d8a5ec4146. The USD invoice 2BFoGCzu8NiDvuyN6zYZQP was paid in XLM, transaction 5fdc28c981da1740fd619e974fc3fa4599ae00f9b79a230e4d69dc5d37c1b583.

### 2026-12-21: a demo that prepares and pays itself

- `testpayer setup` was run on an empty demo right after `docker compose up -d`. After 29 seconds there was a login, a store that accepts XLM and USDC, two funded testnet accounts and two open invoices.
- `testpayer pay-invoice` paid both, with the address, amount and memo from the invoice's payment link. XLM invoice 62iLdVHb6qpGhyhLu1ZPgg: transaction 3f340d40d2f3a3d7e080626d0c53998bc6593215f54359cb1df52b3087f74b1c. USDC invoice K9tSCkb7DeA9o7fbKf6LE6, paid from an XLM balance: transaction 98618983b869385e2cc904cd6bce7fbbcd6de50187f1318ab105c9123ee38eba.
- Paying a settled invoice again is refused, and running `setup` again reuses the login and the store.

### 2026-12-22: a refund, and two payments in the demo

- A refund of 1 USDC to a customer without a USDC trustline: 1 USDC left the store's wallet and the customer received 9.0472822 XLM (at least 8.8663365), transaction 951ed5af327372e842b9b538f8f70cbb0363c8ef4a52f2fc16b5c250b1004a41. A test script signed it, not the Varial extension.
- XLM invoice UBbBBex6D5SNXB1cBM2UDg: 9.0803455 XLM paid in transaction 95036bdae05e7444acad009cf6d0f680a60acd857b18bf1b213f796860830eff. BTCPay marked it Settled.
- USDC invoice 4vrhy9c9js4x7c3KzieSqM: the customer sent 0.4698796 XLM and the store received 1 USDC, transaction 457adb1b0a440b7ee0aad41cd7f1fb984023dad64306cae2581882139468f7d4. BTCPay marked it Settled.

### 2026-12-22: payments without an invoice, linked by hand

- Tested in Chrome on a new demo, with a customer account made for this test. Three payments arrived that the listener could not record. The page listed all three with the reason, and suggested the right invoice for each.
- No memo: 9.022037 XLM in transaction d60818f9a2530d333e6518ed933d0e8de773c847ae11e5a90bec0eaa34d61b40, linked to invoice 7p6pWgktrEEvxfne5w7LPT. A double click on the button recorded it once. BTCPay changed the status from New to Settled, and the invoice page shows "linked by hand".
- Wrong memo (12345) on an invoice that had expired: 18.0440739 XLM in transaction fd2ecb3ef036d92d2c34cb7707aa88cd3f0f738d72f2529a64530b2910bb8afe, linked to invoice Wv95KW68AB1dNNw75mzfTj. The status became Expired (paid late), and the message says how to mark the invoice as settled.
- Paid through the Stellar Asset Contract of XLM: 27.0661108 XLM in transaction 9d4140ed52694d3779198a986fceda36b1483af08d60bc6cdef09efb5130fb0e, linked to invoice 6oTs13tHNdc2EYrYDxvPsy. The status became Settled, and the refund page opened with the full amount.
- A payment of 1.5 XLM next to an invoice of 9.0076098 XLM gave the warning that the amounts differ, transaction 2e679c91541414f93d2710fca34dcbc9f62d260c987ef1099dce5900ef7890e2. After it was linked anyway, the status became New (paid partial).
- 12 quick reloads of the page by one user: 10 were handled and 2 were refused with status 429.
- A link request without an antiforgery token got status 400. Users with BTCPay's Employee and Guest roles, which may modify invoices, could open all pages. The Wallet Manager role, which may not view invoices, was refused.
- Not tested on testnet: a contract that makes two transfers in one operation, a contract wallet as the sender, linking a USDC payment, and signing a refund of a linked payment. Unit tests with a fake Horizon cover these.

### 2026-12-22: EURC from Circle

- An invoice of 5 EUR asked for exactly 5 EURC, and the store received 5 EURC in transaction e973d3374cfb8376f61ca998e99385ec4c95ee3578ce97e105ddbfab75768ebf.
- 2 of those 5 EURC were refunded in transaction ab02775fbe271e37d1c88b993491f4e7fc14593137dc48383d63b8cb9d127d0d.
- A test script signed both, not the Varial extension.
- Horizon was asked for a route from XLM to 10 EURC. On mainnet it gave 2 routes, the cheapest for 96.3806701 XLM. On testnet it gave none, so a customer there needs EURC itself.
- In a new store with XLM, USDC and EURC on, an invoice of 10 EUR asked for 10 EURC, 10.7006337 USDC or 96.5016232 XLM. A payment of 96.5016232 XLM with a wrong memo was linked to it by hand, and BTCPay marked it Settled: invoice 5YMhu5TUUq8Yukb8Q69H7J, transaction e56e5fa1eaf24a07354aa99bb13c4649879e877e9d8eea04329f61c9fb34e745.
- Not tested with a real transaction: paying a EURC invoice with XLM, refunding EURC as XLM, EURC with the real Varial extension, and linking a EURC payment by hand. Tests with a fake Horizon cover these, except the extension.

### 2026-12-22: Dutch and French

- Tested in Chrome on a new demo with BTCPay's own Dutch and French language packs installed. The settings, the checkout, the payments on the invoice page, refunds and the pages for linking a payment were opened in both languages, at 1280 and 390 pixels wide.
- Checkout in Dutch: 8.848271 XLM paid with the wallet button on invoice SgeXUUjDwc6HAiTDw9eBAG, transaction ffbaf29b11c6d1b6ea236f103d2ccd2c1b44fd2803c52533fd84ce4e8f24f00a. BTCPay marked it Settled.
- Checkout in French: the customer sent 0.4713565 XLM and the store received 1 USDC on invoice BGPcJ3dp9jtxbEV8h9FJiZ, transaction 54c81c32a59900a270540f19fc36c940de25fc898157ad2da524d0e4b1210400. Of that, 0.5 USDC was refunded from the French refund page in transaction 5a41ca7d740ba1f7fb94bdc90585baecbd90387dbbff11627451f43203f6021d.
- Errors of the build and submit endpoints came in Dutch and in French when the store used that language, and in English for a store without a language of its own.
- A test script signed these transactions, not the Varial extension.
- BTCPay shows the status of an invoice in English in every language, so Tillstone does that too. Messages from the wallet itself are shown as the wallet gives them.
- Not tested in a browser: the note for mainnet, a refund that is still pending, and the messages for when Horizon cannot be reached.

### 2026-12-22: two stores with the same address

- Tested in Chrome on a new demo, in English and Dutch, at 1280 and 390 pixels wide. Store Alfa used an address for XLM and store Beta used the same address for USDC only. Five payments in XLM arrived at that address.
- The owner of Alfa had no role in Beta. Three payments could not be linked, because another store uses the address: two without a memo and one with a memo that belongs to no invoice. None of them had a button in the list. For one of them the page to choose an invoice, the confirmation page and a form sent by hand were tried too. All refused, and the invoice stayed New.
- A payment with the memo of an invoice of Beta had no button in the list of Alfa, also not for someone with a role in both stores. A payment with the memo of an invoice of Alfa had one.
- The owner of Beta, with BTCPay's Employee role in Alfa, linked a payment without a memo: transaction c654362ebf14a3736116e1fd4f57be7d5eeafa6d2d9fac5456932cbaf1ff90cc.
- A server admin with the Employee role in Alfa and no role in Beta linked the other one: transaction 6eec391986a95fbe18bf42c17b50ae3570c1479917e247d45553cdf46c55a085. Without a role in Alfa, the same admin could open the list, but got status 403 on the page to choose an invoice.
- After each check of Beta, the page and the menu still showed Alfa.

### 2026-12-22: the wallet button when the outcome of a payment is uncertain

- Tested in Chrome on a new demo, in English, with a test script in place of the Varial extension. The script changed or dropped the answer of the store on its way to the page.
- After an uncertain answer, and after no answer, the button stayed off with the text "Pay with Varial". The message stayed under it, also after switching from XLM to USDC and back. Reloading the page switched the button on again.
- After a refusal by Stellar, and after a refusal in the wallet, the button worked again at once.
- A payment of 1.7483057 XLM was really sent, but the page did not get the answer. The button stayed off until the listener found the payment, and then the page showed it as paid: invoice CeSm6k7KKo2D4wHdDjyqYo, transaction 84e95d7e08a2cb2d22df097e910ecb37ff8cf8ee1f75029995b825ef718fe6de.
- Not tested in a browser: switching to a payment method that is not from Tillstone and back, and a real time-out or tx_bad_seq from Horizon. Tests with a fake page and a fake Horizon cover these.

### 2026-12-22: check after merging the second review

- Tested in Chrome on a new demo built from commit `fece358`, in English and Dutch, at 1280 and 390 pixels wide. A test script signed the payments and the refund, not the Varial extension.
- Checkout in Dutch: 8.5379153 XLM paid with the wallet button on invoice DNutnNVUkCdKN5GuJjYUT3, transaction e5836a0f258a18a57b57ad690af6400c214adb6c475f1712cd30a01bb35a4dab. BTCPay marked it Settled. Of that, 2.5 XLM was refunded from the Dutch refund page in transaction e238dab25f11cc9a368769ce935f8dac7a0c1ac49bd235aeddc1a0d16a362080.
- Checkout in English: the customer sent 0.4715648 XLM and the store received 1 USDC on invoice 96LNdYbTt4bG2QVZq9ipeU, transaction 28c19c35ef9bca5c7799251213d22402ef820c9d879fc408c7215d9cdde047b7.
- A payment of 12.7524124 XLM without a memo was linked to invoice Kh6NQweDezzaTEoCfFpYyR, and the status changed from New to Settled: transaction 81f41ef22c7074bdb8c124140a4a14607c1168b149533a3d685fb46f09b86543.
- A payment of 17.0032165 XLM from an address that starts with M: transaction 8a3dd80efe0b55817595acba195a69c54367e1708432b4d0f9a8069bb8c4040a. Horizon gave from_muxed, and the refund page left the address empty and said why.
- A wallet that said it was on mainnet got nothing to sign, in the checkout and on the refund page.
- `dotnet build Tillstone.slnx` was run 6 times in a row on a clean clone with the fix, and all 6 worked. Without the fix, both tries on the same clone failed. With `-c Release` it still failed in the one try. The plugin package is made from the plugin project alone, and its 38 files are the same before and after the fix.
- Not tested: the real Varial extension, a payment from an address that starts with M sent by an exchange, a path payment from such an address on testnet, and EURC.

### 2026-12-22: the demo in a codespace

- A codespace was opened in the browser. The demo started after the folder was trusted and `bash demo/codespace.sh` was run by hand.
- An XLM invoice of 8.6008384 XLM was paid there, transaction 5066900b4c219e7a1de7030dd46ab38f29d57fc6f3d115ccfbc71fcefc31bc31.
- Not checked: whether the script also starts by itself.

### 2026-12-23: the points from the threat model

- Tested in Chrome on a temporary BTCPay Server 2.5.1 with the plugin, in English and Dutch, at 1280 and 390 pixels wide. The settings screen checked the account the first 10 times it was opened. After that it still opened and said that the account was not checked. Saving gave status 429, kept what was typed and changed nothing in the store.
- A payment of 8.7005018 XLM with a wrong memo was linked by hand, and BTCPay marked the invoice Settled: transaction 2f2f59dba4047a7e38aaaf3a65be6a964b4dee7ec00e3e69beca383a38986951.
- Of that payment, 1.5 XLM was refunded and the refund became Completed: transaction 7c85f06c55f5acaabc8b033da58bc69f1cdf9fea4b349f511e13e73256302065.
- For both, the id of the BTCPay user was in the database and in the server log. The refund also had the public address of the wallet that paid it.
- A test script signed these transactions, not the Varial extension.
- The warning for a Horizon that is behind was only tested with a simulated Horizon.

### 2026-12-24: the demo on arm64 and with one command

- Commit `54bac40`, GitHub Actions run https://github.com/3emshh/tillstone/actions/runs/51619382600. The demo images are now built for amd64 and arm64, and `testpayer setup` also starts the server.
- On a Linux server with arm64 from GitHub the plugin loaded, and an invoice of 8.3318434 XLM was paid and settled: transaction b0792c0ed0a5817be71eb84a0af488b03b71ed96601d29da57effb90d74a331c.
- From a fresh clone on a Windows PC with x86-64, `setup` took 32 seconds, with the images already downloaded. Paying the XLM invoice took 11 seconds, transaction 15fa2ef144fb6f377d0193fefcbb0b08f55a7bc308f80037ed879512c6fa46b7. Paying the USDC invoice took 10 seconds, transaction 29ca8308a39cafd66a91408cb94426cb1bc83505c62b221fd3becb23a249bd11.
- Downloading the images took 8 seconds, but a part of them can already have been on the PC.
- Not tested: a real Mac, and a USDC payment on arm64.

### 2026-12-24: a refund with the real Varial extension

- Tested in Chrome, with the demo on localhost:14142. Invoice 7xH5xnU4STRKUZ4vdJtAq4 had been paid with 9.02527 XLM.
- Of that payment, 2 XLM was refunded at 16:17:39 UTC and signed with the real Varial extension: transaction daabc40290ac1058f29e245bf5ae365e550fd08b8290655e84d5a73128283823. The refund page showed "completed".
- The refund came from another wallet than the account of the store.
