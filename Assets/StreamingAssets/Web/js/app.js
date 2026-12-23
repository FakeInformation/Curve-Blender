      const $ = (id) => document.getElementById(id),
        c = $("canvas"),
        ctx = c.getContext("2d");

      let warpIndex = 0;
      let cols = 0,
        rows = 0,
        points = [],
        selected = 0,
        drag = -1,
        busy = false,
        ready = false,
        loading = false;
      const pending = new Map();
      const clamp = (v) => Math.max(-0.5, Math.min(1.5, v));
      let zoom = 1,
        panX = 0,
        panY = 0;
      const X = (x) => 500 + (180 + x * 640 - 500) * zoom + panX,
        Y = (y) => 300 + (480 - y * 360 - 300) * zoom + panY;
      const invX = (x) => ((x - 500 - panX) / zoom + 320) / 640,
        invY = (y) => (180 - (y - 300 - panY) / zoom) / 360;
      let chosen = new Set([0]),
        locked = new Set(),
        undo = [],
        redo = [],
        gesture = null;
      const snapshot = () => points.map((p) => ({ ...p }));
      const remember = () => {
        undo.push(snapshot());
        if (undo.length > 50) undo.shift();
        redo = [];
      };

      function resetAdvanced() {
        selected = (rows - 1) * cols;
        chosen = new Set([selected]);
        locked.clear();
        undo = [];
        redo = [];
        gesture = null;
      }

      function restoreHistory(from, to) {
        if (!ready || loading || gesture || !from.length) return;
        to.push(snapshot());
        const next = from.pop();
        next.forEach((p, i) => {
          points[i] = p;
          pending.set(i, { type: "warp.update", pointIndex: i, ...p });
        });
        activePreset = null;
        updatePresetButtons();
        controls();
        draw();
        flush();
      }
      function constrainAxis(dx, dy) {
        const axis = $("awAxis").value;
        return [axis === "y" ? 0 : dx, axis === "x" ? 0 : dy];
      }
      function moveGroup(base, dx, dy) {
        [dx, dy] = constrainAxis(dx, dy);
        const ids = [...chosen].filter((i) => !locked.has(i) && base[i]);
        if (!ids.length) return;
        dx = Math.max(
          ...ids.map((i) => -0.5 - base[i].x),
          Math.min(...ids.map((i) => 1.5 - base[i].x), dx),
        );
        dy = Math.max(
          ...ids.map((i) => -0.5 - base[i].y),
          Math.min(...ids.map((i) => 1.5 - base[i].y), dy),
        );
        for (const i of ids) {
          points[i] = { x: base[i].x + dx, y: base[i].y + dy };
          pending.set(i, { type: "warp.update", pointIndex: i, ...points[i] });
        }
        activePreset = null;
        updatePresetButtons();
        controls();
        draw();
      }
      function selection(ids) {
        chosen = new Set(ids);
        if (chosen.size) selected = [...chosen][0];
        controls();
        draw();
      }
      function advancedInfo() {
        let folds = 0;
        for (let y = 0; y < rows - 1; y++)
          for (let x = 0; x < cols - 1; x++) {
            const a = points[y * cols + x],
              b = points[y * cols + x + 1],
              d = points[(y + 1) * cols + x],
              e = points[(y + 1) * cols + x + 1];
            if (!e) continue;
            const cross = (p, q, r) =>
              (q.x - p.x) * (r.y - p.y) - (q.y - p.y) * (r.x - p.x);
            if (cross(a, b, d) <= 0 || cross(b, e, d) <= 0) folds++;
          }
        const info = $("awInfo");
        info.replaceChildren(
          ...[
            `${chosen.size} selected`,
            `${locked.size} locked`,
            `${Math.round(zoom * 100)}% zoom`,
            folds
              ? folds + " possible folded cells"
              : "No control-cell folds detected",
          ].map((value, i) => {
            const el = document.createElement("span");
            el.textContent = value;
            if (i === 3) el.className = folds ? "aw-warning" : "aw-ok";
            return el;
          }),
        );
        $("awUndo").disabled = !undo.length;
        $("awRedo").disabled = !redo.length;
      }

      function status(message) {
        const el = $("status");

        let state = "connecting";

        if (message === "Unity Connected") {
          state = "connected";
        } else if (/disconnect|offline|error|failed/i.test(message)) {
          state = "disconnected";
        }

        const dot = document.createElement("span");
        dot.className = `status-dot ${state}`;

        el.replaceChildren(dot, document.createTextNode(message));
      }

      async function api(path, data) {
        const r = await fetch(
          path,
          data === undefined
            ? { cache: "no-store" }
            : {
                method: "POST",
                headers: { "Content-Type": "application/json" },
                body: JSON.stringify(data),
              },
        );
        if (!r.ok) throw Error("HTTP " + r.status);
        return r.json();
      }

      // Display numbering starts at the top-left; Unity indices stay unchanged.
      function getDisplayIndex(i) {
        return (rows - 1 - Math.floor(i / cols)) * cols + (i % cols);
      }

      function pointOptions() {
        return points.map(
          (_, displayIndex) =>
            new Option("Point " + displayIndex, getDisplayIndex(displayIndex)),
        );
      }

      function controls() {
        const p = points[selected];
        if (!p) return;
        $("point").value = selected;
        $("px").value = p.x;
        $("py").value = p.y;
        $("vx").value = p.x.toFixed(3);
        $("vy").value = p.y.toFixed(3);
      }

      function get(x, y, k) {
        if (x < 0) return 2 * get(0, y, k) - get(1, y, k);
        if (x >= cols) return 2 * get(cols - 1, y, k) - get(cols - 2, y, k);
        if (y < 0) return 2 * get(x, 0, k) - get(x, 1, k);
        if (y >= rows) return 2 * get(x, rows - 1, k) - get(x, rows - 2, k);
        return points[y * cols + x][k];
      }

      function cr(a, b, c, d, t) {
        return (
          0.5 *
          (2 * b +
            (-a + c) * t +
            (2 * a - 5 * b + 4 * c - d) * t * t +
            (-a + 3 * b - 3 * c + d) * t * t * t)
        );
      }

      function sample(u, v) {
        let gx = u * (cols - 1),
          gy = v * (rows - 1),
          x = Math.min(cols - 2, Math.floor(gx)),
          y = Math.min(rows - 2, Math.floor(gy));
        return Object.fromEntries(
          ["x", "y"].map((k) => [
            k,
            cr(
              ...[-1, 0, 1, 2].map((j) =>
                cr(...[-1, 0, 1, 2].map((i) => get(x + i, y + j, k)), gx - x),
              ),
              gy - y,
            ),
          ]),
        );
      }

      function line(ps, color, width = 1) {
        ctx.beginPath();
        ps.forEach((p, i) =>
          i ? ctx.lineTo(X(p.x), Y(p.y)) : ctx.moveTo(X(p.x), Y(p.y)),
        );
        ctx.strokeStyle = color;
        ctx.lineWidth = width;
        ctx.stroke();
      }

      const WARP_WIDTH = 1000,
        WARP_HEIGHT = 600;

      function resizeWarpCanvas() {
        if (!c.clientWidth || !c.clientHeight) return;
        const dpr = window.devicePixelRatio || 1;
        const w = Math.max(1, Math.round(c.clientWidth * dpr));
        const h = Math.max(1, Math.round(c.clientHeight * dpr));
        if (c.width !== w || c.height !== h) {
          c.width = w;
          c.height = h;
        }
        draw();
      }

      function draw() {
        ctx.setTransform(
          c.width / WARP_WIDTH,
          0,
          0,
          c.height / WARP_HEIGHT,
          0,
          0,
        );
        ctx.clearRect(0, 0, WARP_WIDTH, WARP_HEIGHT);
        ctx.strokeStyle = "#566170";
        ctx.setLineDash([5, 5]);
        ctx.strokeRect(X(0), Y(1), 640 * zoom, 360 * zoom);
        ctx.setLineDash([]);
        if (!points.length) return;
        if ($("grid").checked) {
          for (let j = 0; j <= 32; j++) {
            line(
              Array.from({ length: 65 }, (_, i) => sample(j / 32, i / 64)),
              "#39546c",
            );
            line(
              Array.from({ length: 65 }, (_, i) => sample(i / 64, j / 32)),
              "#39546c",
            );
          }
        }
        for (let j = 0; j < rows; j++)
          line(
            Array.from({ length: 65 }, (_, i) =>
              sample(i / 64, j / (rows - 1)),
            ),
            "#81b9e6",
            1.5,
          );
        for (let j = 0; j < cols; j++)
          line(
            Array.from({ length: 65 }, (_, i) =>
              sample(j / (cols - 1), i / 64),
            ),
            "#81b9e6",
            1.5,
          );
        points.forEach((p, i) => {
          ctx.beginPath();
          ctx.arc(X(p.x), Y(p.y), chosen.has(i) ? 8 : 5, 0, Math.PI * 2);
          ctx.fillStyle = locked.has(i)
            ? "#ef7777"
            : chosen.has(i)
              ? "#ffbf62"
              : "#eee";
          ctx.fill();
          ctx.font = "13px Arial";
          ctx.fillText(getDisplayIndex(i), X(p.x) + 10, Y(p.y) - 9);
        });
        if (gesture?.kind === "box") {
          ctx.strokeStyle = "#ffbf62";
          ctx.strokeRect(
            gesture.x,
            gesture.y,
            gesture.ex - gesture.x,
            gesture.ey - gesture.y,
          );
        }
        advancedInfo();
      }

      function setPoint(i, x, y) {
        if (!ready || loading || !points[i] || locked.has(i)) return;
        remember();
        points[i] = { x: clamp(x), y: clamp(y) };
        pending.set(i, { type: "warp.update", pointIndex: i, ...points[i] });
        controls();
        draw();

        activePreset = null;
        updatePresetButtons();
      }

      for (const axis of ["x", "y"]) {
        const field = $("v" + axis);

        function commit() {
          const p = points[selected];

          if (!p) return;

          const value = field.valueAsNumber;

          if (ready && !loading && Number.isFinite(value)) {
            const n = Math.round(clamp(value) * 1000) / 1000;

            setPoint(selected, axis === "x" ? n : p.x, axis === "y" ? n : p.y);
          } else {
            controls();
          }
        }

        field.addEventListener("change", commit);

        field.addEventListener("keydown", (e) => {
          if (e.key === "Enter") {
            e.preventDefault();
            field.blur();
          }

          if (e.key === "Escape") {
            e.preventDefault();
            controls();
            field.blur();
          }
        });
      }

      async function flush() {
        if (busy || loading || !pending.size) return;
        busy = true;
        const [i, data] = pending.entries().next().value;
        pending.delete(i);
        try {
          await api("/api/warp/update", { ...data, projectorIndex: warpIndex });
          status(pending.size ? "Sending…" : "Commands queued");
        } catch (e) {
          if (!pending.has(i)) pending.set(i, data);
          status("Update failed — retrying");
        } finally {
          busy = false;
        }
      }

      setInterval(flush, 33);

      async function load() {
        if (busy || pending.size || drag >= 0 || loading) return;
        loading = true;
        try {
          const s = await api("/api/warp?projector=" + warpIndex);
          if (
            !Number.isInteger(s.columns) ||
            !Number.isInteger(s.rows) ||
            s.columns < 2 ||
            s.rows < 2 ||
            !Array.isArray(s.points) ||
            s.points.length !== s.columns * s.rows ||
            !s.points.every((p) => Number.isFinite(p.x) && Number.isFinite(p.y))
          )
            throw Error("Invalid grid");
          cols = s.columns;
          rows = s.rows;
          points = s.points;
          resetAdvanced();

          $("point").replaceChildren(...pointOptions());

          ready = true;
          syncGridSize();
          controls();
          draw();
          status("Unity Connected");
        } catch (e) {
          status("Load failed: " + e.message);
        } finally {
          loading = false;
          $("gridSize").disabled = !ready;
        }
      }

      for (let n = 2; n <= 17; n++) {
        $("gridSize").add(new Option(`${n} × ${n}`, `${n},${n}`));
      }

      function syncGridSize() {
        const value = `${cols},${rows}`;

        if (![...$("gridSize").options].some((o) => o.value === value)) {
          $("gridSize").add(new Option(`${cols} × ${rows}`, value));
        }

        $("gridSize").value = value;

        $("pointCount").textContent = points.length;
      }

      $("gridSize").onchange = async () => {
        const [columns, newRows] = $("gridSize").value.split(",").map(Number);
        if (!ready || loading || busy || pending.size || drag >= 0) {
          syncGridSize();
          status("Wait for pending warp updates, then retry");
          return;
        }

        if (
          !$("preserveGrid").checked &&
          !confirm("Reset geometry while changing grid size?")
        ) {
          syncGridSize();
          return;
        }

        loading = true;
        $("gridSize").disabled = true;
        const requestId =
          Date.now().toString(36) + Math.random().toString(36).slice(2);
        try {
          status("Resizing grid…");
          await api("/api/warp/update", {
            type: "warp.resize",
            projectorIndex: warpIndex,
            columns,
            rows: newRows,
            preserve: $("preserveGrid").checked,
            requestId,
          });
          let s;
          for (let attempt = 0; attempt < 100; attempt++) {
            s = await api("/api/warp?projector=" + warpIndex);
            if (
              s.resizeId === requestId &&
              s.columns === columns &&
              s.rows === newRows &&
              Array.isArray(s.points) &&
              s.points.length === columns * newRows &&
              s.points.every(
                (p) => Number.isFinite(p.x) && Number.isFinite(p.y),
              )
            )
              break;
            s = null;
            await new Promise((resolve) => setTimeout(resolve, 100));
          }
          if (!s) throw Error("Resize not confirmed by Unity");
          cols = s.columns;
          rows = s.rows;
          points = s.points;
          resetAdvanced();
          activePreset = null;
          $("point").replaceChildren(...pointOptions());
          $("warpStrength").value = 100;
          $("warpStrengthValue").textContent = "100%";
          updatePresetButtons();
          syncGridSize();
          controls();
          draw();
          status("Unity Connected");
        } catch (e) {
          ready = false;
          status("Resize failed: " + e.message + " — reload page to resync");
        } finally {
          loading = false;
          $("gridSize").disabled = !ready;
        }
      };

      $("point").onchange = (e) => {
        selected = Number(e.target.value);
        chosen = new Set([selected]);
        controls();
        draw();
      };

      $("px").oninput = (e) => {
        if (points[selected])
          setPoint(selected, +e.target.value, points[selected].y);
      };

      $("py").oninput = (e) => {
        if (points[selected])
          setPoint(selected, points[selected].x, +e.target.value);
      };

      $("grid").onchange = draw;

      function pos(e) {
        let r = c.getBoundingClientRect();
        return [
          ((e.clientX - r.left - c.clientLeft) * WARP_WIDTH) / c.clientWidth,
          ((e.clientY - r.top - c.clientTop) * WARP_HEIGHT) / c.clientHeight,
        ];
      }

      const warpCanvasObserver = new ResizeObserver(resizeWarpCanvas);
      warpCanvasObserver.observe(c);
      window.addEventListener("resize", resizeWarpCanvas);

      c.onpointerdown = (e) => {
        if (!ready || loading || gesture || e.button !== 0) return;
        const [x, y] = pos(e);
        let hit = -1,
          best = 16;
        points.forEach((p, i) => {
          const d = Math.hypot(x - X(p.x), y - Y(p.y));
          if (d < best) {
            best = d;
            hit = i;
          }
        });
        if ($("awPan").checked) {
          gesture = { kind: "pan", x, y, px: panX, py: panY };
        } else if (hit >= 0) {
          if (e.shiftKey) {
            const ids = new Set(chosen);
            ids.has(hit) ? ids.delete(hit) : ids.add(hit);
            selection(ids);
            return;
          }
          if (!chosen.has(hit)) selection([hit]);
          selected = hit;
          if (locked.has(hit)) return;
          gesture = { kind: "move", x, y, base: snapshot(), changed: false };
        } else {
          gesture = { kind: "box", x, y, ex: x, ey: y, add: e.shiftKey };
        }
        drag = hit >= 0 ? hit : 0;
        c.setPointerCapture(e.pointerId);
        draw();
      };
      c.onpointermove = (e) => {
        if (!gesture) return;
        const [x, y] = pos(e),
          g = gesture;
        if (g.kind === "pan") {
          panX = g.px + x - g.x;
          panY = g.py + y - g.y;
        } else if (g.kind === "box") {
          g.ex = x;
          g.ey = y;
        } else {
          let dx = (x - g.x) / (640 * zoom),
            dy = -(y - g.y) / (360 * zoom);
          if ($("awSnap").checked) {
            dx = Math.round(dx * 100) / 100;
            dy = Math.round(dy * 100) / 100;
          }
          [dx, dy] = constrainAxis(dx, dy);
          if (!g.changed && (dx || dy)) {
            remember();
            g.changed = true;
          }
          if (g.changed) moveGroup(g.base, dx, dy);
        }
        draw();
      };
      c.onpointerup =
        c.onpointercancel =
        c.onlostpointercapture =
          () => {
            if (!gesture) return;
            const g = gesture;
            gesture = null;
            drag = -1;
            if (g.kind === "box") {
              const ids = g.add ? [...chosen] : [];
              points.forEach((p, i) => {
                if (
                  X(p.x) >= Math.min(g.x, g.ex) &&
                  X(p.x) <= Math.max(g.x, g.ex) &&
                  Y(p.y) >= Math.min(g.y, g.ey) &&
                  Y(p.y) <= Math.max(g.y, g.ey)
                )
                  ids.push(i);
              });
              selection(ids);
            }
            draw();
            flush();
          };
      $("awUndo").onclick = () => restoreHistory(undo, redo);
      $("awRedo").onclick = () => restoreHistory(redo, undo);
      $("awAll").onclick = () => selection(points.map((_, i) => i));
      $("awRow").onclick = () =>
        selection(
          points
            .map((_, i) => i)
            .filter(
              (i) => Math.floor(i / cols) === Math.floor(selected / cols),
            ),
        );
      $("awCol").onclick = () =>
        selection(
          points.map((_, i) => i).filter((i) => i % cols === selected % cols),
        );
      $("awLock").onclick = () => {
        for (const i of chosen)
          locked.has(i) ? locked.delete(i) : locked.add(i);
        draw();
      };
      $("awUnlock").onclick = () => {
        locked.clear();
        draw();
      };
      $("awPlus").onclick = () => {
        zoom = Math.min(4, zoom * 1.25);
        draw();
      };
      $("awMinus").onclick = () => {
        zoom = Math.max(0.5, zoom / 1.25);
        draw();
      };
      $("awResetView").onclick = () => {
        zoom = 1;
        panX = panY = 0;
        draw();
      };
      document.addEventListener("keydown", (e) => {
        if (
          !ready ||
          loading ||
          gesture ||
          !c.getClientRects().length ||
          /INPUT|SELECT|TEXTAREA|BUTTON/.test(e.target.tagName) ||
          e.target.isContentEditable
        )
          return;
        const k = e.key.toLowerCase();
        if ((e.ctrlKey || e.metaKey) && ["z", "y"].includes(k)) {
          e.preventDefault();
          if (k === "y" || e.shiftKey) restoreHistory(redo, undo);
          else restoreHistory(undo, redo);
          return;
        }
        const d = {
          ArrowLeft: [-1, 0],
          ArrowRight: [1, 0],
          ArrowUp: [0, 1],
          ArrowDown: [0, -1],
        }[e.key];
        if (d) {
          e.preventDefault();
          const n = e.shiftKey ? 0.01 : 0.001;
          const [dx, dy] = constrainAxis(d[0] * n, d[1] * n);
          if (!dx && !dy) return;
          remember();
          moveGroup(snapshot(), dx, dy);
          flush();
        }
      });

      let activePreset = null;

      const presetGroups = [
        {
          name: "Curvature",
          items: [
            ["curve", "Curved In"],
            ["curveOut", "Curved Out"],
            ["curveVertical", "Vertical Curve"],
            ["barrel", "Barrel"],
            ["pincushion", "Pincushion"],
          ],
        },
        {
          name: "Keystone",
          items: [
            ["keystone", "Keystone Top"],
            ["keystoneBottom", "Keystone Bottom"],
            ["keystoneLeft", "Keystone Left"],
            ["keystoneRight", "Keystone Right"],
          ],
        },
        {
          name: "Arc & Wave",
          items: [
            ["arcUp", "Arc Up"],
            ["arc", "Arc Down"],
            ["waveX", "Wave X"],
            ["waveY", "Wave Y"],
          ],
        },
        {
          name: "Transform",
          items: [
            ["skewX", "Skew X"],
            ["skewY", "Skew Y"],
            ["twist", "Twist"],
            ["perspective", "Perspective"],
          ],
        },
      ];

      function createPresetButtons() {
        $("warpPresets").innerHTML = presetGroups
          .map(
            (group) => `
        <div class="small text-secondary mt-3 mb-2">
          ${group.name}
        </div>

        <div class="d-grid gap-2"
            style="grid-template-columns: repeat(2,minmax(0,1fr))">

          ${group.items
            .map(
              ([id, label]) => `
            <button type="button"
                    class="btn btn-outline-light"
                    data-preset="${id}">
              ${label}
            </button>
          `,
            )
            .join("")}

        </div>
      `,
          )
          .join("");
      }

      createPresetButtons();

      function calculatePreset(mode, u, v) {
        const dx = u - 0.5;
        const dy = v - 0.5;
        const r2 = dx * dx + dy * dy;

        let x = u;
        let y = v;

        switch (mode) {
          // Curvature

          case "curve":
            y = v + (1 - 2 * v) * Math.sin(u * Math.PI) * 0.15;
            break;

          case "curveOut":
            y = v - (1 - 2 * v) * Math.sin(u * Math.PI) * 0.15;
            break;

          case "curveVertical":
            x = u + (1 - 2 * u) * Math.sin(v * Math.PI) * 0.15;
            break;

          case "barrel": {
            const factor = 1 - 0.6 * r2;

            x = 0.5 + dx * factor;
            y = 0.5 + dy * factor;
            break;
          }

          case "pincushion": {
            const factor = 1 + 0.6 * r2;

            x = 0.5 + dx * factor;
            y = 0.5 + dy * factor;
            break;
          }

          // Keystone

          case "keystone":
            x = 0.15 * v + u * (1 - 0.3 * v);
            break;

          case "keystoneBottom":
            x = 0.15 * (1 - v) + u * (0.7 + 0.3 * v);
            break;

          case "keystoneLeft":
            y = 0.15 * (1 - u) + v * (0.7 + 0.3 * u);
            break;

          case "keystoneRight":
            y = 0.15 * u + v * (1 - 0.3 * u);
            break;

          // Arc & Wave

          case "arcUp":
            y = v + Math.sin(u * Math.PI) * 0.13;
            break;

          case "arc":
            y = v - Math.sin(u * Math.PI) * 0.13;
            break;

          case "waveX":
            x = u + Math.sin(v * Math.PI * 2) * 0.1;
            break;

          case "waveY":
            y = v + Math.sin(u * Math.PI * 2) * 0.1;
            break;

          // Transform

          case "skewX":
            x = u + dy * 0.3;
            break;

          case "skewY":
            y = v + dx * 0.3;
            break;

          case "twist": {
            const angle = 0.65 * (1 - 2 * r2);
            const cos = Math.cos(angle);
            const sin = Math.sin(angle);

            x = 0.5 + dx * cos - dy * sin;
            y = 0.5 + dx * sin + dy * cos;
            break;
          }

          case "perspective": {
            const depth = 1 + dx * 0.4 + dy * 0.25;

            x = 0.5 + dx / depth;
            y = 0.5 + dy / depth;
            break;
          }

          case "reset":
            x = u;
            y = v;
            break;
        }

        return { x, y };
      }

      function updatePresetButtons() {
        document
          .querySelectorAll("#warpPresets [data-preset]")
          .forEach((button) => {
            const active = button.dataset.preset === activePreset;

            button.classList.toggle("btn-primary", active);
            button.classList.toggle("btn-outline-light", !active);

            button.setAttribute("aria-pressed", String(active));
          });

        $("warpStrength").disabled = !activePreset;
      }

      function applyPreset(mode) {
        if (!ready || loading || drag >= 0) return;

        remember();
        if (mode === "reset") {
          activePreset = null;

          $("warpStrength").value = 100;
          $("warpStrengthValue").textContent = "100%";
        } else {
          activePreset = mode;
        }

        const strength = Number($("warpStrength").value) / 100;

        for (let i = 0; i < points.length; i++) {
          if (locked.has(i)) continue;
          const u = (i % cols) / (cols - 1);
          const v = Math.floor(i / cols) / (rows - 1);

          const p = calculatePreset(mode, u, v);

          const x = clamp(u + (p.x - u) * strength);
          const y = clamp(v + (p.y - v) * strength);

          points[i] = { x, y };

          pending.set(i, {
            type: "warp.update",
            pointIndex: i,
            x,
            y,
          });
        }

        updatePresetButtons();

        controls();
        draw();
        flush();
      }

      document.querySelectorAll("[data-preset]").forEach((button) => {
        button.addEventListener("click", () => {
          applyPreset(button.dataset.preset);
        });
      });

      $("warpStrength").addEventListener("input", () => {
        $("warpStrengthValue").textContent = $("warpStrength").value + "%";

        if (activePreset) {
          applyPreset(activePreset);
        }
      });

      updatePresetButtons();

      let coverItems = [],
        coverFiles = [],
        coverLoaded = false;
      const coverUrl = (name) =>
        "/api/cover/image?name=" + encodeURIComponent(name);

      const normalizeCoverAspect = (value) =>
        ["fit", "fill", "stretch"].includes(value) ? value : "fit";
      const coverObjectFit = (value) =>
        ({ fit: "contain", fill: "cover", stretch: "fill" })[
          normalizeCoverAspect(value)
        ];

      function coverTotal() {
        $("coverTotal").textContent =
          coverItems.length +
          " images / " +
          coverItems.reduce((a, x) => a + (Number(x.seconds) || 0), 0) +
          " seconds";
      }

      function renderCover() {
        $("coverLibrary").replaceChildren();
        $("coverPlaylist").replaceChildren();
        $("imageCount").textContent = coverFiles.length + " images";
        for (const name of coverFiles) {
          const col = document.createElement("div");
          col.className = "col";

          const card = document.createElement("div");
          card.className = "card card-body p-2 h-100";

          const img = document.createElement("img");
          img.src = coverUrl(name);
          img.style.cssText =
            "width:100%;aspect-ratio:16/9;object-fit:contain;background:black";

          const label = document.createElement("div");
          label.className = "media-card-name";
          label.title = name;
          label.setAttribute("data-no-translate", "");
          label.textContent = name;

          const add = document.createElement("button");

          add.className = "btn btn-success btn-sm gallery-btn flex-grow-1";
          add.title = "Add to playlist";
          add.setAttribute("aria-label", "Add to playlist");

          add.innerHTML = `
          <i class="fa-solid fa-plus" aria-hidden="true"></i>
        `;

          add.onclick = () => {
            coverItems.push({
              name,
              seconds: 10,
              aspect: "fit",
            });

            renderCover();

            scheduleCoverSave();
          };

          const del = document.createElement("button");

          del.className = "btn btn-outline-danger btn-sm gallery-btn";
          del.title = "Delete file";
          del.setAttribute("aria-label", "Delete file");

          del.innerHTML = `
          <i class="fa-solid fa-trash" aria-hidden="true"></i>
        `;

          del.onclick = async () => {
            if (!confirm("Delete " + name + "?")) return;

            try {
              await api(
                "/api/cover/delete?name=" + encodeURIComponent(name),
                {},
              );

              coverItems = coverItems.filter((x) => x.name !== name);

              await waitCover(
                () => api("/api/cover/list"),
                (x) => !x.files.includes(name),
              );

              await loadCoverFiles();

              scheduleCoverSave();
            } catch (e) {
              $("coverMessage").textContent = e.message;
            }
          };
          const actions = document.createElement("div");

          actions.className = "media-card-footer";

          actions.append(label, del);

          card.append(img, actions);

          col.append(card);

          $("coverLibrary").append(col);
        }

        coverItems.forEach((item, i) => {
          const row = document.createElement("div");
          row.className =
            "d-flex align-items-center gap-2 border rounded p-2 mb-2 flex-wrap";

          const img = document.createElement("img");
          img.src = coverUrl(item.name);
          img.style.cssText = "width:80px;height:45px;background:black";
          img.style.objectFit = coverObjectFit(item.aspect);

          const label = document.createElement("span");
          label.className = "flex-grow-1 text-break";
          label.textContent = i + 1 + ". " + item.name;

          const seconds = document.createElement("input");
          seconds.type = "number";
          seconds.min = 1;
          seconds.max = 86400;
          seconds.step = 1;
          seconds.value = item.seconds;
          seconds.className = "form-control";
          seconds.style.width = "85px";
          seconds.setAttribute("aria-label", "Duration in seconds");
          seconds.oninput = () => {
            item.seconds = Number(seconds.value);
            coverTotal();

            scheduleCoverSave();
          };
          const aspect = document.createElement("select");
          aspect.className = "form-select";
          aspect.style.width = "190px";
          aspect.setAttribute("aria-label", "Aspect ratio for " + item.name);
          aspect.title = "Aspect Ratio";
          for (const [value, title] of [
            ["fit", "Fit — Black bars"],
            ["fill", "Fill — Crop to screen"],
            ["stretch", "Stretch — Full screen"],
          ]) {
            aspect.add(new Option(title, value));
          }
          aspect.value = normalizeCoverAspect(item.aspect);
          aspect.onchange = () => {
            item.aspect = aspect.value;
            img.style.objectFit = coverObjectFit(item.aspect);
            scheduleCoverSave();
          };
          row.append(
            img,
            label,
            seconds,
            document.createTextNode("sec"),
            aspect,
          );
          for (const [title, fn, disabled] of [
            [
              "↑",
              () => {
                [coverItems[i - 1], coverItems[i]] = [
                  coverItems[i],
                  coverItems[i - 1],
                ];
              },
              i === 0,
            ],
            [
              "↓",
              () => {
                [coverItems[i + 1], coverItems[i]] = [
                  coverItems[i],
                  coverItems[i + 1],
                ];
              },
              i === coverItems.length - 1,
            ],
            ["Remove", () => coverItems.splice(i, 1), false],
          ]) {
            const b = document.createElement("button");
            b.className = "btn btn-outline-light btn-sm";
            b.textContent = title;
            b.disabled = disabled;
            b.onclick = () => {
              fn();

              renderCover();

              scheduleCoverSave();
            };
            row.append(b);
          }
          $("coverPlaylist").append(row);
        });
        coverTotal();
      }

      function updateCoverSettings() {
        const enabled = $("coverEnabled");
        const loop = $("coverLoop");
        const returnCover = $("coverReturn");

        if (!enabled.checked) {
          loop.checked = false;
          returnCover.checked = false;

          loop.disabled = true;
          returnCover.disabled = true;

          return;
        }

        if (loop.checked) {
          returnCover.checked = false;
        }

        loop.disabled = returnCover.checked;
        returnCover.disabled = loop.checked;
      }

      ["coverEnabled", "coverLoop", "coverReturn"].forEach((id) => {
        $(id).addEventListener("change", () => {
          updateCoverSettings();

          scheduleCoverSave();
        });
      });

      async function waitCover(get, check) {
        for (let i = 0; i < 40; i++) {
          const s = await get();
          if (check(s)) return s;
          await new Promise((r) => setTimeout(r, 100));
        }
        throw Error("Unity did not confirm the change");
      }

      async function loadCoverFiles() {
        coverFiles = (await api("/api/cover/list")).files;
        renderCover();
      }

      async function loadCover() {
        try {
          if (!coverLoaded) {
            const s = await api("/api/cover/config");
            $("coverEnabled").checked = s.enabled;
            $("coverLoop").checked = s.loop;
            $("coverReturn").checked = s.returnToCover;
            updateCoverSettings();
            coverItems = (s.items || []).map((x) => ({
              ...x,
              aspect: normalizeCoverAspect(x.aspect),
            }));
            coverLoaded = true;
          }
          await loadCoverFiles();
        } catch (e) {
          $("coverMessage").textContent = e.message;
        }
      }

      $("coverFile").onchange = async () => {
        const input = $("coverFile");
        const files = [...input.files];
        if (input.disabled || !files.length) return;
        input.disabled = true;
        try {
          for (let i = 0; i < files.length; i++) {
            const f = files[i];
            $("coverMessage").textContent =
              `Uploading ${i + 1}/${files.length}: ${f.name}`;
            const r = await fetch(
              "/api/cover/upload?name=" + encodeURIComponent(f.name),
              {
                method: "POST",
                headers: { "Content-Type": "application/octet-stream" },
                body: f,
              },
            );
            if (!r.ok) throw Error(await r.text());
          }
          $("coverMessage").textContent = "Upload complete";
        } catch (e) {
          $("coverMessage").textContent = e.message;
        } finally {
          try {
            await loadCoverFiles();
          } catch (e) {
            $("coverMessage").textContent +=
              " — Library refresh failed: " + e.message;
          } finally {
            input.value = "";
            input.disabled = false;
          }
        }
      };

      let coverSaveTimer = null;
      let coverSaving = false;
      let coverSavePending = false;

      function scheduleCoverSave() {
        if (!coverLoaded) return;

        coverSavePending = true;

        clearTimeout(coverSaveTimer);

        $("coverMessage").textContent = "Saving...";

        coverSaveTimer = setTimeout(saveCoverSettings, 500);
      }

      async function saveCoverSettings() {
        if (!coverLoaded || coverSaving || !coverSavePending) return;

        coverSaving = true;
        coverSavePending = false;

        updateCoverSettings();

        const s = {
          enabled: $("coverEnabled").checked,
          loop: $("coverLoop").checked,
          returnToCover: $("coverReturn").checked,

          items: coverItems.map((x) => ({
            name: x.name,
            seconds: Number(x.seconds),
            aspect: normalizeCoverAspect(x.aspect),
          })),
        };

        try {
          if (
            s.items.length > 200 ||
            s.items.some(
              (x) =>
                !Number.isFinite(x.seconds) ||
                x.seconds < 1 ||
                x.seconds > 86400,
            )
          ) {
            throw new Error("Use 1–86400 seconds and at most 200 images");
          }

          await api("/api/cover/config", s);

          await waitCover(
            () => api("/api/cover/config"),
            (x) =>
              x.enabled === s.enabled &&
              x.loop === s.loop &&
              x.returnToCover === s.returnToCover &&
              Array.isArray(x.items) &&
              x.items.length === s.items.length &&
              x.items.every(
                (item, i) =>
                  item.name === s.items[i].name &&
                  Number(item.seconds) === s.items[i].seconds &&
                  item.aspect === s.items[i].aspect,
              ),
          );

          $("coverMessage").textContent = coverSavePending
            ? "Saving..."
            : "All changes saved";
        } catch (e) {
          $("coverMessage").textContent = "Save failed: " + e.message;
        } finally {
          coverSaving = false;

          if (coverSavePending) {
            scheduleCoverSave();
          }
        }
      }

      const tabIds = [
        "cover",
        "video",
        "sound",
        "custom",
        "projection",
        "warp",
        "blend",
        "lidar",
        "summary",
      ];
      const lastTabKey = "screenTools.lastTab";
      function switchTab(tab) {
        if (!tabIds.includes(tab)) tab = "cover";
        try {
          localStorage.setItem(lastTabKey, tab);
        } catch {}
        for (const id of tabIds) {
          const active = id === tab;

          $(id + "Panel").hidden = !active;

          $(id + "Tab").classList.toggle("active", active);

          $(id + "Tab").setAttribute("aria-selected", String(active));
        }

        if (tab === "sound") soundRefresh();
        else soundRelease();
        if (tab === "video") {
          refreshVideos();
          playback();
        } else {
          for (const v of $("mediaList").querySelectorAll("video")) {
            v.pause();
          }

          $("preview").pause();
        }

        if (tab === "custom") {
          customRefresh();
          customPoll();
        } else {
          $("customVideo").pause();
          for (const v of $("customLibrary").querySelectorAll("video,audio"))
            v.pause();
        }
        if (tab === "warp") {
          resizeWarpCanvas();
          loadProjection();
        }
        if (tab === "projection" || tab === "blend") loadProjection();

        if (tab === "cover") {
          loadCover();
        }
      }

      $("customTab").onclick = () => switchTab("custom");
      $("coverTab").onclick = () => switchTab("cover");
      $("warpTab").onclick = () => switchTab("warp");
      $("videoTab").onclick = () => switchTab("video");

      let galleryFiles = [],
        galleryLoading = false;

      function updateCards(s) {
        for (const card of $("mediaList").querySelectorAll(".card")) {
          const active = card.dataset.name === s?.name;
          card.classList.toggle("border-danger", active);
          card.querySelector(".delete-video").disabled = false;
        }
      }

      function renderGallery(files) {
        const root = $("mediaList");
        for (const v of root.querySelectorAll("video")) {
          v.pause();
          v.removeAttribute("src");
          v.load();
        }
        root.replaceChildren();
        $("videoCount").textContent = files.length + " videos";
        for (const name of files) {
          const col = document.createElement("div");
          col.className = "col";
          col.innerHTML = `<div class="card h-100"><div class="ratio ratio-16x9 bg-black rounded-top overflow-hidden"><video muted playsinline preload="metadata" style="object-fit:contain" controls></video></div><div class="card-body p-2 d-flex flex-column"><div class="media-card-footer"><div class="media-card-name video-name" data-no-translate></div><button class="btn btn-outline-danger btn-sm gallery-btn delete-video" type="button" title="Delete" aria-label="Delete"><i class="fa-solid fa-trash" aria-hidden="true"></i></button></div><div class="small text-body-secondary duration">Loading metadata…</div></div></div>`;
          const card = col.querySelector(".card"),
            v = col.querySelector("video"),
            duration = col.querySelector(".duration");
          card.dataset.name = name;
          col.querySelector(".video-name").textContent = name;
          col.querySelector(".video-name").title = name;
          v.onloadedmetadata = () => {
            queueDurations[name] = v.duration;
            queueSignature = "";
            if (latestPlayback) renderQueue(latestPlayback);
            duration.textContent = Number.isFinite(v.duration)
              ? fmt(v.duration)
              : "Unknown duration";
            if (v.duration > 0.1) v.currentTime = Math.min(0.5, v.duration / 2);
          };
          v.onerror = () => {
            duration.textContent = "Browser preview unavailable";
          };
          v.onplay = () => {
            for (const other of root.querySelectorAll("video"))
              if (other !== v) other.pause();
          };
          v.src = "/api/video/stream?name=" + encodeURIComponent(name);

          col.querySelector(".delete-video").onclick = async () => {
            if (!confirm("Delete " + name + "?")) return;
            v.pause();
            v.removeAttribute("src");
            v.load();
            await command("delete", { name });
            setTimeout(() => {
              refreshVideos();
              playback();
            }, 800);
            setTimeout(() => {
              if (v.isConnected && !v.getAttribute("src"))
                v.src = "/api/video/stream?name=" + encodeURIComponent(name);
            }, 1800);
          };
          root.append(col);
        }

        if (!files.length) {
          const empty = document.createElement("p");
          empty.className = "col text-body-secondary";
          empty.textContent = "No videos in StreamingAssets / video";
          root.append(empty);
        }

        updateCards(latestPlayback);
      }

      async function refreshVideos() {
        if (galleryLoading) return;
        galleryLoading = true;
        try {
          const data = await api("/api/video/list");
          const files = data.files;
          const hasVideos = files.length > 0;

          $("playbackSection").hidden = !hasVideos;

          if (!hasVideos) {
            $("preview").pause();
          }

          if (
            JSON.stringify(files) !== JSON.stringify(galleryFiles) ||
            !$("mediaList").children.length
          ) {
            galleryFiles = files;
            renderGallery(files);
          }
        } catch (e) {
          console.warn(e.message);
        } finally {
          galleryLoading = false;
        }
      }

      function progress(n) {
        n = Math.round(n);
        $("uploadProgress").style.width = n + "%";
        $("uploadProgress").textContent = n + "%";
        $("progressTrack").setAttribute("aria-valuenow", n);
      }

      $("videoFile").onchange = () => {
        if ($("videoFile").disabled) return;
        const file = $("videoFile").files[0];
        if (!file) {
          return;
        }

        const xhr = new XMLHttpRequest();
        progress(0);
        $("progressTrack").hidden = false;
        $("videoFile").disabled = true;
        xhr.open(
          "POST",
          "/api/video/upload?name=" + encodeURIComponent(file.name),
        );
        xhr.setRequestHeader("Content-Type", "application/octet-stream");
        xhr.upload.onprogress = (e) => {
          if (e.lengthComputable) progress((100 * e.loaded) / e.total);
        };
        xhr.onload = () => {
          if (xhr.status !== 201) console.warn(xhr.responseText);
          if (xhr.status === 201) {
            progress(100);
            $("videoFile").value = "";
            refreshVideos();
          }
        };
        xhr.onerror = () => {
          console.warn("Connection failed");
        };
        xhr.onloadend = () => {
          $("progressTrack").hidden = true;
          $("videoFile").value = "";
          $("videoFile").disabled = false;
        };
        xhr.send(file);
      };

      async function command(action, extra = {}) {
        try {
          await api("/api/video/control", { action, ...extra });
        } catch (e) {
          console.warn(e.message);
        }
      }

      for (const action of ["play", "pause", "stop"])
        $(action).onclick = () => command(action);
      for (const action of ["mute"])
        $(action).onchange = () =>
          command(action, { enabled: $(action).checked });
      for (const action of ["seek", "volume"])
        $(action).onchange = () =>
          command(action, { value: Number($(action).value) });

      $("volume").oninput = () =>
        ($("volumeLabel").textContent =
          Math.round($("volume").value * 100) + "%");

      const preview = $("preview");
      let previewName = "",
        latestPlayback = null;
      function syncAspect(mode) {
        preview.style.objectFit =
          { fit: "contain", fill: "cover", stretch: "fill" }[mode] || "contain";
      }

      function syncVideo(s) {
        if ($("playbackSection").hidden) {
          $("preview").pause();
          return;
        }
        latestPlayback = s;
        if (!$("syncPreview").checked || !s.name) {
          preview.pause();
          if (previewName) {
            preview.removeAttribute("src");
            preview.load();
            previewName = "";
          }
          return;
        }
        if (previewName !== s.name) {
          previewName = s.name;
          preview.src = "/api/video/stream?name=" + encodeURIComponent(s.name);
          preview.load();
        }
        if (preview.readyState < 1) return;
        const target = Number(s.time) || 0;
        if (Math.abs(preview.currentTime - target) > 0.45 && !preview.seeking) {
          try {
            preview.currentTime = target;
          } catch (e) {}
        }
        if (s.status === "Playing") {
          if (preview.paused)
            preview
              .play()
              .catch(
                () =>
                  ($("previewStatus").textContent =
                    "Preview blocked: click video to retry."),
              );
        } else preview.pause();
      }

      preview.onloadedmetadata = () => {
        if (latestPlayback) syncVideo(latestPlayback);
      };
      preview.onplaying = () =>
        ($("previewStatus").textContent = "Following Unity (muted)");
      preview.onerror = () =>
        ($("previewStatus").textContent =
          "Preview unavailable: check browser codec support.");
      preview.onclick = () => {
        if (latestPlayback) syncVideo(latestPlayback);
      };

      $("syncPreview").onchange = () => {
        if (latestPlayback) syncVideo(latestPlayback);
      };

      document.addEventListener("click", () => {
        if ($("videoPanel").hidden) preview.pause();
      });

      const queueDurations = Object.create(null);
      let queueSignature = "",
        queueBusy = false,
        queueState = null;
      async function queueCommand(action, extra = {}) {
        if (queueBusy) return;
        queueBusy = true;
        try {
          await api("/api/video/control", { action, ...extra });
          await new Promise((r) => setTimeout(r, 350));
        } catch (e) {
          $("queueMessage").textContent = e.message;
        } finally {
          queueBusy = false;
          queueSignature = "";
          await playback();
        }
      }
      function editQueue(fn) {
        if (!queueState || queueBusy) return;
        const q = JSON.parse(JSON.stringify(queueState.queue));
        q.aspects = q.items.map((_, i) => q.aspects?.[i] || "fit");
        fn(q);
        queueCommand("queue-save", { queue: q });
      }
      function renderQueue(s) {
        if (!s.queue) return;
        queueState = s;
        const q = s.queue;
        const sig = JSON.stringify([
          q,
          s.queueActive,
          s.queueIndex,
          queueDurations,
        ]);
        if (sig === queueSignature) return;
        queueSignature = sig;
        $("queueAuto").checked = q.auto;
        $("queueLoop").checked = q.loop;
        const rows = $("queueRows"),
          track = $("queueTrack");
        rows.replaceChildren();
        track.replaceChildren();
        let total = 0,
          unknown = 0;
        const button = (label, fn, disabled = false) => {
          const b = document.createElement("button");
          b.className = "btn btn-sm btn-outline-secondary";
          b.textContent = label;
          b.onclick = fn;
          b.disabled = disabled;
          return b;
        };
        q.items.forEach((name, i) => {
          const d = queueDurations[name];
          if (Number.isFinite(d)) total += d;
          else unknown++;
          const block = button(
            name + " · " + (Number.isFinite(d) ? fmt(d) : "?"),
            () => queueCommand("queue-play", { index: i }),
          );
          block.style.flexGrow = Number.isFinite(d) ? Math.max(1, d) : 1;
          block.style.minWidth = "90px";
          if (s.queueActive && s.queueIndex === i)
            block.className = "btn btn-success btn-sm";
          track.append(block);
          const row = document.createElement("div");
          row.className = "d-flex align-items-center gap-2 mb-2";
          const label = document.createElement("span");
          label.className = "flex-grow-1 text-break";
          label.textContent = i + 1 + ". " + name;
          const aspect = document.createElement("select");
          aspect.className = "form-select form-select-sm w-auto";
          aspect.setAttribute("aria-label", "Aspect Ratio for " + name);
          for (const [value, text] of [
            ["fit", "Fit — Black bars"],
            ["fill", "Fill — Crop to screen"],
            ["stretch", "Stretch — Full screen"],
          ])
            aspect.add(new Option(text, value));
          aspect.value = q.aspects?.[i] || "fit";
          aspect.disabled = !!s.queueActive;
          aspect.onchange = () =>
            editQueue((q) => (q.aspects[i] = aspect.value));
          row.append(
            label,
            aspect,
            button(
              "↑",
              () =>
                editQueue((q) => {
                  [q.items[i - 1], q.items[i]] = [q.items[i], q.items[i - 1]];
                  [q.aspects[i - 1], q.aspects[i]] = [
                    q.aspects[i],
                    q.aspects[i - 1],
                  ];
                }),
              s.queueActive || i === 0,
            ),
            button(
              "↓",
              () =>
                editQueue((q) => {
                  [q.items[i + 1], q.items[i]] = [q.items[i], q.items[i + 1]];
                  [q.aspects[i + 1], q.aspects[i]] = [
                    q.aspects[i],
                    q.aspects[i + 1],
                  ];
                }),
              s.queueActive || i === q.items.length - 1,
            ),
            button(
              "Remove",
              () =>
                editQueue((q) => {
                  q.items.splice(i, 1);
                  q.aspects.splice(i, 1);
                }),
              s.queueActive,
            ),
          );
          rows.append(row);
        });
        $("queueTotal").textContent =
          q.items.length +
          " videos · " +
          fmt(total) +
          (unknown ? " + " + unknown + " unknown durations" : "");
      }
      $("queueAuto").onchange = () =>
        editQueue((q) => (q.auto = $("queueAuto").checked));
      $("queueLoop").onchange = () =>
        editQueue((q) => (q.loop = $("queueLoop").checked));

      let customSeekPending = false,
        customSeekGeneration = 0,
        customSeeking = false,
        customSeekIndex = -1,
        customAudioBusy = false,
        customVolumeEditing = false,
        customMuted = false;
      let customState = null,
        customBusy = false,
        customSelected = -1,
        customSignature = "",
        customLocalError = "",
        customMedia = [],
        customDurations = {},
        customPolling = false;
      const customButton = (text, fn, disabled = false) => {
        const b = document.createElement("button");
        b.className =
          "btn btn-sm " +
          (text === "+ Add to Timeline"
            ? "btn-success"
            : text === "Remove"
              ? "btn-danger"
              : "btn-outline-light");
        b.textContent = text;
        b.onclick = fn;
        b.disabled = disabled;
        return b;
      };
      const mlIconButton = (kind, muted, fn, disabled) => {
        const label = kind === "delete" ? "Remove" : muted ? "Unmute" : "Mute";
        const b = customButton(label, fn, disabled);
        b.classList.add("ml-icon-button");
        b.title = label;
        b.setAttribute("aria-label", label);
        if (kind !== "delete") b.setAttribute("aria-pressed", String(!!muted));
        const icon = kind === "delete" ? "trash" : muted ? "volume-xmark" : "volume-high";
        b.innerHTML = '<i class="fa-solid fa-' + icon + ' fa-size-18" aria-hidden="true"></i>';
        return b;
      };
      const customDuration = (x) => Number(x.duration) || 0;
      async function customCommand(action, extra = {}) {
        if (customBusy) return;
        customBusy = true;
        customLocalError = "";
        try {
          await api("/api/video/control", {
            action: "custom-" + action,
            ...extra,
          });
          await new Promise((r) => setTimeout(r, 350));
        } catch (e) {
          customLocalError = e.message;
          console.warn(e.message);
        } finally {
          customBusy = false;
          customSignature = "";
          await customPoll();
        }
      }
      function customEdit(fn) {
        if (!customState || customBusy || customState.running || mlDrag) return;
        const c = JSON.parse(JSON.stringify(customState.config));
        if (c.version !== 2) {
          console.warn("Update Unity CustomTimelineManager before editing.");
          return;
        }
        fn(c);
        const error = mlValidate(c);
        if (error) { customLocalError = error; console.warn(error); customSignature = ""; customRender(customState); return; }
        customCommand("save", { custom: c });
      }
      async function customRefresh() {
        try {
          const [a, b, c] = await Promise.all([
            api("/api/cover/list"),
            api("/api/video/list"),
            api("/api/sound/list").catch(() => ({ files: [] })),
          ]);
          customMedia = [
            ...a.files.map((name) => ({ name, type: "image" })),
            ...b.files.map((name) => ({ name, type: "video" })),
            ...c.files.map((f) => ({ name: f.name, type: "sound" })),
          ];
          customLibrary();
          for (const x of customMedia.filter(
            (x) => x.type !== "image" && customDurations[x.type + ":" + x.name] === undefined,
          )) {
            const v = document.createElement(
              x.type === "sound" ? "audio" : "video",
            );
            v.preload = "metadata";
            v.onloadedmetadata = () => {
              customDurations[x.type + ":" + x.name] = Number.isFinite(v.duration)
                ? v.duration
                : 0;
              v.removeAttribute("src");
              v.load();
              customSignature = "";
            };
            v.src =
              "/api/" + x.type + "/stream?name=" + encodeURIComponent(x.name);
          }
        } catch (e) {
          console.warn(e.message);
        }
      }
      let customLibrarySignature = "";
      function customLibrary() {
        const root = $("customLibrary");
        const files = customMedia.filter(
          (x) =>
            $("customFilter").value === "all" ||
            $("customFilter").value === x.type,
        );
        const locked = !customState || customState.index >= 0 || customState.config.version !== 2;
        const signature = JSON.stringify(files);
        if (signature === customLibrarySignature) {
          for (const button of root.querySelectorAll("button"))
            button.disabled = locked || button.dataset.previewOnly === "true";
          return;
        }
        customLibrarySignature = signature;
        for (const v of root.querySelectorAll("video,audio")) {
          v.pause();
          v.removeAttribute("src");
          v.load();
        }
        root.replaceChildren();
        for (const x of files) {
          const col = document.createElement("div"),
            card = document.createElement("div");
          card.className = "card card-body gap-2 h-100";
          card.style.minWidth = "0";
          col.style.minWidth = "0";
          const label = document.createElement("span");
          label.textContent = x.name;
          label.className = "text-truncate";
          label.title = x.name;
          label.setAttribute("data-no-translate", "");
          const media = document.createElement(
            x.type === "image" ? "img" : x.type === "sound" ? "audio" : "video",
          );
          media.style.cssText =
            "width:100%;aspect-ratio:16/9;object-fit:contain;background:#111";
          if (x.type === "image") {
            media.src = coverUrl(x.name);
            media.alt = x.name;
          } else if (x.type === "sound") {
            media.controls = true;
            media.preload = "metadata";
            media.style.cssText = "width:100%;min-width:0";
            media.src = "/api/sound/stream?name=" + encodeURIComponent(x.name);
            media.onplay = () => {
              for (const other of root.querySelectorAll("video,audio"))
                if (other !== media) other.pause();
            };
          } else {
            media.controls = true;
            media.muted = true;
            media.playsInline = true;
            media.preload = "metadata";
            media.setAttribute("aria-label", "Preview " + x.name);
            media.onloadedmetadata = () => {
              if (media.duration > 0.1)
                media.currentTime = Math.min(0.5, media.duration / 2);
            };
            media.onplay = () => {
              for (const other of root.querySelectorAll("video,audio"))
                if (other !== media) other.pause();
            };
            media.src = "/api/video/stream?name=" + encodeURIComponent(x.name);
          }
          if (x.type === "sound") {
            const preview = document.createElement("div");
            preview.style.cssText =
              "aspect-ratio:16/9;display:flex;align-items:center;justify-content:center;background:#111;min-width:0";
            preview.append(media);
            const supported = /\.(mp3|wav|ogg)$/i.test(x.name);
            const add = customButton(
              supported
                ? "+ Add to Timeline"
                : "Preview only (unsupported format)",
              () =>
                mlAddClip(x),
              locked || !supported,
            );
            add.dataset.previewOnly = String(!supported);
            add.classList.add("mt-auto");
            card.append(preview, label, add);
          } else {
            const add = customButton(
              "+ Add to Timeline",
              () =>
                mlAddClip(x),
              locked,
            );
            add.classList.add("mt-auto");
            card.append(media, label, add);
          }
          col.append(card);
          root.append(col);
        }
      }
      // Multi-layer timeline: V1–V8 are visual priority lanes, A1–A8 are mixed audio.
      const mlLabelWidth = 66;
      let mlDrag = null, mlScale = 12;
      const mlAudio = (x) => x.type === "sound";
      const mlRound = (n) => Math.round(n * 100) / 100;
      const mlEnd = (c) => Math.max(0, ...c.items.map(x => Number(x.start) + customDuration(x)));
      const mlLane = (x) => (mlAudio(x) ? "A" : "V") + (x.layer + 1);
      const mlValidate = (c) => {
        if (c.items.length > 200) return "Maximum 200 clips.";
        for (const x of c.items) {
          if (!Number.isFinite(x.start) || !Number.isFinite(x.duration) || x.start < 0 || x.duration < .05 || x.duration > 86400 || x.start + x.duration > 604800)
            return "Invalid start time or duration.";
          if (!Number.isInteger(x.layer) || x.layer < 0 || x.layer >= (mlAudio(x) ? c.audioLayers : c.visualLayers)) return "Invalid layer.";
        }
        for (let i = 0; i < c.items.length; i++) for (let j = i + 1; j < c.items.length; j++) {
          const a = c.items[i], b = c.items[j];
          if (mlAudio(a) === mlAudio(b) && a.layer === b.layer && a.start < b.start + b.duration - .0001 && b.start < a.start + a.duration - .0001)
            return "Clips overlap on " + mlLane(a) + ". Move one clip to another layer.";
        }
        return "";
      };
      // Pointer drag keeps the clip DOM stable while Unity status is polled.
      const mlConfigKey = c => JSON.stringify([c.version, c.visualLayers, c.audioLayers, c.items]);
      const mlCanDrag = () => !!customState && !customBusy &&
        !customState.running && !(customState.index >= 0) &&
        customState.config?.version === 2 && !$("customPanel").hidden;

      function mlClearPreview(d) {
        d.ghost?.remove();
        d.ghost = null;
        d.area?.classList.remove("ml-drop");
        d.area = null;
        d.target = null;
      }
      function mlPreviewDrag(d, e) {
        mlClearPreview(d);
        const area = document.elementFromPoint(e.clientX, e.clientY)?.closest(".ml-area");
        if (!area || !$("customTrack").contains(area) ||
            area.dataset.mlAudio !== String(d.audio)) return;
        const layer = Number(area.dataset.mlLayer);
        const start = mlRound(Math.max(0, (e.clientX - area.getBoundingClientRect().left - d.offset) / d.scale));
        const config = JSON.parse(JSON.stringify(d.config));
        config.items[d.index].start = start;
        config.items[d.index].layer = layer;
        const error = mlValidate(config);

        const ghost = d.source.cloneNode(true);
        ghost.removeAttribute("title");
        ghost.setAttribute("aria-hidden", "true");
        ghost.tabIndex = -1;
        ghost.draggable = false;
        ghost.style.left = start * d.scale + "px";
        ghost.style.pointerEvents = "none";
        ghost.style.opacity = ".85";
        ghost.style.zIndex = "5";
        ghost.style.outline = error ? "2px solid #dc3545" : "2px solid #22c55e";
        ghost.style.cursor = "grabbing";
        area.append(ghost);
        if (!error) area.classList.add("ml-drop");
        d.ghost = ghost;
        d.area = area;
        d.target = { start, layer, error };
      }
      function mlFinishDrag(e, cancel = false) {
        const d = mlDrag;
        if (!d || (e && e.pointerId !== d.pointerId)) return;
        const stillEditable = mlCanDrag() && mlConfigKey(customState.config) === d.key;
        if (!cancel && stillEditable && d.moved) mlPreviewDrag(d, e);
        const target = d.target;
        mlClearPreview(d);
        d.source.style.opacity = "";
        d.source.style.cursor = d.cursor;
        mlDrag = null;
        if (d.source.hasPointerCapture(d.pointerId)) d.source.releasePointerCapture(d.pointerId);
        if (!cancel && stillEditable) {
          customSelected = d.index;
          if (d.moved && target && !target.error &&
              (d.config.items[d.index].start !== target.start ||
               d.config.items[d.index].layer !== target.layer)) {
            customEdit(c => {
              c.items[d.index].start = target.start;
              c.items[d.index].layer = target.layer;
            });
          } else if (d.moved && target?.error) {
            console.warn(target.error);
          }
        }
        customSignature = "";
        if (customState && !$("customPanel").hidden) customRender(customState);
      }
      function mlBindDrag(block, x, i, c, scale, locked) {
        block.draggable = false;
        if (locked) return;
        block.style.touchAction = "none";
        block.style.userSelect = "none";
        block.style.cursor = "grab";
        block.onpointerdown = e => {
          if (e.button !== 0 || mlDrag || !mlCanDrag() ||
              mlConfigKey(customState.config) !== mlConfigKey(c)) return;
          e.preventDefault();
          try { block.setPointerCapture(e.pointerId); } catch (_) { return; }
          mlDrag = {
            pointerId: e.pointerId, source: block, index: i, audio: mlAudio(x),
            config: JSON.parse(JSON.stringify(c)), key: mlConfigKey(c), scale,
            offset: e.clientX - block.getBoundingClientRect().left,
            x: e.clientX, y: e.clientY, moved: false, cursor: block.style.cursor
          };
          block.style.cursor = "grabbing";
        };
        block.onpointermove = e => {
          const d = mlDrag;
          if (!d || d.source !== block || d.pointerId !== e.pointerId) return;
          e.preventDefault();
          if (!d.moved && Math.hypot(e.clientX-d.x, e.clientY-d.y) < 4) return;
          d.moved = true;
          block.style.opacity = ".4";
          mlPreviewDrag(d, e);
        };
        block.onpointerup = e => {
          if (mlDrag?.source !== block || mlDrag.pointerId !== e.pointerId) return;
          e.preventDefault();
          if (Math.hypot(e.clientX-mlDrag.x, e.clientY-mlDrag.y) >= 4) mlDrag.moved = true;
          mlFinishDrag(e);
        };
        block.onpointercancel = block.onlostpointercapture = e => {
          if (mlDrag?.source === block) mlFinishDrag(e, true);
        };
      }
      window.addEventListener("blur", () => mlFinishDrag(null, true));

      function mlAddClip(x) {
        customEdit(c => {
          const layer = Number($(mlAudio(x) ? "mlAudioTarget" : "mlVisualTarget").value) || 0;
          const start = mlRound(Math.max(0, ...c.items.filter(y => mlAudio(y) === mlAudio(x) && y.layer === layer).map(y => y.start + y.duration)));
          const duration = x.type === "image" ? 10 : Math.max(.05, mlRound(customDurations[x.type + ":" + x.name] || 10));
          c.items.push({ ...x, layer, start, duration, aspect: "fit", mute: false });
          customSelected = c.items.length - 1;
        });
      }
      function mlChangeLayers(audio, delta) {
        customEdit(c => {
          const k = audio ? "audioLayers" : "visualLayers";
          if (delta < 0 && c.items.some(x => mlAudio(x) === audio && x.layer === c[k]-1)) {
            console.warn("Remove clips from the last layer first.");
            return;
          }
          c[k] = Math.max(1, Math.min(8, c[k]+delta));
        });
      }
      $("mlAddVisual").onclick = () => mlChangeLayers(false, 1);
      $("mlAddAudio").onclick = () => mlChangeLayers(true, 1);
      $("mlRemoveVisual").onclick = () => mlChangeLayers(false, -1);
      $("mlRemoveAudio").onclick = () => mlChangeLayers(true, -1);
      function mlSelectLayers(id, count, prefix, locked) {
        const select = $(id), old = Number(select.value) || 0;
        select.replaceChildren(...Array.from({length:count}, (_,i) => new Option(prefix+(i+1), String(i))));
        select.value = String(Math.min(old,count-1)); select.disabled = locked;
      }
      function tv2Position(s) {
        const head = $("tv2Playhead");
        head.hidden = !s.running;
        head.style.left = mlLabelWidth + (s.time || 0) * mlScale + "px";
      }
      $("tv2Zoom").oninput = () => { customSignature = ""; if (customState) customRender(customState); };
      function mlPlaceholder() {
        const el = document.createElement("span");
        el.className = "ml-placeholder";
        el.setAttribute("aria-hidden", "true");
        return el;
      }
      function mlNumber(value, min, max, label, locked, change) {
        const el = document.createElement("input");
        el.type = "number"; el.step = ".01"; el.min = min; el.max = max;
        el.value = mlRound(value); el.className = "form-control form-control-sm";
        el.setAttribute("aria-label", label); el.disabled = locked;
        el.onchange = () => {
          if (!el.checkValidity() || el.value === "") { el.value = mlRound(value); return; }
          change(Number(el.value));
        };
        const wrap = document.createElement("label"); wrap.textContent = label; wrap.append(el);
        return wrap;
      }
      function customRender(s) {
        if (mlDrag) return;
        const c = s.config, locked = !!s.running || s.index >= 0 || c.version !== 2;
        if (c.version !== 2) {
          console.warn("Multi-layer timeline requires the updated Unity scripts.");
          return;
        }
        const zoom = Number($("tv2Zoom").value);
        const total = mlEnd(c), span = Math.max(30, total + 5);
        const viewport = $("tv2Scroll").clientWidth || 800;
        const scale = Math.min(2000000 / span, Math.max(2, (viewport - mlLabelWidth) / span) * (1 + zoom / 20));
        mlScale = scale; tv2Position(s);
        const sig = JSON.stringify([c, locked, customSelected, customDurations, zoom, viewport, s.activeIndices, s.visualIndex]);
        if (sig === customSignature) return;
        customSignature = sig;
        $("customAuto").checked = c.autoPlay; $("customLoop").checked = c.loop;
        $("customAuto").disabled = $("customLoop").disabled = locked;
        mlSelectLayers("mlVisualTarget", c.visualLayers, "V", locked);
        mlSelectLayers("mlAudioTarget", c.audioLayers, "A", locked);
        $("mlVisualCount").textContent = c.visualLayers + (c.visualLayers === 1 ? " layer" : " layers");
        $("mlAudioCount").textContent = c.audioLayers + (c.audioLayers === 1 ? " layer" : " layers");
        $("mlAddVisual").disabled = locked || c.visualLayers >= 8;
        $("mlAddAudio").disabled = locked || c.audioLayers >= 8;
        $("mlRemoveVisual").disabled = locked || c.visualLayers <= 1 || c.items.some(x => !mlAudio(x) && x.layer === c.visualLayers - 1);
        $("mlRemoveAudio").disabled = locked || c.audioLayers <= 1 || c.items.some(x => mlAudio(x) && x.layer === c.audioLayers - 1);
        customLibrary();
        const rows = $("customRows"), track = $("customTrack"), ruler = $("tv2Ruler");
        rows.replaceChildren(); track.replaceChildren(); ruler.replaceChildren();
        $("tv2Canvas").style.width = mlLabelWidth + span * scale + "px";
        const tickOptions = [.1,.2,.5,1,2,5,10,15,30,60,120,300,600,1800,3600,7200,21600,86400];
        const step = tickOptions.find(n => n*scale >= 75) || 86400;
        for (let t=0; t<=span; t+=step) {
          const tick = document.createElement("span");
          tick.className = "ml-tick"; tick.style.left = mlLabelWidth + t*scale + "px";
          tick.textContent = step < 1 ? t.toFixed(1)+"s" : fmt(t);
          ruler.append(tick);
        }
        for (const audio of [false, true]) {
          const count = audio ? c.audioLayers : c.visualLayers;
          for (let layer=count-1;layer>=0;layer--) {
            const lane = document.createElement("div"), label = document.createElement("div"), area = document.createElement("div");
            lane.className = "ml-lane"; label.className = "ml-label"; area.className = "ml-area";
            label.textContent = (audio?"A":"V")+(layer+1);
            label.title = audio ? "Audio layer" : "Visual layer";
            area.style.backgroundSize = step*scale+"px 100%";
            area.dataset.mlAudio = String(audio);
            area.dataset.mlLayer = String(layer);
            c.items.forEach((x,i) => {
              if (mlAudio(x) !== audio || x.layer !== layer) return;
              const block = document.createElement("button");
              block.type = "button";
              block.className = "ml-clip ml-"+x.type+(customSelected===i?" selected":"")+(s.activeIndices?.includes(i)?" playing":"")+(s.visualIndex===i?" visible-clip":"")+(x.mute?" muted":"");
              block.style.left = x.start*scale+"px"; block.style.width = Math.max(1,x.duration*scale)+"px";
              block.title = x.name+" · "+mlRound(x.start)+"s – "+mlRound(x.start+x.duration)+"s";
              const name=document.createElement("span"); name.textContent = x.name; name.setAttribute("data-no-translate","");
              block.append(name);
              block.onclick = e => {
                // Pointer users select on release; keep keyboard activation available.
                if (!locked && e.detail !== 0) return;
                customSelected = i; customSignature = "";
                customRender(customState || s);
              };
              mlBindDrag(block, x, i, c, scale, locked);
              area.append(block);
            });
            lane.append(label,area); track.append(lane);
          }
        }
        c.items.forEach((x,i) => {
          const row = document.createElement("div"); row.className="ml-property"+(i===customSelected?" selected":"");
          const name=document.createElement("button"); name.type="button"; name.className="ml-property-name"; name.textContent=x.name; name.title=x.name; name.setAttribute("data-no-translate","");
          name.onclick=()=>{customSelected=i;customSignature="";customRender(s);};
          const layer=document.createElement("select");
          layer.className="form-select form-select-sm"; layer.setAttribute("aria-label","Layer");
          for(let j=0;j<(mlAudio(x)?c.audioLayers:c.visualLayers);j++) layer.add(new Option((mlAudio(x)?"A":"V")+(j+1),String(j)));
          layer.value=String(x.layer); layer.disabled=locked;
          layer.onchange=()=>customEdit(d=>d.items[i].layer=Number(layer.value));
          row.append(name,layer,
            mlNumber(x.start,0,604800,"Start (s)",locked,n=>customEdit(d=>d.items[i].start=n)),
            mlNumber(x.duration,.05,86400,"Duration (s)",locked,n=>customEdit(d=>d.items[i].duration=n)));
          if(x.type!=="sound") {
            const aspect=document.createElement("select"); aspect.className="form-select form-select-sm"; aspect.setAttribute("aria-label","Aspect");
            for(const a of ["fit","fill","stretch"]) aspect.add(new Option(a,a));
            aspect.value=x.aspect; aspect.disabled=locked; aspect.onchange=()=>customEdit(d=>d.items[i].aspect=aspect.value); row.append(aspect);
          } else row.append(mlPlaceholder());
          if(x.type!=="image") row.append(mlIconButton("mute",x.mute,()=>customEdit(d=>d.items[i].mute=!x.mute),locked));
          else row.append(mlPlaceholder());
          row.append(mlIconButton("delete",false,()=>customEdit(d=>{d.items.splice(i,1);customSelected=-1;}),locked));
          rows.append(row);
        });
        $("customTotal").textContent=c.items.length+" clips · "+fmt(total);
        $("tv2Counts").textContent=c.visualLayers+" visual · "+c.audioLayers+" audio";
      }
      window.addEventListener("resize", () => { customSignature=""; if(customState && !$("customPanel").hidden) customRender(customState); });
      async function customPoll() {
        if (customPolling || customBusy || $("customPanel").hidden) return;
        customPolling = true;
        const generation = customSeekGeneration;
        try {
          const s = await api("/api/custom/status");
          if (
            !s.config ||
            generation !== customSeekGeneration ||
            customSeekPending
          )
            return;
          customState = s;
          customRender(s);
          const x = s.config.items[s.visualIndex],
            v = $("customVideo"),
            im = $("customImage");
          im.hidden = !x || x.type !== "image";
          v.hidden = !x || x.type !== "video";
          if (x) {
            const fit =
              { fit: "contain", fill: "cover", stretch: "fill" }[x.aspect] ||
              "contain";
            im.style.objectFit = v.style.objectFit = fit;
            if (x.type === "image") {
              if (im.getAttribute("src") !== coverUrl(x.name))
                im.src = coverUrl(x.name);
              v.pause();
            } else if (x.type === "sound") {
              v.pause();
            } else {
              const url =
                "/api/video/stream?name=" + encodeURIComponent(x.name);
              if (v.getAttribute("src") !== url) v.src = url;
              if (
                !customSeeking &&
                v.readyState >= 1 &&
                Math.abs(v.currentTime - s.visualTime) > 0.6
              )
                v.currentTime = Math.min(s.visualTime, Number.isFinite(v.duration) ? Math.max(0,v.duration-.05) : s.visualTime);
              if (s.running && s.status !== "Paused" && (!Number.isFinite(v.duration) || s.visualTime < v.duration)) v.play().catch(() => {});
              else v.pause();
            }
          } else v.pause();
          const seek = $("customSeek");
          if (!customSeeking) {
            seek.disabled = !s.seekable || !(s.duration > 0);
            seek.max = s.duration || 0;
            seek.value = s.time || 0;
            $("customStatus").textContent =
              (x ? x.name + " · " : "") +
              s.status +
              " · " +
              fmt(s.time) +
              " / " +
              fmt(s.duration);
          }
          console.warn(s.error || customLocalError || (s.config.version !== 2 ? "Update Unity scripts to enable multi-layer timeline." : ""));
          for (const id of [
            "customPlay",
            "customPause",
            "customStop",
            "customPrev",
            "customNext",
          ])
            $(id).disabled = s.config.version !== 2 || !s.config.items.length;
        } catch (e) {
          console.warn(e.message);
        } finally {
          customPolling = false;
        }
      }
      const cs = $("customSeek"),
        cv = $("customVolume");
      function beginCustomSeek() {
        if (!customSeeking) {
          customSeekIndex = customState?.index ?? -1;
          customSeeking = true;
          customSeekGeneration++;
        }
      }
      cs.onpointerdown = beginCustomSeek;
      cs.oninput = () => {
        beginCustomSeek();
        $("customStatus").textContent =
          fmt(Number(cs.value)) + " / " + fmt(Number(cs.max));
      };
      cs.onchange = async () => {
        beginCustomSeek();
        const index = customSeekIndex,
          value = Number(cs.value);
        if (customSeekPending) return;
        customSeekPending = true;
        customSeekGeneration++;
        try {
          if (customState?.running) {
            await api("/api/video/control", {
              action: "custom-seek",
              index,
              value,
            });
            await new Promise((r) => setTimeout(r, 500));
          }
        } catch (e) {
          console.warn(e.message);
        } finally {
          customSeekPending = false;
          customSeeking = false;
          customSeekGeneration++;
          await customPoll();
        }
      };
      cs.onpointercancel = () => {
        if (!customSeekPending) {
          customSeeking = false;
          customSeekGeneration++;
        }
      };
      cs.onblur = () => {
        if (!customSeekPending) {
          customSeeking = false;
          customSeekGeneration++;
        }
      };
      cs.onpointerup = () => {
        if (!customSeekPending) {
          customSeeking = false;
          customSeekGeneration++;
        }
      };
      function customAudioDisplay(s) {
        customMuted = !!s.mute;
        $("customMute").setAttribute("aria-pressed", String(customMuted));
        $("customMute").title = customMuted ? "Unmute" : "Mute";
        $("customMute").setAttribute("aria-label", $("customMute").title);
        $("customSoundIcon").classList.toggle("fa-volume-high", !customMuted);
        $("customSoundIcon").classList.toggle("fa-volume-xmark", customMuted);
        if (!customVolumeEditing) {
          cv.value = Math.round((s.volume ?? 1) * 100);
          $("customVolumeLabel").textContent = cv.value + "%";
        }
      }
      async function customAudioPoll() {
        if (customAudioBusy || $("customPanel").hidden) return;
        try {
          const s = await api("/api/video/status");
          if (!customAudioBusy) customAudioDisplay(s);
        } catch (e) {
          console.warn(e.message);
        }
      }
      async function customAudio(action, extra) {
        if (customAudioBusy) return;
        customAudioBusy = true;
        try {
          await api("/api/video/control", { action, ...extra });
          await new Promise((r) => setTimeout(r, 350));
        } catch (e) {
          console.warn(e.message);
        } finally {
          customAudioBusy = false;
          customVolumeEditing = false;
          await customAudioPoll();
        }
      }
      cv.oninput = () => {
        customVolumeEditing = true;
        $("customVolumeLabel").textContent = cv.value + "%";
      };
      cv.onchange = () =>
        customAudio("volume", { value: Number(cv.value) / 100 });
      cv.onpointercancel = () => {
        customVolumeEditing = false;
      };
      $("customMute").onclick = () =>
        customAudio("mute", { enabled: !customMuted });
      setInterval(customAudioPoll, 500);
      $("customFilter").onchange = customLibrary;
      $("customAuto").onchange = () =>
        customEdit((c) => (c.autoPlay = $("customAuto").checked));
      $("customLoop").onchange = () =>
        customEdit((c) => (c.loop = $("customLoop").checked));
      $("customPlay").onclick = () =>
        customCommand("play", {
          index: -1,
        });
      for (const a of ["Pause", "Stop", "Prev", "Next"])
        $("custom" + a).onclick = () => customCommand(a.toLowerCase());
      setInterval(customPoll, 500);

      let polling = false;

      function fmt(n) {
        n = Math.max(0, Math.floor(n || 0));
        return Math.floor(n / 60) + ":" + String(n % 60).padStart(2, "0");
      }

      async function playback() {
        if (polling || $("videoPanel").hidden) return;
        polling = true;
        try {
          const s = await api("/api/video/status");
          if (s.aspectMode) syncAspect(s.aspectMode);
          renderQueue(s);
          $("queueMessage").textContent = s.error || "";
          syncVideo(s);
          updateCards(s);
          $("playingName").textContent = s.name || "No video selected";
          $("playStatus").textContent =
            "(" + s.status + (s.error ? " — " + s.error : "") + ")";
          $("timeLabel").textContent = fmt(s.time) + " / " + fmt(s.duration);
          $("seek").disabled = !s.seekable;
          if (document.activeElement !== $("seek")) {
            $("seek").max = s.duration || 1;
            $("seek").value = s.time || 0;
          }
          if (document.activeElement !== $("volume")) {
            $("volume").value = s.volume;
            $("volumeLabel").textContent = Math.round(s.volume * 100) + "%";
          }
          $("mute").checked = s.mute;
        } catch (e) {
          preview.pause();
          $("playStatus").textContent = "(" + e.message + ")";
        } finally {
          polling = false;
        }
      }

      let pc = null,
        pd = [],
        pw = 0,
        ph = 0,
        saving = false,
        capacity = 0;
      async function loadProjection() {
        if (saving) return;
        try {
          const s = await api("/api/projection");
          if (!s.config) throw Error("Projection Manager not assigned");
          pc = s.config;
          pd = s.displays;
          pw = s.width || 0;
          ph = s.height || 0;
          capacity = s.capacity || 0;
          renderProj();
          renderBlend();
        } catch (e) {
          console.debug("Projection:", e.message);
        }
      }
      function crop(i) {
        const s = pc.outputs[i];
        if (pc.mode === "custom") return [s.x, s.y, s.w, s.h];
        if (pc.mode === "mirror") return [0, 0, 1, 1];
        const ov = pc.count === 1 ? 0 : pc.overlap,
          w = (1 + ov * (pc.count - 1)) / pc.count;
        return [i * (w - ov), 0, w, 1];
      }
      function renderProj() {
        $("projInfo").textContent =
          `${pd.length} displays detected | Source ${pw} × ${ph}`;
        $("projOutputMode").value = pc.simulation ? "simulation" : "physical";
        $("projCount").replaceChildren(
          ...Array.from(
            { length: Math.min(capacity, pc.simulation ? 8 : pd.length) },
            (_, i) => new Option(i + 1, i + 1),
          ),
        );
        $("projCount").value = pc.count;
        const wp = $("warpProjector");
        wp.replaceChildren(
          ...Array.from(
            { length: capacity },
            (_, i) => new Option("Projector " + (i + 1), i),
          ),
        );
        wp.value = warpIndex;
        $("projMode").value = pc.mode;
        $("projOverlap").value = pc.overlap * 100;
        $("projOverlap").disabled = pc.mode !== "split" || pc.count === 1;
        const root = $("projOutputs"),
          preview = $("projPreview");
        root.replaceChildren();
        preview.replaceChildren();
        for (let i = 0; i < pc.count; i++) {
          const s = pc.outputs[i],
            r = crop(i),
            color = [
              "#0d6efd",
              "#198754",
              "#fd7e14",
              "#6f42c1",
              "#0dcaf0",
              "#dc3545",
              "#ffc107",
              "#adb5bd",
            ][i];
          const region = document.createElement("div");
          region.className =
            "position-absolute d-flex align-items-center justify-content-center text-center";
          Object.assign(region.style, {
            left: (pc.mode === "mirror" ? i / pc.count : r[0]) * 100 + "%",
            top: r[1] * 100 + "%",
            width: (pc.mode === "mirror" ? 1 / pc.count : r[2]) * 100 + "%",
            height: r[3] * 100 + "%",
            border: "2px solid " + color,
            background: color + "44",
          });
          region.textContent = `P${i + 1} · ${Math.round(r[2] * pw)} × ${Math.round(r[3] * ph)}`;
          preview.append(region);
          const card = document.createElement("div");
          card.className = "col-lg-4";
          card.innerHTML = `<div class="card card-body"><h5>Projector ${i + 1}</h5>${pc.simulation ? `<img data-preview="${i}" class="w-100 rounded bg-black mb-2" style="aspect-ratio:16/9;object-fit:contain" alt="Virtual projector ${i + 1}">` : ``}<label>Target Display<select class="form-select" data-key="display" ${pc.simulation ? "disabled" : ""}>${pd.map((d) => `<option value="${d.index}">${d.index + 1} (${d.width} × ${d.height})</option>`).join("")}</select></label><div class="row g-2 my-2">${["x", "y", "w", "h"].map((k, j) => `<label class="col-6">Crop ${["X", "Y", "Width", "Height"][j]}<input class="form-control" type="number" min="0" data-crop="${k}" value="${Math.round(r[j] * (j % 2 ? ph : pw))}" ${pc.mode === "custom" ? "" : "disabled"}></label>`).join("")}</div>${["brightness", "gamma"].map((k) => `<label>${k}<input class="form-range" type="range" min="${k === "gamma" ? 0.1 : 0}" max="${k === "gamma" ? 4 : 2}" step=".05" data-key="${k}" value="${s[k]}"></label>`).join("")}${["flipX", "flipY", "blackout", "test"].map((k) => `<label><input class="form-check-input me-2" type="checkbox" data-key="${k}" ${s[k] ? "checked" : ""}>${k === "test" ? "Projection Mapping" : k}</label>`).join("")}<button type="button" class="btn btn-outline-info mt-3" data-identify-projector>Identify Projector</button><button type="button" class="btn btn-danger mt-2" data-reset-projector>Reset this projector</button></div>`;
          const sel = card.querySelector("select");
          sel.value = s.display;
          card.querySelectorAll("[data-key]").forEach(
            (el) =>
              (el.onchange = () => {
                const k = el.dataset.key,
                  v = el.type === "checkbox" ? el.checked : Number(el.value);
                if (
                  k === "display" &&
                  pc.outputs.some(
                    (o, j) => j !== i && j < pc.count && o.display === v,
                  )
                ) {
                  el.value = s.display;
                  return;
                }
                s[k] = v;
                saveProj();
              }),
          );
          card.querySelectorAll("[data-crop]").forEach(
            (el) =>
              (el.onchange = () => {
                const k = el.dataset.crop;
                s[k] = Math.max(
                  0,
                  Math.min(
                    1,
                    Number(el.value) /
                      Math.max(1, ["x", "w"].includes(k) ? pw : ph),
                  ),
                );
                s.x = Math.min(s.x, 0.999);
                s.y = Math.min(s.y, 0.999);
                s.w = Math.max(0.001, Math.min(s.w, 1 - s.x));
                s.h = Math.max(0.001, Math.min(s.h, 1 - s.y));
                renderProj();
                saveProj();
              }),
          );
          card.querySelector("[data-identify-projector]").onclick = () =>
            api("/api/projection", { action: "identify", index: i }).catch(
              (e) => console.warn(e.message),
            );
          card.querySelector("[data-reset-projector]").onclick = () => {
            if (saving || !pc || pc.outputs[i] !== s) return;
            Object.assign(s, {
              x: 0, y: 0, w: 1, h: 1,
              brightness: 1, gamma: 1,
              flipX: false, flipY: false, blackout: false, test: false,
              blendMode: 0, left: 0, right: 0, top: 0, bottom: 0,
              blendPower: 1, blendGamma: 1, red: 1, green: 1, blue: 1,
              blackLevel: 0,
            });
            renderProj();
            renderBlend();
            saveProj();
          };
          root.append(card);
        }
      }
      let projSaveOK = false,
        projPending = false;
      const projectionNotice = (message) => {
        console.debug("Projection:", message);
      };
      const projectionDelay = ms => new Promise(resolve => setTimeout(resolve, ms));
      async function projectionStatusWithTimeout() {
        const controller = new AbortController();
        const timer = setTimeout(() => controller.abort(), 2500);
        try {
          const response = await fetch("/api/projection", {
            cache: "no-store", signal: controller.signal,
          });
          if (!response.ok) throw Error("HTTP " + response.status);
          return await response.json();
        } finally { clearTimeout(timer); }
      }
      async function saveProj(countChange = false) {
        projPending = true;
        if (saving) return;
        saving = true;
        projSaveOK = false;
        try {
          while (projPending) {
            projPending = false;
            const id = Date.now() + "-" + Math.random();
            const requestedCount = pc.count;
            projectionNotice("Saving…");
            await api("/api/projection", { action: "config", id, config: pc });
            let confirmed = null;
            for (let i = 0; i < 50; i++) {
              const s = await projectionStatusWithTimeout();
              if (s.id === id) {
                if (s.error) throw Error(s.error);
                if (s.config?.count !== requestedCount)
                  throw Error("Projector count differs from saved settings");
                confirmed = s;
                break;
              }
              await projectionDelay(100);
            }
            if (!confirmed) throw Error("No confirmation");
            const standby = confirmed.standbyDisplays || [];
            const suffix = standby.length
              ? " · Black standby: Display " + standby.map(d => d + 1).join(", ")
              : "";
            projectionNotice("Settings saved" + suffix);
            projSaveOK = true;
          }
        } catch (e) {
          projSaveOK = false;
          projectionNotice(e.message);
          if (countChange && !projPending) {
            // Resync the count after a rejected save, without reloading the page.
            try {
              const s = await projectionStatusWithTimeout();
              if (s.config) {
                pc = s.config; pd = s.displays; pw = s.width || 0;
                ph = s.height || 0; capacity = s.capacity || 0;
                renderProj(); renderBlend();
              }
            } catch (_) {}
          }
        } finally {
          saving = false;
          if (pc) epRender();
        }
      }
      $("projCount").onchange = () => {
        if (!pc) return;
        if (saving) {
          $("projCount").value = pc.count;
          return;
        }
        const n = Number($("projCount").value);
        if (n === pc.count) return;
        if (!Number.isInteger(n) || n < 1 || n > capacity || (!pc.simulation && n > pd.length)) {
          $("projCount").value = pc.count;
          console.warn("Windows/Unity detects only " +
            pd.length +
            " displays. Use Simulation or extend desktop.");
          return;
        }
        const used = new Set();
        for (let i = 0; i < n; i++) {
          const s = pc.outputs[i];
          if (
            !pc.simulation &&
            (used.has(s.display) || !pd.some((d) => d.index === s.display))
          )
            s.display = pd.find((d) => !used.has(d.index)).index;
          used.add(s.display);
        }
        pc.count = n;
        renderProj();
        renderBlend();
        return saveProj(true);
      };
      $("projOutputMode").onchange = () => {
        if (!pc) return;
        const sim = $("projOutputMode").value === "simulation";
        if (!sim && pc.count > pd.length) {
          $("projOutputMode").value = "simulation";
          console.warn("Connect more displays or reduce projector count");
          return;
        }
        if (!sim) {
          const used = new Set();
          for (let i = 0; i < pc.count; i++) {
            const o = pc.outputs[i];
            if (used.has(o.display) || !pd.some((d) => d.index === o.display))
              o.display = pd.find((d) => !used.has(d.index)).index;
            used.add(o.display);
          }
        }
        pc.simulation = sim;
        renderProj();
        saveProj();
      };
      setInterval(() => {
        if (!pc || !pc.simulation || $("projectionPanel").hidden) return;
        document.querySelectorAll("[data-preview]").forEach((img) => {
          if (img.dataset.loading) return;
          img.dataset.loading = "1";
          const next = new Image();
          next.onload = () => {
            img.src = next.src;
            delete img.dataset.loading;
          };
          next.onerror = () => {
            delete img.dataset.loading;
          };
          next.src =
            "/api/projection/preview?index=" +
            img.dataset.preview +
            "&t=" +
            Date.now();
        });
      }, 600);
      $("projMode").onchange = () => {
        if (!pc) return;
        if ($("projMode").value === "custom") {
          for (let i = 0; i < pc.count; i++) {
            const r = crop(i);
            Object.assign(pc.outputs[i], {
              x: r[0],
              y: r[1],
              w: r[2],
              h: r[3],
            });
          }
        }
        pc.mode = $("projMode").value;
        renderProj();
        saveProj();
      };
      $("projOverlap").onchange = () => {
        if (!pc) return;
        pc.overlap = Math.max(
          0,
          Math.min(0.2, Number($("projOverlap").value) / 100),
        );
        renderProj();
        saveProj();
      };
      function renderBlend() {
        if (!pc) return;
        const sel = $("blendProjector"),
          i = Math.min(Number(sel.value) || 0, pc.count - 1);
        sel.replaceChildren(
          ...Array.from(
            { length: pc.count },
            (_, j) => new Option("Projector " + (j + 1), j),
          ),
        );
        sel.value = i;
        const o = pc.outputs[i],
          root = $("blendControls");
        const defaults = {
          blendMode: 0,
          left: 0,
          right: 0,
          top: 0,
          bottom: 0,
          blendPower: 1,
          blendGamma: 1,
          red: 1,
          green: 1,
          blue: 1,
          blackLevel: 0,
        };
        for (const k in defaults) if (o[k] == null) o[k] = defaults[k];
        root.innerHTML = `<label>Blend Mode<select id="blendMode" class="form-select"><option value="0">Auto Overlap</option><option value="1">Manual</option><option value="2">Off</option></select></label><div id="blendFields" class="mt-3"></div><button id="blendReset" class="btn btn-danger mt-3">Reset this projector</button>`;
        $("blendMode").value = o.blendMode;
        $("blendMode").onchange = () => {
          o.blendMode = Number($("blendMode").value);
          renderBlend();
          saveProj();
        };
        const b =
          pc.mode === "split" && pc.count > 1 ? pc.overlap / crop(i)[2] : 0;
        const fields = [
          ["left", "Left", 0, 50, 1, 100],
          ["right", "Right", 0, 50, 1, 100],
          ["top", "Top", 0, 50, 1, 100],
          ["bottom", "Bottom", 0, 50, 1, 100],
          ["blendPower", "Blend Power", 0.1, 5, 0.1, 1],
          ["blendGamma", "Blend Gamma", 0.1, 4, 0.1, 1],
          ["brightness", "Brightness", 0, 2, 0.05, 1],
          ["gamma", "Color Gamma", 0.1, 4, 0.05, 1],
          ["red", "Red", 0, 2, 0.05, 1],
          ["green", "Green", 0, 2, 0.05, 1],
          ["blue", "Blue", 0, 2, 0.05, 1],
          ["blackLevel", "Black Level Lift", 0, 0.2, 0.005, 1],
        ];
        const groups = [
          [
            "Edge Width",
            "Adjust the overlap width of each edge.",
            ["left", "right", "top", "bottom"],
          ],
          [
            "Blend Adjustment",
            "Adjust the fade curve across the overlap.",
            ["blendPower", "blendGamma"],
          ],
          [
            "Image Adjustment",
            "Adjust brightness, gamma and black level.",
            ["brightness", "gamma", "blackLevel"],
          ],
          [
            "Color Correction",
            "Balance the RGB channels of this projector.",
            ["red", "green", "blue"],
          ],
        ];
        for (const [title, description, keys] of groups) {
          const section = document.createElement("section");
          section.className = "blend-group";
          const heading = document.createElement("h5");
          heading.textContent = title;
          const hint = document.createElement("p");
          hint.className = "small text-secondary mb-3";
          hint.textContent = description;
          const grid = document.createElement("div");
          grid.className = "blend-group-grid";
          section.append(heading, hint, grid);
          $("blendFields").append(section);
          for (const [k, label, min, max, step, scale] of keys.map((key) =>
            fields.find((field) => field[0] === key),
          )) {
            const edge = scale === 100;
            let v = o[k];
            if (edge && o.blendMode !== 1)
              v =
                o.blendMode === 2
                  ? 0
                  : k === "left" && i > 0
                    ? b
                    : k === "right" && i < pc.count - 1
                      ? b
                      : 0;
            const el = document.createElement("label");
            el.className = "d-block mb-2";
            el.innerHTML = `${label} <span>${(v * scale).toFixed(edge ? 1 : 2)}${edge ? "%" : ""}</span><input type="range" class="form-range" min="${min}" max="${Math.max(max, v * scale)}" step="${step}" value="${v * scale}" ${edge && o.blendMode !== 1 ? "disabled" : ""}>`;
            const input = el.querySelector("input");
            input.oninput = () => {
              o[k] = Number(input.value) / scale;
              el.querySelector("span").textContent =
                Number(input.value).toFixed(edge ? 1 : 2) + (edge ? "%" : "");
            };
            input.onchange = () => {
              epRender();
              saveProj();
            };
            grid.append(el);
          }
        }
        epRender();
        $("blendReset").onclick = () => {
          Object.assign(o, defaults, { brightness: 1, gamma: 1 });
          renderBlend();
          saveProj();
        };
      }

      const epKeys = [
        "blendMode",
        "left",
        "right",
        "top",
        "bottom",
        "blendPower",
        "blendGamma",
        "brightness",
        "gamma",
        "red",
        "green",
        "blue",
        "blackLevel",
      ];
      let epItems = [],
        epActive = null,
        epBusy = false;
      function epSnapshot() {
        if (!pc) throw Error("Projection unavailable");
        return pc.outputs
          .slice(0, pc.count)
          .map((o) =>
            Object.fromEntries(
              epKeys.map((k) => [
                k,
                Number(
                  o[k] ??
                    ([
                      "blendPower",
                      "blendGamma",
                      "brightness",
                      "gamma",
                      "red",
                      "green",
                      "blue",
                    ].includes(k)
                      ? 1
                      : 0),
                ),
              ]),
            ),
          );
      }
      function epRender() {
        if (!pc) return;
        const current = epSnapshot();
        const dirty =
          epActive &&
          JSON.stringify(current) !== JSON.stringify(epActive.outputs);
        $("epStatus").textContent = epActive
          ? (dirty ? "Unsaved changes" : "Preset saved") + " · " + epActive.name
          : "No preset loaded";
      }
      async function epRefresh() {
        const old = $("epSelect").value;
        epItems = (await api("/api/edge-presets/list")).items || [];
        $("epSelect").replaceChildren(
          new Option("Select preset", ""),
          ...epItems.map(
            (p) => new Option(p.name + " · " + p.outputs.length + " P", p.id),
          ),
        );
        $("epSelect").value = epItems.some((p) => p.id === old)
          ? old
          : epActive?.id || "";
        epRender();
      }
      function epSelected() {
        const p = epItems.find((p) => p.id === $("epSelect").value);
        if (!p) throw Error("Select preset first");
        return p;
      }
      function epValidate(p) {
        if (
          !p ||
          !Array.isArray(p.outputs) ||
          p.outputs.length < 1 ||
          p.outputs.length > 8
        )
          throw Error("Invalid preset");
        const bounds = [
          [0, 2],
          [0, 0.5],
          [0, 0.5],
          [0, 0.5],
          [0, 0.5],
          [0.1, 5],
          [0.1, 4],
          [0, 2],
          [0.1, 4],
          [0, 2],
          [0, 2],
          [0, 2],
          [0, 0.2],
        ];
        return p.outputs.map((o) =>
          Object.fromEntries(
            epKeys.map((k, i) => {
              const v = o[k];
              if (
                typeof v !== "number" ||
                !Number.isFinite(v) ||
                v < bounds[i][0] ||
                v > bounds[i][1] ||
                (i === 0 && !Number.isInteger(v))
              )
                throw Error("Invalid " + k);
              return [k, v];
            }),
          ),
        );
      }
      async function epApply(p) {
        if (!pc || saving) throw Error("Wait for projection settings");
        const outputs = epValidate(p);
        if (outputs.length !== pc.count)
          throw Error("Projector count does not match");
        if (
          epActive &&
          JSON.stringify(epSnapshot()) !== JSON.stringify(epActive.outputs) &&
          !confirm("Discard unsaved preset changes?")
        )
          return;
        const before = epSnapshot();
        outputs.forEach((o, i) => Object.assign(pc.outputs[i], o));
        renderBlend();
        try {
          await saveProj();
          if (!projSaveOK) throw Error("Unity did not confirm settings");
          epActive = { ...p, outputs };
          $("epSelect").value = p.id;
          epRender();
        } catch (e) {
          before.forEach((o, i) => Object.assign(pc.outputs[i], o));
          renderBlend();
          throw e;
        }
      }
      async function epStore(p) {
        const saved = await api("/api/edge-presets/save", p);
        await epRefresh();
        $("epSelect").value = saved.id;
        return saved;
      }
      function epAction(id, fn) {
        $(id).onclick = async () => {
          if (epBusy) return;
          epBusy = true;
          try {
            await fn();
          } catch (e) {
            $("epStatus").textContent = e.message;
          } finally {
            epBusy = false;
          }
        };
      }
      async function epNew() {
        const name = prompt("Preset name");
        if (!name?.trim()) return;
        epActive = await epStore({ name: name.trim(), outputs: epSnapshot() });
        epRender();
      }
      epAction("epNew", epNew);
      $("epSelect").onchange = async () => {
        if (epBusy) {
          $("epSelect").value = epActive?.id || "";
          return;
        }
        if (!$("epSelect").value) {
          $("epSelect").value = epActive?.id || "";
          return;
        }
        epBusy = true;
        $("epSelect").disabled = true;
        try {
          await epApply(epSelected());
        } catch (e) {
          $("epStatus").textContent = e.message;
        } finally {
          $("epSelect").value = epActive?.id || "";
          $("epSelect").disabled = false;
          epBusy = false;
        }
      };
      epAction("epRevert", () => {
        if (!epActive) throw Error("No preset loaded");
        return epApply(epActive);
      });
      epAction("epSave", async () => {
        if (!epActive) throw Error("Load or create a preset first");
        epActive = await epStore({ ...epActive, outputs: epSnapshot() });
        epRender();
      });
      epAction("epRename", async () => {
        const p = epSelected(),
          name = prompt("Preset name", p.name);
        if (!name?.trim()) return;
        const saved = await epStore({ ...p, name: name.trim() });
        if (epActive?.id === saved.id) epActive = saved;
        epRender();
      });
      epAction("epDelete", async () => {
        const p = epSelected();
        if (!confirm("Delete " + p.name + "?")) return;
        await api("/api/edge-presets/delete", { id: p.id });
        if (epActive?.id === p.id) epActive = null;
        await epRefresh();
      });
      $("blendProjector").onchange = renderBlend;
      $("blendTab").onclick = async () => {
        switchTab("blend");
        try {
          await epRefresh();
        } catch (e) {
          $("epStatus").textContent = e.message;
        }
      };
      $("lidarTab").onclick = () => switchTab("lidar");
      $("summaryTab").onclick = () => switchTab("summary");
      $("projectionTab").onclick = () => switchTab("projection");
      $("warpProjector").onchange = async () => {
        if (busy || pending.size || loading || drag >= 0) {
          $("warpProjector").value = warpIndex;
          status("Wait for pending warp updates");
          return;
        }
        warpIndex = Number($("warpProjector").value);
        ready = false;
        points = [];
        activePreset = null;
        updatePresetButtons();
        draw();
        await load();
      };

      let soundGeneration = 0;
      const soundURL = (action, name) =>
        "/api/sound/" + action + "?name=" + encodeURIComponent(name);
      async function soundRequest(url, options) {
        const r = await fetch(url, options);
        if (!r.ok) throw new Error((await r.text()) || String(r.status));
        return r;
      }
      function soundRelease() {
        soundGeneration++;
        for (const a of $("soundLibrary").querySelectorAll("audio")) {
          a.pause();
          a.removeAttribute("src");
          a.load();
        }
        $("soundLibrary").replaceChildren();
      }
      async function soundRefresh() {
        soundRelease();
        const gen = soundGeneration;
        try {
          const files = (await (await soundRequest("/api/sound/list")).json())
            .files;
          if (gen !== soundGeneration || $("soundPanel").hidden) return;
          $("soundCount").textContent = files.length + " audios";
          for (const f of files) {
            const col = document.createElement("div");
            col.className = "col";
            const card = document.createElement("div");
            card.className = "card card-body p-2 h-100 sound-card";
            const name = document.createElement("div");
            name.className = "media-card-name";
            name.title = f.name;
            name.setAttribute("data-no-translate", "");
            name.textContent = f.name;
            const audio = document.createElement("audio");
            audio.controls = true;
            audio.preload = "metadata";
            audio.src = soundURL("stream", f.name);
            audio.onplay = () => {
              for (const other of $("soundLibrary").querySelectorAll("audio"))
                if (other !== audio) other.pause();
            };
            const del = document.createElement("button");
            del.className = "btn btn-outline-danger btn-sm gallery-btn";
            del.type = "button";
            del.title = "Delete file";
            del.setAttribute("aria-label", "Delete file");
            del.innerHTML = `<i class="fa-solid fa-trash" aria-hidden="true"></i>`;
            del.onclick = async () => {
              if (
                !confirm(
                  document.documentElement.lang === "th"
                    ? "ลบไฟล์เสียงนี้?"
                    : "Delete this audio file?",
                )
              )
                return;
              try {
                audio.pause();
                audio.removeAttribute("src");
                audio.load();
                await soundRequest(soundURL("delete", f.name), {
                  method: "POST",
                });
                await soundRefresh();
              } catch (e) {
                $("soundMessage").textContent = e.message;
              }
            };
            const actions = document.createElement("div");
            actions.className = "media-card-footer";
            actions.append(name, del);
            card.append(audio, actions);
            col.append(card);
            $("soundLibrary").append(col);
          }
        } catch (e) {
          $("soundMessage").textContent = e.message;
        }
      }
      $("soundTab").onclick = () => switchTab("sound");
      $("soundFile").onchange = async () => {
        const input = $("soundFile"),
          files = Array.from(input.files);
        input.disabled = true;
        let errors = [];
        try {
          for (const f of files) {
            try {
              await new Promise((resolve, reject) => {
                const xhr = new XMLHttpRequest();
                xhr.open("POST", soundURL("upload", f.name));
                xhr.setRequestHeader(
                  "Content-Type",
                  "application/octet-stream",
                );
                xhr.upload.onprogress = (e) => {
                  if (e.lengthComputable)
                    $("soundMessage").textContent =
                      f.name +
                      " " +
                      Math.round((e.loaded / e.total) * 100) +
                      "%";
                };
                xhr.onload = () =>
                  xhr.status >= 200 && xhr.status < 300
                    ? resolve()
                    : reject(new Error(xhr.responseText || xhr.status));
                xhr.onerror = () => reject(new Error("Network error"));
                xhr.send(f);
              });
            } catch (e) {
              errors.push(f.name + ": " + e.message);
            }
          }
          $("soundMessage").textContent = errors.length
            ? errors.join(" | ")
            : "Audio files saved";
        } finally {
          input.value = "";
          input.disabled = false;
          await soundRefresh();
        }
      };

      let initialTab = "cover";
      try {
        const savedTab = localStorage.getItem(lastTabKey);
        if (tabIds.includes(savedTab)) initialTab = savedTab;
      } catch {}
      if (initialTab === "blend") $("blendTab").click();
      else switchTab(initialTab);
      playback();
      setInterval(playback, 1000);
      setInterval(() => {
        if (!$("videoPanel").hidden) refreshVideos();
      }, 5000);
      load();
    
