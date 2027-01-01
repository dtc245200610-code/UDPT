(() => {
  const state = {
    sensors: new Map(),
    alerts: [],
    selectedHistorySensorId: null,
    lastHistoryData: null,
    hubConnection: null
  };

  const els = {
    signalrStatus: document.getElementById("signalrStatus"),
    serviceHealthBar: document.getElementById("serviceHealthBar"),
    refreshAllBtn: document.getElementById("refreshAllBtn"),
    toastBanner: document.getElementById("toastBanner"),
    kpiTotalSensors: document.getElementById("kpiTotalSensors"),
    kpiActiveAlerts: document.getElementById("kpiActiveAlerts"),
    kpiTotalReadings: document.getElementById("kpiTotalReadings"),
    kpiAuditAlerts: document.getElementById("kpiAuditAlerts"),
    kpiLastUpdated: document.getElementById("kpiLastUpdated"),
    sensorsGrid: document.getElementById("sensorsGrid"),
    alertsFeed: document.getElementById("alertsFeed"),
    auditStatusHint: document.getElementById("auditStatusHint"),
    auditSummaryGrid: document.getElementById("auditSummaryGrid"),
    createSensorForm: document.getElementById("createSensorForm"),
    manualReadingForm: document.getElementById("manualReadingForm"),
    manualSensorSelect: document.getElementById("manualSensorSelect"),
    manualReadingValue: document.getElementById("manualReadingValue"),
    historyFilterForm: document.getElementById("historyFilterForm"),
    historySensorSelect: document.getElementById("historySensorSelect"),
    historyFrom: document.getElementById("historyFrom"),
    historyTo: document.getElementById("historyTo"),
    historyStatus: document.getElementById("historyStatus"),
    historyMeta: document.getElementById("historyMeta"),
    sensorStatsBar: document.getElementById("sensorStatsBar"),
    historyChartContainer: document.getElementById("historyChartContainer"),
    historyTableBody: document.getElementById("historyTableBody"),
    exportCsvBtn: document.getElementById("exportCsvBtn")
  };

  function escapeHtml(value) {
    return String(value ?? "")
      .replace(/&/g, "&amp;")
      .replace(/</g, "&lt;")
      .replace(/>/g, "&gt;")
      .replace(/"/g, "&quot;")
      .replace(/'/g, "&#39;");
  }

  function formatTime(iso) {
    if (!iso) return "--";
    const d = new Date(iso);
    return Number.isNaN(d.getTime()) ? "--" : d.toLocaleString("vi-VN");
  }

  function formatShortTime(iso) {
    if (!iso) return "--:--:--";
    const d = new Date(iso);
    return Number.isNaN(d.getTime()) ? "--:--:--" : d.toLocaleTimeString("vi-VN");
  }

  function toLocalInputValue(date) {
    const pad = (n) => String(n).padStart(2, "0");
    return `${date.getFullYear()}-${pad(date.getMonth() + 1)}-${pad(date.getDate())}T${pad(date.getHours())}:${pad(date.getMinutes())}`;
  }

  let toastTimer = null;
  function showToast(message) {
    els.toastBanner.textContent = message;
    els.toastBanner.classList.remove("hidden");
    clearTimeout(toastTimer);
    toastTimer = setTimeout(() => els.toastBanner.classList.add("hidden"), 6000);
  }

  function setSignalRStatus(cssClass, text) {
    els.signalrStatus.className = `status-pill ${cssClass}`;
    els.signalrStatus.textContent = text;
  }

  async function apiFetch(url, options = {}) {
    const res = await fetch(url, options);
    const text = await res.text();
    let json = null;
    try {
      json = text ? JSON.parse(text) : null;
    } catch {
      json = null;
    }
    if (!res.ok) {
      throw new Error(json?.error || `HTTP ${res.status}`);
    }
    return json;
  }

  function updateKpis() {
    const sensors = Array.from(state.sensors.values());
    const activeAlerts = sensors.filter((s) => s.latestReading?.isAlert).length;
    els.kpiTotalSensors.textContent = String(sensors.length);
    els.kpiActiveAlerts.textContent = String(activeAlerts);
  }

  function renderAuditSummary(summary) {
    if (!summary) {
      els.auditStatusHint.textContent = "AuditService tạm thời không khả dụng (hệ thống chính vẫn hoạt động bình thường)";
      els.auditSummaryGrid.innerHTML = '<p class="empty-state">Chưa kết nối được tới AuditService.</p>';
      return;
    }

    els.kpiAuditAlerts.textContent = String(summary.totalAlertsRecorded ?? 0);
    els.auditStatusHint.textContent = summary.lastAlertAt
      ? `AuditService đang hoạt động • Ghi nhận gần nhất: ${formatTime(summary.lastAlertAt)}`
      : "AuditService đang hoạt động • Chưa có cảnh báo vượt ngưỡng";

    const items = summary.alertsBySensor || [];
    if (items.length === 0) {
      els.auditSummaryGrid.innerHTML = '<p class="empty-state">Chưa có cảnh báo nào được ghi trong Audit log.</p>';
      return;
    }

    els.auditSummaryGrid.innerHTML = items
      .map((item) => `
        <article class="audit-card">
          <div class="sensor-title">${escapeHtml(item.sensorName)}</div>
          <div class="sensor-meta">${escapeHtml(item.sensorId)}</div>
          <strong>${item.alertCount} lần vượt ngưỡng</strong>
          <div class="sensor-meta">Lần cuối: ${item.lastValue} (ngưỡng ${item.lastThreshold}) • ${formatShortTime(item.lastAlertAt)}</div>
        </article>
      `)
      .join("");
  }

  function renderSensorStats(stats) {
    if (!stats || stats.totalReadings === 0) {
      els.sensorStatsBar.classList.add("hidden");
      els.sensorStatsBar.innerHTML = "";
      return;
    }

    els.sensorStatsBar.classList.remove("hidden");
    els.sensorStatsBar.innerHTML = `
      <div class="stat-chip"><span>Tổng mẫu</span><strong>${stats.totalReadings}</strong></div>
      <div class="stat-chip"><span>Bình thường</span><strong>${stats.normalCount}</strong></div>
      <div class="stat-chip"><span>Vượt ngưỡng</span><strong>${stats.alertCount} (${stats.alertRatePercent}%)</strong></div>
      <div class="stat-chip"><span>Thấp nhất</span><strong>${stats.minValue ?? "--"} ${escapeHtml(stats.unit)}</strong></div>
      <div class="stat-chip"><span>Trung bình</span><strong>${stats.averageValue ?? "--"} ${escapeHtml(stats.unit)}</strong></div>
      <div class="stat-chip"><span>Cao nhất</span><strong>${stats.maxValue ?? "--"} ${escapeHtml(stats.unit)}</strong></div>
    `;
  }

  function syncSensorSelectors() {
    const sensors = Array.from(state.sensors.values());
    const prevManual = els.manualSensorSelect.value;
    const prevHistory = state.selectedHistorySensorId || els.historySensorSelect.value;

    const optionsHtml = sensors
      .map((s) => `<option value="${escapeHtml(s.id)}">${escapeHtml(s.name)} (${escapeHtml(s.id)})</option>`)
      .join("");

    els.manualSensorSelect.innerHTML = optionsHtml || '<option value="">Chưa có cảm biến</option>';
    els.historySensorSelect.innerHTML = optionsHtml || '<option value="">Chưa có cảm biến</option>';

    if (prevManual && state.sensors.has(prevManual)) {
      els.manualSensorSelect.value = prevManual;
    }
    if (prevHistory && state.sensors.has(prevHistory)) {
      els.historySensorSelect.value = prevHistory;
      state.selectedHistorySensorId = prevHistory;
    } else if (sensors.length > 0) {
      state.selectedHistorySensorId = sensors[0].id;
      els.historySensorSelect.value = sensors[0].id;
    }
  }

  function renderSensors() {
    const sensors = Array.from(state.sensors.values());
    if (sensors.length === 0) {
      els.sensorsGrid.innerHTML = '<p class="empty-state">Chưa có cảm biến nào được đăng ký.</p>';
      updateKpis();
      return;
    }

    els.sensorsGrid.innerHTML = sensors
      .map((s) => {
        const latest = s.latestReading;
        const isAlert = Boolean(latest?.isAlert);
        const badgeClass = !latest ? "badge-pending" : isAlert ? "badge-alert" : "badge-normal";
        const badgeLabel = !latest ? "Chờ dữ liệu" : isAlert ? "Cảnh báo" : "Bình thường";
        const readingText = latest ? `${latest.value} ${escapeHtml(s.unit)}` : `-- ${escapeHtml(s.unit)}`;

        return `
          <article class="sensor-card ${isAlert ? "is-alert" : ""}" data-sensor-id="${escapeHtml(s.id)}">
            <div class="sensor-card-top">
              <div>
                <div class="sensor-title">${escapeHtml(s.name)}</div>
                <div class="sensor-meta">${escapeHtml(s.id)} • ${escapeHtml(s.type)} • ${escapeHtml(s.location)}</div>
              </div>
              <span class="badge ${badgeClass}">${badgeLabel}</span>
            </div>
            <div class="sensor-reading-value">${readingText}</div>
            <div class="sensor-details">
              <span>Ngưỡng: <strong>${s.alertThreshold} ${escapeHtml(s.unit)}</strong></span>
              <span>${latest ? formatShortTime(latest.measuredAt) : "Chưa đo"}</span>
            </div>
            <div class="sensor-actions">
              <button type="button" class="btn btn-danger-outline btn-sm" data-action="spike" data-id="${escapeHtml(s.id)}">Test vượt ngưỡng</button>
              <button type="button" class="btn btn-secondary btn-sm" data-action="threshold" data-id="${escapeHtml(s.id)}">Sửa ngưỡng</button>
              <button type="button" class="btn btn-secondary btn-sm" data-action="history" data-id="${escapeHtml(s.id)}">Lịch sử</button>
            </div>
          </article>
        `;
      })
      .join("");

    updateKpis();
  }

  function renderAlerts() {
    if (state.alerts.length === 0) {
      els.alertsFeed.innerHTML = '<p class="empty-state">Chưa có cảnh báo vượt ngưỡng.</p>';
      updateKpis();
      return;
    }

    els.alertsFeed.innerHTML = state.alerts
      .slice(0, 40)
      .map((a) => `
        <div class="alert-item">
          <div class="alert-item-head">
            <span>${escapeHtml(a.sensorName)} (${escapeHtml(a.sensorId)})</span>
            <span>${formatShortTime(a.measuredAt)}</span>
          </div>
          <div class="alert-item-msg">${escapeHtml(a.message)}</div>
          <div class="alert-item-meta">
            Giá trị: ${a.value} ${escapeHtml(a.unit)} | Ngưỡng: ${a.alertThreshold} ${escapeHtml(a.unit)} | CorrID: ${escapeHtml(a.correlationId)}
          </div>
        </div>
      `)
      .join("");

    updateKpis();
  }

  function renderHistoryChart(readings, threshold, unit) {
    if (!readings || readings.length === 0) {
      els.historyChartContainer.innerHTML = '<p class="empty-state">Không có điểm dữ liệu để vẽ biểu đồ.</p>';
      return;
    }

    // Reverse to chronological order (left -> right)
    const points = [...readings].reverse();
    const width = 820;
    const height = 180;
    const padL = 48;
    const padR = 20;
    const padT = 18;
    const padB = 28;
    const plotW = width - padL - padR;
    const plotH = height - padT - padB;

    const values = points.map((p) => p.value);
    if (Number.isFinite(threshold)) values.push(threshold);

    let minY = Math.min(...values);
    let maxY = Math.max(...values);
    if (minY === maxY) {
      minY -= 1;
      maxY += 1;
    } else {
      const margin = (maxY - minY) * 0.12;
      minY -= margin;
      maxY += margin;
    }

    const xAt = (idx) => (points.length === 1 ? padL + plotW / 2 : padL + (idx / (points.length - 1)) * plotW);
    const yAt = (val) => padT + ((maxY - val) / (maxY - minY)) * plotH;

    const polyline = points.map((p, idx) => `${xAt(idx).toFixed(1)},${yAt(p.value).toFixed(1)}`).join(" ");
    const thresholdY = yAt(threshold).toFixed(1);

    const circles = points
      .map((p, idx) => {
        const cx = xAt(idx).toFixed(1);
        const cy = yAt(p.value).toFixed(1);
        const color = p.isAlert ? "#ef4444" : "#38bdf8";
        return `<circle cx="${cx}" cy="${cy}" r="4" fill="${color}"><title>${escapeHtml(formatTime(p.measuredAt))}: ${p.value} ${escapeHtml(unit)} (${escapeHtml(p.alertStatus)})</title></circle>`;
      })
      .join("");

    els.historyChartContainer.innerHTML = `
      <svg viewBox="0 0 ${width} ${height}" width="100%" height="${height}" aria-label="Biểu đồ lịch sử cảm biến">
        <line x1="${padL}" y1="${padT}" x2="${padL}" y2="${height - padB}" stroke="#334155" stroke-width="1" />
        <line x1="${padL}" y1="${height - padB}" x2="${width - padR}" y2="${height - padB}" stroke="#334155" stroke-width="1" />
        <line x1="${padL}" y1="${thresholdY}" x2="${width - padR}" y2="${thresholdY}" stroke="#ef4444" stroke-width="1.5" stroke-dasharray="6 4" />
        <text x="${padL + 6}" y="${Math.max(12, Number(thresholdY) - 5)}" fill="#fca5a5" font-size="11">Ngưỡng: ${threshold} ${escapeHtml(unit)}</text>
        <text x="4" y="${padT + 8}" fill="#94a3b8" font-size="11">${maxY.toFixed(1)}</text>
        <text x="4" y="${height - padB}" fill="#94a3b8" font-size="11">${minY.toFixed(1)}</text>
        <polyline fill="none" stroke="#38bdf8" stroke-width="2" points="${polyline}" />
        ${circles}
        <text x="${padL}" y="${height - 6}" fill="#94a3b8" font-size="11">${escapeHtml(formatShortTime(points[0].measuredAt))}</text>
        <text x="${width - padR - 55}" y="${height - 6}" fill="#94a3b8" font-size="11">${escapeHtml(formatShortTime(points[points.length - 1].measuredAt))}</text>
      </svg>
    `;
  }

  async function loadHistory() {
    const sensorId = els.historySensorSelect.value;
    if (!sensorId) {
      els.historyTableBody.innerHTML = '<tr><td colspan="5" class="empty-state">Chưa có cảm biến.</td></tr>';
      return;
    }

    state.selectedHistorySensorId = sensorId;
    const params = new URLSearchParams({ limit: "60" });
    if (els.historyFrom.value) {
      params.set("from", new Date(els.historyFrom.value).toISOString());
    }
    if (els.historyTo.value) {
      params.set("to", new Date(els.historyTo.value).toISOString());
    }
    if (els.historyStatus.value) {
      params.set("status", els.historyStatus.value);
    }

    try {
      const rangeParams = new URLSearchParams();
      if (els.historyFrom.value) rangeParams.set("from", new Date(els.historyFrom.value).toISOString());
      if (els.historyTo.value) rangeParams.set("to", new Date(els.historyTo.value).toISOString());
      const statsQuery = rangeParams.toString() ? `?${rangeParams.toString()}` : "";

      const [data, stats] = await Promise.all([
        apiFetch(`/api/sensors/${encodeURIComponent(sensorId)}/readings?${params.toString()}`),
        apiFetch(`/api/sensors/${encodeURIComponent(sensorId)}/stats${statsQuery}`).catch(() => null)
      ]);

      state.lastHistoryData = data;
      renderSensorStats(stats);
      els.historyMeta.textContent =
        `Cảm biến: ${data.sensorName} (${data.sensorId}) • Tổng bản ghi khớp điều kiện: ${data.totalCount} (hiển thị ${data.readings.length} bản ghi mới nhất)`;

      const sensor = state.sensors.get(sensorId);
      const threshold = data.readings[0]?.alertThreshold ?? sensor?.alertThreshold ?? 0;
      renderHistoryChart(data.readings, threshold, data.unit);

      if (data.readings.length === 0) {
        els.historyTableBody.innerHTML = '<tr><td colspan="5" class="empty-state">Không có dữ liệu trong khoảng thời gian đã chọn.</td></tr>';
        return;
      }

      els.historyTableBody.innerHTML = data.readings
        .map((r) => `
          <tr>
            <td>${escapeHtml(formatTime(r.measuredAt))}</td>
            <td><strong>${r.value} ${escapeHtml(r.unit)}</strong></td>
            <td>${r.alertThreshold} ${escapeHtml(r.unit)}</td>
            <td><span class="badge ${r.isAlert ? "badge-alert" : "badge-normal"}">${escapeHtml(r.alertStatus)}</span></td>
            <td><code>${escapeHtml(r.correlationId)}</code></td>
          </tr>
        `)
        .join("");
    } catch (err) {
      els.historyMeta.textContent = `Lỗi tra cứu: ${err.message}`;
    }
  }

  function renderSystemHealth(health) {
    if (!health) {
      els.serviceHealthBar.innerHTML = '<span class="health-chip down">Không kiểm tra được trạng thái các service</span>';
      return;
    }

    const sensorApi = health.sensorApi || {};
    const notif = health.notificationService || {};
    const audit = health.auditService || {};
    const rabbitOk = sensorApi.rabbitMq === "Connected" || notif.rabbitMq === "Connected";

    const chips = [
      { label: "SensorApi", ok: sensorApi.reachable, warn: sensorApi.reachable && sensorApi.status === "Degraded", text: sensorApi.status || "Unavailable" },
      { label: "PostgreSQL", ok: sensorApi.database === "Connected", warn: false, text: sensorApi.database || "Unknown" },
      { label: "RabbitMQ", ok: rabbitOk, warn: false, text: rabbitOk ? "Connected" : "Reconnecting/Down" },
      { label: "NotificationService", ok: notif.reachable, warn: notif.reachable && notif.status === "Degraded", text: notif.status || "Unavailable" },
      { label: "AuditService", ok: audit.reachable, warn: audit.reachable && audit.status === "Degraded", text: audit.status || "Unavailable" }
    ];

    els.serviceHealthBar.innerHTML = chips
      .map((c) => {
        const cls = c.warn ? "warn" : c.ok ? "ok" : "down";
        return `<span class="health-chip ${cls}">${escapeHtml(c.label)}: <strong>${escapeHtml(c.text)}</strong></span>`;
      })
      .join("");
  }

  async function loadStatsAndAudit() {
    const [overview, auditSummary, systemHealth] = await Promise.all([
      apiFetch("/api/stats/overview").catch(() => null),
      apiFetch("/api/audit/summary").catch(() => null),
      apiFetch("/api/system-health").catch(() => null)
    ]);

    if (overview) {
      els.kpiTotalReadings.textContent = String(overview.totalReadings ?? 0);
    }
    renderAuditSummary(auditSummary);
    renderSystemHealth(systemHealth);
  }

  async function loadInitialData() {
    try {
      const [sensors, alerts] = await Promise.all([
        apiFetch("/api/sensors"),
        apiFetch("/api/alerts?limit=40")
      ]);

      state.sensors.clear();
      sensors.forEach((s) => state.sensors.set(s.id, s));
      state.alerts = alerts || [];

      syncSensorSelectors();
      renderSensors();
      renderAlerts();
      await loadStatsAndAudit();
      if (state.selectedHistorySensorId) {
        await loadHistory();
      }
    } catch (err) {
      showToast(`Không thể tải dữ liệu từ Sensor API: ${err.message}`);
    }
  }

  async function connectSignalR() {
    if (typeof signalR === "undefined") {
      setSignalRStatus("status-disconnected", "Thiếu thư viện SignalR JS");
      return;
    }

    let hubUrl = "http://localhost:5002/hubs/alerts";
    try {
      const cfg = await apiFetch("/api/config");
      if (cfg?.notificationHubUrl) {
        hubUrl = cfg.notificationHubUrl;
      }
    } catch {
      // Fallback to default hubUrl.
    }

    const connection = new signalR.HubConnectionBuilder()
      .withUrl(hubUrl)
      .withAutomaticReconnect([0, 2000, 4000, 8000, 15000])
      .build();

    connection.on("ReadingUpdated", (reading) => {
      const existing = state.sensors.get(reading.sensorId);
      if (existing) {
        existing.latestReading = reading;
        existing.alertThreshold = reading.alertThreshold;
      } else {
        // New sensor registered externally: reload full list
        function toCsvCell(value) {
    let text = String(value ?? "");
    if (/^[=+\-@]/.test(text)) {
      text = `'${text}`;
    }
    return `"${text.replace(/"/g, '""')}"`;
  }

  els.exportCsvBtn.addEventListener("click", () => {
    const data = state.lastHistoryData;
    if (!data || !Array.isArray(data.readings) || data.readings.length === 0) {
      showToast("Chưa có dữ liệu lịch sử để xuất CSV.");
      return;
    }

    const header = ["ReadingId", "SensorId", "SensorName", "MeasuredAt", "Value", "Unit", "AlertThreshold", "AlertStatus", "CorrelationId"];
    const rows = data.readings.map((r) => [
      r.readingId,
      r.sensorId,
      r.sensorName,
      r.measuredAt,
      r.value,
      r.unit,
      r.alertThreshold,
      r.alertStatus,
      r.correlationId
    ]);

    const csvContent = "\uFEFF" + [header, ...rows].map((row) => row.map(toCsvCell).join(",")).join("\r\n");
    const blob = new Blob([csvContent], { type: "text/csv;charset=utf-8;" });
    const url = URL.createObjectURL(blob);
    const link = document.createElement("a");
    link.href = url;
    link.download = `${data.sensorId || "sensor"}-history.csv`;
    document.body.appendChild(link);
    link.click();
    document.body.removeChild(link);
    URL.revokeObjectURL(url);
  });

  loadInitialData();
        return;
      }

      els.kpiLastUpdated.textContent = formatShortTime(reading.measuredAt);
      const currentTotal = Number(els.kpiTotalReadings.textContent || 0);
      if (Number.isFinite(currentTotal)) {
        els.kpiTotalReadings.textContent = String(currentTotal + 1);
      }
      renderSensors();

      if (state.selectedHistorySensorId === reading.sensorId && !els.historyTo.value) {
        loadHistory();
      }
    });

    connection.on("AlertTriggered", (alert) => {
      state.alerts.unshift(alert);
      if (state.alerts.length > 60) {
        state.alerts.length = 60;
      }
      renderAlerts();
      showToast(alert.message);
      setTimeout(loadStatsAndAudit, 500);
    });

    connection.onreconnecting(() => {
      setSignalRStatus("status-connecting", "Đang kết nối lại SignalR...");
    });

    connection.onreconnected(async () => {
      setSignalRStatus("status-connected", "Đã kết nối SignalR");
      await loadInitialData();
    });

    connection.onclose(() => {
      setSignalRStatus("status-disconnected", "Mất kết nối SignalR");
      setTimeout(() => startConnection(connection), 5000);
    });

    state.hubConnection = connection;
    await startConnection(connection);
  }

  async function startConnection(connection) {
    try {
      setSignalRStatus("status-connecting", "Đang kết nối SignalR...");
      await connection.start();
      setSignalRStatus("status-connected", "Đã kết nối SignalR");
    } catch {
      setSignalRStatus("status-disconnected", "Chờ Notification Service...");
      setTimeout(() => startConnection(connection), 4000);
    }
  }

  els.refreshAllBtn.addEventListener("click", loadInitialData);

  els.sensorsGrid.addEventListener("click", async (event) => {
    const btn = event.target.closest("button[data-action]");
    if (!btn) return;
    const sensorId = btn.dataset.id;
    const action = btn.dataset.action;
    const sensor = state.sensors.get(sensorId);
    if (!sensor) return;

    if (action === "history") {
      els.historySensorSelect.value = sensorId;
      await loadHistory();
      els.historyFilterForm.scrollIntoView({ behavior: "smooth", block: "start" });
    } else if (action === "spike") {
      const spikeValue = Number((sensor.alertThreshold + 5).toFixed(2));
      try {
        await apiFetch(`/api/sensors/${encodeURIComponent(sensorId)}/readings`, {
          method: "POST",
          headers: { "Content-Type": "application/json" },
          body: JSON.stringify({ value: spikeValue })
        });
      } catch (err) {
        showToast(`Lỗi gửi dữ liệu test: ${err.message}`);
      }
    } else if (action === "threshold") {
      const input = window.prompt(`Nhập ngưỡng cảnh báo mới cho ${sensor.name} (${sensor.unit}):`, String(sensor.alertThreshold));
      if (input === null) return;
      const parsed = Number(input);
      if (!Number.isFinite(parsed)) {
        showToast("Ngưỡng cảnh báo không hợp lệ.");
        return;
      }
      try {
        const updated = await apiFetch(`/api/sensors/${encodeURIComponent(sensorId)}/threshold`, {
          method: "PUT",
          headers: { "Content-Type": "application/json" },
          body: JSON.stringify({ alertThreshold: parsed })
        });
        state.sensors.set(updated.id, updated);
        renderSensors();
      } catch (err) {
        showToast(`Lỗi cập nhật ngưỡng: ${err.message}`);
      }
    }
  });

  els.createSensorForm.addEventListener("submit", async (event) => {
    event.preventDefault();
    const payload = {
      id: document.getElementById("newSensorId").value.trim() || null,
      name: document.getElementById("newSensorName").value.trim(),
      type: document.getElementById("newSensorType").value.trim() || "Generic",
      unit: document.getElementById("newSensorUnit").value.trim() || "unit",
      location: document.getElementById("newSensorLocation").value.trim() || "Unspecified",
      alertThreshold: Number(document.getElementById("newSensorThreshold").value)
    };

    try {
      await apiFetch("/api/sensors", {
        method: "POST",
        headers: { "Content-Type": "application/json" },
        body: JSON.stringify(payload)
      });
      document.getElementById("newSensorId").value = "";
      document.getElementById("newSensorName").value = "";
      await loadInitialData();
    } catch (err) {
      showToast(`Không thể đăng ký cảm biến: ${err.message}`);
    }
  });

  els.manualReadingForm.addEventListener("submit", async (event) => {
    event.preventDefault();
    const sensorId = els.manualSensorSelect.value;
    const value = Number(els.manualReadingValue.value);
    if (!sensorId || !Number.isFinite(value)) {
      showToast("Vui lòng chọn cảm biến và nhập giá trị hợp lệ.");
      return;
    }

    try {
      await apiFetch(`/api/sensors/${encodeURIComponent(sensorId)}/readings`, {
        method: "POST",
        headers: { "Content-Type": "application/json" },
        body: JSON.stringify({ value })
      });
      els.manualReadingValue.value = "";
    } catch (err) {
      showToast(`Lỗi gửi dữ liệu: ${err.message}`);
    }
  });

  els.historyFilterForm.addEventListener("submit", async (event) => {
    event.preventDefault();
    await loadHistory();
  });

  els.historyFilterForm.querySelectorAll("button[data-range]").forEach((btn) => {
    btn.addEventListener("click", async () => {
      const range = btn.dataset.range;
      const now = new Date();
      if (range === "all") {
        els.historyFrom.value = "";
        els.historyTo.value = "";
      } else {
        const minutes = range === "15m" ? 15 : 60;
        els.historyFrom.value = toLocalInputValue(new Date(now.getTime() - minutes * 60_000));
        els.historyTo.value = "";
      }
      await loadHistory();
    });
  });

  function toCsvCell(value) {
    let text = String(value ?? "");
    if (/^[=+\-@]/.test(text)) {
      text = `'${text}`;
    }
    return `"${text.replace(/"/g, '""')}"`;
  }

  els.exportCsvBtn.addEventListener("click", () => {
    const data = state.lastHistoryData;
    if (!data || !Array.isArray(data.readings) || data.readings.length === 0) {
      showToast("Chưa có dữ liệu lịch sử để xuất CSV.");
      return;
    }

    const header = ["ReadingId", "SensorId", "SensorName", "MeasuredAt", "Value", "Unit", "AlertThreshold", "AlertStatus", "CorrelationId"];
    const rows = data.readings.map((r) => [
      r.readingId,
      r.sensorId,
      r.sensorName,
      r.measuredAt,
      r.value,
      r.unit,
      r.alertThreshold,
      r.alertStatus,
      r.correlationId
    ]);

    const csvContent = "\uFEFF" + [header, ...rows].map((row) => row.map(toCsvCell).join(",")).join("\r\n");
    const blob = new Blob([csvContent], { type: "text/csv;charset=utf-8;" });
    const url = URL.createObjectURL(blob);
    const link = document.createElement("a");
    link.href = url;
    link.download = `${data.sensorId || "sensor"}-history.csv`;
    document.body.appendChild(link);
    link.click();
    document.body.removeChild(link);
    URL.revokeObjectURL(url);
  });

  loadInitialData();
  connectSignalR();
})();
