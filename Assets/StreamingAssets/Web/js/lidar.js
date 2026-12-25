(() => {
  "use strict";
  const $ = id => document.getElementById(id);
  const panel = $("lidarPanel");
  const fields = [...panel.querySelectorAll("[data-ld-field]")];
  const scan = $("ldScan"), output = $("ldOutput");
  const tr = (en, th) => document.documentElement.lang === "th" ? th : en;
  const sleep = ms => new Promise(resolve => setTimeout(resolve, ms));
  let state = null, pending = false, loading = false, dirty = false, draft = [], settingsSignature = "", portsSignature = "", layoutSignature = "", regionDisplay = 0, layoutError = "";
  const modes = [...panel.querySelectorAll('input[name="ld-output-mode"]')];
  function getLayout() { return state?.layout || {mode:"extended",displays:[state?.display||0],regions:[],throughProjection:false}; }
  function independent() { return getLayout().mode==="independent"; }
  function regionCorners() { return (getLayout().regions||[]).find(r=>r.display===regionDisplay)?.corners || []; }
  function projectionTiles() {
    const l=getLayout(), tiles=state?.projectionTiles;
    return l.throughProjection && !state?.projectionError && tiles?.length===l.displays.length && tiles.every((t,i)=>t.display===l.displays[i]&&t.w>0) ? tiles : null;
  }
  function routesForTouch(t) {
    const l=getLayout(), {outputWidth:w,outputHeight:h}=state.settings, tiles=projectionTiles();
    if(tiles) {
      const u=t.pixel.x/(state.logicalWidth||w), v=t.pixel.y/h;
      return tiles.flatMap((tile,i)=>{
        if(u<tile.x-1e-6||u>tile.x+tile.w+1e-6)return [];
        const x=Math.max(0,Math.min(1,(u-tile.x)/tile.w));
        return [{i,display:tile.display,x:(tile.flipX?1-x:x)*w,y:(tile.flipY?1-v:v)*h}];
      });
    }
    if(l.mode==="duplicate")return l.displays.map((display,i)=>({i,display,x:t.pixel.x,y:t.pixel.y}));
    const i=Math.max(0,Math.min(l.displays.length-1,Math.floor(t.pixel.x/w)));
    return [{i,display:l.displays[i],x:t.pixel.x-i*w,y:t.pixel.y}];
  }
  function renderLayout() {
    const l=getLayout(), available=state.displayCount||1;
    const sig=JSON.stringify([l.mode,l.displays,available,document.documentElement.lang]);
    if(sig!==layoutSignature) {
      const previousRegion=regionDisplay;
      if(!l.displays.includes(regionDisplay))regionDisplay=l.displays[0];
      if(previousRegion!==regionDisplay) {draft=[];$("ldCalMode").checked=false;}
      $("ldOutputCount").replaceChildren(...Array.from({length:available},(_,i)=>new Option(String(i+1),String(i+1))));
      $("ldDisplaySlots").replaceChildren(...l.displays.map((display,i)=>{
        const label=document.createElement("label"), title=document.createElement("span"), select=document.createElement("select");
        label.className="ld-display-slot";title.textContent=tr("Position ","ตำแหน่ง ")+(i+1);select.className="form-select";select.setAttribute("aria-label",title.textContent);
        for(let d=0;d<available;d++){const opt=new Option(tr("Display ","จอ ")+(d+1),String(d));opt.disabled=d!==display&&l.displays.includes(d);select.add(opt);}
        select.value=String(display); select.onchange=()=>{const ids=[...getLayout().displays];ids[i]=Number(select.value);changeLayout(getLayout().mode,ids,false);};
        label.append(title,select); return label;
      }));
      $("ldRegionDisplay").replaceChildren(...l.displays.map(d=>new Option(tr("Display ","จอ ")+(d+1),String(d))));
      layoutSignature=sig;
    }
    modes.forEach(el=>el.checked=el.value===l.mode);
    $("ldOutputCount").value=String(l.displays.length);
    $("ldRegionDisplay").value=String(regionDisplay);
    $("ldRegionControls").hidden=!independent();
    $("ldProjectionMarkers").checked=!!l.throughProjection;
    $("ldRegionStatus").textContent=regionCorners().length===4?tr("Calibrated","เทียบพิกัดแล้ว"):tr("Not calibrated","ยังไม่ได้เทียบพิกัด");
    const hint=independent()?tr("Calibrate each display in the Calibration tab. The global ROI is not used.","เทียบพิกัดแต่ละจอในแท็บ Calibration โหมดนี้ไม่ใช้ ROI รวม"):
      l.throughProjection?tr("Uses the existing Projection crop, warp and blending.","ใช้ Crop, Warp และ Blend จาก Projection"):
      !state.projectionAvailable?tr("Connect ProjectionManager to enable Warp & Blend.","เชื่อม ProjectionManager เพื่อเปิด Warp & Blend"):"";
    $("ldLayoutHint").textContent=hint;$("ldLayoutHint").hidden=!hint;
    const err=layoutError||state.projectionError||"";
    $("ldLayoutError").textContent=err;$("ldLayoutError").hidden=!err;
  }
  function changeLayout(mode,displays,throughProjection) {
    if(pending||dirty||!state)return;
    const old=getLayout();
    command("outputLayout",{layout:{mode,displays,throughProjection}},()=>{
      if(old.mode!==mode||JSON.stringify(old.displays)!==JSON.stringify(displays)){draft=[];$("ldCalMode").checked=false;}
    });
  }
  let lastMessage = "", portDirty = false;
  let saveTimer, revision = 0, saveDue = false;
  function message(msg, isError = false) {
    if (isError) console.warn("[LiDAR]", msg);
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
      layoutError = "";
      if (after) after();
      await poll(true);
      message(tr("Command applied", "ใช้คำสั่งเรียบร้อย"));
    } catch (e) {
      message(e.message || String(e), true);
      if (["outputLayout","calibrateRegion","resetRegion","markerVisibility"].includes(action)) { layoutError=e.message||String(e); await poll(true); if(state)renderLayout(); }
    } finally {
      pending = false;
      controls();
      if (saveDue) saveSettings();
    }
  }
  function syncInputs(s) {
    const signature = JSON.stringify(fields.map(el => s[el.dataset.ldField]));
    if (signature === settingsSignature) return;
    for (const el of fields) {
      const value = s[el.dataset.ldField];
      if (el.type === "checkbox") el.checked = !!value;
      else if (typeof value === 'number' && el.type === 'number') {
        const step = Number(el.step); const digits = step > 0 ? Math.max(0, (String(step).split('.')[1] || '').length) : 6;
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
    $("ldCapture").disabled = blocked || !state?.hasFrames || state?.captureRemaining > 0;
    $("ldClearBg").disabled = blocked;
    $("ldCalApply").disabled = blocked || draft.length !== 4;
    $("ldUndo").disabled = pending || draft.length === 0;
    $("ldCalReset").disabled = blocked;
    $("ldMarkers").disabled = blocked;
    const locked=blocked||dirty||!!drag||state?.captureRemaining>0;
    modes.forEach(el=>el.disabled=locked);
    $("ldOutputCount").disabled=locked;
    $("ldDisplaySlots").querySelectorAll("select").forEach(el=>el.disabled=locked);
    $("ldRegionDisplay").disabled=locked;
    $("ldProjectionMarkers").disabled=locked||independent()||(!state?.projectionAvailable&&!getLayout().throughProjection);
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
      $("ldStatus").textContent = tr("LiDAR API offline", "ไม่ได้เชื่อมต่อ LiDAR API");
      $("ldHz").textContent = "— Hz";
      ["ldRaw","ldForeground","ldClusters","ldTouches"].forEach(id => $(id).textContent = "—");
      $("ldContacts").replaceChildren();
      scan.getContext("2d").clearRect(0,0,scan.width,scan.height);
      output.getContext("2d").clearRect(0,0,output.width,output.height);
      message(tr("Check Unity server and LiDAR scripts. ", "ตรวจสอบ Unity Server และสคริปต์ LiDAR: ") + (e.message || e), true);
      controls();
    } finally { loading = false; if (saveDue) saveSettings(); }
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
    renderLayout();
    $("ldMarkers").checked = !!state.showMarkers;
    $("ldDot").className = "ld-dot" + (state.hasFrames ? " live" : state.running ? " wait" : "");
    $("ldStatus").textContent = state.testing ? tr("Test point", "กำลังทดสอบจุด") : state.supported ? (state.hasFrames ? tr("Scanning", "กำลังสแกน") : state.status) : tr("Windows only · simulation available", "รองรับเซนเซอร์บน Windows · ใช้ทดสอบจุดได้");
    $("ldHz").textContent = (state.hasFrames ? Number(state.scanHz).toFixed(1) : "—") + " Hz";
    $("ldRaw").textContent = state.rawCount;
    $("ldForeground").textContent = state.foregroundCount;
    $("ldClusters").textContent = state.acceptedCount ?? (state.clusters || []).filter(c => c.accepted).length;
    $("ldTouches").textContent = (state.touches || []).length;
    $("ldResolution").textContent = (state.logicalWidth||s.outputWidth) + " × " + s.outputHeight;
    $("ldCaptureStatus").textContent = state.captureRemaining > 0 ? tr("Capturing: ", "กำลังเก็บ: ") + state.captureRemaining : (s.backgroundEnabled ? tr("Background enabled", "เปิดตัวกรองพื้นหลัง") : tr("Background disabled", "ปิดตัวกรองพื้นหลัง"));
    const rows = (state.touches || []).flatMap(t => routesForTouch(t).map(route => {
      const row = document.createElement("tr");
      for (const v of [t.id, route.display+1, route.x.toFixed(1), route.y.toFixed(1)]) {
        const td = document.createElement("td"); td.textContent = v; row.append(td);
      }
      return row;
    }));
    $("ldContacts").replaceChildren(...rows);
    if (state.error && state.error !== lastMessage) message(state.error, true);
    lastMessage = state.error;
    drawScan(); drawOutput(); renderCorners(); controls();
  }
  // Sensor coordinates are mm; screen plot mirrors before applying view rotation.
  function plotTransform() {
    const s = previewSettings(), scale = Math.min(scan.width,scan.height) / (2 * s.viewRange);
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
    const roi = roiCorners(previewSettings()).map(apply);
    if(!independent())poly(ctx,roi,"#56d8c1");
    else for(const region of getLayout().regions||[]) {
      if(!getLayout().displays.includes(region.display)||region.corners?.length!==4)continue;
      const pts=region.corners.map(apply);poly(ctx,pts,region.display===regionDisplay?"#ffc46a":"#56d8c1");
      ctx.fillStyle="#56d8c1";ctx.font="12px sans-serif";ctx.fillText(tr("Display ","จอ ")+(region.display+1),pts[0].x+3,pts[0].y-12);
    }
    if (!independent() && !$('ldCalMode').checked) {
      const r=scan.getBoundingClientRect(), w=8*scan.width/(r.width||scan.width), h=8*scan.height/(r.height||scan.height);
      ctx.fillStyle="#56d8c1";
      for(const q of roi) ctx.fillRect(q.x-w/2,q.y-h/2,w,h);
    }
    for(const c of state.clusters||[]) circle(ctx,apply(c.center),8,c.accepted?"#46eb6e":"#ff5067");
    circle(ctx,apply({x:0,y:0}),5,"#ffc46a",true);
    const corners = $("ldCalMode").checked ? draft : (independent()?regionCorners():(state.settings.corners || []));
    poly(ctx,corners.map(apply),"#ffc46a",corners.length===4);
    corners.forEach((p,i) => {const q=apply(p);circle(ctx,q,7,"#ffc46a");ctx.fillStyle="#ffc46a";ctx.font="12px sans-serif";ctx.fillText(["TL","TR","BR","BL"][i],q.x+10,q.y-5);});
  }
  function outputRect() {
    const s=state.settings,count=getLayout().displays.length;
    const scale=Math.min(output.width/(s.outputWidth*count),output.height/s.outputHeight);
    const w=s.outputWidth*count*scale,h=s.outputHeight*scale;
    return {x:(output.width-w)/2,y:(output.height-h)/2,w,h,scale,tileW:s.outputWidth*scale};
  }
  function drawOutput() {
    if(!state)return;
    const l=getLayout(),s=state.settings;
    const height=Math.max(130,Math.min(720,Math.round(output.width*s.outputHeight/(s.outputWidth*l.displays.length))));
    if(output.height!==height)output.height=height;
    const ctx=output.getContext("2d"),r=outputRect();
    ctx.fillStyle="#0b0d10";ctx.fillRect(0,0,output.width,output.height);
    ctx.save();ctx.translate(r.x,r.y);
    l.displays.forEach((display,i)=>{
      ctx.save();ctx.translate(i*r.tileW,0);grid(ctx,r.tileW,r.h);
      ctx.strokeStyle="#66717e";ctx.strokeRect(.5,.5,r.tileW-1,r.h-1);
      ctx.fillStyle="#aebbc8";ctx.font="12px sans-serif";ctx.fillText(tr("Display ","จอ ")+(display+1),8,18);ctx.restore();
    });
    for(const t of state.touches||[])for(const route of routesForTouch(t)){
      ctx.save();ctx.translate(route.i*r.tileW,0);ctx.beginPath();ctx.rect(0,0,r.tileW,r.h);ctx.clip();
      const p={x:route.x*r.scale,y:route.y*r.scale};
      circle(ctx,p,12,"#ff5067");circle(ctx,p,3,"#ff5067",true);
      ctx.fillStyle="#ffd2d8";ctx.font="12px sans-serif";ctx.fillText("#"+t.id,p.x+15,p.y-6);ctx.restore();
    }
    ctx.restore();
  }
  function renderCorners() {
    const values=$("ldCalMode").checked ? draft : independent()?regionCorners():(state?.settings.corners || []);
    $("ldCorners").replaceChildren(...["TL","TR","BR","BL"].map((name,i)=>{
      const li=document.createElement("li"), p=values[i];li.textContent=name+"  "+(p?p.x.toFixed(1)+", "+p.y.toFixed(1)+" mm":"—");return li;
    }));
  }
  function eventPoint(e, canvas) {
    const r = canvas.getBoundingClientRect();
    return { x:(e.clientX-r.left)*canvas.width/r.width, y:(e.clientY-r.top)*canvas.height/r.height };
  }
  function previewSettings() {
    const s = {...state.settings};
    if (dirty) for (const el of fields) {
      if (el.type === 'checkbox') s[el.dataset.ldField] = el.checked;
      else if (el.value.trim() && el.checkValidity()) s[el.dataset.ldField] = Number(el.value);
    }
    return s;
  }
  function rotate(p, degrees) {
    const a = degrees * Math.PI / 180, c = Math.cos(a), n = Math.sin(a);
    return {x:p.x*c-p.y*n,y:p.x*n+p.y*c};
  }
  function roiCorners(s) {
    const cx=(s.minX+s.maxX)/2, cy=(s.minY+s.maxY)/2;
    return [[s.minX,s.minY],[s.maxX,s.minY],[s.maxX,s.maxY],[s.minX,s.maxY]].map(([x,y])=>{
      const p=rotate({x:x-cx,y:y-cy},s.roiRotation);return {x:p.x+cx,y:p.y+cy};
    });
  }
  let drag=null;
  scan.style.touchAction='none';
  const field = key => fields.find(el=>el.dataset.ldField===key);
  const center = s => ({x:(s.minX+s.maxX)/2,y:(s.minY+s.maxY)/2});
  function inside(p,s){const c=center(s),q=rotate({x:p.x-c.x,y:p.y-c.y},-s.roiRotation);return Math.abs(q.x)<=(s.maxX-s.minX)/2&&Math.abs(q.y)<=(s.maxY-s.minY)/2;}
  function hitCorner(p,s,t){
    const r=scan.getBoundingClientRect();
    let best=12, index=-1;
    roiCorners(s).map(t.apply).forEach((q,i)=>{const d=Math.hypot((p.x-q.x)*r.width/scan.width,(p.y-q.y)*r.height/scan.height);if(d<best){best=d;index=i;}});
    return index;
  }
  function resizeCursor(i,s,t){
    const q=roiCorners(s).map(t.apply), a=q[i], b=q[(i+2)%4];
    const angle=(Math.atan2(a.y-b.y,a.x-b.x)*180/Math.PI+180)%180;
    return ['ew-resize','nwse-resize','ns-resize','nesw-resize'][Math.round(angle/45)%4];
  }
  const angleAt = p => Math.atan2(scan.height/2-p.y,p.x-scan.width/2);
  scan.addEventListener('contextmenu',e=>e.preventDefault());
  scan.addEventListener('pointerdown',e=>{
    if(!state||drag||![0,2].includes(e.button))return;
    const s=previewSettings(), transform=plotTransform(), q=eventPoint(e,scan), p=transform.inverse(q);
    if(e.button===2){
      drag={id:e.pointerId,mode:'rotate',angle:angleAt(q),rotation:s.plotRotation};
    }else{
      if($('ldCalMode').checked||independent())return;
      const corner=hitCorner(q,s,transform);
      if(corner<0&&!inside(p,s))return;
      drag={id:e.pointerId,mode:corner<0?'move':'resize',s,p,transform,corner};
    }
    scan.setPointerCapture(e.pointerId);scan.style.cursor=drag.mode==='resize'?resizeCursor(drag.corner,s,transform):'grabbing';e.preventDefault();
  });
  scan.addEventListener('pointermove',e=>{
    if(!state)return;
    const q=eventPoint(e,scan);
    if(!drag){const s=previewSettings(),t=plotTransform(),i=hitCorner(q,s,t);scan.style.cursor=$('ldCalMode').checked?'crosshair':independent()?'default':i>=0?resizeCursor(i,s,t):inside(t.inverse(q),s)?'grab':'default';return;}
    if(e.pointerId!==drag.id)return;
    if(drag.mode==='rotate'){
      if(Math.hypot(q.x-scan.width/2,q.y-scan.height/2)<5)return;
      const a=angleAt(q), delta=a-drag.angle;
      drag.rotation+=Math.atan2(Math.sin(delta),Math.cos(delta))*180/Math.PI;drag.angle=a;
      field('plotRotation').value=Math.round(((drag.rotation+180)%360+360)%360-180);scheduleSave();return;
    }
    const p=drag.transform.inverse(q),s=drag.s;
    let values;
    if(drag.mode==='move'){
      const dx=Math.round(Math.max(-100000-s.minX,Math.min(100000-s.maxX,p.x-drag.p.x))),dy=Math.round(Math.max(-100000-s.minY,Math.min(100000-s.maxY,p.y-drag.p.y)));
      values={minX:s.minX+dx,maxX:s.maxX+dx,minY:s.minY+dy,maxY:s.maxY+dy};
    }else{
      const i=drag.corner, corners=roiCorners(s), anchor=corners[(i+2)%4], start=corners[i];
      const target={x:start.x+p.x-drag.p.x,y:start.y+p.y-drag.p.y};
      const d=rotate({x:target.x-anchor.x,y:target.y-anchor.y},-s.roiRotation);
      const sx=[-1,1,1,-1][i],sy=[-1,-1,1,1][i];
      const w=Math.max(2,sx*d.x),h=Math.max(2,sy*d.y);
      const offset=rotate({x:sx*w/2,y:sy*h/2},s.roiRotation),c={x:anchor.x+offset.x,y:anchor.y+offset.y};
      values={minX:c.x-w/2,maxX:c.x+w/2,minY:c.y-h/2,maxY:c.y+h/2};
      if(Object.values(values).some(v=>v < -100000 || v > 100000))return;
    }
    for(const [key,v] of Object.entries(values))field(key).value=Math.round(v);
    scheduleSave();
  });
  function endDrag(e){if(!drag||e.pointerId!==drag.id)return;drag=null;scan.style.cursor='default';if(dirty)scheduleSave();}
  scan.addEventListener('pointerup',endDrag);scan.addEventListener('pointercancel',endDrag);scan.addEventListener('lostpointercapture',endDrag);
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
    const l=getLayout(),s=state.settings,tiles=projectionTiles(),i=Math.min(l.displays.length-1,Math.floor((p.x-r.x)/r.tileW));
    const x=Math.max(0,Math.min(s.outputWidth,(p.x-r.x-i*r.tileW)/r.scale)),y=(p.y-r.y)/r.scale;
    if(tiles){const t=tiles[i],u=x/s.outputWidth,v=y/s.outputHeight;command("test",{x:(t.x+(t.flipX?1-u:u)*t.w)*(state.logicalWidth||s.outputWidth),y:(t.flipY?1-v:v)*s.outputHeight});}
    else command("test",{x:l.mode==="duplicate"?x:i*s.outputWidth+Math.min(x,s.outputWidth-.01),y});
  });
  $("ldRefresh").onclick=()=>command("ports");
  $("ldPort").oninput=()=>{portDirty=true;};
  $("ldConnect").onclick=()=>command("connect",{port:$("ldPort").value},()=>{portDirty=false;});
  $("ldDisconnect").onclick=()=>command("disconnect");
  $("ldCapture").onclick=()=>command("capture");
  $("ldClearBg").onclick=()=>command("clearBackground");
  $("ldUndo").onclick=()=>{draft.pop();renderCorners();drawScan();controls();};
  $("ldCalMode").onchange=()=>{if($("ldCalMode").checked)draft=[];renderCorners();drawScan();controls();};
  const onCalibrated=()=>{$("ldCalMode").checked=false;draft=[];settingsSignature="";};
  $("ldCalApply").onclick=()=>independent()?command("calibrateRegion",{display:regionDisplay,corners:draft},onCalibrated):command("calibrate",{corners:draft},onCalibrated);
  $("ldCalReset").onclick=()=>independent()?command("resetRegion",{display:regionDisplay},onCalibrated):command("resetCalibration",{},onCalibrated);
  $("ldRegionDisplay").onchange=()=>{regionDisplay=Number($("ldRegionDisplay").value);draft=[];$("ldCalMode").checked=false;render();};
  $("ldMarkers").onchange=()=>command("markerVisibility",{enabled:$("ldMarkers").checked});
  modes.forEach(el=>el.onchange=()=>{if(el.checked)changeLayout(el.value,getLayout().displays,false);});
  $("ldOutputCount").onchange=()=>{
    const n=Number($("ldOutputCount").value),l=getLayout(),ids=l.displays.slice(0,n);
    for(let d=0;ids.length<n&&d<state.displayCount;d++)if(!ids.includes(d))ids.push(d);
    changeLayout(l.mode,ids,false);
  };
  $("ldProjectionMarkers").onchange=()=>changeLayout(getLayout().mode,getLayout().displays,$("ldProjectionMarkers").checked);
  function scheduleSave() {
    dirty = true; revision++; saveDue = false; controls(); if(state){drawScan();drawOutput();}
    clearTimeout(saveTimer);
    saveTimer = setTimeout(() => { saveDue = true; saveSettings(); }, 500);
  }
  function saveSettings() {
    if (!saveDue || !dirty || !state || pending || loading || drag || state.captureRemaining > 0) return;
    if (fields.some(el => !el.checkValidity())) { saveDue = false; message(tr('Check settings values.', 'ตรวจสอบค่าตั้ง'), true); return; }
    saveDue = false;
    const version = revision;
    const proposed = {...state.settings};
    for (const el of fields) {
      if (el.type !== 'checkbox' && (el.value.trim() === '' || !Number.isFinite(Number(el.value)))) return;
      proposed[el.dataset.ldField] = el.type === 'checkbox' ? el.checked : Number(el.value);
    }
    command('settings', {settings: proposed}, () => {
      if (version === revision) { dirty = false; settingsSignature = ''; }
    });
  }
  for (const el of fields) el.addEventListener('input', scheduleSave);
  $('ldSettings').onsubmit = e => { e.preventDefault(); scheduleSave(); };
  new MutationObserver(()=>{if(!panel.hidden){render();}}).observe(document.documentElement,{attributes:true,attributeFilter:["lang"]});
  new MutationObserver(()=>{if(!panel.hidden)poll(true);}).observe(panel,{attributes:true,attributeFilter:["hidden"]});
  controls();
  if(!panel.hidden)poll(true);
  setInterval(()=>poll(),350);
})();
