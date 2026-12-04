"use strict";

const assert = require("node:assert/strict");
const { once } = require("node:events");
const fs = require("node:fs/promises");
const http = require("node:http");
const os = require("node:os");
const path = require("node:path");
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

async function awaitAlarm(url, predicate) {
  for (let i = 0; i < 75; i++) {
    const alarm = await fetch(new URL("/api/live", url)).then(response => response.json()).then(snapshot => snapshot.alarm);
    if (predicate(alarm)) return alarm;
    await wait(80);
  }
  throw new Error("The expected alarm state did not arrive");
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
      : { minuteTrend: [{ startAt: minute, nmhcMeasured: 1.22, nmhcStandard: 1.35 }], hourly: [{ startAt: hour, nmhcMeasured: 1.18, nmhcStandard: 1.31, nmhcEmissionRate: 0.00354, nmhcEmissionKg: 0.00281 }] };
    response.writeHead(200, { "Content-Type": "application/json" }).end(JSON.stringify(payload));
  }), t);
  const web = await start(createDashboard({ source, token: key, siteName: "CEMS test" }), t);
  const snapshot = await awaitSnapshot(web);
  assert.equal(snapshot.status, "partial");
  assert.equal(snapshot.historyBasis, "standard");
  assert.equal(snapshot.siteName, "CEMS test");
  assert.equal(snapshot.values.nmhcMeasured, 1.25);
  assert.equal(snapshot.values.methaneMeasured, null);
  assert.equal(Object.hasOwn(snapshot.values, "internal"), false);
  assert.equal(snapshot.minuteTrend[0].startAt, minute);
  assert.equal(snapshot.minuteTrend[0].nmhcMeasured, 1.22);
  assert.equal(snapshot.minuteTrend[0].nmhcStandard, 1.35);
  assert.equal(snapshot.hourly[0].startAt, hour);
  assert.equal(snapshot.hourly[0].nmhcEmissionRate, 0.00354);
  assert.equal(snapshot.hourly[0].nmhcEmissionKg, 0.00281);
  assert.equal(snapshot.hourly[0].nmhcStandard, 1.31);
  assert.deepEqual(snapshot.alarm, { level: "none", short: 30, long: 40, dataAvailable: true });
  assert.equal(requests.length, 2);
  assert.ok(requests.every(request => request.method === "GET" && request.credential === `Bearer ${key}`));
  assert.deepEqual(requests.map(request => request.path).sort(), ["/api/v1/history", "/api/v1/live"]);
  const page = await fetch(web);
  assert.equal(page.status, 200);
  const pageBody = await page.text();
  assert.match(pageBody, /浓度值趋势[\s\S]+标干分钟均值[\s\S]+非甲烷总烃小时统计[\s\S]+标干浓度均值/);
  assert.match(pageBody, /实时数据 · 页面约每 2 秒刷新/);
  assert.match(pageBody, /排放量（kg）/);
  assert.match(pageBody, /在线查看/);
  assert.match(await fetch(new URL("/viewer-presence.js", web)).then(response => response.text()), /X-CEMS-Viewer/);
  for (const [id, total] of [["invalid", 0], ["a".repeat(32), 1], ["A".repeat(32), 1], ["b".repeat(32), 2]]) {
    const result = await fetch(new URL("/api/live", web), { headers: { "X-CEMS-Viewer": id } }).then(response => response.json());
    assert.equal(result.onlineViewers, total);
  }
  assert.equal((await fetch(new URL("/api/ingest", web), { method: "POST" })).status, 405);
});

test("an old source sample remains available while its status is offline", async t => {
  const sampledAt = new Date(Date.now() - 60000).toISOString();
  const startAt = new Date(Math.floor(Date.now() / 3600000) * 3600000 - 3600000).toISOString();
  const source = await start(http.createServer((request, response) => {
    response.end(JSON.stringify(request.url === "/api/v1/live"
      ? { sampledAt, values: { nmhcMeasured: 99 } }
      : { minuteTrend: [], hourly: [{ startAt, nmhcMeasured: null }] }));
  }), t);
  const web = await start(createDashboard({ source, token: key, siteName: "CEMS test" }), t);
  const snapshot = await awaitSnapshot(web);
  assert.equal(snapshot.status, "offline");
  assert.equal(snapshot.historyBasis, "measured");
  assert.equal(snapshot.sampledAt, sampledAt);
  assert.equal(snapshot.values.nmhcMeasured, 99);
  assert.deepEqual(snapshot.alarm, { level: "none", short: 30, long: 40, dataAvailable: false });
  assert.equal(snapshot.hourly[0].nmhcMeasured, null);
  assert.equal(snapshot.hourly[0].nmhcEmissionKg, null);
});

test("a fresh reading is live when only the hidden oxygen point is missing", async t => {
  const values = {
    thcMeasured: 2, thcStandard: 2, thcConverted: 2, methaneMeasured: 1, methaneStandard: 1, methaneConverted: 1,
    nmhcMeasured: 1, nmhcStandard: 1, nmhcConverted: 1, temperature: 12, pressure: 0.01, velocity: 1, flow: 2000, humidity: 2,
    oxygen: null,
  };
  const source = await start(http.createServer((request, response) => {
    response.end(JSON.stringify(request.url === "/api/v1/live"
      ? { sampledAt: new Date().toISOString(), values }
      : { minuteTrend: [], hourly: [{ startAt: new Date(Math.floor(Date.now() / 3600000) * 3600000).toISOString() }] }));
  }), t);
  const web = await start(createDashboard({ source, token: key }), t);
  const snapshot = await awaitSnapshot(web);
  assert.equal(snapshot.status, "live");
  assert.equal(snapshot.values.oxygen, null);
});

test("live alarm levels use strict thresholds, retain the last alarm when a reading is missing, and can be changed persistently", async t => {
  const directory = await fs.mkdtemp(path.join(os.tmpdir(), "forcecontrol-alarm-"));
  const alarmSettingsFile = path.join(directory, "thresholds.json");
  t.after(() => fs.rm(alarmSettingsFile, { force: true }).then(() => fs.rmdir(directory)));
  let measurement = 30;
  const source = await start(http.createServer((request, response) => {
    response.end(JSON.stringify(request.url === "/api/v1/live"
      ? { sampledAt: new Date().toISOString(), values: { nmhcMeasured: measurement, flow: 3200 } }
      : { minuteTrend: [], hourly: [] }));
  }), t);
  const config = { source, token: key, siteName: "CEMS test", alarmSettingsFile };
  const web = await start(createDashboard(config), t);
  assert.equal((await awaitAlarm(web, alarm => alarm.dataAvailable)).level, "none");

  measurement = 40;
  assert.equal((await awaitAlarm(web, alarm => alarm.level === "short")).dataAvailable, true);
  measurement = 41;
  await awaitAlarm(web, alarm => alarm.level === "long");
  measurement = null;
  const unavailable = await awaitAlarm(web, alarm => !alarm.dataAvailable);
  assert.equal(unavailable.level, "long");
  measurement = 30;
  await awaitAlarm(web, alarm => alarm.dataAvailable && alarm.level === "none");

  const settings = new URL("/api/alarm/settings", web);
  const put = (value, origin = web.origin) => fetch(settings, {
    method: "PUT", headers: { Origin: origin, "Content-Type": "application/json" }, body: JSON.stringify(value),
  });
  assert.equal((await put({ short: 20, long: 20 })).status, 400);
  assert.equal((await put({ short: 20, long: 25 }, "https://another.example")).status, 403);
  const saved = await put({ short: 20, long: 25 });
  assert.equal(saved.status, 200);
  assert.deepEqual(await saved.json(), { level: "long", short: 20, long: 25, dataAvailable: true });
  assert.deepEqual(JSON.parse(await fs.readFile(alarmSettingsFile, "utf8")), { short: 20, long: 25 });
  const restarted = await start(createDashboard(config), t);
  const restored = await awaitAlarm(restarted, alarm => alarm.dataAvailable);
  assert.deepEqual(restored, { level: "long", short: 20, long: 25, dataAvailable: true });
});
