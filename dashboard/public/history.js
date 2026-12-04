(() => {
  const root = document.getElementById("cems-history");
  const byId = name => root.querySelector("#" + name);
  const periodButtons = Array.from(root.querySelectorAll("[data-period]"));
  const canvasList = Array.from(root.querySelectorAll("canvas[data-chart]"));
  const paint = root.querySelector(".cems-paint");
  const basisInput = byId("cems-history-basis");
  const startInput = byId("cems-history-start");
  const endInput = byId("cems-history-end");
  const rangeError = byId("cems-range-error");
  const calendar = byId("cems-calendar");
  const calendarDays = byId("cems-days");
  const previousMonth = byId("cems-month-prev");
  const nextMonth = byId("cems-month-next");
  const calendarCache = new Map();
  let dateTrigger, visibleMonth;
  const positionInput = byId("cems-history-position");
  const paramInputs = [byId("cems-parameter-first"), byId("cems-parameter-second")];
  let params = new Map();
  const hour = 3600000;
  const status = byId("cems-load-status");
  const liveStatus = byId("status");
  const liveStatusText = byId("status-text");
  const sampledAt = byId("sample-time");
  const basisStorageKey = "cems-concentration-basis";
  function savedBasis() {
    try { if (sessionStorage.getItem(basisStorageKey) === "measured") return "measured"; }
    catch { /* Browser storage is optional. */ }
    return "standard";
  }
  let state = { period: 168, basis: savedBasis(), selected: 0, first: "flow", second: "temperature", custom: null };
  let range;
  let data = [];
  let bounds = {};
  let controller;
  let emission = false;
  let colors = {};
  const geometry = new WeakMap();
  const chartStyle = getComputedStyle(root);
  const plotStart = parseFloat(chartStyle.getPropertyValue("--cems-plot-start"));
  const plotEnd = parseFloat(chartStyle.getPropertyValue("--cems-plot-end"));
  const display = (value, digits) => !Number.isFinite(value) ? "—" : value.toLocaleString("zh-CN", {
    minimumFractionDigits: digits, maximumFractionDigits: digits,
  });
  const tz = "Asia/Shanghai";
  const fullDate = new Intl.DateTimeFormat("zh-CN", {
    timeZone: tz, month: "2-digit", day: "2-digit", hour: "2-digit", minute: "2-digit", hourCycle: "h23",
  });
  const date = new Intl.DateTimeFormat("zh-CN", { timeZone: tz, month: "2-digit", day: "2-digit" });
  const clock = new Intl.DateTimeFormat("zh-CN", { timeZone: tz, hour: "2-digit", minute: "2-digit", hourCycle: "h23" });
  const sampleClock = new Intl.DateTimeFormat("zh-CN", {
    timeZone: tz, year: "numeric", month: "2-digit", day: "2-digit",
    hour: "2-digit", minute: "2-digit", second: "2-digit", hourCycle: "h23",
  });

  async function refreshHeader() {
    let state = "offline";
    try {
      const response = await fetch("/api/status", { cache: "no-store", signal: AbortSignal.timeout(4500), headers: viewerPresence.headers() });
      if (!response.ok) throw new Error("Status request failed");
      const reading = await response.json();
      viewerPresence.render(reading.onlineViewers);
      state = reading.status;
      byId("cems-history-site").textContent = reading.siteName;
      sampledAt.dateTime = reading.sampledAt || "";
      sampledAt.textContent = reading.sampledAt ? sampleClock.format(new Date(reading.sampledAt)) : "—";
    } catch { viewerPresence.render(); }
    finally {
      if (liveStatus.dataset.state !== state) {
        liveStatus.dataset.state = state;
        liveStatusText.textContent = { live: "实时连接", partial: "部分点位缺失", connecting: "正在连接", offline: "连接中断" }[state];
      }
      setTimeout(refreshHeader, 2000);
    }
  }

  const dayString = time => new Date(time + 8 * hour).toISOString().slice(0, 10);

  function parseDay(value) {
    if (typeof value !== "string" || !/^\d{4}-\d{2}-\d{2}$/.test(value)) return NaN;
    const time = Date.parse(value + "T00:00:00+08:00");
    return Number.isFinite(time) && dayString(time) === value ? time : NaN;
  }

  function updatePalette() {
    for (const name of ["title", "quiet", "border", "green", "blue", "amber", "flow", "gap", "guide"]) {
      paint.style.color = "var(--cems-" + name + ")";
      colors[name] = getComputedStyle(paint).color;
    }
  }

  function axisBounds(values) {
    const observed = values.filter(Number.isFinite);
    const low = Math.min(0, ...observed), high = Math.max(0, ...observed);
    const interval = (high - low) / 3 || 1 / 3;
    const base = Math.pow(10, Math.floor(Math.log10(interval)));
    const step = [1, 2, 2.5, 5, 10].map(value => value * base).find(value => value >= interval);
    const first = Math.floor(low / step), last = Math.max(1, Math.ceil(high / step));
    return { first, last, step };
  }

  function drawPlot(canvas, key, options = {}) {
    const size = canvas.getBoundingClientRect();
    const w = size.width, h = size.height;
    if (w < 20 || h < 12 || !data.length) return;
    const scale = Math.min(window.devicePixelRatio || 1, 2);
    const pxW = Math.round(w * scale), pxH = Math.round(h * scale);
    if (canvas.width !== pxW) canvas.width = pxW;
    if (canvas.height !== pxH) canvas.height = pxH;
    const ctx = canvas.getContext("2d");
    ctx.setTransform(scale, 0, 0, scale, 0, 0);
    ctx.clearRect(0, 0, w, h);
    const values = data.map(row => (options.parameter ? row.values[key] : row[key]) ?? null);
    const left = options.mini ? 0 : plotStart, right = options.mini ? w : w - plotEnd;
    const top = options.mini ? 3 : 7, bottom = h - (options.time ? 22 : options.mini ? 3 : 7);
    const step = (right - left) / data.length;
    const axis = axisBounds(values);
    const x = index => left + step * (index + .5);
    const y = value => bottom - (bottom - top) * (value / axis.step - axis.first) / (axis.last - axis.first);
    geometry.set(canvas, { left, step });

    if (!options.mini) {
      ctx.font = '11px "Microsoft YaHei UI", system-ui, sans-serif';
      ctx.textAlign = "right";
      ctx.textBaseline = "middle";
      for (let i = axis.first; i <= axis.last; i++) {
        if (h < 65 && i !== axis.first && i !== axis.last && i !== Math.round((axis.first + axis.last) / 2)) continue;
        const tick = axis.step * i, at = y(tick);
        ctx.strokeStyle = colors.border;
        ctx.beginPath(); ctx.moveTo(left, at); ctx.lineTo(right, at); ctx.stroke();
        ctx.fillStyle = colors.quiet;
        const label = tick !== 0 && Math.abs(tick) < .0001 ? tick.toExponential(1) :
          tick.toLocaleString("zh-CN", { maximumFractionDigits: 6 });
        ctx.fillText(label, left - 6, at);
      }
    }
    ctx.fillStyle = colors.gap;
    ctx.globalAlpha = .58;
    values.forEach((value, i) => {
      if (value === null) ctx.fillRect(left + step * i, top, step + .2, bottom - top);
    });
    ctx.globalAlpha = 1;
    ctx.strokeStyle = colors[options.color || "green"];
    ctx.fillStyle = ctx.strokeStyle;
    if (options.bars) {
      const bar = Math.min(13, Math.max(1, step * .67));
      values.forEach((value, i) => {
        if (value === null) return;
        ctx.globalAlpha = state.selected === i ? 1 : .73;
        ctx.fillRect(x(i) - bar / 2, Math.min(y(value), y(0)), bar, Math.abs(y(0) - y(value)));
      });
      ctx.globalAlpha = 1;
    } else {
      let first = -1;
      ctx.lineJoin = "round";
      ctx.lineCap = "round";
      ctx.lineWidth = options.mini ? 1 : 1.8;
      for (let i = 0; i <= values.length; i++) {
        if (i < values.length && values[i] !== null) {
          if (first < 0) first = i;
          continue;
        }
        if (first < 0) continue;
        if (!options.mini && i - first > 1) {
          ctx.globalAlpha = .08;
          ctx.beginPath(); ctx.moveTo(x(first), y(0));
          for (let j = first; j < i; j++) ctx.lineTo(x(j), y(values[j]));
          ctx.lineTo(x(i - 1), y(0)); ctx.closePath(); ctx.fill();
          ctx.globalAlpha = 1;
        }
        ctx.beginPath(); ctx.moveTo(x(first), y(values[first]));
        for (let j = first + 1; j < i; j++) ctx.lineTo(x(j), y(values[j]));
        if (i - first === 1) { ctx.arc(x(first), y(values[first]), 2.2, 0, Math.PI * 2); ctx.fill(); }
        else ctx.stroke();
        first = -1;
      }
    }
    if (!options.mini) {
      const index = state.selected, cursor = x(index);
      ctx.strokeStyle = colors.guide;
      ctx.lineWidth = 1;
      ctx.setLineDash([3, 4]);
      ctx.beginPath(); ctx.moveTo(cursor, top); ctx.lineTo(cursor, bottom); ctx.stroke();
      ctx.setLineDash([]);
      if (!options.bars && values[index] !== null) {
        ctx.beginPath(); ctx.arc(cursor, y(values[index]), 3.7, 0, Math.PI * 2); ctx.fill();
      }
    }
    if (options.time) {
      const shortRange = range.hours <= 30;
      const spacing = shortRange ? (w >= 470 ? 4 : 6) : (w >= 590 ? 24 : 48);
      const daySpacing = Math.max(5, Math.ceil(data.length / (w >= 470 ? 7 : 4)));
      ctx.fillStyle = colors.quiet;
      ctx.textBaseline = "top";
      for (let index = 0; index < data.length; index++) {
        const time = data[index].time;
        const tick = range.daily ? index % daySpacing === 0 : ((time / hour) + 8) % spacing === 0;
        if (!tick) continue;
        const position = x(index);
        ctx.textAlign = position - left < 22 ? "left" : right - position < 22 ? "right" : "center";
        ctx.fillText(shortRange ? clock.format(time) : date.format(time), position, bottom + 6);
      }
    }
  }

  function updateSelection() {
    const row = data[state.selected];
    if (!row) return;
    const start = range.daily ? date.format(row.time) + (row.span < 24 ? " · 截至 " + clock.format(row.time + row.span * hour) : "") :
      date.format(row.time) + " " + clock.format(row.time) + "–" + clock.format(row.time + hour);
    byId("cems-selection-time").textContent = start;
    byId("cems-selected-conc").textContent = display(row.concentration, 2);
    byId("cems-selected-mass").textContent = display(row.mass, 3);
    byId("cems-selected-quality").textContent = range.daily ? "有效小时 " + row.count + " / " + row.span :
      "有效分钟 " + row.minutes + " / 60";
    positionInput.value = state.selected;
    positionInput.setAttribute("aria-valuetext", start);
    for (const side of ["first", "second"]) {
      const key = state[side], meta = params.get(key);
      if (!meta) continue;
      byId("cems-parameter-" + side + "-value").textContent = display(row.values[key], meta.Decimals);
      byId("cems-parameter-" + side + "-unit").textContent = meta.Unit;
      const chart = root.querySelector('[data-chart="' + side + '"]');
      chart.setAttribute("aria-label", meta.Name + "趋势（" + meta.Unit + "）");
    }
    drawAll();
  }

  function drawAll() {
    for (const canvas of canvasList) {
      const key = canvas.dataset.chart;
      if (key === "overview") drawPlot(canvas, "concentration", { mini: true });
      else if (key === "mass" && emission) drawPlot(canvas, "mass", { bars: true, color: "blue", time: true });
      else if (key === "concentration") drawPlot(canvas, key, { time: !emission });
      else if (params.has(state[key])) drawPlot(canvas, state[key], { color: key === "second" ? "amber" : "flow", time: true, parameter: true });
    }
  }

  function render(payload, syncDates, previousTime) {
    range = payload.report;
    data = range.series;
    bounds = payload.calendar;
    emission = payload.emission;
    const retained = data.findIndex(row => row.time === previousTime);
    state.selected = retained >= 0 ? retained : data.findLastIndex(row => row.concentration !== null);
    if (state.selected < 0) state.selected = Math.max(0, data.length - 1);
    params = new Map(payload.parameters.map(param => [param.Field, param]));
    const keys = [...params.keys()];
    if (!params.has(state.first)) state.first = keys[0];
    if (!params.has(state.second)) state.second = keys.find(key => key !== state.first);
    paramInputs.forEach((input, index) => {
      input.replaceChildren(...keys.map(key => new Option(params.get(key).Name, key)));
      input.value = index === 0 ? state.first : state.second;
      input.closest(".cems-parameter").hidden = index >= keys.length;
    });
    root.querySelector(".cems-other").hidden = keys.length === 0;
    root.querySelector(".cems-emissions").hidden = !emission;
    byId("cems-mass-summary").hidden = !emission;
    byId("cems-mass-readout").hidden = !emission;
    byId("cems-history-site").textContent = payload.siteName;
    byId("cems-mean-label").textContent = payload.concentration.name + "平均浓度";
    byId("cems-concentration-title").textContent = payload.concentration.name + "浓度";
    byId("cems-emissions-title").textContent = payload.concentration.name + "排放量";
    byId("cems-selected-name").textContent = payload.concentration.name;
    for (const unit of root.querySelectorAll(".cems-concentration-unit")) unit.textContent = payload.concentration.unit;
    periodButtons.forEach(button => button.setAttribute("aria-pressed", !state.custom && +button.dataset.period === state.period));
    if (syncDates && bounds.first) {
      const startDate = dayString(range.start), endDate = dayString(range.end - 1);
      setPickerDate(startInput, startDate < bounds.first ? bounds.first : startDate > bounds.last ? bounds.last : startDate);
      setPickerDate(endInput, endDate < bounds.first ? bounds.first : endDate > bounds.last ? bounds.last : endDate);
      rangeError.hidden = true;
    }
    startInput.disabled = endInput.disabled = byId("cems-history-query").disabled = !bounds.first;
    basisInput.parentElement.hidden = !payload.basis;
    basisInput.value = state.basis;
    positionInput.max = Math.max(0, data.length - 1);
    positionInput.disabled = data.length < 2;
    positionInput.style.setProperty("--cems-time-count", Math.max(1, data.length));
    byId("cems-history-dates").textContent = fullDate.format(range.start) + " — " + fullDate.format(range.end) + " · 北京时间";
    byId("cems-mean").textContent = display(range.mean, 2);
    byId("cems-total").textContent = display(range.total, 3);
    byId("cems-coverage").textContent = display(range.validHours, 0);
    byId("cems-hours-total").textContent = "/ " + range.hours + " 小时";
    root.querySelector(".cems-concentration .cems-grain").textContent = range.daily ? "日均值" : "小时均值";
    root.querySelector(".cems-emissions .cems-grain").textContent = range.daily ? "每日" : "每小时";
    updateSelection();
  }

  async function loadReport(next, syncDates = true) {
    controller?.abort();
    const request = new AbortController();
    controller = request;
    const timeout = setTimeout(() => request.abort(), 30000);
    const previousTime = syncDates ? null : data[state.selected]?.time;
    const query = new URLSearchParams({ basis: next.basis, ...(next.custom ?? { period: String(next.period) }) });
    if (dateTrigger) closeCalendar();
    status.textContent = "正在查询历史数据…";
    status.hidden = false;
    rangeError.hidden = true;
    try {
      const response = await fetch("/api/history?" + query, { cache: "no-store", signal: request.signal });
      const payload = await response.json();
      if (!response.ok) throw new Error(payload.error || "历史数据查询失败");
      if (controller !== request) return false;
      state.period = next.period;
      state.custom = next.custom;
      state.basis = payload.basis || "standard";
      render(payload, syncDates, previousTime);
      status.textContent = "所选范围内没有有效小时数据。";
      status.hidden = range.validHours > 0;
      return true;
    } catch (error) {
      if (controller !== request) return false;
      basisInput.value = state.basis;
      status.textContent = error.name === "AbortError" ? "查询超时，请重试。" : error.message;
      return false;
    } finally {
      clearTimeout(timeout);
      if (controller === request) controller = null;
    }
  }
  function announce() {
    byId("cems-history-announcement").textContent = byId("cems-selection-time").textContent +
      "，浓度 " + byId("cems-selected-conc").textContent + "，排放量 " + byId("cems-selected-mass").textContent;
  }
  function setPickerDate(button, value) {
    button.value = value;
    button.textContent = value;
    button.setAttribute("aria-label", (button === startInput ? "开始日期 " : "结束日期 ") + value);
  }
  const monthStart = value => parseDay(value.slice(0, 7) + "-01");
  function shiftMonth(time, amount) {
    const local = new Date(time + 8 * hour);
    return Date.UTC(local.getUTCFullYear(), local.getUTCMonth() + amount, 1) - 8 * hour;
  }
  function closeCalendar(restoreFocus = false) {
    calendar.hidden = true;
    dateTrigger.setAttribute("aria-expanded", "false");
    if (restoreFocus) dateTrigger.focus({ preventScroll: true });
    dateTrigger = null;
  }
  async function renderMonth(focusDay = false) {
    const current = visibleMonth, basis = state.basis;
    const local = new Date(current + 8 * hour);
    byId("cems-month").textContent = local.getUTCFullYear() + " 年 " + (local.getUTCMonth() + 1) + " 月";
    const startOffset = (local.getUTCDay() + 6) % 7;
    const next = shiftMonth(current, 1);
    previousMonth.disabled = current <= monthStart(bounds.first);
    nextMonth.disabled = current >= monthStart(bounds.last);
    calendarDays.replaceChildren();
    const hint = calendar.querySelector(".cems-calendar-hint");
    hint.textContent = "正在查询可选日期…";
    const query = new URLSearchParams({ month: dayString(current).slice(0, 7), basis }).toString();
    let valid;
    try {
      const cached = calendarCache.get(query);
      if (cached && Date.now() - cached.time < 60000) valid = cached.valid;
      else {
        const response = await fetch("/api/history/dates?" + query, { cache: "no-store", signal: AbortSignal.timeout(8000) });
        if (!response.ok) throw new Error("Date query failed");
        valid = new Set((await response.json()).dates);
        calendarCache.set(query, { time: Date.now(), valid });
      }
    } catch {
      if (dateTrigger && visibleMonth === current && state.basis === basis) hint.textContent = "日期读取失败，请重新打开日历。";
      return;
    }
    if (!dateTrigger || visibleMonth !== current || state.basis !== basis) return;
    calendarDays.replaceChildren();
    hint.textContent = "灰色日期无有效记录";
    for (let i = 0; i < startOffset; i++) calendarDays.append(document.createElement("span"));
    for (let time = current, number = 1; time < next; time += 24 * hour, number++) {
      const value = dayString(time);
      const button = document.createElement("button");
      button.type = "button";
      button.className = "cursor-interaction";
      button.dataset.date = value;
      button.textContent = number;
      button.disabled = !valid.has(value);
      button.setAttribute("aria-label", value + (button.disabled ? "，无有效记录" : ""));
      button.setAttribute("aria-pressed", value === dateTrigger.value);
      calendarDays.append(button);
    }
    if (focusDay) (calendarDays.querySelector('[aria-pressed="true"]:not(:disabled)') ??
      calendarDays.querySelector("button:not(:disabled)"))?.focus({ preventScroll: true });
  }
  function applyDates() {
    const start = startInput.value, end = endInput.value;
    if (!(parseDay(start) <= parseDay(end))) {
      rangeError.textContent = "请选择有有效记录的起止日期，开始日期应早于或等于结束日期。";
      rangeError.hidden = false;
      return;
    }
    void loadReport({ ...state, custom: { start, end } });
  }
  function chooseFromChart(event, canvas, commit) {
    const box = geometry.get(canvas);
    if (!box || !box.step) return;
    const local = event.clientX - canvas.getBoundingClientRect().left;
    const index = Math.max(0, Math.min(data.length - 1, Math.floor((local - box.left) / box.step)));
    if (index !== state.selected) { state.selected = index; updateSelection(); }
    if (commit) announce();
  }

  updatePalette();
  for (const button of periodButtons) button.addEventListener("click", () => {
    void loadReport({ ...state, period: +button.dataset.period, custom: null });
  });
  byId("cems-history-query").addEventListener("click", applyDates);
  for (const button of [startInput, endInput]) {
    button.addEventListener("click", () => {
      if (!bounds.first) return;
      if (dateTrigger === button) { closeCalendar(); return; }
      if (dateTrigger) closeCalendar();
      dateTrigger = button;
      visibleMonth = monthStart(button.value);
      button.setAttribute("aria-expanded", "true");
      calendar.hidden = false;
      void renderMonth(true);
    });
  }
  previousMonth.addEventListener("click", () => { visibleMonth = shiftMonth(visibleMonth, -1); void renderMonth(); });
  nextMonth.addEventListener("click", () => { visibleMonth = shiftMonth(visibleMonth, 1); void renderMonth(); });
  calendarDays.addEventListener("click", event => {
    const selected = event.target.closest("button[data-date]");
    if (!selected || selected.disabled) return;
    setPickerDate(dateTrigger, selected.dataset.date);
    rangeError.hidden = true;
    closeCalendar(true);
  });
  document.addEventListener("click", event => {
    if (dateTrigger && !event.target.closest(".cems-range-picker")) closeCalendar();
  });
  calendar.addEventListener("keydown", event => {
    if (event.key === "Escape") { event.preventDefault(); closeCalendar(true); }
  });
  basisInput.addEventListener("change", async () => {
    const basis = basisInput.value;
    if (await loadReport({ ...state, basis }, false)) {
      try { sessionStorage.setItem(basisStorageKey, state.basis); }
      catch { /* The current page retains the active basis. */ }
      announce();
    }
  });
  paramInputs.forEach((input, index) => input.addEventListener("change", () => {
    state[index ? "second" : "first"] = input.value;
    updateSelection();
  }));
  positionInput.addEventListener("input", () => { state.selected = +positionInput.value; updateSelection(); });
  positionInput.addEventListener("change", announce);
  for (const canvas of canvasList.filter(canvas => canvas.dataset.chart !== "overview")) {
    canvas.addEventListener("pointermove", event => { if (event.pointerType !== "touch") chooseFromChart(event, canvas, false); });
    canvas.addEventListener("click", event => chooseFromChart(event, canvas, true));
  }
  const resize = new ResizeObserver(drawAll);
  canvasList.forEach(canvas => resize.observe(canvas));
  matchMedia("(prefers-color-scheme: dark)").addEventListener("change", () => { updatePalette(); drawAll(); });
  void loadReport({ ...state });
  void refreshHeader();
})();
