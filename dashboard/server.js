"use strict";

const fs = require("node:fs");
const http = require("node:http");
const net = require("node:net");
const path = require("node:path");

const liveFields = [
  "thcMeasured", "thcStandard", "thcConverted", "methaneMeasured", "methaneStandard", "methaneConverted",
  "nmhcMeasured", "nmhcStandard", "nmhcConverted", "oxygen", "temperature", "pressure", "velocity", "flow", "humidity",
];
const minuteFields = ["thcMeasured", "methaneMeasured", "nmhcMeasured"];
const hourFields = [...minuteFields, "nmhcEmissionRate"];
const assets = new Map([
  ["/", ["index.html", "text/html"]],
  ["/styles.css", ["styles.css", "text/css"]],
  ["/dashboard.js", ["dashboard.js", "text/javascript"]],
].map(([url, [file, type]]) => [url, {
  body: fs.readFileSync(path.join(__dirname, "public", file)), type: `${type}; charset=utf-8`,
}]));

function port(raw, name) {
  const value = Number(raw);
  if (!Number.isInteger(value) || value < 1 || value > 65535) throw new Error(`${name} must be a valid TCP port`);
  return value;
}

function readConfig(env) {
  const address = env.SOURCE_HOST;
  const addressFamily = net.isIP(address);
  if (!addressFamily) throw new Error("SOURCE_HOST must be the IP address of the Win7 agent");
  const scheme = env.SOURCE_SCHEME || "https";
  if (scheme !== "https" && scheme !== "http") throw new Error("SOURCE_SCHEME must be https or http");
  const token = fs.readFileSync(env.SOURCE_TOKEN_FILE || "/run/secrets/source_token", "utf8").trim();
  if (!/^[a-f0-9]{64}$/i.test(token)) throw new Error("The source token must contain 64 hexadecimal characters");
  const host = addressFamily === 6 ? `[${address}]` : address;
  return {
    source: new URL(`${scheme}://${host}:${port(env.SOURCE_PORT || 8787, "SOURCE_PORT")}/`),
    webPort: port(env.WEB_PORT || 8786, "WEB_PORT"), token, siteName: (env.SITE_NAME || "力控 CEMS").trim().slice(0, 120),
  };
}

function pickNumbers(input, names) {
  return Object.fromEntries(names.map(name => [name, Number.isFinite(input?.[name]) ? input[name] : null]));
}

function liveRecord(input) {
  const time = Date.parse(input.sampledAt);
  const values = pickNumbers(input.values, liveFields);
  if (!Number.isFinite(time) || time > Date.now() + 10000 || !Object.values(values).some(Number.isFinite)) {
    throw new Error("Invalid live record");
  }
  return { time, sampledAt: new Date(time).toISOString(), values };
}

function historyRows(rows, fieldNames, step, limit) {
  if (!Array.isArray(rows) || rows.length > limit) throw new Error("Invalid history series");
  const indexed = new Map();
  for (const row of rows) {
    const start = Date.parse(row?.startAt);
    if (!Number.isFinite(start) || start % step !== 0) throw new Error("Invalid history timestamp");
    indexed.set(start, { startAt: new Date(start).toISOString(), ...pickNumbers(row, fieldNames) });
  }
  return [...indexed.entries()].sort(([a], [b]) => a - b).map(([, row]) => row);
}

async function readSource(config, route, signal) {
  const response = await fetch(new URL(route, config.source), {
    signal: AbortSignal.any([signal, AbortSignal.timeout(4500)]), redirect: "error",
    headers: { Authorization: `Bearer ${config.token}`, Accept: "application/json" },
  });
  if (!response.ok) {
    await response.body?.cancel();
    throw new Error(`Source HTTP ${response.status}`);
  }
  const chunks = [];
  let bytes = 0;
  for await (const chunk of response.body) {
    bytes += chunk.length;
    if (bytes > 65536) throw new Error("Source response exceeds 64 KiB");
    chunks.push(chunk);
  }
  return JSON.parse(Buffer.concat(chunks).toString("utf8"));
}

function createDashboard(config) {
  const stop = new AbortController();
  const timers = new Set();
  const started = Date.now();
  let live = null;
  let history = { minuteTrend: [], hourly: [] };

  function poll(route, interval, store) {
    let lastError;
    async function tick() {
      try {
        const record = await readSource(config, route, stop.signal);
        store(record);
        lastError = undefined;
      } catch (error) {
        if (!stop.signal.aborted && lastError !== error.message) {
          console.error(`${route}: ${error.message}`);
          lastError = error.message;
        }
      }
      if (stop.signal.aborted) return;
      const timer = setTimeout(() => { timers.delete(timer); void tick(); }, interval);
      timers.add(timer);
    }
    void tick();
  }

  const server = http.createServer({ requestTimeout: 10000, headersTimeout: 5000 }, (request, response) => {
    response.setHeader("Cache-Control", "no-store");
    response.setHeader("X-Content-Type-Options", "nosniff");
    response.setHeader("Content-Security-Policy", "default-src 'self'; object-src 'none'; base-uri 'none'; frame-ancestors 'none'");
    if (request.method !== "GET") return response.writeHead(405, { Allow: "GET" }).end();
    const url = request.url.split("?", 1)[0];
    if (url === "/healthz") return response.writeHead(200, { "Content-Type": "text/plain" }).end("ok\n");
    if (url === "/api/live") {
      const stale = Date.now() - (live?.time ?? started) > 8000;
      const status = stale ? "offline" : !live ? "connecting" : Object.values(live.values).includes(null) ? "partial" : "live";
      const data = { status, siteName: config.siteName, sampledAt: live?.sampledAt ?? null, values: live?.values ?? {}, ...history };
      return response.writeHead(200, { "Content-Type": "application/json; charset=utf-8" }).end(JSON.stringify(data));
    }
    const asset = assets.get(url);
    return asset ? response.writeHead(200, { "Content-Type": asset.type }).end(asset.body) : response.writeHead(404).end();
  });
  server.once("listening", () => {
    poll("/api/v1/live", 2000, record => {
      const next = liveRecord(record);
      if (!live || next.time >= live.time) live = next;
    });
    poll("/api/v1/history", 10000, record => {
      history = {
        minuteTrend: historyRows(record.minuteTrend, minuteFields, 60000, 60),
        hourly: historyRows(record.hourly, hourFields, 3600000, 12),
      };
    });
  });
  server.once("close", () => {
    stop.abort();
    for (const timer of timers) clearTimeout(timer);
  });
  return server;
}

if (require.main === module) {
  const config = readConfig(process.env);
  const server = createDashboard(config);
  server.listen(config.webPort, "0.0.0.0", () => console.log(`Dashboard listening on ${config.webPort}`));
  for (const signal of ["SIGINT", "SIGTERM"]) process.once(signal, () => server.close());
}

module.exports = { createDashboard, readConfig };
