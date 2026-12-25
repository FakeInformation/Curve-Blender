(() => {
  "use strict";
  const $ = (id) => document.getElementById(id);
  const panel = $("lidarPanel");
  const fields = [...panel.querySelectorAll("[data-ld-field]")];
  const scan = $("ldScan"),
    output = $("ldOutput");
  const tr = (en, th) => (document.documentElement.lang === "th" ? th : en);
  const sleep = (ms) => new Promise((resolve) => setTimeout(resolve, ms));
  let state = null,
    pending = false,
    loading = false,
    dirty = false,
    draft = [],
    settingsSignature = "",
    portsSignature = "",
    layoutSignature = "",
    regionDisplay = 0,
    layoutError = "";
  const modes = [...panel.querySelectorAll('input[name="ld-output-mode"]')];

  function getLayout() {
    return (
      state?.layout || {
        mode: "extended",
        displays: [state?.display || 0],
        regions: [],
      }
    );
  }

  function independent() {
    return getLayout().mode === "independent";
  }

  function regionCorners() {
    return (
      (getLayout().regions || []).find((r) => r.display === regionDisplay)
        ?.corners || []
    );
  }

  function routesForTouch(t) {
    const l = getLayout(),
      { outputWidth: w } = state.settings;
    if (l.mode === "duplicate")
      return l.displays.map((display, i) => ({
        i,
        display,
        x: t.pixel.x,
        y: t.pixel.y,
      }));
    const i = Math.max(
      0,
      Math.min(l.displays.length - 1, Math.floor(t.pixel.x / w)),
    );
    return [{ i, display: l.displays[i], x: t.pixel.x - i * w, y: t.pixel.y }];
  }

  function renderLayout() {
    const l = getLayout(),
      available = state.displayCount || 1;
    const sig = JSON.stringify([
      l.mode,
      l.displays,
      available,
      document.documentElement.lang,
    ]);
    if (sig !== layoutSignature) {
      const previousRegion = regionDisplay;
      if (!l.displays.includes(regionDisplay)) regionDisplay = l.displays[0];
      if (previousRegion !== regionDisplay) {
        draft = [];
        $("ldCalMode").checked = false;
      }
      $("ldOutputCount").replaceChildren(
        ...Array.from(
          { length: available },
          (_, i) => new Option(String(i + 1), String(i + 1)),
        ),
      );
      $("ldDisplaySlots").replaceChildren(
        ...l.displays.map((display, i) => {
          const label = document.createElement("label"),
            title = document.createElement("span"),
            select = document.createElement("select");
          label.className = "ld-display-slot";
          title.textContent = tr("Position ", "ตำแหน่ง ") + (i + 1);
          select.className = "form-select";
          select.setAttribute("aria-label", title.textContent);
          for (let d = 0; d < available; d++) {
            const opt = new Option(tr("Display ", "จอ ") + (d + 1), String(d));
            opt.disabled = d !== display && l.displays.includes(d);
            select.add(opt);
          }
          select.value = String(display);
          select.onchange = () => {
            const ids = [...getLayout().displays];
            ids[i] = Number(select.value);
            changeLayout(getLayout().mode, ids);
          };
          label.append(title, select);
          return label;
        }),
      );
      $("ldRegionDisplay").replaceChildren(
        ...l.displays.map(
          (d) => new Option(tr("Display ", "จอ ") + (d + 1), String(d)),
        ),
      );
      layoutSignature = sig;
    }
    modes.forEach((el) => (el.checked = el.value === l.mode));
    $("ldOutputCount").value = String(l.displays.length);
    $("ldRegionDisplay").value = String(regionDisplay);
    $("ldRegionControls").hidden = !independent();
    $("ldRegionStatus").textContent =
      regionCorners().length === 4
        ? tr("Calibrated", "เทียบพิกัดแล้ว")
        : tr("Not calibrated", "ยังไม่ได้เทียบพิกัด");
    const hint = independent()
      ? tr(
          "Calibrate each display in the Calibration tab. The global ROI is not used.",
          "เทียบพิกัดแต่ละจอในแท็บ Calibration โหมดนี้ไม่ใช้ ROI รวม",
        )
      : "";
    $("ldLayoutHint").textContent = hint;
    $("ldLayoutHint").hidden = !hint;
    const err = layoutError || "";
    $("ldLayoutError").textContent = err;
    $("ldLayoutError").hidden = !err;
  }

  function changeLayout(mode, displays) {
    if (pending || dirty || !state) return;
    const old = getLayout();
    command("outputLayout", { layout: { mode, displays } }, () => {
      if (
        old.mode !== mode ||
        JSON.stringify(old.displays) !== JSON.stringify(displays)
      ) {
        draft = [];
        $("ldCalMode").checked = false;
      }
    });
  }

  let lastMessage = "",
    portDirty = false;

  let saveTimer,
    revision = 0,
    saveDue = false;

  function message(msg, isError = false) {
    if (isError) console.warn("[LiDAR]", msg);
  }

  async function request(url, data) {
    const controller = new AbortController(),
      timeout = setTimeout(() => controller.abort(), 6000);
    try {
      const res = await fetch(url, {
        cache: "no-store",
        signal: controller.signal,
        ...(data === undefined
          ? {}
          : {
              method: "POST",
              headers: { "Content-Type": "application/json" },
              body: JSON.stringify(data),
            }),
      });
      if (!res.ok) throw Error((await res.text()) || "HTTP " + res.status);
      return await res.json();
    } finally {
      clearTimeout(timeout);
    }
  }

  async function command(action, args = {}, after = null) {
    if (pending) return;
    pending = true;
    controls();
    message(tr("Sending command…", "กำลังส่งคำสั่ง…"));
    try {
      const { id } = await request("/api/lidar/command", { action, ...args });
      let reply = null;
      for (let n = 0; n < 40; n++) {
        reply = await request("/api/lidar/result?id=" + encodeURIComponent(id));
        if (reply.done) break;
        await sleep(150);
      }
      if (!reply?.done)
        throw Error(
          tr("Unity did not confirm the command.", "Unity ยังไม่ยืนยันคำสั่ง"),
        );
      if (!reply.ok) throw Error(reply.message);
      layoutError = "";
      if (after) after();
      await poll(true);
      message(tr("Command applied", "ใช้คำสั่งเรียบร้อย"));
    } catch (e) {
      message(e.message || String(e), true);
      if (
        [
          "outputLayout",
          "calibrateRegion",
          "resetRegion",
          "markerVisibility",
        ].includes(action)
      ) {
        layoutError = e.message || String(e);
        await poll(true);
        if (state) renderLayout();
      }
    } finally {
      pending = false;
      controls();
      if (saveDue) saveSettings();
    }
  }

  function syncInputs(s) {
    const signature = JSON.stringify(fields.map((el) => s[el.dataset.ldField]));
    if (signature === settingsSignature) return;
    for (const el of fields) {
      const value = s[el.dataset.ldField];
      if (el.type === "checkbox") el.checked = !!value;
      else if (typeof value === "number" && el.type === "number") {
        const step = Number(el.step);
        const digits =
          step > 0 ? Math.max(0, (String(step).split(".")[1] || "").length) : 6;
        el.value = Number(value.toFixed(digits));
      } else el.value = value;
    }
    settingsSignature = signature;
  }

  function controls() {
    const blocked = pending || !state;
    $("ldConnect").disabled = blocked || !state?.supported || !!state?.running;
    $("ldDisconnect").disabled = blocked || !state?.running;
    $("ldRefresh").disabled = blocked;
    $("ldCapture").disabled =
      blocked || !state?.hasFrames || state?.captureRemaining > 0;
    $("ldClearBg").disabled = blocked;
    $("ldCalApply").disabled = blocked || draft.length !== 4;
    $("ldUndo").disabled = pending || draft.length === 0;
    $("ldCalReset").disabled = blocked;
    $("ldMarkers").disabled = blocked;
    const locked = blocked || dirty || !!drag || state?.captureRemaining > 0;
    modes.forEach((el) => (el.disabled = locked));
    $("ldOutputCount").disabled = locked;
    $("ldDisplaySlots")
      .querySelectorAll("select")
      .forEach((el) => (el.disabled = locked));
    $("ldRegionDisplay").disabled = locked;
    $("ldPort").disabled = pending || !!state?.running;

    $("ldTestMode").disabled = blocked || state?.captureRemaining > 0;
  }

  async function poll(force = false) {
    if (loading || (!force && (panel.hidden || pending))) return;
    loading = true;
    try {
      const next = await request("/api/lidar/state");
      if (!next.settings) throw Error("LiDAR state unavailable");
      state = next;
      render();
    } catch (e) {
      state = null;
      $("ldDot").className = "ld-dot";
      $("ldStatus").textContent = tr(
        "LiDAR API offline",
        "ไม่ได้เชื่อมต่อ LiDAR API",
      );
      $("ldHz").textContent = "— Hz";
      ["ldRaw", "ldForeground", "ldClusters", "ldTouches"].forEach(
        (id) => ($(id).textContent = "—"),
      );
      $("ldContacts").replaceChildren();
      scan.getContext("2d").clearRect(0, 0, scan.width, scan.height);
      output.getContext("2d").clearRect(0, 0, output.width, output.height);
      message(
        tr(
          "Check Unity server and LiDAR scripts. ",
          "ตรวจสอบ Unity Server และสคริปต์ LiDAR: ",
        ) + (e.message || e),
        true,
      );
      controls();
    } finally {
      loading = false;
      if (saveDue) saveSettings();
    }
  }

  function render() {
    if (!state) return;
    const s = state.settings;
    if (!dirty) syncInputs(s);
    if (!$("ldPort").matches(":focus") && !portDirty)
      $("ldPort").value = s.port || "COM3";
    const p = JSON.stringify(state.ports || []);
    if (p !== portsSignature) {
      $("ldPorts").replaceChildren(
        ...(state.ports || []).map((v) => new Option(v, v)),
      );
      portsSignature = p;
    }
    renderLayout();
    $("ldMarkers").checked = !!state.showMarkers;
    $("ldDot").className =
      "ld-dot" + (state.hasFrames ? " live" : state.running ? " wait" : "");
    $("ldStatus").textContent = state.testing
      ? tr("Test point", "กำลังทดสอบจุด")
      : state.supported
        ? state.hasFrames
          ? tr("Scanning", "กำลังสแกน")
          : state.status
        : tr(
            "Windows only · simulation available",
            "รองรับเซนเซอร์บน Windows · ใช้ทดสอบจุดได้",
          );
    $("ldHz").textContent =
      (state.hasFrames ? Number(state.scanHz).toFixed(1) : "—") + " Hz";
    $("ldRaw").textContent = state.rawCount;
    $("ldForeground").textContent = state.foregroundCount;
    $("ldClusters").textContent =
      state.acceptedCount ??
      (state.clusters || []).filter((c) => c.accepted).length;
    $("ldTouches").textContent = (state.touches || []).length;
    $("ldResolution").textContent =
      (state.logicalWidth || s.outputWidth) + " × " + s.outputHeight;
    $("ldCaptureStatus").textContent =
      state.captureRemaining > 0
        ? tr("Capturing: ", "กำลังเก็บ: ") + state.captureRemaining
        : s.backgroundEnabled
          ? tr("Background enabled", "เปิดตัวกรองพื้นหลัง")
          : tr("Background disabled", "ปิดตัวกรองพื้นหลัง");
    const rows = (state.touches || []).flatMap((t) =>
      routesForTouch(t).map((route) => {
        const row = document.createElement("tr");
        for (const v of [
          t.id,
          route.display + 1,
          route.x.toFixed(1),
          route.y.toFixed(1),
        ]) {
          const td = document.createElement("td");
          td.textContent = v;
          row.append(td);
        }
        return row;
      }),
    );
    $("ldContacts").replaceChildren(...rows);
    if (state.error && state.error !== lastMessage) message(state.error, true);
    lastMessage = state.error;
    drawScan();
    drawOutput();
    renderCorners();
    controls();
  }

  // Sensor coordinates are mm; screen plot mirrors before applying view rotation.
  function plotTransform() {
    const s = previewSettings(),
      scale = Math.min(scan.width, scan.height) / (2 * s.viewRange);
    const angle = (s.plotRotation * Math.PI) / 180,
      cs = Math.cos(angle),
      sn = Math.sin(angle);
    const apply = (p) => {
      const x = s.mirrorPlotX ? -p.x : p.x,
        y = p.y;
      return {
        x: scan.width / 2 + (x * cs - y * sn) * scale,
        y: scan.height / 2 - (x * sn + y * cs) * scale,
      };
    };
    const inverse = (p) => {
      const x = (p.x - scan.width / 2) / scale,
        y = (scan.height / 2 - p.y) / scale;
      const xx = x * cs + y * sn,
        yy = -x * sn + y * cs;
      return { x: s.mirrorPlotX ? -xx : xx, y: yy };
    };
    return { apply, inverse };
  }

  function grid(ctx, w, h) {
    ctx.fillStyle = "#15191e";
    ctx.fillRect(0, 0, w, h);
    ctx.strokeStyle = "#303841";
    ctx.lineWidth = 1;
    ctx.beginPath();
    for (let i = 1; i < 8; i++) {
      ctx.moveTo((i * w) / 8, 0);
      ctx.lineTo((i * w) / 8, h);
    }
    for (let i = 1; i < 6; i++) {
      ctx.moveTo(0, (i * h) / 6);
      ctx.lineTo(w, (i * h) / 6);
    }
    ctx.stroke();
  }

  function poly(ctx, pts, color, close = true) {
    if (!pts.length) return;
    ctx.strokeStyle = color;
    ctx.lineWidth = 2;
    ctx.beginPath();
    pts.forEach((p, i) => (i ? ctx.lineTo(p.x, p.y) : ctx.moveTo(p.x, p.y)));
    if (close) ctx.closePath();
    ctx.stroke();
  }

  function circle(ctx, p, radius, color, fill = false) {
    ctx.beginPath();
    ctx.arc(p.x, p.y, radius, 0, Math.PI * 2);
    ctx.lineWidth = 2;
    if (fill) {
      ctx.fillStyle = color;
      ctx.fill();
    } else {
      ctx.strokeStyle = color;
      ctx.stroke();
    }
  }

  function drawScan() {
    if (!state) return;
    const ctx = scan.getContext("2d"),
      { apply } = plotTransform();
    grid(ctx, scan.width, scan.height);
    for (const [points, color, size] of [
      [state.raw, "#becfd7", 2],
      [state.foreground, "#56d8c1", 3],
    ]) {
      ctx.fillStyle = color;
      for (const p of points || []) {
        const q = apply(p);
        ctx.fillRect(q.x - size / 2, q.y - size / 2, size, size);
      }
    }
    const roi = roiCorners(previewSettings()).map(apply);
    if (!independent()) poly(ctx, roi, "#56d8c1");
    else
      for (const region of getLayout().regions || []) {
        if (
          !getLayout().displays.includes(region.display) ||
          region.corners?.length !== 4
        )
          continue;
        const pts = region.corners.map(apply);
        poly(
          ctx,
          pts,
          region.display === regionDisplay ? "#ffc46a" : "#56d8c1",
        );
        ctx.fillStyle = "#56d8c1";
        ctx.font = "12px sans-serif";
        ctx.fillText(
          tr("Display ", "จอ ") + (region.display + 1),
          pts[0].x + 3,
          pts[0].y - 12,
        );
      }
    if (!independent() && !$("ldCalMode").checked) {
      const r = scan.getBoundingClientRect(),
        w = (8 * scan.width) / (r.width || scan.width),
        h = (8 * scan.height) / (r.height || scan.height);
      ctx.fillStyle = "#56d8c1";
      for (const q of roi) ctx.fillRect(q.x - w / 2, q.y - h / 2, w, h);
    }
    for (const c of state.clusters || [])
      circle(ctx, apply(c.center), 8, c.accepted ? "#46eb6e" : "#ff5067");
    circle(ctx, apply({ x: 0, y: 0 }), 5, "#ffc46a", true);
    const corners = $("ldCalMode").checked
      ? draft
      : independent()
        ? regionCorners()
        : state.settings.corners || [];
    poly(ctx, corners.map(apply), "#ffc46a", corners.length === 4);
    corners.forEach((p, i) => {
      const q = apply(p);
      circle(ctx, q, 7, "#ffc46a");
      ctx.fillStyle = "#ffc46a";
      ctx.font = "12px sans-serif";
      ctx.fillText(["TL", "TR", "BR", "BL"][i], q.x + 10, q.y - 5);
    });
  }

  function outputRect() {
    const s = state.settings,
      count = getLayout().displays.length;
    const scale = Math.min(
      output.width / (s.outputWidth * count),
      output.height / s.outputHeight,
    );
    const w = s.outputWidth * count * scale,
      h = s.outputHeight * scale;
    return {
      x: (output.width - w) / 2,
      y: (output.height - h) / 2,
      w,
      h,
      scale,
      tileW: s.outputWidth * scale,
    };
  }

  function drawOutput() {
    if (!state) return;
    const l = getLayout(),
      s = state.settings;
    const height = Math.max(
      130,
      Math.min(
        720,
        Math.round(
          (output.width * s.outputHeight) / (s.outputWidth * l.displays.length),
        ),
      ),
    );
    if (output.height !== height) output.height = height;
    const ctx = output.getContext("2d"),
      r = outputRect();
    ctx.fillStyle = "#0b0d10";
    ctx.fillRect(0, 0, output.width, output.height);
    ctx.save();
    ctx.translate(r.x, r.y);
    l.displays.forEach((display, i) => {
      ctx.save();
      ctx.translate(i * r.tileW, 0);
      grid(ctx, r.tileW, r.h);
      ctx.strokeStyle = "#66717e";
      ctx.strokeRect(0.5, 0.5, r.tileW - 1, r.h - 1);
      ctx.fillStyle = "#aebbc8";
      ctx.font = "12px sans-serif";
      ctx.fillText(tr("Display ", "จอ ") + (display + 1), 8, 18);
      ctx.restore();
    });
    for (const t of state.touches || [])
      for (const route of routesForTouch(t)) {
        ctx.save();
        ctx.translate(route.i * r.tileW, 0);
        ctx.beginPath();
        ctx.rect(0, 0, r.tileW, r.h);
        ctx.clip();
        const p = { x: route.x * r.scale, y: route.y * r.scale };
        circle(ctx, p, 12, "#ff5067");
        circle(ctx, p, 3, "#ff5067", true);
        ctx.fillStyle = "#ffd2d8";
        ctx.font = "12px sans-serif";
        ctx.fillText("#" + t.id, p.x + 15, p.y - 6);
        ctx.restore();
      }
    ctx.restore();
  }

  function renderCorners() {
    const values = $("ldCalMode").checked
      ? draft
      : independent()
        ? regionCorners()
        : state?.settings.corners || [];
    $("ldCorners").replaceChildren(
      ...["TL", "TR", "BR", "BL"].map((name, i) => {
        const li = document.createElement("li"),
          p = values[i];
        li.textContent =
          name +
          "  " +
          (p ? p.x.toFixed(1) + ", " + p.y.toFixed(1) + " mm" : "—");
        return li;
      }),
    );
  }

  function eventPoint(e, canvas) {
    const r = canvas.getBoundingClientRect();
    return {
      x: ((e.clientX - r.left) * canvas.width) / r.width,
      y: ((e.clientY - r.top) * canvas.height) / r.height,
    };
  }

  function previewSettings() {
    const s = { ...state.settings };
    if (dirty)
      for (const el of fields) {
        if (el.type === "checkbox") s[el.dataset.ldField] = el.checked;
        else if (el.value.trim() && el.checkValidity())
          s[el.dataset.ldField] = Number(el.value);
      }
    return s;
  }

  function rotate(p, degrees) {
    const a = (degrees * Math.PI) / 180,
      c = Math.cos(a),
      n = Math.sin(a);
    return { x: p.x * c - p.y * n, y: p.x * n + p.y * c };
  }

  function roiCorners(s) {
    const cx = (s.minX + s.maxX) / 2,
      cy = (s.minY + s.maxY) / 2;
    return [
      [s.minX, s.minY],
      [s.maxX, s.minY],
      [s.maxX, s.maxY],
      [s.minX, s.maxY],
    ].map(([x, y]) => {
      const p = rotate({ x: x - cx, y: y - cy }, s.roiRotation);
      return { x: p.x + cx, y: p.y + cy };
    });
  }

  let drag = null;
  scan.style.touchAction = "none";
  const field = (key) => fields.find((el) => el.dataset.ldField === key);
  const center = (s) => ({
    x: (s.minX + s.maxX) / 2,
    y: (s.minY + s.maxY) / 2,
  });

  function inside(p, s) {
    const c = center(s),
      q = rotate({ x: p.x - c.x, y: p.y - c.y }, -s.roiRotation);
    return (
      Math.abs(q.x) <= (s.maxX - s.minX) / 2 &&
      Math.abs(q.y) <= (s.maxY - s.minY) / 2
    );
  }

  function hitCorner(p, s, t) {
    const r = scan.getBoundingClientRect();
    let best = 12,
      index = -1;
    roiCorners(s)
      .map(t.apply)
      .forEach((q, i) => {
        const d = Math.hypot(
          ((p.x - q.x) * r.width) / scan.width,
          ((p.y - q.y) * r.height) / scan.height,
        );
        if (d < best) {
          best = d;
          index = i;
        }
      });
    return index;
  }

  function resizeCursor(i, s, t) {
    const q = roiCorners(s).map(t.apply),
      a = q[i],
      b = q[(i + 2) % 4];
    const angle =
      ((Math.atan2(a.y - b.y, a.x - b.x) * 180) / Math.PI + 180) % 180;
    return ["ew-resize", "nwse-resize", "ns-resize", "nesw-resize"][
      Math.round(angle / 45) % 4
    ];
  }

  const angleAt = (p) =>
    Math.atan2(scan.height / 2 - p.y, p.x - scan.width / 2);
  scan.addEventListener("contextmenu", (e) => e.preventDefault());
  scan.addEventListener("pointerdown", (e) => {
    if (!state || drag || ![0, 2].includes(e.button)) return;
    const s = previewSettings(),
      transform = plotTransform(),
      q = eventPoint(e, scan),
      p = transform.inverse(q);
    if (e.button === 2) {
      drag = {
        id: e.pointerId,
        mode: "rotate",
        angle: angleAt(q),
        rotation: s.plotRotation,
      };
    } else {
      if ($("ldCalMode").checked || independent()) return;
      const corner = hitCorner(q, s, transform);
      if (corner < 0 && !inside(p, s)) return;
      drag = {
        id: e.pointerId,
        mode: corner < 0 ? "move" : "resize",
        s,
        p,
        transform,
        corner,
      };
    }
    scan.setPointerCapture(e.pointerId);
    scan.style.cursor =
      drag.mode === "resize"
        ? resizeCursor(drag.corner, s, transform)
        : "grabbing";
    e.preventDefault();
  });

  scan.addEventListener("pointermove", (e) => {
    if (!state) return;
    const q = eventPoint(e, scan);
    if (!drag) {
      const s = previewSettings(),
        t = plotTransform(),
        i = hitCorner(q, s, t);
      scan.style.cursor = $("ldCalMode").checked
        ? "crosshair"
        : independent()
          ? "default"
          : i >= 0
            ? resizeCursor(i, s, t)
            : inside(t.inverse(q), s)
              ? "grab"
              : "default";
      return;
    }
    if (e.pointerId !== drag.id) return;
    if (drag.mode === "rotate") {
      if (Math.hypot(q.x - scan.width / 2, q.y - scan.height / 2) < 5) return;
      const a = angleAt(q),
        delta = a - drag.angle;
      drag.rotation +=
        (Math.atan2(Math.sin(delta), Math.cos(delta)) * 180) / Math.PI;
      drag.angle = a;
      field("plotRotation").value = Math.round(
        ((((drag.rotation + 180) % 360) + 360) % 360) - 180,
      );
      scheduleSave();
      return;
    }
    const p = drag.transform.inverse(q),
      s = drag.s;
    let values;
    if (drag.mode === "move") {
      const dx = Math.round(
          Math.max(-100000 - s.minX, Math.min(100000 - s.maxX, p.x - drag.p.x)),
        ),
        dy = Math.round(
          Math.max(-100000 - s.minY, Math.min(100000 - s.maxY, p.y - drag.p.y)),
        );
      values = {
        minX: s.minX + dx,
        maxX: s.maxX + dx,
        minY: s.minY + dy,
        maxY: s.maxY + dy,
      };
    } else {
      const i = drag.corner,
        corners = roiCorners(s),
        anchor = corners[(i + 2) % 4],
        start = corners[i];
      const target = {
        x: start.x + p.x - drag.p.x,
        y: start.y + p.y - drag.p.y,
      };
      const d = rotate(
        { x: target.x - anchor.x, y: target.y - anchor.y },
        -s.roiRotation,
      );
      const sx = [-1, 1, 1, -1][i],
        sy = [-1, -1, 1, 1][i];
      const w = Math.max(2, sx * d.x),
        h = Math.max(2, sy * d.y);
      const offset = rotate(
          { x: (sx * w) / 2, y: (sy * h) / 2 },
          s.roiRotation,
        ),
        c = { x: anchor.x + offset.x, y: anchor.y + offset.y };
      values = {
        minX: c.x - w / 2,
        maxX: c.x + w / 2,
        minY: c.y - h / 2,
        maxY: c.y + h / 2,
      };
      if (Object.values(values).some((v) => v < -100000 || v > 100000)) return;
    }
    for (const [key, v] of Object.entries(values))
      field(key).value = Math.round(v);
    scheduleSave();
  });

  function endDrag(e) {
    if (!drag || e.pointerId !== drag.id) return;
    drag = null;
    scan.style.cursor = "default";
    if (dirty) scheduleSave();
  }

  scan.addEventListener("pointerup", endDrag);
  scan.addEventListener("pointercancel", endDrag);
  scan.addEventListener("lostpointercapture", endDrag);
  scan.addEventListener("click", (e) => {
    if (!state || !$("ldCalMode").checked || draft.length >= 4 || pending)
      return;
    let mm = plotTransform().inverse(eventPoint(e, scan)),
      best = 80 * 80;
    for (const p of state.raw || []) {
      const d = (p.x - mm.x) ** 2 + (p.y - mm.y) ** 2;
      if (d < best) {
        best = d;
      }
    }
    // Snap against the unmodified click coordinate, not successive nearest points.
    if (best < 80 * 80) {
      const q = mm;
      let nearest = best + 0.00001;
      for (const p of state.raw || []) {
        const d = (p.x - q.x) ** 2 + (p.y - q.y) ** 2;
        if (d < nearest) {
          nearest = d;
          mm = p;
        }
      }
    }
    draft.push({
      x: Math.round(mm.x * 10) / 10,
      y: Math.round(mm.y * 10) / 10,
    });
    renderCorners();
    drawScan();
    controls();
  });

  output.addEventListener("click", (e) => {
    if (
      !state ||
      !$("ldTestMode").checked ||
      pending ||
      state.captureRemaining > 0
    )
      return;
    const p = eventPoint(e, output),
      r = outputRect();
    if (p.x < r.x || p.x > r.x + r.w || p.y < r.y || p.y > r.y + r.h) return;
    const l = getLayout(),
      s = state.settings,
      i = Math.min(l.displays.length - 1, Math.floor((p.x - r.x) / r.tileW));
    const x = Math.max(
        0,
        Math.min(s.outputWidth, (p.x - r.x - i * r.tileW) / r.scale),
      ),
      y = (p.y - r.y) / r.scale;
    command("test", {
      x:
        l.mode === "duplicate"
          ? x
          : i * s.outputWidth + Math.min(x, s.outputWidth - 0.01),
      y,
    });
  });

  $("ldRefresh").onclick = () => command("ports");

  $("ldPort").oninput = () => {
    portDirty = true;
  };

  $("ldConnect").onclick = () =>
    command("connect", { port: $("ldPort").value }, () => {
      portDirty = false;
    });

  $("ldDisconnect").onclick = () => command("disconnect");

  $("ldCapture").onclick = () => command("capture");

  $("ldClearBg").onclick = () => command("clearBackground");

  $("ldUndo").onclick = () => {
    draft.pop();
    renderCorners();
    drawScan();
    controls();
  };

  $("ldCalMode").onchange = () => {
    if ($("ldCalMode").checked) draft = [];
    renderCorners();
    drawScan();
    controls();
  };

  const onCalibrated = () => {
    $("ldCalMode").checked = false;
    draft = [];
    settingsSignature = "";
  };

  $("ldCalApply").onclick = () =>
    independent()
      ? command(
          "calibrateRegion",
          { display: regionDisplay, corners: draft },
          onCalibrated,
        )
      : command("calibrate", { corners: draft }, onCalibrated);

  $("ldCalReset").onclick = () =>
    independent()
      ? command("resetRegion", { display: regionDisplay }, onCalibrated)
      : command("resetCalibration", {}, onCalibrated);

  $("ldRegionDisplay").onchange = () => {
    regionDisplay = Number($("ldRegionDisplay").value);
    draft = [];
    $("ldCalMode").checked = false;
    render();
  };

  $("ldMarkers").onchange = () =>
    command("markerVisibility", { enabled: $("ldMarkers").checked });
  modes.forEach(
    (el) =>
      (el.onchange = () => {
        if (el.checked) changeLayout(el.value, getLayout().displays);
      }),
  );

  $("ldOutputCount").onchange = () => {
    const n = Number($("ldOutputCount").value),
      l = getLayout(),
      ids = l.displays.slice(0, n);
    for (let d = 0; ids.length < n && d < state.displayCount; d++)
      if (!ids.includes(d)) ids.push(d);
    changeLayout(l.mode, ids);
  };

  function scheduleSave() {
    dirty = true;
    revision++;
    saveDue = false;
    controls();
    if (state) {
      drawScan();
      drawOutput();
    }
    clearTimeout(saveTimer);
    saveTimer = setTimeout(() => {
      saveDue = true;
      saveSettings();
    }, 500);
  }

  function saveSettings() {
    if (
      !saveDue ||
      !dirty ||
      !state ||
      pending ||
      loading ||
      drag ||
      state.captureRemaining > 0
    )
      return;
    if (fields.some((el) => !el.checkValidity())) {
      saveDue = false;
      message(tr("Check settings values.", "ตรวจสอบค่าตั้ง"), true);
      return;
    }
    saveDue = false;
    const version = revision;
    const proposed = { ...state.settings };
    for (const el of fields) {
      if (
        el.type !== "checkbox" &&
        (el.value.trim() === "" || !Number.isFinite(Number(el.value)))
      )
        return;
      proposed[el.dataset.ldField] =
        el.type === "checkbox" ? el.checked : Number(el.value);
    }
    command("settings", { settings: proposed }, () => {
      if (version === revision) {
        dirty = false;
        settingsSignature = "";
      }
    });
  }

  for (const el of fields) el.addEventListener("input", scheduleSave);
  $("ldSettings").onsubmit = (e) => {
    e.preventDefault();
    scheduleSave();
  };

  new MutationObserver(() => {
    if (!panel.hidden) {
      render();
    }
  }).observe(document.documentElement, {
    attributes: true,
    attributeFilter: ["lang"],
  });

  new MutationObserver(() => {
    if (!panel.hidden) poll(true);
  }).observe(panel, { attributes: true, attributeFilter: ["hidden"] });

  controls();

  if (!panel.hidden) poll(true);

  setInterval(() => poll(), 350);
})();

// LiDAR marker controls
(() => {
  "use strict";
  const $ = (id) => document.getElementById(id);
  const pane = $("ldPane-marker"),
    panel = $("lidarPanel");
  if (!pane || !panel) return;
  const tr = (en, th) => (document.documentElement.lang === "th" ? th : en);
  const api = "/api/lidar/marker/";
  const defaults = () => ({
    type: "default",
    asset: "",
    color: "#ff5067",
    size: 100,
    rotation: 0,
    opacity: 100,
    behavior: "follow",
    animation: "scale",
    lifetime: 2,
  });
  const dataFields = {
    color: "ldMarkerColor",
    size: "ldMarkerSize",
    rotation: "ldMarkerRotation",
    opacity: "ldMarkerOpacity",
    behavior: "ldMarkerMode",
    animation: "ldMarkerAnimation",
    lifetime: "ldMarkerLifetime",
  };
  const typeButtons = [...pane.querySelectorAll("[data-marker-type]")];
  let server = null,
    draft = defaults(),
    revision = 0,
    dirty = false,
    saving = false,
    assetBusy = false,
    pollBusy = false,
    saveDue = false,
    timer = 0,
    listToken = 0,
    currentFiles = [],
    filesType = "",
    optionsKey = "",
    networkError = "",
    localError = "",
    previewKey = "",
    previewImage = null,
    previewFailed = false,
    previewBorn = performance.now(),
    raf = 0;
  const remembered = { image: "", model: "" };
  const canvas = $("ldMarkerPreview");
  const ctx = canvas.getContext("2d");
  const visible = () => !panel.hidden && pane.classList.contains("active");
  const sameAsset = () =>
    server?.marker?.type === draft.type &&
    server?.marker?.asset === draft.asset;

  async function req(url, options = {}, timeout = 10000) {
    const abort = new AbortController();
    const job = setTimeout(() => abort.abort(), timeout);
    try {
      const r = await fetch(url, {
        cache: "no-store",
        ...options,
        signal: abort.signal,
      });
      if (!r.ok) throw Error((await r.text()) || "HTTP " + r.status);
      return r;
    } finally {
      clearTimeout(job);
    }
  }

  async function json(url, options) {
    return (await req(url, options)).json();
  }

  function post(body) {
    return {
      method: "POST",
      headers: { "Content-Type": "application/json" },
      body: JSON.stringify(body),
    };
  }

  async function command(action, args) {
    const { id } = await json("/api/lidar/command", post({ action, ...args }));
    for (let i = 0; i < 100; i++) {
      const result = await json(
        "/api/lidar/result?id=" + encodeURIComponent(id),
      );
      if (result.done) {
        if (!result.ok) throw Error(result.message || "Unity command failed");
        return;
      }
      await new Promise((r) => setTimeout(r, 150));
    }
    throw Error(
      tr("Unity did not confirm the command.", "Unity ยังไม่ยืนยันคำสั่ง"),
    );
  }

  function message() {
    const own =
      draft.type === "model" && server && !server.modelSupported
        ? tr(
            "3D Model requires glTFast and SCREEN_TOOLS_GLTF.",
            "โมเดล 3D ต้องติดตั้ง glTFast และเปิด SCREEN_TOOLS_GLTF",
          )
        : "";
    const backend = sameAsset() ? server?.error || "" : "";
    const msg = networkError || localError || own || backend;
    $("ldMarkerError").textContent = msg || "";
    $("ldMarkerError").hidden = !msg;
  }

  function labels() {
    for (const el of pane.querySelectorAll("[data-en-title]")) {
      const s = tr(el.dataset.enTitle, el.dataset.thTitle);
      el.title = s;
      el.setAttribute("aria-label", s);
    }
    for (const o of pane.querySelectorAll("option[data-en]"))
      o.textContent = tr(o.dataset.en, o.dataset.th);
    $("ldMarkerAssetHint").textContent =
      draft.type === "image"
        ? tr("PNG / JPG · 20 MB max", "PNG / JPG · สูงสุด 20 MB")
        : tr(
            "Self-contained GLB · 50 MB max",
            "GLB รวม Texture · สูงสุด 50 MB",
          );
    const libraryLabel = $("ldMarkerLibrary").querySelector("label");
    libraryLabel.querySelector(".ld-en").textContent =
      draft.type === "model" ? "Model library" : "Image library";
    libraryLabel.querySelector(".ld-th").textContent =
      draft.type === "model" ? "คลังโมเดล" : "คลังรูปภาพ";
    for (const [id, suffix] of [
      ["ldMarkerSize", "%"],
      ["ldMarkerRotation", "°"],
      ["ldMarkerOpacity", "%"],
    ])
      $(id + "Value").textContent = $(id).value + suffix;
  }

  function renderOptions() {
    const key = JSON.stringify([
      draft.type,
      draft.asset,
      filesType,
      currentFiles,
      document.documentElement.lang,
    ]);
    if (key === optionsKey) return;
    optionsKey = key;
    const items = filesType === draft.type ? currentFiles : [];
    const options = [new Option(tr("Select asset", "เลือกไฟล์"), "")];
    for (const name of items) options.push(new Option(name, name));
    if (draft.asset && !items.includes(draft.asset))
      options.push(new Option(draft.asset, draft.asset));
    $("ldMarkerAsset").replaceChildren(...options);
    $("ldMarkerAsset").value = draft.asset || "";
  }

  function render() {
    const disabled = !server;
    for (const b of typeButtons) {
      b.setAttribute(
        "aria-pressed",
        String(b.dataset.markerType === draft.type),
      );
      b.disabled = disabled || assetBusy;
    }
    for (const [key, id] of Object.entries(dataFields)) {
      const el = $(id);
      if (document.activeElement !== el || key !== "lifetime")
        el.value = draft[key];
      el.disabled = disabled || assetBusy;
    }
    $("ldMarkerColorField").hidden = draft.type !== "default";
    $("ldMarkerLibrary").hidden = draft.type === "default";
    $("ldMarkerDelete").hidden = draft.type !== "model";
    $("ldMarkerLifetimeField").hidden = draft.behavior !== "spawn";
    $("ldMarkerReset").disabled = disabled || assetBusy;
    for (const id of [
      "ldMarkerAsset",
      "ldMarkerRefresh",
      "ldMarkerUpload",
      "ldMarkerDelete",
    ])
      $(id).disabled =
        disabled ||
        assetBusy ||
        (id === "ldMarkerDelete" && (!draft.asset || saving));
    renderOptions();
    labels();
    message();
    syncPreview();
  }

  function markDirty() {
    revision++;
    dirty = true;
    saveDue = false;
    localError = "";
    clearTimeout(timer);
    timer = setTimeout(() => {
      saveDue = true;
      save();
    }, 300);
    render();
  }

  async function poll(force = false) {
    if (pollBusy || (!force && !visible())) return;
    pollBusy = true;
    const rev = revision;
    try {
      const next = await json(api + "state");
      if (!next.marker)
        throw Error(
          tr(
            "Update Unity Marker scripts and HTTP route.",
            "อัปเดตสคริปต์ Marker และ HTTP route ใน Unity",
          ),
        );
      const first = !server,
        previousType = draft.type;
      server = next;
      networkError = "";
      if (!dirty && !saving && !assetBusy && rev === revision) {
        draft = { ...defaults(), ...next.marker };
        if (draft.type !== "default" && draft.asset)
          remembered[draft.type] = draft.asset;
        if (first || previousType !== draft.type) loadFiles(draft.type);
      }
      render();
    } catch (e) {
      networkError = tr("Marker API: ", "Marker API: ") + (e.message || e);
      if (!server) render();
      else message();
    } finally {
      pollBusy = false;
    }
  }

  function validDraft() {
    if (!server) return false;
    if (draft.type === "model" && !server.modelSupported) return false;
    if (draft.type !== "default" && !draft.asset) return false;
    return (
      Number.isFinite(draft.lifetime) &&
      draft.lifetime >= 0.1 &&
      draft.lifetime <= 60
    );
  }

  async function save() {
    if (!dirty || !saveDue || saving || assetBusy || !validDraft()) return;
    saveDue = false;
    saving = true;
    const rev = revision,
      copy = { ...draft };
    try {
      await command("markerSettings", { marker: copy });
      if (rev === revision) {
        dirty = false;
        localError = "";
      }
      // Fetch the authoritative state after Unity confirms persistence.
      await poll(true);
    } catch (e) {
      localError = e.message || String(e);
      // Keep the draft; another edit or explicit refresh can retry.
    } finally {
      saving = false;
      render();
      if (saveDue && dirty) save();
    }
  }

  async function loadFiles(type, choose = false) {
    if (type === "default") {
      listToken++;
      filesType = "";
      currentFiles = [];
      optionsKey = "";
      render();
      return;
    }
    const token = ++listToken;
    try {
      const reply = await json(
        type === "image" ? "/api/cover/list" : api + "models",
      );
      if (token !== listToken || draft.type !== type) return;
      filesType = type;
      currentFiles = (reply.files || []).filter(
        (x) =>
          typeof x === "string" &&
          (type === "image" ? /\.(png|jpe?g)$/i : /\.glb$/i).test(x),
      );
      currentFiles.sort((a, b) => a.localeCompare(b));
      if (choose && !draft.asset && currentFiles.length) {
        draft.asset = currentFiles.includes(remembered[type])
          ? remembered[type]
          : currentFiles[0];
        remembered[type] = draft.asset;
        markDirty();
      } else render();
    } catch (e) {
      if (token === listToken) {
        localError = e.message || String(e);
        message();
      }
    }
  }

  function selectType(type) {
    if (type === draft.type) return;
    if (draft.type !== "default" && draft.asset)
      remembered[draft.type] = draft.asset;
    draft.type = type;
    draft.asset = type === "default" ? "" : remembered[type] || "";
    filesType = "";
    currentFiles = [];
    optionsKey = "";
    previewBorn = performance.now();
    markDirty();
    loadFiles(type, true);
  }

  for (const b of typeButtons)
    b.onclick = () => selectType(b.dataset.markerType);

  for (const [key, id] of Object.entries(dataFields)) {
    $(id).addEventListener("input", () => {
      const el = $(id);
      if (key === "lifetime" && (!el.checkValidity() || el.value === ""))
        return;
      draft[key] =
        el.type === "range" || el.type === "number"
          ? Number(el.value)
          : el.value;
      if (key === "animation" || key === "behavior" || key === "lifetime")
        previewBorn = performance.now();
      markDirty();
    });
    if (key === "lifetime")
      $(id).addEventListener("blur", () => {
        $(id).value = draft[key];
      });
  }

  $("ldMarkerAsset").onchange = () => {
    draft.asset = $("ldMarkerAsset").value;
    if (draft.asset) remembered[draft.type] = draft.asset;
    previewBorn = performance.now();
    markDirty();
  };

  $("ldMarkerReset").onclick = () => {
    draft = defaults();
    filesType = "";
    currentFiles = [];
    previewBorn = performance.now();
    markDirty();
  };

  $("ldMarkerRefresh").onclick = async () => {
    localError = "";
    previewKey = "";
    await loadFiles(draft.type);
    await poll(true);
    if (dirty) {
      saveDue = true;
      save();
    }
  };

  $("ldMarkerUpload").onclick = () => {
    const el = $("ldMarkerUploadFile");
    el.accept = draft.type === "model" ? ".glb" : ".png,.jpg,.jpeg";
    el.value = "";
    el.click();
  };

  $("ldMarkerUploadFile").onchange = async (e) => {
    const file = e.target.files?.[0],
      type = draft.type;
    if (!file || type === "default" || assetBusy) return;
    const isModel = type === "model",
      max = (isModel ? 50 : 20) * 1024 * 1024;
    if (
      file.size <= 0 ||
      file.size > max ||
      !(isModel ? /\.glb$/i : /\.(png|jpe?g)$/i).test(file.name)
    ) {
      localError = tr(
        "Invalid file type or size.",
        "ชนิดหรือขนาดไฟล์ไม่ถูกต้อง",
      );
      message();
      return;
    }
    assetBusy = true;
    localError = "";
    render();
    try {
      await req(
        (isModel ? api + "upload" : "/api/cover/upload") +
          "?name=" +
          encodeURIComponent(file.name),
        {
          method: "POST",
          headers: { "Content-Type": "application/octet-stream" },
          body: file,
        },
        120000,
      );
      await loadFiles(type);
      draft.asset = file.name;
      remembered[type] = file.name;
      previewBorn = performance.now();
      markDirty();
    } catch (e) {
      localError = e.message || String(e);
    } finally {
      assetBusy = false;
      render();
      if (saveDue) save();
    }
  };

  $("ldMarkerDelete").onclick = async () => {
    if (!draft.asset || draft.type !== "model" || assetBusy || saving) return;
    const name = draft.asset;
    if (!confirm(tr("Delete model ", "ลบโมเดล ") + name + "?")) return;
    assetBusy = true;
    clearTimeout(timer);
    saveDue = false;
    localError = "";
    render();
    try {
      await command("markerDelete", { name });
      remembered.model = "";
      draft = { ...draft, type: "default", asset: "" };
      revision++;
      dirty = false;
      await loadFiles("default");
      // If the chosen model was only local, also persist the default.
      await command("markerSettings", { marker: draft });
    } catch (e) {
      localError = e.message || String(e);
    } finally {
      assetBusy = false;
      render();
      await poll(true);
    }
  };

  function syncPreview() {
    let key = "",
      url = "";
    if (
      draft.type === "image" &&
      draft.asset &&
      !(sameAsset() && server.error)
    ) {
      key = "image:" + draft.asset;
      url = "/api/cover/image?name=" + encodeURIComponent(draft.asset);
    } else if (draft.type === "model" && sameAsset() && server.previewReady) {
      key = "model:" + draft.asset + ":" + server.previewVersion;
      url = api + "preview?v=" + server.previewVersion;
    }
    if (key === previewKey) return;
    previewKey = key;
    previewImage = null;
    previewFailed = false;
    if (url) {
      const im = new Image();
      im.onload = () => {
        if (previewKey === key) {
          previewImage = im;
          previewFailed = false;
        }
      };
      im.onerror = () => {
        if (previewKey === key) {
          previewImage = null;
          previewFailed = true;
        }
      };
      im.src = url;
    }
  }

  function draw(now) {
    raf = 0;
    if (!visible()) return;
    const w = canvas.width,
      h = canvas.height;
    ctx.clearRect(0, 0, w, h);
    ctx.fillStyle = "#12161a";
    ctx.fillRect(0, 0, w, h);
    ctx.strokeStyle = "#252b32";
    ctx.lineWidth = 1;
    ctx.beginPath();
    for (let x = 0; x <= w; x += 20) {
      ctx.moveTo(x + 0.5, 0);
      ctx.lineTo(x + 0.5, h);
    }
    for (let y = 0; y <= h; y += 20) {
      ctx.moveTo(0, y + 0.5);
      ctx.lineTo(w, y + 0.5);
    }
    ctx.stroke();
    const age = Math.max(0, (now - previewBorn) / 1000),
      t = Math.min(1, age / 0.22);
    const expired = draft.behavior === "spawn" && age >= draft.lifetime;
    let s = (90 * draft.size) / 100,
      alpha = draft.opacity / 100,
      rotation = draft.rotation,
      bounce = 0;
    const exit =
      draft.behavior === "spawn"
        ? Math.max(0, Math.min(1, (draft.lifetime - age) / 0.2))
        : 1;
    if (draft.animation === "scale")
      s *= (0.15 + 0.85 * (1 - (1 - t) * (1 - t))) * exit;
    if (draft.animation === "fade") alpha *= t * exit;
    if (draft.animation === "rotate") rotation += age * 90;
    if (draft.animation === "bounce")
      bounce = Math.abs(Math.sin(age * 6)) * Math.exp(-age * 0.7) * 30;
    if (!expired) {
      ctx.save();
      ctx.translate(w / 2, h / 2 - bounce);
      ctx.rotate((rotation * Math.PI) / 180);
      ctx.globalAlpha = Math.max(0, alpha);
      if (previewImage) {
        const f =
          s / Math.max(previewImage.naturalWidth, previewImage.naturalHeight);
        const iw = previewImage.naturalWidth * f,
          ih = previewImage.naturalHeight * f;
        ctx.drawImage(previewImage, -iw / 2, -ih / 2, iw, ih);
      } else {
        const color = draft.type === "default" ? draft.color : "#718096";
        ctx.strokeStyle = color;
        ctx.fillStyle = color;
        ctx.lineWidth = Math.max(1, s * 0.045);
        ctx.beginPath();
        ctx.arc(0, 0, s * 0.39, 0, Math.PI * 2);
        ctx.stroke();
        ctx.beginPath();
        ctx.arc(0, 0, s * 0.07, 0, Math.PI * 2);
        ctx.fill();
      }
      ctx.restore();
      if (draft.type !== "default" && !previewImage) {
        ctx.fillStyle = "#a4acb7";
        ctx.font = "13px sans-serif";
        ctx.textAlign = "center";
        ctx.fillText(
          previewFailed
            ? tr("Preview unavailable", "ไม่สามารถแสดงตัวอย่าง")
            : !draft.asset
              ? tr("Select an asset", "เลือกไฟล์")
              : draft.type === "model" && !server?.modelSupported
                ? tr("glTFast required", "ต้องติดตั้ง glTFast")
                : tr("Waiting for preview…", "รอตัวอย่าง…"),
          w / 2,
          h - 22,
        );
      }
    }
    raf = requestAnimationFrame(draw);
  }

  function activate() {
    if (!visible()) return;
    previewBorn = performance.now();
    poll(true);
    if (!raf) raf = requestAnimationFrame(draw);
  }

  $("ldMarkerReplay").onclick = () => {
    previewBorn = performance.now();
    if (!raf && visible()) raf = requestAnimationFrame(draw);
  };

  $("ldTab-marker").addEventListener("shown.bs.tab", activate);

  new MutationObserver(() => {
    if (visible()) activate();
  }).observe(panel, { attributes: true, attributeFilter: ["hidden"] });
  new MutationObserver(() => {
    optionsKey = "";
    render();
  }).observe(document.documentElement, {
    attributes: true,
    attributeFilter: ["lang"],
  });
  // Existing Lidar form remains untouched: these controls use no data-ld-field attributes.
  render();

  if (visible()) activate();

  setInterval(() => {
    if (visible()) poll();
  }, 900);
})();
