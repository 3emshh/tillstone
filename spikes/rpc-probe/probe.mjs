// Read-only probe: which public Stellar RPC servers return events for classic payments?
// Node 24, built-in fetch only. Writes nothing to disk.

const SAMPLE_COUNT = 3;
const MAX_HORIZON_PAGES = 5;
const MAX_EVENT_PAGES = 10;
const EVENT_LIMIT = 1000;
const PAUSE_MS = 300;
const SLOW_PAUSE_MS = { Tatum: 13000 };
const TIMEOUT_MS = 15000;

// XDR for the symbol "transfer".
const TRANSFER_TOPIC = "AAAADwAAAAh0cmFuc2Zlcg==";

const USDC_ISSUER = "GA5ZSEJYB37JRC5AVCIA5MOP4RHTM335X2KGX3IHOJAPP5RE34K4KZVN";

const NETWORKS = [
  {
    name: "mainnet",
    horizon: "https://horizon.stellar.org",
    contractId: "CCW67TSZV3SSS2HXMBQ5JFGCKJNXKZM7UQUWUZPUTHXSTZLEO7SJMI75",
    unit: "USDC",
    isSample: (p) =>
      p.type === "payment" && p.asset_code === "USDC" && p.asset_issuer === USDC_ISSUER,
    rpcs: [
      ["Gateway", "https://soroban-rpc.mainnet.stellar.gateway.fm"],
      ["sorobanrpc.com", "https://mainnet.sorobanrpc.com"],
      ["Nodies", "https://stellar-soroban-public.nodies.app"],
      ["OnFinality", "https://stellar.api.onfinality.io/public"],
      ["Lightsail", "https://rpc.lightsail.network/"],
      ["Lightsail archive", "https://archive-rpc.lightsail.network/"],
      ["Ankr archive", "https://rpc.ankr.com/stellar_soroban"],
      ["Tatum", "https://stellar-mainnet-soroban.gateway.tatum.io"],
    ],
  },
  {
    name: "testnet",
    horizon: "https://horizon-testnet.stellar.org",
    contractId: "CDLZFC3SYJYDZT7K67VZ75HPJVIEUVNIXF47ZG2FB2RMQQVU2HHGCYSC",
    unit: "XLM",
    isSample: (p) => p.type === "payment" && p.asset_type === "native",
    rpcs: [
      ["SDF", "https://soroban-testnet.stellar.org"],
      ["Gateway", "https://soroban-rpc.testnet.stellar.gateway.fm"],
      ["Nodies", "https://stellar-soroban-testnet-public.nodies.app"],
      ["Tatum", "https://stellar-testnet-soroban.gateway.tatum.io"],
    ],
  },
];

const sleep = (ms) => new Promise((resolve) => setTimeout(resolve, ms));

function shortError(err) {
  const text =
    err?.name === "TimeoutError"
      ? `timeout na ${TIMEOUT_MS / 1000} s`
      : [err?.message ?? String(err), err?.cause?.code].filter(Boolean).join(" ");
  return text.replace(/\s+/g, " ").slice(0, 160);
}

async function request(url, options = {}, pauseMs = PAUSE_MS) {
  await sleep(pauseMs);
  const res = await fetch(url, { ...options, signal: AbortSignal.timeout(TIMEOUT_MS) });
  const text = await res.text();
  let body;
  try {
    body = JSON.parse(text);
  } catch {
    body = undefined;
  }
  if (!res.ok) {
    const error = body?.error;
    const detail =
      (typeof error === "string" ? error : error?.message) ?? body?.message ?? body?.title;
    throw new Error(`HTTP ${res.status}${detail ? ` ${detail}` : ""}`);
  }
  if (body === undefined) throw new Error(`HTTP ${res.status} zonder geldige JSON`);
  return body;
}

async function rpcCall(server, method, params) {
  const payload = { jsonrpc: "2.0", id: 1, method };
  if (params) payload.params = params;
  const body = await request(
    server.url,
    {
      method: "POST",
      headers: { "Content-Type": "application/json" },
      body: JSON.stringify(payload),
    },
    server.pauseMs,
  );
  if (body.error) {
    throw new Error(`JSON-RPC ${body.error.code ?? ""} ${body.error.message ?? body.error}`);
  }
  if (!body.result) throw new Error("JSON-RPC antwoord zonder result");
  return body.result;
}

async function findSamples(network) {
  const payments = new Map(); // one payment per transaction_hash
  let url = `${network.horizon}/payments?order=desc&limit=200&include_failed=false`;
  for (let page = 0; page < MAX_HORIZON_PAGES && url && payments.size < SAMPLE_COUNT; page++) {
    const body = await request(url);
    const records = body._embedded.records;
    for (const p of records) {
      if (p.transaction_successful !== true || !network.isSample(p)) continue;
      if (!payments.has(p.transaction_hash)) payments.set(p.transaction_hash, p);
    }
    url = records.length > 0 ? body._links?.next?.href : undefined;
  }

  const samples = [];
  for (const p of [...payments.values()].slice(0, SAMPLE_COUNT)) {
    const tx = await request(`${network.horizon}/transactions/${p.transaction_hash}`);
    if (!Number.isInteger(tx.ledger)) throw new Error("transactie zonder geheel ledgernummer");
    samples.push({ hash: p.transaction_hash, ledger: tx.ledger, amount: p.amount });
  }
  return samples;
}

async function checkSample(server, contractId, sample, health) {
  // Without a usable range from getHealth, getEvents is still tried.
  if (sample.ledger < health.oldestLedger || sample.ledger > health.latestLedger) {
    return "BUITEN_BEREIK";
  }
  const filters = [
    {
      type: "contract",
      contractIds: [contractId],
      topics: [[TRANSFER_TOPIC, "*", "*", "**"]],
    },
  ];
  let params = {
    startLedger: sample.ledger,
    endLedger: sample.ledger + 1,
    filters,
    pagination: { limit: EVENT_LIMIT },
  };
  try {
    for (let page = 0; page < MAX_EVENT_PAGES; page++) {
      const result = await rpcCall(server, "getEvents", params);
      const events = result.events ?? [];
      const hit = events.find((e) => e.txHash === sample.hash && e.type === "contract");
      if (hit) return `GEVONDEN (${hit.topic?.length ?? "?"} topics)`;
      if (events.length !== EVENT_LIMIT || !result.cursor) break;
      params = { filters, pagination: { cursor: result.cursor, limit: EVENT_LIMIT } };
    }
    return "NIET_GEVONDEN";
  } catch (err) {
    return `FOUT: ${shortError(err)}`;
  }
}

function conclude(results) {
  if (results.some((r) => r.startsWith("GEVONDEN"))) return "MELDT_KLASSIEKE_BETALINGEN";
  const inRange = results.filter((r) => r !== "BUITEN_BEREIK");
  if (inRange.length > 0 && inRange.every((r) => r === "NIET_GEVONDEN")) return "MELDT_ZE_NIET";
  return "ONBEKEND";
}

async function probeServer(server, contractId, samples) {
  let health;
  try {
    const h = await rpcCall(server, "getHealth");
    health = { status: h.status, oldestLedger: h.oldestLedger, latestLedger: h.latestLedger };
  } catch (err) {
    health = { status: `FOUT: ${shortError(err)}` };
  }
  const results = [];
  for (const sample of samples) {
    results.push(await checkSample(server, contractId, sample, health));
  }
  return { health, results, conclusion: conclude(results) };
}

for (const network of NETWORKS) {
  console.log(`\n=== ${network.name} ===`);
  let samples;
  try {
    samples = await findSamples(network);
  } catch (err) {
    console.log(`Voorbeeldbetalingen ophalen mislukt: ${shortError(err)}`);
    process.exitCode = 1;
    continue;
  }

  console.log(`Voorbeeldbetalingen (${samples.length}):`);
  samples.forEach((s, i) =>
    console.log(`  ${i + 1}. ${s.hash} | ledger ${s.ledger} | ${s.amount} ${network.unit}`),
  );

  console.log("Servers:");
  for (const [name, url] of network.rpcs) {
    const server = { url, pauseMs: SLOW_PAUSE_MS[name] ?? PAUSE_MS };
    const { health, results, conclusion } = await probeServer(server, network.contractId, samples);
    const range = `${health.oldestLedger ?? "?"}-${health.latestLedger ?? "?"}`;
    const perSample = results.map((r, i) => `${i + 1}=${r}`).join(", ");
    console.log(`  ${name} | ${health.status} | ${range} | ${perSample} | ${conclusion}`);
  }
}
