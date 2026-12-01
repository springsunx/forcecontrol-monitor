"use strict";

const readings = [...document.querySelectorAll("[data-reading]")];
const siteName = document.querySelector("#site-name");
const statusBox = document.querySelector("#status");
const statusText = document.querySelector("#status-text");
const notice = document.querySelector("#status-message");
const sampleTime = document.querySelector("#sample-time");
const refreshButton = document.querySelector("#refresh");
const chart = document.querySelector("#chart");
const empty = document.querySelector("#chart-empty");
const minuteWindow = document.querySelector("#minute-window");
const minuteCurrent = document.querySelector("#minute-current");
const averageButton = document.querySelector("#average-series");
const averageValue = document.querySelector("#average-value");
const hourChart = document.querySelector("#hour-chart");
const hourEmpty = document.querySelector("#hour-chart-empty");
const hourSlots = document.querySelector("#hour-slots");
const hourScroller = document.querySelector(".chart-scroll");
const seriesButtons = [...document.querySelectorAll("[data-series]")];
const palette = ["#007e62", "#976207", "#405ab3"];
const series = [true, true, true];
const hourlySeries = [false, false, true];
const seriesFields = ["thcMeasured", "methaneMeasured", "nmhcMeasured"];
const minuteMs = 60 * 1000;
const hourMs = 60 * minuteMs;
const hoursShown = 12;
const axisTime = new Intl.DateTimeFormat("zh-CN", { timeZone: "Asia/Shanghai", hour: "2-digit", minute: "2-digit", hourCycle: "h23" });
const axisDate = new Intl.DateTimeFormat("zh-CN", { timeZone: "Asia/Shanghai", month: "2-digit", day: "2-digit" });
const clockTime = new Intl.DateTimeFormat("zh-CN", {
  timeZone: "Asia/Shanghai", year: "numeric", month: "2-digit", day: "2-digit",
  hour: "2-digit", minute: "2-digit", second: "2-digit", hourCycle: "h23",
});
let hours = [];
let minutes = [];
let minuteStart = null;
let showAverage = true;
let requestInFlight = false;

function timeWindow(report, step, count, end = Math.floor(Date.now() / hourMs) * hourMs) {
  const byStart = new Map(report.map(item => [Date.parse(item.startAt), item]));
  return Array.from({ length: count }, (_, i) => {
    const start = end - (count - i) * step;
    const item = byStart.get(start);
    const values = seriesFields.map(field => Number.isFinite(item?.[field]) ? item[field] : null);
    return { start, values, rate: Number.isFinite(item?.nmhcEmissionRate) ? item.nmhcEmissionRate : null };
  });
}

function updateMinutes(report = []) {
  const end = Math.floor(Date.now() / minuteMs) * minuteMs;
  const start = Math.floor(end / hourMs) * hourMs;
  const next = timeWindow(report, minuteMs, (end - start) / minuteMs, end);
  const label = `${axisTime.format(start)}–${axisTime.format(start + hourMs)}`;
  const current = `截至 ${axisTime.format(end)}`;
  if (minuteWindow.textContent !== label) minuteWindow.textContent = label;
  if (minuteCurrent.textContent !== current) minuteCurrent.textContent = current;
  if (start === minuteStart && JSON.stringify(next) === JSON.stringify(minutes)) return;
  minuteStart = start;
  minutes = next;
  drawMinuteTrend();
}

function updateHours(report = []) {
  const next = timeWindow(report, hourMs, hoursShown);
  if (JSON.stringify(next) === JSON.stringify(hours)) return;
  const latestHourChanged = next.at(-1).start !== hours.at(-1)?.start;
  hours = next;

  const slots = hours.map(({ start, rate }) => {
    const slot = document.createElement("li");
    slot.className = "hour-slot";
    const time = document.createElement("time");
    time.dateTime = new Date(start).toISOString();
    time.textContent = axisTime.format(start);
    time.title = `${axisDate.format(start)} ${time.textContent} 北京时间`;
    const emission = document.createElement("span");
    emission.className = "hour-rate";
    emission.textContent = rate?.toFixed(5) ?? "—";
    slot.append(time, emission);
    return slot;
  });
  hourSlots.replaceChildren(...slots);
  if (latestHourChanged) hourScroller.scrollLeft = 0;
  drawHourlyTrend();
}

function drawMinuteTrend() {
  const concentrations = minutes.map(({ values }) => values[2]).filter(Number.isFinite);
  const average = concentrations.length ? concentrations.reduce((sum, value) => sum + value, 0) / concentrations.length : null;
  averageButton.disabled = average === null;
  averageValue.textContent = average?.toFixed(2) ?? "—";
  drawTrend(chart, empty, minutes, series, { start: minuteStart, average: showAverage ? average : null });
}

function drawHourlyTrend() {
  drawTrend(hourChart, hourEmpty, hours, hourlySeries);
}

function drawTrend(canvas, placeholder, points, visibleSeries, minuteAxis = null) {
  const size = canvas.getBoundingClientRect();
  if (!size.width || !size.height) return;
  const scale = window.devicePixelRatio || 1;
  canvas.width = Math.round(size.width * scale);
  canvas.height = Math.round(size.height * scale);
  const context = canvas.getContext("2d");
  context.scale(scale, scale);
  const chartStyle = getComputedStyle(canvas);
  const left = parseFloat(chartStyle.getPropertyValue("--axis-left"));
  const right = size.width - parseFloat(chartStyle.getPropertyValue("--axis-right"));
  const top = 13;
  const bottom = size.height - (minuteAxis ? 27 : 8);
  const average = minuteAxis?.average;
  const slots = minuteAxis ? hourMs / minuteMs : points.length;
  const visibleValues = points.flatMap(({ values }) => values.filter((value, i) => visibleSeries[i] && Number.isFinite(value)));
  if (Number.isFinite(average)) visibleValues.push(average);
  const low = Math.min(0, ...visibleValues);
  const high = Math.max(low + .5, Math.ceil(Math.max(0, ...visibleValues) * 2) / 2);
  const x = position => left + position / slots * (right - left);
  const y = value => bottom - (value - low) / (high - low) * (bottom - top);

  context.font = "11px system-ui, sans-serif";
  context.fillStyle = "#536b61";
  context.strokeStyle = "#e1ebe6";
  context.textAlign = "right";
  const ySteps = size.height < 112 ? 2 : size.height < 156 ? 3 : 4;
  for (let i = 0; i <= ySteps; i++) {
    const reading = low + (high - low) * i / ySteps;
    const position = y(reading);
    context.beginPath();
    context.moveTo(left, position);
    context.lineTo(right, position);
    context.stroke();
    if (visibleValues.length) context.fillText(reading.toFixed(2), left - 7, position + 4);
  }

  if (minuteAxis?.start != null) {
    const step = size.width < 520 ? 15 : 10;
    context.textAlign = "center";
    for (let minute = 0; minute < slots; minute += step) {
      context.fillText(axisTime.format(minuteAxis.start + minute * minuteMs), x(minute), bottom + 18);
    }
    context.textAlign = "right";
    context.fillText(axisTime.format(minuteAxis.start + hourMs), right, bottom + 18);
  }

  if (Number.isFinite(average)) {
    context.save();
    context.strokeStyle = palette[2];
    context.lineWidth = 1.5;
    context.setLineDash([6, 4]);
    context.beginPath();
    context.moveTo(left, y(average));
    context.lineTo(x(points.length), y(average));
    context.stroke();
    context.restore();
  }

  context.lineWidth = 2;
  visibleSeries.forEach((visible, i) => {
    if (!visible) return;
    context.strokeStyle = palette[i];
    context.fillStyle = palette[i];
    context.beginPath();
    let previous = false;
    const markers = [];
    points.forEach(({ values }, index) => {
      const value = values[i];
      if (!Number.isFinite(value)) { previous = false; return; }
      const point = [x(index + .5), y(value)];
      if (!previous) context.moveTo(...point);
      else context.lineTo(...point);
      previous = true;
      markers.push(point);
    });
    context.stroke();
    for (const point of minuteAxis ? markers.slice(-1) : markers) {
      context.beginPath();
      context.arc(...point, 3, 0, 2 * Math.PI);
      context.fill();
    }
  });

  placeholder.hidden = visibleValues.length > 0;
  if (minuteAxis) {
    if (!visibleSeries.some(Boolean) && !Number.isFinite(average)) placeholder.textContent = "选择一个污染物以显示趋势";
    else placeholder.textContent = points.length ? "暂无本小时分钟数据" : "等待本小时的第一分钟数据";
  }
}

function setStatus(state, sampledAt) {
  statusBox.dataset.state = state;
  statusText.textContent = { live: "实时连接", partial: "部分点位缺失", connecting: "正在连接", offline: "数据已离线" }[state];
  document.body.dataset.stale = String(state === "offline");
  notice.hidden = state !== "offline" && state !== "partial";
  notice.textContent = state === "partial" ? "部分点位暂未返回，缺失读数以横线显示。" :
    sampledAt ? "连接中断，页面显示最近一次收到的读数。" : "暂未收到力控数据，正在尝试重新连接。";
}

async function refresh() {
  if (requestInFlight) return;
  requestInFlight = true;
  try {
    const response = await fetch("/api/live", { cache: "no-store", signal: AbortSignal.timeout(4500) });
    if (!response.ok) throw new Error("Data request failed");
    const data = await response.json();
    setStatus(data.status, data.sampledAt);
    if (data.siteName && siteName.textContent !== data.siteName) siteName.textContent = data.siteName;
    sampleTime.dateTime = data.sampledAt || "";
    sampleTime.textContent = data.sampledAt ? clockTime.format(new Date(data.sampledAt)) : "—";
    for (const reading of readings) {
      const key = reading.dataset.reading;
      const value = data.values[key];
      reading.textContent = Number.isFinite(value) ? value.toFixed(key === "flow" ? 0 : 2) : "—";
    }
    updateMinutes(Array.isArray(data.minuteTrend) ? data.minuteTrend : []);
    updateHours(Array.isArray(data.hourly) ? data.hourly : []);
  } catch {
    setStatus("offline", sampleTime.dateTime);
  } finally {
    requestInFlight = false;
  }
}

seriesButtons.forEach((button, i) => button.addEventListener("click", () => {
  series[i] = !series[i];
  button.setAttribute("aria-pressed", String(series[i]));
  drawMinuteTrend();
}));
averageButton.addEventListener("click", () => {
  showAverage = !showAverage;
  averageButton.setAttribute("aria-pressed", String(showAverage));
  drawMinuteTrend();
});
refreshButton.addEventListener("click", refresh);
new ResizeObserver(drawMinuteTrend).observe(chart);
new ResizeObserver(drawHourlyTrend).observe(hourChart);
updateMinutes();
updateHours();
refresh();
setInterval(refresh, 2000);
