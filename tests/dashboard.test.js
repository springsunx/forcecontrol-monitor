"use strict";

const assert = require("node:assert/strict");
const { once } = require("node:events");
const http = require("node:http");
const { setTimeout: wait } = require("node:timers/promises");
const { test } = require("node:test");
const { createDashboard } = require("../dashboard/server.js");

const key = "f".repeat(64);
async function start(server, t) {
  server.listen(0, "127.0.0.1");
  await once(server, "listening");
  t.after(() => new Promise(resolve => server.close(resolve)));
  return new URL(`http://127.0.0.1:${server.address().port}/`);
}

async function awaitSnapshot(url) {
  for (let i = 0; i < 60; i++) {
    const result = await fetch(new URL("/api/live", url)).then(response => response.json());
    if (result.sampledAt && result.hourly.length) return result;
    await wait(25);
  }
  throw new Error("Source snapshot did not reach the dashboard");
}

test("the dashboard pulls authenticated live, minute and hourly data through one web port", async t => {
  const now = Date.now();
  const minute = new Date(Math.floor(now / 60000) * 60000 - 60000).toISOString();
  const hour = new Date(Math.floor(now / 3600000) * 3600000 - 3600000).toISOString();
  const requests = [];
  const source = await start(http.createServer((request, response) => {
    requests.push({ path: request.url, method: request.method, credential: request.headers.authorization });
    const payload = request.url === "/api/v1/live"
      ? { sampledAt: new Date().toISOString(), values: { nmhcMeasured: 1.25, flow: 3000, internal: 14 } }
      : { minuteTrend: [{ startAt: minute, nmhcMeasured: 1.22 }], hourly: [{ startAt: hour, nmhcMeasured: 1.18, nmhcEmissionRate: 0.00354 }] };
    response.writeHead(200, { "Content-Type": "application/json" }).end(JSON.stringify(payload));
  }), t);
  const web = await start(createDashboard({ source, token: key, siteName: "CEMS test" }), t);
  const snapshot = await awaitSnapshot(web);
  assert.equal(snapshot.status, "partial");
  assert.equal(snapshot.siteName, "CEMS test");
  assert.equal(snapshot.values.nmhcMeasured, 1.25);
  assert.equal(snapshot.values.methaneMeasured, null);
  assert.equal(Object.hasOwn(snapshot.values, "internal"), false);
  assert.equal(snapshot.minuteTrend[0].startAt, minute);
  assert.equal(snapshot.minuteTrend[0].nmhcMeasured, 1.22);
  assert.equal(snapshot.hourly[0].startAt, hour);
  assert.equal(snapshot.hourly[0].nmhcEmissionRate, 0.00354);
  assert.equal(requests.length, 2);
  assert.ok(requests.every(request => request.method === "GET" && request.credential === `Bearer ${key}`));
  assert.deepEqual(requests.map(request => request.path).sort(), ["/api/v1/history", "/api/v1/live"]);
  const page = await fetch(web);
  assert.equal(page.status, 200);
  assert.match(await page.text(), /非甲烷总烃小时统计/);
  assert.equal((await fetch(new URL("/api/ingest", web), { method: "POST" })).status, 405);
});

test("an old source sample remains available while its status is offline", async t => {
  const sampledAt = new Date(Date.now() - 60000).toISOString();
  const startAt = new Date(Math.floor(Date.now() / 3600000) * 3600000 - 3600000).toISOString();
  const source = await start(http.createServer((request, response) => {
    response.end(JSON.stringify(request.url === "/api/v1/live"
      ? { sampledAt, values: { nmhcMeasured: 1.23 } }
      : { minuteTrend: [], hourly: [{ startAt, nmhcMeasured: null }] }));
  }), t);
  const web = await start(createDashboard({ source, token: key, siteName: "CEMS test" }), t);
  const snapshot = await awaitSnapshot(web);
  assert.equal(snapshot.status, "offline");
  assert.equal(snapshot.sampledAt, sampledAt);
  assert.equal(snapshot.values.nmhcMeasured, 1.23);
  assert.equal(snapshot.hourly[0].nmhcMeasured, null);
});
