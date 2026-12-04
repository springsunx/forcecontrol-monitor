"use strict";

let readings = [...document.querySelectorAll("[data-reading]")];
const siteName = document.querySelector("#site-name");
const statusBox = document.querySelector("#status");
const statusText = document.querySelector("#status-text");
const partialNotice = document.querySelector("#status-message");
const disconnectNotice = document.querySelector("#disconnect-notice");
const disconnectMessage = document.querySelector("#disconnect-message");
const disconnectLastSample = document.querySelector("#disconnect-last-sample");
const disconnectSampleTime = document.querySelector("#disconnect-sample-time");
const alarmStatus = document.querySelector("#alarm-status");
const alarmSoundButton = document.querySelector("#alarm-sound");
const alarmAudioHint = document.querySelector("#alarm-audio-hint");
const alarmSettings = document.querySelector("#alarm-settings");
const alarmSettingsButton = document.querySelector("#alarm-settings-open");
const alarmShortInput = document.querySelector("#alarm-short");
const alarmLongInput = document.querySelector("#alarm-long");
const alarmSettingsError = document.querySelector("#alarm-settings-error");
const alarmSaveButton = document.querySelector("#alarm-settings-save");
const basisSelect = document.querySelector("#concentration-basis");
const basisError = document.querySelector("#basis-error");
const sampleTime = document.querySelector("#sample-time");
const refreshButton = document.querySelector("#refresh");
const dashboard = document.querySelector("main");
const fillWidthButton = document.querySelector("#fill-width");
const desktopViewport = matchMedia("(min-width: 821px)");
const desktopGutters = parseFloat(getComputedStyle(dashboard).getPropertyValue("--desktop-shell-gutters"));
const chart = document.querySelector("#chart");
const empty = document.querySelector("#chart-empty");
const minuteBasisLabel = document.querySelector("#minute-basis-label");
const minuteWindow = document.querySelector("#minute-window");
const minuteCurrent = document.querySelector("#minute-current");
const averageButton = document.querySelector("#average-series");
const averageValue = document.querySelector("#average-value");
const hourChart = document.querySelector("#hour-chart");
const hourlyConcentrationLabel = document.querySelector("#hourly-concentration-label");
const hourYAxis = document.querySelector("#hour-y-axis");
const hourEmpty = document.querySelector("#hour-chart-empty");
const hourSlots = document.querySelector("#hour-slots");
const hourScroller = document.querySelector(".chart-scroll");
const seriesButtons = [...document.querySelectorAll("[data-series]")];
const palette = ["#007e62", "#976207", "#405ab3", "#a23659", "#387345", "#ad541b", "#506378", "#843a90"];
let series = [true, true, true];
let hourlySeries = [false, false, true];
let displayProfile;
let displaySignature;
let averageIndex = 2;
let averageDecimals = 2;
let hourlyDecimals = 2;
let emissionDisplayed = true;
const historyFields = {
  standard: ["thcStandard", "methaneStandard", "nmhcStandard"],
  measured: ["thcMeasured", "methaneMeasured", "nmhcMeasured"],
};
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
let historyBasis = "standard";
let dashboardBasis;
const basisStorageKey = "cems-concentration-basis";
let preferredBasis = readPreferredBasis();
let basisRevision = 0;
let requestInFlight = false;
let alarm = { level: "none", short: 30, long: 40, dataAvailable: false };
const AlarmAudioContext = window.AudioContext || window.webkitAudioContext;
let alarmAudio;
let soundEnabled = true;
let audioUnavailable = !AlarmAudioContext;
let playingAlarm;

const alarmPatterns = {
  short: { interval: 2, tones: [[0, .25, 660]] },
  long: { interval: 2, tones: [[0, 1.2, 820]] },
  offline: { interval: 4, tones: [[0, .14, 520], [.30, .14, 420]] },
};

function alarmPattern(level) {
  const { interval, tones } = alarmPatterns[level];
  const rate = alarmAudio.sampleRate;
  const pattern = alarmAudio.createBuffer(1, interval * rate, rate);
  const samples = pattern.getChannelData(0);
  const fade = rate * .02;
  for (const [start, duration, pitch] of tones) {
    const offset = Math.floor(start * rate);
    const length = Math.floor(duration * rate);
    for (let i = 0; i < length; i++) {
      const envelope = Math.min(1, i / fade, (length - i) / fade);
      samples[offset + i] = .12 * envelope * Math.sin(2 * Math.PI * pitch * i / rate);
    }
  }
  return pattern;
}

function updateAlarmSound() {
  const activeLevel = statusBox.dataset.state === "offline" ? "offline" : alarm.level;
  const running = alarmAudio?.state === "running";
  const hint = soundEnabled && activeLevel !== "none" && !running
    ? (audioUnavailable ? "此浏览器无法播放报警音" : "点击页面激活声音") : "";
  alarmAudioHint.hidden = !hint;
  if (alarmAudioHint.textContent !== hint) alarmAudioHint.textContent = hint;
  const level = soundEnabled && running ? activeLevel : "none";
  if (playingAlarm?.level === level) return;
  if (playingAlarm) {
    playingAlarm.node.stop();
    playingAlarm.node.disconnect();
    playingAlarm = undefined;
  }
  if (level === "none") return;
  const node = alarmAudio.createBufferSource();
  node.buffer = alarmPattern(level);
  node.loop = true;
  node.connect(alarmAudio.destination);
  node.start();
  playingAlarm = { level, node };
}

function showAlarm(next) {
  if (!next) return;
  alarm = next;
  const active = next.level !== "none";
  if (active) document.body.dataset.alarm = next.level;
  else delete document.body.dataset.alarm;
  const field = next.field ?? "nmhcMeasured";
  for (const reading of readings) reading.classList.toggle("alarm-reading", active && reading.dataset.reading === field);
  const title = next.level === "long" ? "二级超限" : "一级超限";
  const threshold = next.level === "long" ? next.long : next.short;
  const basisLabel = next.basis === "measured" ? "测量值" : next.basis === "standard" ? "标干值" : "";
  const name = `${next.name ?? "非甲烷总烃"}${basisLabel ? `（${basisLabel}）` : ""}`;
  const unit = next.unit ?? "mg/m³";
  const label = next.dataAvailable ? `${title} · ${name} > ${threshold}${unit ? ` ${unit}` : ""}` : `${title} · 等待新数据`;
  alarmSettingsButton.hidden = next.enabled === false;
  const settingsTitle = document.querySelector("#alarm-settings-title");
  if (settingsTitle.textContent !== `${name}报警阈值`) settingsTitle.textContent = `${name}报警阈值`;
  document.querySelectorAll(".alarm-unit").forEach(label => { if (label.textContent !== unit) label.textContent = unit; });
  alarmStatus.hidden = !active;
  if (active && alarmStatus.textContent !== label) alarmStatus.textContent = label;
}

function tryAlarmAudio() {
  if (!soundEnabled || audioUnavailable || alarmAudio?.state === "running") return;
  try {
    if (!alarmAudio) {
      alarmAudio = new AlarmAudioContext();
      alarmAudio.addEventListener("statechange", updateAlarmSound);
    }
    if (alarmAudio.state !== "running") void alarmAudio.resume().then(updateAlarmSound, updateAlarmSound);
  } catch {
    audioUnavailable = true;
  }
  updateAlarmSound();
}

function toggleAlarmSound() {
  soundEnabled = !soundEnabled;
  alarmSoundButton.textContent = soundEnabled ? "静音" : "恢复声音";
  alarmSoundButton.setAttribute("aria-pressed", String(soundEnabled));
  if (soundEnabled) tryAlarmAudio();
  updateAlarmSound();
}

function unlockAlarmAudio(event) {
  if (!event.repeat && !alarmSoundButton.contains(event.target) && navigator.userActivation?.isActive !== false) tryAlarmAudio();
}

function showSettingsError(message) {
  alarmSettingsError.textContent = message;
  alarmSettingsError.hidden = !message;
}

async function saveAlarmThresholds(event) {
  event.preventDefault();
  const short = alarmShortInput.valueAsNumber;
  const long = alarmLongInput.valueAsNumber;
  if (!Number.isFinite(short) || !Number.isFinite(long) || short < 0 || long <= short) {
    showSettingsError("第二档必须大于第一档，且第一档不能为负数。");
    return;
  }
  alarmSaveButton.disabled = true;
  showSettingsError("");
  try {
    const url = dashboardBasis ? `/api/alarm/settings?basis=${dashboardBasis}` : "/api/alarm/settings";
    const response = await fetch(url, {
      method: "PUT", headers: { "Content-Type": "application/json" }, body: JSON.stringify({ short, long }),
      signal: AbortSignal.timeout(4500),
    });
    const data = await response.json();
    if (!response.ok) throw new Error(data.error || "阈值保存失败");
    showAlarm(data);
    updateAlarmSound();
    alarmSettings.close();
  } catch (error) {
    showSettingsError(error.message || "阈值保存失败");
  } finally {
    alarmSaveButton.disabled = false;
  }
}

function updateHistoryBasis(next) {
  if (displayProfile) return;
  if (!Object.hasOwn(historyFields, next) || next === historyBasis) return;
  historyBasis = next;
  const standard = next === "standard";
  minuteBasisLabel.textContent = standard ? "标干分钟均值" : "测量值分钟均值";
  hourlyConcentrationLabel.textContent = standard ? "标干浓度均值" : "测量浓度均值";
  const valueType = standard ? "标干值" : "测量值";
  chart.setAttribute("aria-label", `总烃、甲烷和非甲烷总烃从本小时整点到当前分钟的${valueType}均值曲线`);
  hourChart.setAttribute("aria-label", `非甲烷总烃最近 12 个整小时的${valueType}均值曲线`);
}

function openSeries(button, index) {
  button.addEventListener("click", () => {
    series[index] = !series[index];
    button.setAttribute("aria-pressed", String(series[index]));
    drawMinuteTrend();
  });
}

function element(tag, content, className) {
  const node = document.createElement(tag);
  if (content !== undefined) node.textContent = content;
  if (className) node.className = className;
  return node;
}

function readingNode(tag, field, decimals, className) {
  const reading = element(tag, "—", className);
  if (field) {
    reading.dataset.reading = field;
    reading.dataset.decimals = decimals;
  }
  return reading;
}

function applyDisplay(profile, selected) {
  if (!profile) return;
  const signature = JSON.stringify([profile, selected]);
  if (signature === displaySignature) return;
  displaySignature = signature;
  displayProfile = profile;
  const metadata = new Map();
  const units = new Set(profile.Pollutants.map(factor => factor.Unit));
  document.querySelector("#concentration-unit").textContent = units.size === 1 ? units.values().next().value : "";
  const unitPerRow = units.size > 1;
  const tbody = document.querySelector(".table-wrapper tbody");
  tbody.closest("table").setAttribute("aria-label", units.size === 1 ? `污染物浓度（${units.values().next().value}）` : "污染物浓度");
  tbody.closest(".panel").hidden = profile.Pollutants.length === 0;
  tbody.replaceChildren(...profile.Pollutants.map(factor => {
    const row = element("tr");
    const name = element("th", unitPerRow && factor.Unit ? `${factor.Name}（${factor.Unit}）` : factor.Name);
    name.scope = "row";
    row.append(name);
    for (const basis of ["Measured", "Standard", "Converted"]) {
      const key = factor[basis];
      if (key) metadata.set(key, { name: factor.Name, unit: factor.Unit, decimals: factor.Decimals, basis });
      const emphasized = selected === "measured" ? "Measured" : "Standard";
      row.append(readingNode("td", key, factor.Decimals, basis === emphasized ? "primary" : ""));
    }
    return row;
  }));
  const metrics = document.querySelector(".metrics");
  metrics.closest(".panel").hidden = profile.Parameters.length === 0;
  metrics.replaceChildren(...profile.Parameters.map(parameter => {
    metadata.set(parameter.Field, { name: parameter.Name, unit: parameter.Unit, decimals: parameter.Decimals, basis: "" });
    const metric = element("div", undefined, "metric");
    const value = element("dd");
    value.append(readingNode("span", parameter.Field, parameter.Decimals));
    if (parameter.Unit) value.append(element("span", parameter.Unit, "unit"));
    metric.append(element("dt", parameter.Name), value);
    return metric;
  }));
  readings = [...document.querySelectorAll("[data-reading]")];

  const minuteKeys = profile.MinuteTrend;
  const legend = averageButton.parentElement;
  legend.querySelectorAll("[data-series]").forEach(button => button.remove());
  series = minuteKeys.map(() => true);
  minuteKeys.forEach((key, index) => {
    const button = element("button", undefined, "series");
    button.type = "button";
    button.dataset.series = index;
    button.setAttribute("aria-pressed", "true");
    const swatch = element("span", undefined, "swatch");
    swatch.style.backgroundColor = palette[index];
    button.append(swatch, document.createTextNode(metadata.get(key).name));
    openSeries(button, index);
    legend.insertBefore(button, averageButton);
  });
  const description = basis => basis === "Standard" ? "标干" : basis === "Measured" ? "测量值" : basis === "Converted" ? "折算" : "";
  const basis = new Set(minuteKeys.map(key => metadata.get(key).basis));
  const unit = metadata.get(minuteKeys[0])?.unit;
  minuteBasisLabel.textContent = `${basis.size === 1 ? description(basis.values().next().value) : ""}分钟均值`;
  document.querySelector("#minute-unit").textContent = unit ? ` · ${unit}` : "";
  document.querySelector("#trend-title").textContent = minuteKeys.every(key => metadata.get(key).basis) ? "浓度值趋势" : "测量值趋势";
  chart.setAttribute("aria-label", `${minuteKeys.map(key => metadata.get(key).name).join("、")}本小时分钟均值`);
  chart.closest(".trend-panel").hidden = minuteKeys.length === 0;
  averageIndex = minuteKeys.indexOf(profile.AverageField);
  averageButton.hidden = averageIndex < 0;
  if (averageIndex >= 0) {
    const average = metadata.get(profile.AverageField);
    averageDecimals = average.decimals;
    document.querySelector("#average-name").textContent = `${average.name}本小时均值`;
  }
  const hour = metadata.get(profile.HourlyField);
  hourChart.closest(".trend-panel").hidden = !hour;
  document.querySelector("main").style.setProperty("--dashboard-rows", 1 + Number(minuteKeys.length > 0) + Number(Boolean(hour)));
  if (hour) {
    hourlySeries = [true];
    hourlyDecimals = hour.decimals;
    document.querySelector("#hourly-title").textContent = `${hour.name}小时统计`;
    hourlyConcentrationLabel.textContent = hour.basis === "Standard" ? "标干浓度均值" :
      hour.basis === "Measured" ? "测量浓度均值" : `${description(hour.basis)}均值`;
    document.querySelector("#hourly-unit").textContent = hour.unit ? ` · ${hour.unit}` : "";
    hourChart.setAttribute("aria-label", `${hour.name}最近 12 个整小时均值`);
  }
  emissionDisplayed = Boolean(profile.EmissionFlow);
  document.querySelector("#hour-emission-caption").hidden = !emissionDisplayed;
  document.querySelector(".chart-scroll").setAttribute("aria-label", emissionDisplayed ? "小时曲线与排放量" : "小时曲线");
  minuteStart = null;
  hours = [];
}

function timeWindow(report, step, count, end = Math.floor(Date.now() / hourMs) * hourMs) {
  const keys = displayProfile
    ? (step === hourMs ? [displayProfile.HourlyField] : displayProfile.MinuteTrend)
    : historyFields[historyBasis];
  const byStart = new Map(report.map(item => [Date.parse(item.startAt), item]));
  return Array.from({ length: count }, (_, i) => {
    const start = end - (count - i) * step;
    const item = byStart.get(start);
    const values = keys.map(field => Number.isFinite(item?.[field]) ? item[field] : null);
    const mass = dashboardBasis && item?.emissionKgByBasis ? item.emissionKgByBasis[dashboardBasis] : item?.nmhcEmissionKg;
    return { start, values, emissionKg: Number.isFinite(mass) ? mass : null };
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

  const slots = hours.map(({ start, emissionKg }) => {
    const slot = document.createElement("li");
    slot.className = "hour-slot";
    const time = document.createElement("time");
    time.dateTime = new Date(start).toISOString();
    time.textContent = axisTime.format(start);
    time.title = `${axisDate.format(start)} ${time.textContent} 北京时间`;
    const emission = document.createElement("span");
    emission.className = "hour-emission";
    if (emissionKg === null) emission.textContent = "—";
    else emission.textContent = Math.abs(emissionKg) < 0.01 ? "0" : emissionKg.toFixed(2);
    slot.append(time);
    if (emissionDisplayed) slot.append(emission);
    return slot;
  });
  hourSlots.replaceChildren(...slots);
  if (latestHourChanged) hourScroller.scrollLeft = 0;
  drawHourlyTrend();
}

function drawMinuteTrend() {
  const concentrations = minutes.map(({ values }) => values[averageIndex]).filter(Number.isFinite);
  const average = concentrations.length ? concentrations.reduce((sum, value) => sum + value, 0) / concentrations.length : null;
  averageButton.disabled = average === null;
  averageValue.textContent = average?.toFixed(averageDecimals) ?? "—";
  drawTrend(chart, empty, minutes, series, { minuteAxis: { start: minuteStart, average: showAverage ? average : null } });
}

function drawHourlyTrend() {
  drawTrend(hourChart, hourEmpty, hours, hourlySeries, { yAxis: hourYAxis });
}

function drawTrend(canvas, placeholder, points, visibleSeries, { minuteAxis = null, yAxis = null } = {}) {
  const size = canvas.getBoundingClientRect();
  if (!size.width || !size.height) return;
  const scale = window.devicePixelRatio || 1;
  canvas.width = Math.round(size.width * scale);
  canvas.height = Math.round(size.height * scale);
  const context = canvas.getContext("2d");
  context.scale(scale, scale);
  const chartStyle = getComputedStyle(canvas);
  const axisWidth = parseFloat(chartStyle.getPropertyValue("--axis-left"));
  const left = yAxis ? 0 : axisWidth;
  const right = size.width - parseFloat(chartStyle.getPropertyValue("--axis-right"));
  const top = minuteAxis ? 13 : 24;
  const bottom = size.height - (minuteAxis ? 27 : 8);
  const average = minuteAxis?.average;
  const slots = minuteAxis ? hourMs / minuteMs : points.length;
  const visibleValues = points.flatMap(({ values }) => values.filter((value, i) => visibleSeries[i] && Number.isFinite(value)));
  if (Number.isFinite(average)) visibleValues.push(average);
  const low = Math.min(0, ...visibleValues);
  const high = Math.max(low + .5, Math.ceil(Math.max(0, ...visibleValues) * 2) / 2);
  const x = position => left + position / slots * (right - left);
  const y = value => bottom - (value - low) / (high - low) * (bottom - top);

  let axisContext = context;
  if (yAxis) {
    yAxis.style.height = `${size.height}px`;
    yAxis.width = Math.round(axisWidth * scale);
    yAxis.height = canvas.height;
    axisContext = yAxis.getContext("2d");
    axisContext.scale(scale, scale);
  }
  axisContext.font = "11px system-ui, sans-serif";
  axisContext.fillStyle = "#536b61";
  axisContext.textAlign = "right";
  context.strokeStyle = "#e1ebe6";
  const ySteps = size.height < 112 ? 2 : size.height < 156 ? 3 : 4;
  for (let i = 0; i <= ySteps; i++) {
    const reading = low + (high - low) * i / ySteps;
    const position = y(reading);
    context.beginPath();
    context.moveTo(left, position);
    context.lineTo(right, position);
    context.stroke();
    if (visibleValues.length) axisContext.fillText(reading.toFixed(2), axisWidth - 7, position + 4);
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
    context.strokeStyle = palette[averageIndex];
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
    const color = displayProfile && yAxis ? palette[2] : palette[i];
    context.strokeStyle = color;
    context.fillStyle = color;
    context.beginPath();
    let previous = false;
    const markers = [];
    points.forEach(({ values }, index) => {
      const value = values[i];
      if (!Number.isFinite(value)) { previous = false; return; }
      const px = x(index + .5);
      const py = y(value);
      if (!previous) context.moveTo(px, py);
      else context.lineTo(px, py);
      previous = true;
      markers.push({ px, py, value });
    });
    context.stroke();
    for (const { px, py } of minuteAxis ? markers.slice(-1) : markers) {
      context.beginPath();
      context.arc(px, py, 3, 0, 2 * Math.PI);
      context.fill();
    }
    if (!minuteAxis) {
      context.font = "11px system-ui, sans-serif";
      context.textAlign = "center";
      for (const { px, py, value } of markers) context.fillText(value.toFixed(hourlyDecimals), px, py - 8);
    }
  });

  placeholder.hidden = visibleValues.length > 0;
  if (minuteAxis) {
    if (!visibleSeries.some(Boolean) && !Number.isFinite(average)) placeholder.textContent = "选择一个污染物以显示趋势";
    else placeholder.textContent = points.length ? "暂无本小时分钟数据" : "等待本小时的第一分钟数据";
  }
}

function setStatus(state, sampledAt) {
  const offline = state === "offline";
  if (statusBox.dataset.state !== state) {
    statusBox.dataset.state = state;
    statusText.textContent = { live: "实时连接", partial: "部分点位缺失", connecting: "正在连接", offline: "连接中断" }[state];
  }
  document.body.dataset.stale = String(offline);
  partialNotice.hidden = state !== "partial";
  if (offline) {
    const lastSample = Date.parse(sampledAt);
    const hasSample = Number.isFinite(lastSample);
    const message = hasSample ? "当前显示缓存读数" : "尚未收到采集数据，正在重连";
    if (disconnectMessage.textContent !== message) disconnectMessage.textContent = message;
    if (hasSample && disconnectSampleTime.dateTime !== sampledAt) {
      disconnectSampleTime.dateTime = sampledAt;
      disconnectSampleTime.textContent = clockTime.format(lastSample);
    }
    disconnectLastSample.hidden = !hasSample;
  }
  disconnectNotice.hidden = !offline;
}

function updateFillWidthButton() {
  const filled = document.body.hasAttribute("data-fill-width");
  fillWidthButton.hidden = !desktopViewport.matches ||
    (!filled && dashboard.offsetWidth + desktopGutters >= document.documentElement.clientWidth);
}

function readPreferredBasis() {
  try { if (sessionStorage.getItem(basisStorageKey) === "measured") return "measured"; }
  catch { /* The view still works when browser storage is disabled. */ }
  return "standard";
}

async function fetchSnapshot(basis) {
  const response = await fetch(`/api/live?basis=${basis}`, { cache: "no-store", signal: AbortSignal.timeout(4500), headers: viewerPresence.headers() });
  if (!response.ok) throw new Error("Data request failed");
  return response.json();
}

async function refresh() {
  if (requestInFlight || basisSelect.disabled) return;
  requestInFlight = true;
  const revision = basisRevision;
  try {
    const data = await fetchSnapshot(preferredBasis);
    if (revision === basisRevision) renderSnapshot(data);
  } catch {
    if (revision === basisRevision) {
      viewerPresence.render();
      setStatus("offline", sampleTime.dateTime);
      showAlarm({ ...alarm, dataAvailable: false });
    }
  } finally {
    requestInFlight = false;
    updateAlarmSound();
  }
}

function renderSnapshot(data) {
  viewerPresence.render(data.onlineViewers);
  document.querySelector("#history-link").hidden = !data.historyPage;
  dashboardBasis = data.concentrationBasis;
  basisSelect.hidden = !dashboardBasis;
  if (dashboardBasis) basisSelect.value = dashboardBasis;
  applyDisplay(data.display, dashboardBasis);
  const emissionBasisNote = document.querySelector("#emission-basis-note");
  const pairedMass = data.hourly?.some(hour => hour.emissionKgByBasis);
  emissionBasisNote.hidden = !dashboardBasis || !pairedMass;
  emissionBasisNote.textContent = dashboardBasis === "measured" ? "按测量值计算" : "按标干值计算";
  setStatus(data.status, data.sampledAt);
  if (!alarmSaveButton.disabled) showAlarm(data.alarm);
  if (data.siteName && siteName.textContent !== data.siteName) siteName.textContent = data.siteName;
  sampleTime.dateTime = data.sampledAt || "";
  sampleTime.textContent = data.sampledAt ? clockTime.format(new Date(data.sampledAt)) : "—";
  for (const reading of readings) {
    const key = reading.dataset.reading;
    const value = data.values[key];
    reading.textContent = Number.isFinite(value) ? value.toFixed(reading.dataset.decimals ?? (key === "flow" ? 0 : 2)) : "—";
  }
  updateHistoryBasis(data.historyBasis);
  updateMinutes(Array.isArray(data.minuteTrend) ? data.minuteTrend : []);
  updateHours(Array.isArray(data.hourly) ? data.hourly : []);
}

async function changeBasis() {
  basisSelect.disabled = true;
  basisError.hidden = true;
  basisRevision++;
  const selected = basisSelect.value;
  try {
    const data = await fetchSnapshot(selected);
    if (data.concentrationBasis !== selected) throw new Error("Basis selection unavailable");
    renderSnapshot(data);
    preferredBasis = selected;
    try { sessionStorage.setItem(basisStorageKey, selected); }
    catch { /* The selected view remains in memory for this page. */ }
    updateAlarmSound();
  } catch {
    basisSelect.value = dashboardBasis;
    basisError.textContent = "切换失败，请重试";
    basisError.hidden = false;
  } finally {
    basisSelect.disabled = false;
  }
}

seriesButtons.forEach(openSeries);
averageButton.addEventListener("click", () => {
  showAverage = !showAverage;
  averageButton.setAttribute("aria-pressed", String(showAverage));
  drawMinuteTrend();
});
refreshButton.addEventListener("click", refresh);
basisSelect.addEventListener("change", changeBasis);
fillWidthButton.addEventListener("click", () => {
  const filled = document.body.toggleAttribute("data-fill-width");
  fillWidthButton.textContent = filled ? "恢复宽度" : "铺满";
  updateFillWidthButton();
  if (fillWidthButton.hidden) alarmSettingsButton.focus({ preventScroll: true });
});
alarmSoundButton.addEventListener("click", toggleAlarmSound);
document.addEventListener("click", unlockAlarmAudio, true);
document.addEventListener("keydown", unlockAlarmAudio, true);
alarmSettingsButton.addEventListener("click", () => {
  alarmShortInput.value = alarm.short;
  alarmLongInput.value = alarm.long;
  showSettingsError("");
  alarmSettings.showModal();
});
document.querySelector("#alarm-settings-cancel").addEventListener("click", () => alarmSettings.close());
document.querySelector("#alarm-settings-form").addEventListener("submit", saveAlarmThresholds);
new ResizeObserver(drawMinuteTrend).observe(chart);
new ResizeObserver(drawHourlyTrend).observe(hourChart);
const layoutObserver = new ResizeObserver(updateFillWidthButton);
layoutObserver.observe(document.body);
layoutObserver.observe(dashboard);
updateMinutes();
updateHours();
tryAlarmAudio();
refresh();
setInterval(refresh, 2000);
