/* ---------- assembly of the scene ---------- */
function finalizeStatic(){
  for(const b of GROUPS.values()){if(!b.n)continue;
    const m=new T.Mesh(b.geometry(),MAT[b.mat]),main=b.layer==='main'||b.layer==='ht';
    m.castShadow=main&&!['glass','glow','screen','fence','ladder','grate','spr','sign','fenceG'].includes(b.mat);
    m.receiveShadow=!['glow','screen','glass'].includes(b.mat);
    if(b.mat==='glass')m.renderOrder=2;
    m.userData={zone:b.zone,layer:b.layer,mat:b.mat};scene.add(m);STATIC.push(m);
  }
}
const BGCR=[];
function buildCranes(){
  const pick=f=>SLOTS.filter(f);
  CRANES.push(new Crane(AX(0),-25,pick(s=>Math.abs(s.x-AX(0))<2),'form'));
  CRANES.push(new Crane(AX(1),-25,pick(s=>Math.abs(s.x-AX(1))<2),'form'));
  CRANES.push(new Crane(WHD,-25,pick(s=>Math.abs(s.x-WHD)<2),'ware'));
  CRANES[0].sp=1;
  /* background cranes stand still (spec 3) */
  for(let k=2;k<NA;k++)BGCR.push([AX(k),AL[k].t==='c'?-36-rnd()*16:-30-rnd()*38,1+rnd()*9]);
  BGCR.push([WHB,-52,5]);
  BGCR.forEach(()=>{reg('craneDim',0,0,0,1,1,1,{mode:'manual'});reg('carriageDim',0,0,0,1,1,1,{mode:'manual'});});
}
const t0=performance.now();
buildElectrode();buildAssembly();buildFormation();buildBackground();buildConveyors();buildShell();buildFacilities();buildAgvs();
buildRacks();buildCranes();
finalizeStatic();linkWallDoors();buildFloors();mirrorZone('asm','#E3E8EA',.62);mirrorZone('elec','#3B6D64',.76);buildRollers();buildWebs();buildBeacons();finalizeKinds();
{const m=new T.Matrix4();BGCR.forEach((b,i)=>{m.makeTranslation(b[0],0,b[1]);KINDS.craneDim.mesh.setMatrixAt(i,m);m.makeTranslation(b[0],b[2],b[1]);KINDS.carriageDim.mesh.setMatrixAt(i,m);});}
for(let i=0;i<340;i++)trayStep(.5,0);
for(let i=0;i<60;i++)agvStep(.5);
buildQuar();buildHero();buildChrome();wirePointer();applyVis();

const v0=window.__PL.defaultView(innerWidth/innerHeight);
const baseFov=v0.fov;camera.fov=v0.fov;camera.position.set(...v0.eye);controls.target.set(...v0.tgt);camera.updateProjectionMatrix();controls.update();

/* frame stats, kept for the test hook */
const FT=new Float32Array(600);let ftn=0,ftw=0;
let SIMT=REDUCED?12.5:0,last=performance.now(),viewX=0,viewY=0;
function resize(){const w=stage.clientWidth,h=stage.clientHeight;renderer.setSize(w,h,false);camera.aspect=w/h;camera.updateProjectionMatrix();}
addEventListener('resize',resize);resize();

function updateView(dt){
  /* keep the subject clear of the panel */
  const w=innerWidth,mobile=w<=720,pn=$('panel');let tx=0,ty=0;
  if(!pn.hidden){if(mobile)ty=pn.offsetHeight*.42;else tx=(pn.offsetWidth+24)/2;}
  const k=REDUCED?1:1-Math.exp(-dt*5);viewX+=(tx-viewX)*k;viewY+=(ty-viewY)*k;
  if(Math.abs(viewX)<.5&&Math.abs(viewY)<.5&&!tx&&!ty){if(camera.view&&camera.view.enabled)camera.clearViewOffset();}
  else camera.setViewOffset(stage.clientWidth,stage.clientHeight,viewX,viewY,stage.clientWidth,stage.clientHeight);
}
const _wc=new T.Vector3();
function updateWalls(dt){
  for(const w of WALLS){const u=w.userData;let t=u.h;
    if(!u.partition&&!UI.roof){if(UI.walls)t=1.2;else{_wc.copy(camera.position).sub(w.position);if(_wc.dot(u.n)>0)t=u.low;}}
    else if(u.partition&&UI.walls)t=Math.min(u.h,1.2);
    w.scale.y+=(t-w.scale.y)*(REDUCED?1:Math.min(1,dt*6));
    if(u.doors){const on=w.visible&&w.scale.y>=u.doorH;for(const d of u.doors)d.visible=on;}}
}
const _ap2=new T.Vector3();
/* reduced motion: nothing in the scene moves by itself (no trays, cranes, blinking; flights are jumps), so it is drawn only for a few frames after something
   could have changed it: a beacon state, the on-duty tags or a selection the operator screens sent (bridge.js; the screens resend unchanged values every
   refresh, which wake nothing), a pointer, wheel or key, a resize, the camera still settling (controls.update), a flight, the follow or isolation views.
   Otherwise the frame is skipped. The operator screens embed this page from the same
   origin, so the scene shares their one main thread; on a slow or loaded machine one frame can take seconds (carry note C19: about 4 s each under CPU load,
   and every script call of the page around it waited that long), and a scene that redraws only on change leaves that thread to the page. Without reduced
   motion the loop is as before: a frame on every animation frame. */
let wake=1;
const poke=()=>{wake=2;};
if(REDUCED){addEventListener('resize',poke);for(const k of ['pointerdown','pointermove','pointerup','wheel','keydown'])addEventListener(k,poke,{capture:true,passive:true});}
function tick(now){
  if(REDUCED&&wake<=0&&!FL&&!F.on&&!Q.on){last=now;requestAnimationFrame(tick);return;}
  if(wake>0)wake--;
  requestAnimationFrame(tick);
  const raw=now-last;last=now;const dt=Math.min(.05,raw/1000);
  FT[ftw]=raw;ftw=(ftw+1)%FT.length;ftn=Math.min(FT.length,ftn+1);
  if(!REDUCED){SIMT+=dt;trayStep(dt,SIMT);agvStep(dt);forkStep(dt);for(const c of CRANES)c.update(dt);
    TX.webA.offset.x=TX.webC.offset.x=-SIMT*.55;
    const cr=CRANES[0],want=(cr.z<HTZ.z0+9)?1:0;HTZ.shut.open+=(want-HTZ.shut.open)*Math.min(1,dt*2.2);HTZ.shut2.open=HTZ.shut.open;
    beaconBlink(SIMT);}
  for(const c of CRANES)c.draw();
  trayDraw();agvDraw();forkDraw();updateMovers(SIMT);
  if(FL){FL.u=Math.min(1,FL.u+dt/FL.d);const u=smooth(FL.u),uu=u*u*(3-2*u)*.5+u*.5;camera.position.lerpVectors(FL.e0,FL.e1,uu);camera.position.y+=Math.sin(uu*Math.PI)*FL.lift;controls.target.lerpVectors(FL.t0,FL.t1,uu);if(FL.u>=1)FL=null;}
  if(F.on)followGo(dt);
  if(Q.on)qUpdate(dt);
  if(controls.update())poke(); // damping: the camera keeps moving a little after a drag
  /* depth range follows the camera */
  const dist=camera.position.distanceTo(controls.target);const fovT=lerp(46,baseFov,smooth((dist-14)/150));if(Math.abs(camera.fov-fovT)>.01)camera.fov=fovT;camera.near=clamp(dist*.04,.25,30);camera.far=Math.max(1800,dist*8);camera.updateProjectionMatrix();
  updateView(dt);updateWalls(dt);
  U.uDim.value+=(dimT-U.uDim.value)*(REDUCED?1:Math.min(1,dt*6));
  if(SEL.e){const b=SEL.e.box;_ap2.set((b.min.x+b.max.x)/2,b.max.y,(b.min.z+b.max.z)/2).project(camera);const a=$('anchor');if(_ap2.z<1&&Math.abs(_ap2.x)<1.05&&Math.abs(_ap2.y)<1.05){a.hidden=false;a.innerHTML=`<b>P${String(SEL.p).padStart(2,'0')}</b>${SEL.e.id}`;const x=(_ap2.x+1)/2*stage.clientWidth,y=(1-_ap2.y)/2*stage.clientHeight;a.style.transform=`translate(${x.toFixed(1)}px,${(y-44).toFixed(1)}px)`;}else a.hidden=true;}
  dutyDraw();
  renderer.render(scene,camera);
  if(!firstFrame)firstFrame=performance.now();
}
let firstFrame=0;
renderer.shadowMap.needsUpdate=true;
window.__factory={scene,renderer,camera,controls,SLOTS,EQ,BGEQ,BGK,PROC,UI,Q,F,CRANES,RM,FAC,FORKS,WALLS,STATIC,
  go:(k)=>{if(k==='all')viewAll(.01);else goZone(k);},
  cam:(e,t)=>{FL=null;camera.position.set(...e);controls.target.set(...t);controls.update();},
  sel:selectProc,clear:clearSel,quar:(i)=>{if(!Q.on)qStart();qChoose(i<COILS.length?COILS[i]:COIL_ALL);},qStop,follow:startFollow,stop:stopFollow,aisle:aisleView,
  seek:(t)=>{F.t=t;},apply:applyVis,
  counts:()=>{const c={};for(const s of SLOTS)c[s.proc]=(c[s.proc]||0)+1;return c;},
  stats:()=>{const a=Array.from(FT.subarray(0,ftn)).filter(x=>x>0).sort((x,y)=>x-y),n=a.length,avg=a.reduce((x,y)=>x+y,0)/Math.max(1,n);return{frames:n,avgMs:+avg.toFixed(2),p50:a[n>>1],p95:a[Math.floor(n*.95)],calls:renderer.info.render.calls,tris:renderer.info.render.triangles,geom:renderer.info.memory.geometries,tex:renderer.info.memory.textures,build:Math.round(tBuild),firstFrameMs:Math.round(firstFrame)};},
  bench:(n=60)=>{const gl=renderer.getContext(),px=new Uint8Array(4),t=performance.now();for(let i=0;i<n;i++){renderer.render(scene,camera);gl.readPixels(0,0,1,1,gl.RGBA,gl.UNSIGNED_BYTE,px);}return +((performance.now()-t)/n).toFixed(2);},
  resetStats:()=>{ftn=0;ftw=0;FT.fill(0);}
};
const tBuild=performance.now()-t0;
requestAnimationFrame(n=>{last=n;tick(n);$('poster').classList.add('gone');});
