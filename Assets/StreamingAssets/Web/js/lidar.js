(() => {
  "use strict";
  const $ = id => document.getElementById(id);
  const panel = $("lidarPanel");
  const fields = [...panel.querySelectorAll("[data-ld-field]")];
  const scan = $("ldScan"), output = $("ldOutput");
  const tr = (en, th) => document.documentElement.lang === "th" ? th : en;
  const sleep = ms => new Promise(resolve => setTimeout(resolve, ms));
  let state = null, pending = false, loading = false, dirty = false, draft = [], settingsSignature = "", portsSignature = "", displaySignature = "";
  let lastMessage = "", portDirty = false;
  function message(msg, isError = false) {
    $("ldMessage").textContent = msg;
    $("ldMessage").classList.toggle("ld-error", isError);
  }
  async function request(url, data) {
    const controller = new AbortController(), timeout = setTimeout(() => controller.abort(), 6000);
    try {
      const res = await fetch(url, {
        cache: "no-store", signal: controller.signal,
        ...(data === undefined ? {} : { method: "POST", headers: { "Content-Type": "application/json" }, body: JSON.stringify(data) })
      });
      if (!res.ok) throw Error(await res.text() || "HTTP " + res.status);
      return await res.json();
    } finally { clearTimeout(timeout); }
  }
  async function command(action, args = {}, after = null) {
    if (pending) return;
    pending = true; controls();
    message(tr("Sending command…", "กำลังส่งคำสั่ง…"));
    try {
      const { id } = await request("/api/lidar/command", { action, ...args });
      let reply = null;
      for (let n = 0; n < 40; n++) {
        reply = await request("/api/lidar/result?id=" + encodeURIComponent(id));
        if (reply.done) break;
        await sleep(150);
      }
      if (!reply?.done) throw Error(tr("Unity did not confirm the command.", "Unity ยังไม่ยืนยันคำสั่ง"));
      if (!reply.ok) throw Error(reply.message);
      if (after) after();
      await poll(true);
      message(tr("Command applied", "ใช้คำสั่งเรียบร้อย"));
    } catch (e) {
      message(e.message || String(e), true);
    } finally {
      pending = false;
      controls();
    }
  }
  function syncInputs(s) {
    const signature = JSON.stringify(fields.map(el => s[el.dataset.ldField]));
    if (signature === settingsSignature) return;
    for (const el of fields) {
      const value = s[el.dataset.ldField];
      if (el.type === "checkbox") el.checked = !!value;
      else el.value = value;
    }
    settingsSignature = signature;
  }
  function controls() {
    const blocked = pending || !state;
    $("ldConnect").disabled = blocked || !state?.supported || !!state?.running;
    $("ldDisconnect").disabled = blocked || !state?.running;
    $("ldRefresh").disabled = blocked;
    $("ldCapture").disabled = blocked || !state?.hasFrames || state?.captureRemaining > 0;
    $("ldClearBg").disabled = blocked;
    $("ldApply").disabled = blocked || !dirty || state?.captureRemaining > 0;
    $("ldCalApply").disabled = blocked || draft.length !== 4;
    $("ldUndo").disabled = pending || draft.length === 0;
    $("ldCalReset").disabled = blocked;
    $("ldMarkers").disabled = blocked;
    $("ldDisplay").disabled = blocked;
    $("ldPort").disabled = pending || !!state?.running;
    $("ldDirty").textContent = dirty ? tr("Unsaved settings", "ยังไม่ได้บันทึกค่าตั้ง") : "";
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
      $("ldStatus").textContent = tr("LiDAR API offline", "ไม่ได้เชื่อมต่อ LiDAR API");
      $("ldHz").textContent = "— Hz";
      ["ldRaw","ldForeground","ldClusters","ldTouches"].forEach(id => $(id).textContent = "—");
      $("ldContacts").replaceChildren();
      scan.getContext("2d").clearRect(0,0,scan.width,scan.height);
      output.getContext("2d").clearRect(0,0,output.width,output.height);
      message(tr("Check Unity server and LiDAR scripts. ", "ตรวจสอบ Unity Server และสคริปต์ LiDAR: ") + (e.message || e), true);
      controls();
    } finally { loading = false; }
  }
  function render() {
    if (!state) return;
    const s = state.settings;
    if (!dirty) syncInputs(s);
    if (!$("ldPort").matches(":focus") && !portDirty) $("ldPort").value = s.port || "COM3";
    const p = JSON.stringify(state.ports || []);
    if (p !== portsSignature) {
      $("ldPorts").replaceChildren(...(state.ports || []).map(v => new Option(v, v)));
      portsSignature = p;
    }
    const d = String(state.displayCount);
    if (d !== displaySignature) {
      $("ldDisplay").replaceChildren(...Array.from({ length: state.displayCount || 1 }, (_, i) => new Option(String(i + 1), String(i))));
      displaySignature = d;
    }
    $("ldDisplay").value = String(state.display);
    $("ldMarkers").checked = !!state.showMarkers;
    $("ldDot").className = "ld-dot" + (state.hasFrames ? " live" : state.running ? " wait" : "");
    $("ldStatus").textContent = state.testing ? tr("Test point", "กำลังทดสอบจุด") : state.supported ? (state.hasFrames ? tr("Scanning", "กำลังสแกน") : state.status) : tr("Windows only · simulation available", "รองรับเซนเซอร์บน Windows · ใช้ทดสอบจุดได้");
    $("ldHz").textContent = (state.hasFrames ? Number(state.scanHz).toFixed(1) : "—") + " Hz";
    $("ldRaw").textContent = state.rawCount;
    $("ldForeground").textContent = state.foregroundCount;
    $("ldClusters").textContent = state.acceptedCount ?? (state.clusters || []).filter(c => c.accepted).length;
    $("ldTouches").textContent = (state.touches || []).length;
    $("ldResolution").textContent = s.outputWidth + " × " + s.outputHeight;
    $("ldCaptureStatus").textContent = state.captureRemaining > 0 ? tr("Capturing: ", "กำลังเก็บ: ") + state.captureRemaining : (s.backgroundEnabled ? tr("Background enabled", "เปิดตัวกรองพื้นหลัง") : tr("Background disabled", "ปิดตัวกรองพื้นหลัง"));
    const rows = (state.touches || []).map(t => {
      const row = document.createElement("tr");
      for (const v of [t.id, t.pixel.x.toFixed(1), t.pixel.y.toFixed(1)]) {
        const td = document.createElement("td"); td.textContent = v; row.append(td);
      }
      return row;
    });
    $("ldContacts").replaceChildren(...rows);
    if (state.error && state.error !== lastMessage) message(state.error, true);
    lastMessage = state.error;
    drawScan(); drawOutput(); renderCorners(); controls();
  }
  // Sensor coordinates are mm; screen plot mirrors before applying view rotation.
  function plotTransform() {
    const s = state.settings, scale = Math.min(scan.width,scan.height) / (2 * s.viewRange);
    const angle = s.plotRotation * Math.PI / 180, cs = Math.cos(angle), sn = Math.sin(angle);
    const apply = p => {
      const x = s.mirrorPlotX ? -p.x : p.x, y = p.y;
      return { x: scan.width/2+(x*cs-y*sn)*scale, y: scan.height/2-(x*sn+y*cs)*scale };
    };
    const inverse = p => {
      const x = (p.x-scan.width/2)/scale, y = (scan.height/2-p.y)/scale;
      const xx = x*cs+y*sn, yy = -x*sn+y*cs;
      return {x:s.mirrorPlotX ? -xx : xx, y:yy};
    };
    return { apply, inverse };
  }
  function grid(ctx, w, h) {
    ctx.fillStyle = "#15191e"; ctx.fillRect(0,0,w,h);
    ctx.strokeStyle = "#303841"; ctx.lineWidth = 1; ctx.beginPath();
    for (let i = 1; i < 8; i++) {ctx.moveTo(i*w/8,0);ctx.lineTo(i*w/8,h);}
    for (let i = 1; i < 6; i++) {ctx.moveTo(0,i*h/6);ctx.lineTo(w,i*h/6);}
    ctx.stroke();
  }
  function poly(ctx, pts, color, close = true) {
    if (!pts.length) return;
    ctx.strokeStyle = color; ctx.lineWidth=2; ctx.beginPath();
    pts.forEach((p,i)=>i?ctx.lineTo(p.x,p.y):ctx.moveTo(p.x,p.y));
    if(close)ctx.closePath();ctx.stroke();
  }
  function circle(ctx, p, radius, color, fill = false) {
    ctx.beginPath();ctx.arc(p.x,p.y,radius,0,Math.PI*2);ctx.lineWidth=2;
    if(fill){ctx.fillStyle=color;ctx.fill();}else{ctx.strokeStyle=color;ctx.stroke();}
  }
  function drawScan() {
    if(!state)return;
    const ctx=scan.getContext("2d"), {apply}=plotTransform(); grid(ctx,scan.width,scan.height);
    for (const [points,color,size] of [[state.raw,"#becfd7",2],[state.foreground,"#56d8c1",3]]) {
      ctx.fillStyle=color; for(const p of points||[]) { const q=apply(p); ctx.fillRect(q.x-size/2,q.y-size/2,size,size); }
    }
    poly(ctx,(state.roi||[]).map(apply),"#56d8c1");
    for(const c of state.clusters||[]) circle(ctx,apply(c.center),8,c.accepted?"#46eb6e":"#ff5067");
    circle(ctx,apply({x:0,y:0}),5,"#ffc46a",true);
    const corners = $("ldCalMode").checked ? draft : (state.settings.corners || []);
    poly(ctx,corners.map(apply),"#ffc46a",corners.length===4);
    corners.forEach((p,i) => {const q=apply(p);circle(ctx,q,7,"#ffc46a");ctx.fillStyle="#ffc46a";ctx.font="12px sans-serif";ctx.fillText(["TL","TR","BR","BL"][i],q.x+10,q.y-5);});
  }
  function outputRect() {
    const s = state.settings, scale = Math.min(output.width / s.outputWidth, output.height / s.outputHeight);
    const w = s.outputWidth * scale, h = s.outputHeight * scale;
    return { x: (output.width-w)/2, y:(output.height-h)/2, w,h,scale };
  }
  function drawOutput() {
    if(!state)return;
    const ctx=output.getContext("2d"), r=outputRect();
    ctx.fillStyle="#0b0d10";ctx.fillRect(0,0,output.width,output.height);
    ctx.save();ctx.translate(r.x,r.y);grid(ctx,r.w,r.h);
    for (const t of state.touches||[]) {
      const p={x:t.pixel.x*r.scale,y:t.pixel.y*r.scale};
      circle(ctx,p,12,"#ff5067");circle(ctx,p,3,"#ff5067",true);
      ctx.fillStyle="#ffd2d8";ctx.font="12px sans-serif";ctx.fillText("#"+t.id,p.x+15,p.y-6);
    }
    ctx.restore();
  }
  function renderCorners() {
    const values=$("ldCalMode").checked ? draft : state?.settings.corners || [];
    $("ldCorners").replaceChildren(...["TL","TR","BR","BL"].map((name,i)=>{
      const li=document.createElement("li"), p=values[i];li.textContent=name+"  "+(p?p.x.toFixed(1)+", "+p.y.toFixed(1)+" mm":"—");return li;
    }));
  }
  function eventPoint(e, canvas) {
    const r = canvas.getBoundingClientRect();
    return { x:(e.clientX-r.left)*canvas.width/r.width, y:(e.clientY-r.top)*canvas.height/r.height };
  }
  scan.addEventListener("click", e => {
    if (!state || !$("ldCalMode").checked || draft.length >= 4 || pending) return;
    let mm=plotTransform().inverse(eventPoint(e,scan)), best=80*80;
    for(const p of state.raw||[]) {const d=(p.x-mm.x)**2+(p.y-mm.y)**2;if(d<best){best=d;}}
    // Snap against the unmodified click coordinate, not successive nearest points.
    if(best<80*80) {
      const q=mm;let nearest=best+.00001;
      for(const p of state.raw||[]) {const d=(p.x-q.x)**2+(p.y-q.y)**2;if(d<nearest){nearest=d;mm=p;}}
    }
    draft.push({x:Math.round(mm.x*10)/10,y:Math.round(mm.y*10)/10});renderCorners();drawScan();controls();
  });
  output.addEventListener("click", e => {
    if(!state||!$("ldTestMode").checked||pending||state.captureRemaining>0)return;
    const p=eventPoint(e,output), r=outputRect();
    if(p.x<r.x||p.x>r.x+r.w||p.y<r.y||p.y>r.y+r.h)return;
    command("test",{x:(p.x-r.x)/r.scale,y:(p.y-r.y)/r.scale});
  });
  $("ldRefresh").onclick=()=>command("ports");
  $("ldPort").oninput=()=>{portDirty=true;};
  $("ldConnect").onclick=()=>command("connect",{port:$("ldPort").value},()=>{portDirty=false;});
  $("ldDisconnect").onclick=()=>command("disconnect");
  $("ldCapture").onclick=()=>command("capture");
  $("ldClearBg").onclick=()=>command("clearBackground");
  $("ldUndo").onclick=()=>{draft.pop();renderCorners();drawScan();controls();};
  $("ldCalMode").onchange=()=>{if($("ldCalMode").checked)draft=[];renderCorners();drawScan();controls();};
  $("ldCalApply").onclick=()=>command("calibrate",{corners:draft},()=>{$("ldCalMode").checked=false;draft=[];fields.find(el=>el.dataset.ldField==="useHomography").checked=true;settingsSignature="";});
  $("ldCalReset").onclick=()=>command("resetCalibration",{},()=>{$("ldCalMode").checked=false;draft=[];fields.find(el=>el.dataset.ldField==="useHomography").checked=false;settingsSignature="";});
  const setMarkers=()=>command("markers",{display:Number($("ldDisplay").value),enabled:$("ldMarkers").checked});
  $("ldMarkers").onchange=setMarkers;$("ldDisplay").onchange=setMarkers;
  for(const el of fields) el.addEventListener("input",()=>{dirty=true;controls();});
  $("ldSettings").onsubmit=e=>{
    e.preventDefault();
    if (!state || pending || !$("ldSettings").reportValidity())return;
    const proposed={...state.settings};
    for(const el of fields){proposed[el.dataset.ldField]=el.type==="checkbox"?el.checked:Number(el.value);}
    command("settings",{settings:proposed},()=>{dirty=false;settingsSignature="";});
  };
  new MutationObserver(()=>{if(!panel.hidden){render();}}).observe(document.documentElement,{attributes:true,attributeFilter:["lang"]});
  new MutationObserver(()=>{if(!panel.hidden)poll(true);}).observe(panel,{attributes:true,attributeFilter:["hidden"]});
  controls();
  if(!panel.hidden)poll(true);
  setInterval(()=>poll(),350);
})();
