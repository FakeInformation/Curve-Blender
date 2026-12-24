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
