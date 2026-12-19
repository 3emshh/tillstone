# Tillstone evidence log

Weekly record of what was built and measured. Every entry points to a commit or a script that can be rerun.

## Week 1 (2026-12-14 to 2026-12-20)

### 2026-12-19: project start and three risk checks

- Started from the official BTCPay Server plugin template, pinned to BTCPay Server v2.5.1 (`d77917cc4dc7c67e7be0a2f1694b9c606013209e`). Commit `fe9ee38`.
- Check 1, payment detection. Stellar RPC `getEvents` returned a `transfer` event for classic payments (USDC on mainnet, XLM on testnet), matched by transaction hash. Mainnet worked on Gateway, sorobanrpc.com, Lightsail, Ankr archive and Tatum. Testnet worked on SDF, Gateway and Tatum. Nodies and Liquify did not work during the test. Script: `spikes/rpc-probe/probe.mjs`.
- Check 2, the plugin loads. It builds with 0 warnings and 0 errors, and BTCPay Server 2.5.1 logs `Running plugin Tillstone - 0.0.1`.
- Check 3, the Stellar SDK inside a packaged plugin. `stellar-dotnet-sdk` 17.0.0 was published and packed the way Plugin Builder does it, installed into the official `btcpayserver/btcpayserver:2.5.1` Docker image, and at startup it created, signed and verified an Ed25519 signature (`rid=linux-x64`). BTCPay shares its own NSec.Cryptography 25.4.0 and libsodium 1.0.20.1 with plugins, so the versions inside the package were not the ones used. This has to be retested on every new BTCPay release. Code: branch `spike/proof3-nsec`, commit `d7ec436`.
