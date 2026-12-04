"use strict";

const fs = require("node:fs");
const http = require("node:http");
const net = require("node:net");
const path = require("node:path");

const displayedLiveFields = [
  "thcMeasured", "thcStandard", "thcConverted", "methaneMeasured", "methaneStandard", "methaneConverted",
  "nmhcMeasured", "nmhcStandard", "nmhcConverted", "temperature", "pressure", "velocity", "flow", "humidity",
];
const liveFields = [...displayedLiveFields, "oxygen"];
const standardFields = ["thcStandard", "methaneStandard", "nmhcStandard"];
const minuteFields = ["thcMeasured", "methaneMeasured", "nmhcMeasured", ...standardFields];
const hourFields = [...minuteFields, "nmhcEmissionRate", "nmhcEmissionKg"];
const liveMaxAgeMs = 8000;
const defaultAlarmThresholds = { short: 30, long: 40 };
const assets = new Map([
  ["/", ["index.html", "text/html"]],
  ["/masthead.css", ["masthead.css", "text/css"]],
  ["/viewer-presence.js", ["viewer-presence.js", "text/javascript"]],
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

function validateAlarmThresholds(value) {
  const { short, long } = value || {};
  if (!Number.isFinite(short) || !Number.isFinite(long) || short < 0 || long <= short) {
    throw new TypeError("Alarm thresholds must be finite, with 0 <= short < long");
  }
  return { short, long };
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
    alarmSettingsFile: env.NMHC_ALARM_SETTINGS_FILE || "/home/node/forcecontrol-alarm.json",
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
  return readJson(response.body, 65536);
}

async function readJson(body, limit) {
  const chunks = [];
  let bytes = 0;
  for await (const chunk of body) {
    bytes += chunk.length;
    if (bytes > limit) throw new RangeError("JSON body is too large");
    chunks.push(chunk);
  }
  return JSON.parse(Buffer.concat(chunks).toString("utf8"));
}

function readAlarmSettings(file) {
  if (!file) return defaultAlarmThresholds;
  try {
    return validateAlarmThresholds(JSON.parse(fs.readFileSync(file, "utf8")));
  } catch (error) {
    if (error.code === "ENOENT") return defaultAlarmThresholds;
    throw error;
  }
}

function saveAlarmSettings(file, value) {
  const temp = `${file}.tmp`;
  try {
    fs.writeFileSync(temp, JSON.stringify(value) + "\n", { mode: 0o600 });
    fs.renameSync(temp, file);
  } finally {
    fs.rmSync(temp, { force: true });
  }
}

function json(response, status, value) {
  return response.writeHead(status, { "Content-Type": "application/json; charset=utf-8" }).end(JSON.stringify(value));
}

function createDashboard(config) {
  const viewers = new Map();
  const stop = new AbortController();
  const timers = new Set();
  const started = Date.now();
  let live = null;
  let history = { historyBasis: "standard", minuteTrend: [], hourly: [] };
  let thresholds = readAlarmSettings(config.alarmSettingsFile);
  let alarmLevel = "none";

  function hasAlarmReading() {
    return !!live && Date.now() - live.time <= liveMaxAgeMs && Number.isFinite(live.values.nmhcMeasured);
  }

  function evaluateAlarm() {
    if (!hasAlarmReading()) return;
    const value = live.values.nmhcMeasured;
    alarmLevel = value > thresholds.long ? "long" : value > thresholds.short ? "short" : "none";
  }

  function alarmSnapshot() {
    return { level: alarmLevel, ...thresholds, dataAvailable: hasAlarmReading() };
  }

  async function updateAlarmSettings(request, response) {
    const origin = URL.parse(request.headers.origin || "");
    if (!origin || !["http:", "https:"].includes(origin.protocol) || origin.host !== request.headers.host?.toLowerCase() ||
        (request.headers["sec-fetch-site"] && request.headers["sec-fetch-site"] !== "same-origin")) {
      return json(response, 403, { error: "请求来源无效" });
    }
    if (request.headers["content-type"]?.split(";", 1)[0] !== "application/json") {
      return json(response, 415, { error: "阈值设置需要 JSON" });
    }
    let next;
    try {
      next = validateAlarmThresholds(await readJson(request, 1024));
    } catch (error) {
      return json(response, error instanceof RangeError ? 413 : 400, { error: "请输入两个数值，且第二档必须大于第一档" });
    }
    try {
      if (!config.alarmSettingsFile) throw new Error("No settings file is configured");
      saveAlarmSettings(config.alarmSettingsFile, next);
    } catch (error) {
      console.error(`Alarm settings: ${error.message}`);
      return json(response, 500, { error: "阈值保存失败，请检查看板的存储目录" });
    }
    thresholds = next;
    evaluateAlarm();
    return json(response, 200, alarmSnapshot());
  }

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
    const url = request.url.split("?", 1)[0];
    if (url === "/api/alarm/settings" && request.method === "PUT") {
      void updateAlarmSettings(request, response);
      return;
    }
    if (request.method !== "GET") return response.writeHead(405, { Allow: "GET" }).end();
    if (url === "/healthz") return response.writeHead(200, { "Content-Type": "text/plain" }).end("ok\n");
    if (url === "/api/live") {
      const now = performance.now();
      for (const [id, seenAt] of viewers) {
        if (now - seenAt >= 45000) viewers.delete(id);
      }
      const id = request.headers["x-cems-viewer"]?.toLowerCase();
      if (/^[0-9a-f]{32}$/.test(id) && (viewers.size < 4096 || viewers.has(id))) viewers.set(id, now);
      const stale = Date.now() - (live?.time ?? started) > liveMaxAgeMs;
      const status = stale ? "offline" : !live ? "connecting"
        : displayedLiveFields.some(field => live.values[field] === null) ? "partial" : "live";
      return json(response, 200, { status, siteName: config.siteName, sampledAt: live?.sampledAt ?? null, onlineViewers: viewers.size, values: live?.values ?? {}, ...history, alarm: alarmSnapshot() });
    }
    const asset = assets.get(url);
    return asset ? response.writeHead(200, { "Content-Type": asset.type }).end(asset.body) : response.writeHead(404).end();
  });
  server.once("listening", () => {
    poll("/api/v1/live", 2000, record => {
      const next = liveRecord(record);
      if (!live || next.time >= live.time) {
        live = next;
        evaluateAlarm();
      }
    });
    poll("/api/v1/history", 10000, record => {
      const minuteTrend = historyRows(record.minuteTrend, minuteFields, 60000, 60);
      const hourly = historyRows(record.hourly, hourFields, 3600000, 12);
      const sourceRows = [...record.minuteTrend, ...record.hourly];
      const supportsStandard = sourceRows.some(row => standardFields.some(field => Object.hasOwn(row, field)));
      history = {
        historyBasis: sourceRows.length ? (supportsStandard ? "standard" : "measured") : history.historyBasis,
        minuteTrend,
        hourly,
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
