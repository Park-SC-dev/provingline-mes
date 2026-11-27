/* ---------- camera, selection, panels ---------- */
const controls=new T.OrbitControls(camera,renderer.domElement);
Object.assign(controls,{enableDamping:true,dampingFactor:.09,maxPolarAngle:1.53,minDistance:2.2,maxDistance:1100,screenSpacePanning:false,rotateSpeed:.55,zoomSpeed:1.05,panSpeed:.9});
controls.touches={ONE:T.TOUCH.ROTATE,TWO:T.TOUCH.DOLLY_PAN};
const V3=(a)=>new T.Vector3(a[0],a[1],a[2]);
const UI={zone:'all',iso:false,roof:false,walls:false,bg:true,ceil:true};
let ISO_SET=null;
const ISOZ={elec:['elec'],asm:['asm'],form:['form','post','spine','bg'],ware:['ware','post','bg','site']};
const portraitK=()=>{const a=innerWidth/innerHeight;return a<1.25?Math.min(1.9,1.25/Math.max(a,.42)):1;};
const ZVIEW={
  elec:{eye:[-40,62,150],tgt:[-90,0,42]},
  asm:{eye:[70,64,140],tgt:[22,0,38]},
  form:{eye:[-14,128,74],tgt:[-100,4,-46]},
  ware:{eye:[104,62,40],tgt:[26,4,-44]}
};
let FL=null;
function fly(eye,tgt,dur=1.5){
  if(REDUCED){camera.position.copy(eye);controls.target.copy(tgt);controls.update();return;}
  FL={e0:camera.position.clone(),t0:controls.target.clone(),e1:eye.clone(),t1:tgt.clone(),u:0,d:dur,lift:Math.min(60,eye.distanceTo(camera.position)*.14)};
}
controls.addEventListener('start',()=>{FL=null;});
function viewAll(dur){const v=window.__PL.defaultView(innerWidth/innerHeight);fly(V3(v.eye),V3(v.tgt),dur);}
function goZone(z){UI.zone=z;$('zones').querySelectorAll('button').forEach(b=>b.setAttribute('aria-pressed',b.dataset.z===z));
  if(z==='all')viewAll(1.6);else{const v=ZVIEW[z],k=portraitK(),t=V3(v.tgt),e=V3(v.eye).sub(t).multiplyScalar(k).add(t);fly(e,t,1.6);}
  applyVis();}

const STATIC=[];let visSig='';
function applyVis(){
  ISO_SET=(UI.iso&&UI.zone!=='all')?new Set(ISOZ[UI.zone]):null;
  const ok=z=>!ISO_SET||ISO_SET.has(z);
  for(const m of STATIC){const u=m.userData;let v=ok(u.zone);if(u.layer==='ceil')v=v&&UI.ceil&&!Q.on&&!SEL.e;if(u.layer==='roof')v=UI.roof&&!ISO_SET&&!Q.on;if(u.layer==='bg')v=v&&UI.bg;m.visible=v;}
  for(const f of FLOORS){const z=f.userData.zone;f.visible=z==='site'||ok(z);}
  for(const w of WALLS)w.visible=ok(w.userData.zone)&&!Q.on;
  for(const im of INST)im.visible=ok(im.userData.zone)&&(!im.userData.bg||UI.bg);
  for(const im of BGK)im.visible=UI.bg&&ok(im.userData.zone);
  const showBg=UI.bg&&(!ISO_SET||ISO_SET.has('bg'));
  for(const k of ['frameBg','bgSlot','bgSlotC','bgEnd','proxyBg','cabBg'])RM[k].visible=showBg;
  KINDS.craneDim.mesh.visible=KINDS.carriageDim.mesh.visible=showBg;
  const rk=!ISO_SET||ISO_SET.has('form')||ISO_SET.has('ware');
  for(const k of ['frameL1','tray','led','chg','proxy','cab'])RM[k].visible=rk;
  document.body.classList.toggle('bg-off',!UI.bg);
  const sig=[UI.iso,UI.zone,UI.bg].join();if(sig!==visSig){visSig=sig;renderer.shadowMap.needsUpdate=true;}
}

/* selection */
const TAGOF=p=>(p===14||p===18||p===19)?15:p;
const SEL={e:null,p:null};
const brMat=new T.LineBasicMaterial({color:'#E8590C',depthTest:false,transparent:true});
const bracket=new T.LineSegments(new T.BufferGeometry(),brMat);bracket.renderOrder=20;bracket.visible=false;bracket.frustumCulled=false;scene.add(bracket);
function setBracket(b){
  const a=[],s=b.getSize(new T.Vector3()),k=Math.min(s.x,s.y,s.z)*.3+.5,c=[b.min,b.max];
  for(const x of[0,1])for(const y of[0,1])for(const z of[0,1]){const px=c[x].x,py=c[y].y,pz=c[z].z,dx=x?-1:1,dy=y?-1:1,dz=z?-1:1;
    a.push(px,py,pz,px+dx*Math.min(k,s.x/2),py,pz,px,py,pz,px,py+dy*Math.min(k,s.y/2),pz,px,py,pz,px,py,pz+dz*Math.min(k,s.z/2));}
  bracket.geometry.setAttribute('position',new T.Float32BufferAttribute(a,3));bracket.visible=true;
}
function frameOf(e){
  if(e.view&&e.view.aisle!==undefined&&e.rack){const b=e.box,c=b.getCenter(new T.Vector3()),s=b.getSize(new T.Vector3());const t=new T.Vector3(c.x,5,c.z);const dist=Math.max(30,Math.max(s.x,s.z)*1.8)*portraitK();return {eye:t.clone().add(new T.Vector3(.55,.62,.75).multiplyScalar(dist)),tgt:t};}
  const b=e.box,c=b.getCenter(new T.Vector3()),s=b.getSize(new T.Vector3()),L=Math.max(s.x,s.z,s.y*1.4);
  const dist=clamp(L*2.3,24,210)*portraitK();return {eye:c.clone().add(new T.Vector3(.42,.56,.82).normalize().multiplyScalar(dist)),tgt:c};
}
function selectUnit(e,o={}){
  if(e.bgEq){selectBg(e);return;}
  if(e.fac){selectFac(e);return;}
  SEL.e=e;SEL.p=o.p||e.p;U.uSel.value=TAGOF(e.p);dimT=1;setBracket(e.box);setStrip(SEL.p);renderPanel(SEL.p,e);
  document.body.classList.add('has-panel');
  if(!o.noFly){const f=frameOf(e);fly(f.eye,f.tgt,1.5);}
  applyVis();announceSel();
}
function selectProc(p){const t=TAGOF(p),list=EQ.filter(e=>e.p===t);if(list.length)selectUnit(list[0],{p});else{SEL.p=p;renderPanel(p,null);}}
/* background: a short note instead of the equipment panel (spec 3) */
function selectBg(e){
  SEL.e=null;SEL.p=null;U.uSel.value=-1;dimT=0;setBracket(e.box);setStrip(null);$('anchor').hidden=true;
  const pn=$('panel');pn.innerHTML=`<div class="ph"><div><div class="pid">배경 · ${e.id}</div><h2>다른 라인 배경</h2></div><button class="x" id="pClose" aria-label="안내 닫기">×</button></div>
  <div class="pb"><p class="say">다른 라인 배경입니다. 시뮬레이션 밖이라 데이터가 없습니다.</p><p class="fine">데이터로 움직이는 것은 라인 1뿐입니다. 배경은 보기 메뉴의 "배경 라인"으로 숨길 수 있습니다.</p>${/통로/.test(e.id)?`<p class="fine">${SPR_NOTE}</p>`:''}</div>`;
  pn.hidden=false;$('pClose').onclick=clearSel;document.body.classList.add('has-panel');applyVis();announceSel();
}
/* facility: same place and form as the background note (spec 3 stage 2) */
function facOn(f){if(Q.on)return false;const ok=!ISO_SET||ISO_SET.has(f.zone);if(f.layer==='roof')return UI.roof&&!ISO_SET;if(f.layer==='ceil')return ok&&UI.ceil&&!SEL.e;if(f.layer==='bg')return ok&&UI.bg;return ok;}
function selectFac(f){
  SEL.e=null;SEL.p=null;U.uSel.value=-1;dimT=0;setBracket(f.box);setStrip(null);$('anchor').hidden=true;
  const pn=$('panel');pn.innerHTML=`<div class="ph"><div><div class="pid">시설 · ${f.name}</div><h2>${f.name}</h2></div><button class="x" id="pClose" aria-label="안내 닫기">×</button></div>
  <div class="pb"><p class="say">시설입니다. 시뮬레이션 밖이라 데이터가 없습니다.</p><p class="say" style="font-size:15px;font-weight:400">${f.say}</p><p class="fine">근거: ${f.grade}</p></div>`;
  pn.hidden=false;$('pClose').onclick=clearSel;document.body.classList.add('has-panel');applyVis();announceSel();
}
function clearSel(){SEL.e=null;SEL.p=null;if(!Q.on)dimT=0;bracket.visible=false;$('anchor').hidden=true;setStrip(null);$('panel').hidden=true;document.body.classList.remove('has-panel');applyVis();announceSel();}
let dimT=0;

/* strip */
const SHORT=['믹싱','탱크','코터','프레스','슬리터','진공건조','노칭','스태킹','Hi-pot','탭 용접','포장','주액','Pre-aging','Pre-charge','Formation','HT aging','디개싱','Capacity','SoC','OCV1','RT aging','OCV2','최종','창고','출하'];
function buildStrip(){
  const s=$('strip');
  PROC.forEach((d,i)=>{const b=document.createElement('button');b.dataset.p=d.p;b.style.setProperty('--zc',`var(${ZN[d.z].c})`);
    b.setAttribute('aria-label',`P${String(d.p).padStart(2,'0')} ${d.k}. ${ZN[d.z].ko} 구역`);
    b.innerHTML=`<span class="pn">P${String(d.p).padStart(2,'0')}</span><span class="pk">${SHORT[i]}</span>`;
    b.onclick=()=>{if(F.on)stopFollow();if(Q.on)qStop();selectProc(d.p);};s.appendChild(b);});
  s.addEventListener('keydown',ev=>{const c=document.activeElement;if(c.parentElement!==s)return;
    if(ev.key==='ArrowRight'&&c.nextElementSibling){c.nextElementSibling.focus();ev.preventDefault();}
    if(ev.key==='ArrowLeft'&&c.previousElementSibling){c.previousElementSibling.focus();ev.preventDefault();}});
}
function setStrip(p,doneUpTo){
  const s=$('strip');let cur=null;
  [...s.children].forEach(b=>{const n=+b.dataset.p;if(n===p){b.setAttribute('aria-current','true');cur=b;}else b.removeAttribute('aria-current');b.classList.toggle('done',!!doneUpTo&&doneUpTo.has(n)&&n!==p);});
  if(cur){const r=cur.offsetLeft+cur.offsetWidth/2-s.clientWidth/2;s.scrollLeft=r;}
}

/* panel */
const gr=g=>g?`<span class="gr">${g}</span>`:'';
function renderPanel(p,e){
  const d=PBYID(p),pn=$('panel'),id=`P${String(p).padStart(2,'0')}`,t=TAGOF(p);
  const units=EQ.filter(x=>x.p===t);
  const unitBtns=units.length>1?`<div class="units" role="group" aria-label="설비 호기">${units.map((u,i)=>`<button data-i="${EQ.indexOf(u)}" aria-pressed="${e===u}">${u.id}</button>`).join('')}</div>`:'';
  const inAisle=d.rack?`<div class="pact"><button id="btnInAisle">통로 안에서 보기</button></div>`:'';
  pn.innerHTML=`<div class="ph"><div><div class="pid">${id} · ${d.en}${e?' · '+e.id:''}</div><h2>${d.k}</h2></div><button class="x" id="pClose" aria-label="설명 닫기">×</button></div>
  <div class="pb"><p class="say">${d.say}</p>
  <dl class="kv"><dt>대수</dt><dd>${d.n}</dd><dt>시간</dt><dd>${d.t}${gr(d.tg)}</dd><dt>처리 단위</dt><dd>${d.u}${gr(d.tgu)}</dd><dt>추적</dt><dd><code>${d.tr}</code></dd><dt>Hold</dt><dd>${d.hold}</dd></dl>
  <p class="mes"><b>이 설비에서 MES가 하는 일</b>${d.mes}</p>${unitBtns}${inAisle}
  <p class="fine">시간과 대수는 프로젝트 설정값이고 실제 공장 값이 아닙니다. 외형 근거: ${d.shape}${d.shape==='모름'?'. 영상에서 못 봐서 대체 형상입니다':''}.</p>${[13,21,24].includes(p)?`<p class="fine">${SPR_NOTE}</p>`:''}</div>`;
  pn.hidden=false;
  $('pClose').onclick=clearSel;
  pn.querySelectorAll('.units button').forEach(b=>b.onclick=()=>selectUnit(EQ[+b.dataset.i],{p}));
  const ia=$('btnInAisle');if(ia)ia.onclick=()=>aisleView(d.aisle,e);
}
function aisleView(a,e){
  const x=a==='w'?WHD:AX(a),z=(e&&e.view&&e.view.z)||(a==='w'?-27:-28);
  const eye=new T.Vector3(x+.35,1.75,-25.2),tgt=new T.Vector3(x,3.4,Math.min(z-20,-46));
  if(a==='w'){tgt.z=-40;}
  $('panel').hidden=false;fly(eye,tgt,1.8);
}

/* picking */
const ray=new T.Raycaster(),ndc=new T.Vector2(),hitV=new T.Vector3();
function pickAt(cx,cy){
  const r=renderer.domElement.getBoundingClientRect();ndc.set((cx-r.left)/r.width*2-1,-(cy-r.top)/r.height*2+1);ray.setFromCamera(ndc,camera);
  let best=null,bd=1e9;for(const e of EQ){if(ISO_SET&&!ISO_SET.has(e.zone))continue;const h=ray.ray.intersectBox(e.box,hitV);if(h){const d=h.distanceToSquared(ray.ray.origin);if(d<bd){bd=d;best=e;}}}
  if(UI.bg)for(const e of BGEQ){if(ISO_SET&&!ISO_SET.has(e.zone))continue;const h=ray.ray.intersectBox(e.box,hitV);if(h){const d=h.distanceToSquared(ray.ray.origin);if(d<bd){bd=d;best=e;}}}
  /* facilities: the nearest box wins, the same rule as equipment */
  for(const f of FAC){if(!facOn(f))continue;if(f.wall){const y=f.wall.scale.y;f.boxes[0].max.y=y;f.box.max.y=y;}
    for(const b of f.boxes){const h=ray.ray.intersectBox(b,hitV);if(h){const d=h.distanceToSquared(ray.ray.origin);if(d<bd){bd=d;best=f;}}}}
  return best;
}
function wirePointer(){
  const el=renderer.domElement;let down=null;
  el.addEventListener('pointerdown',e=>{down={x:e.clientX,y:e.clientY,t:performance.now()};if(F.on&&!F.step){F.free=performance.now();}});
  el.addEventListener('pointerup',e=>{if(!down)return;const d=Math.hypot(e.clientX-down.x,e.clientY-down.y);if(d<7&&performance.now()-down.t<600&&!F.on&&!Q.on){const hit=pickAt(e.clientX,e.clientY);if(hit)selectUnit(hit);}down=null;});
  if(matchMedia('(hover:hover)').matches){
    const h=$('hover');let last=0;
    el.addEventListener('pointermove',e=>{const n=performance.now();if(n-last<60||e.buttons)return;last=n;if(F.on||Q.on){h.hidden=true;return;}const hit=pickAt(e.clientX,e.clientY);if(hit){h.hidden=false;h.innerHTML=hit.bgEq?`<b>배경</b>다른 라인 배경, 시뮬레이션 밖`:hit.fac?`<b>시설</b>${hit.name}`:`<b>P${String(hit.p).padStart(2,'0')}</b>${PBYID(hit.p).k}`;h.style.transform=`translate(${e.clientX+14}px,${e.clientY+12}px)`;el.style.cursor='pointer';}else{h.hidden=true;el.style.cursor='';}});
    el.addEventListener('pointerleave',()=>{h.hidden=true;});
  }
}

/* ---------- isolation scene ---------- */
const Q={on:false,coil:null,picks:[],t:0,n:0,mesh:null,hull:null,saved:null};
function buildQuar(){
  const g=new T.BoxGeometry(.5,.26,.7).translate(0,.13,0);
  Q.mesh=new T.InstancedMesh(g,new T.MeshBasicMaterial({map:TX.hatch,toneMapped:false,transparent:true}),2200);
  Q.hull=new T.InstancedMesh(g,new T.MeshBasicMaterial({color:'#FFFFFF',side:T.BackSide,toneMapped:false,transparent:true}),2200);
  Q.mesh.renderOrder=31;Q.hull.renderOrder=30;
  Q.mesh.frustumCulled=Q.hull.frustumCulled=false;Q.mesh.visible=Q.hull.visible=false;Q.mesh.count=Q.hull.count=0;scene.add(Q.hull,Q.mesh);
}
const GH={};
const SKYD=new T.Color('#13171A');
function xray(on){
  if(!GH.frame){GH.frame=new T.MeshBasicMaterial({color:'#6C8378',transparent:true,opacity:.34,depthWrite:false,toneMapped:false});GH.tray=new T.MeshBasicMaterial({color:'#2C3439',transparent:true,opacity:.5,depthWrite:false,toneMapped:false});GH.f0=RM.frameL1.material;GH.t0=RM.tray.material;GH.c0=RM.chg.material;}
  RM.frameL1.material=on?GH.frame:GH.f0;RM.tray.material=on?GH.tray:GH.t0;RM.chg.material=on?GH.tray:GH.c0;RM.led.visible=!on;
  scene.background=on?SKYD:SKY;scene.fog.color.copy(on?SKYD:SKY);
  U.uDimC.value.setRGB(on?.012:.42,on?.015:.45,on?.017:.47);U.uDimK.value=on?.985:.62;
  for(const m of STATIC)if(m.userData.layer==='ht')m.visible=!on;
  KINDS.crane.mesh.visible=true;
}
function qStart(){
  if(F.on)stopFollow();clearSel();Q.on=true;Q.saved={iso:UI.iso};UI.iso=false;$('btnIso').setAttribute('aria-pressed','false');
  $('btnQuar').setAttribute('aria-pressed','true');U.uSel.value=-1;dimT=1;Q.on=true;applyVis();xray(true);Q.mesh.visible=Q.hull.visible=true;
  document.body.classList.add('has-panel');qChoose(COILS[0]);
}
function qStop(){Q.on=false;Q.mesh.visible=Q.hull.visible=false;xray(false);U.uDim.value=0;$('btnQuar').setAttribute('aria-pressed','false');dimT=0;$('panel').hidden=true;document.body.classList.remove('has-panel');applyVis();announceSel();}
function qChoose(c){
  Q.coil=c;const seedSave=_seed;_seed=(c.id.length*7919+c.id.charCodeAt(c.id.length-1)*104729)>>>0;
  const picks=[],by={};
  for(const key in c.dist){const pk=isNaN(+key)?key:+key,cand=SLOTS.filter(s=>s.proc===pk);for(let i=cand.length-1;i>0;i--){const j=Math.floor(rnd()*(i+1));[cand[i],cand[j]]=[cand[j],cand[i]];}
    const n=Math.min(c.dist[key],cand.length);picks.push(...cand.slice(0,n));by[key]=n;}
  _seed=seedSave;
  Q.picks=picks;Q.by=by;Q.t=REDUCED?10:0;Q.mesh.count=Q.hull.count=picks.length;
  const b=new T.Box3();picks.forEach(s=>b.expandByPoint(tv1.set(s.x,s.y,s.z)));Q.box=b;
  renderQuar();
  const c0=b.getCenter(new T.Vector3()),sz=b.getSize(new T.Vector3()),wide=sz.x>100;
  const k=portraitK();
  Q.mesh.material.depthTest=Q.hull.material.depthTest=!wide;
  if(wide){const t=new T.Vector3(-58,0,-48);fly(t.clone().add(new T.Vector3(-10*k,330*k,232*k)),t,1.7);}
  else{const t=new T.Vector3(AX(0)+5,5.2,clamp(c0.z,-58,-40));fly(t.clone().add(new T.Vector3(-50*k,33*k,36*k)),t,1.7);}
}
const tv1=new T.Vector3();
function renderQuar(){
  const c=Q.coil,pn=$('panel'),n=Q.picks.length;
  const rows=Object.keys(Q.by).map(k=>`<div>${QLABEL[k]}</div><div>${Q.by[k].toLocaleString()}칸</div>`).join('');
  const list=[...COILS,COIL_ALL].map((x,i)=>`<button data-i="${i}" aria-pressed="${x===c}"><span class="c">${x.id}</span><span class="w">${x.where}</span></button>`).join('');
  const cells=c.all?`남은 재공과 창고만 셉니다. 이미 나간 ${c.shipped.toLocaleString()}셀은 랙에 없어서 고객 통보 목록으로 갑니다.`:`코일 1개는 ${c.cells}셀, 트레이 약 31개 분량입니다.`;
  pn.innerHTML=`<div class="ph"><div><div class="pid">격리 범위 보기</div><h2>${c.all?'이 금형 구간은 지금 어디에 있나':'이 코일은 지금 어디에 있나'}</h2></div><span class="sample">예시 데이터</span><button class="x" id="pClose" aria-label="격리 범위 닫기">×</button></div>
  <div class="pb"><p class="bignum"><b id="qNum">${REDUCED?n.toLocaleString():0}</b><span>칸</span></p>
  <p class="say" style="margin:6px 0 0;font-size:14px">크레인은 빈 칸에 넣습니다. 그래서 같은 코일의 트레이도 랙 곳곳에 흩어집니다. 표시된 칸만 막으면 됩니다.</p>
  <div class="brk">${rows}</div><p class="fine">${cells}</p>
  <div class="key"><i></i><span>빗금, 흰 윤곽, 통로 쪽으로 튀어나온 칸이 격리 대상입니다.</span></div>
  <div class="coils" role="group" aria-label="의심 코일 고르기">${list}</div></div>`;
  pn.hidden=false;$('pClose').onclick=qStop;
  pn.querySelectorAll('.coils button').forEach(b=>b.onclick=()=>qChoose(+b.dataset.i<COILS.length?COILS[+b.dataset.i]:COIL_ALL));
}
const _qm=new T.Matrix4(),_qs=new T.Vector3(),_qp=new T.Vector3(),_qq=new T.Quaternion();
function qUpdate(dt){
  if(!Q.on)return;Q.t+=dt;const P=Q.picks,n=P.length,done=Q.t>1.15;let shown=0;
  for(let i=0;i<n;i++){const s=P[i],d=REDUCED?1:smooth((Q.t-(i/n)*.7)/.45);if(d>0)shown++;
    _qp.set(s.x+s.side*(.62*d),s.y+.0,s.z);_qs.setScalar(.65+.35*d);_qm.compose(_qp,_qq,_qs);Q.mesh.setMatrixAt(i,_qm);
    _qs.set(1.12,1.2,1.09).multiplyScalar(.65+.35*d);_qm.compose(_qp,_qq,_qs);Q.hull.setMatrixAt(i,_qm);}
  if(Q.t<3){Q.mesh.instanceMatrix.needsUpdate=true;Q.hull.instanceMatrix.needsUpdate=true;const q=$('qNum');if(q)q.textContent=(done?n:shown).toLocaleString();}
}

/* ---------- follow a tray ---------- */
const F={on:false,u:0,steps:[],i:0,clock:0,step:false,free:0,hero:null,slot:null,done:new Set()};
function buildHero(){
  const g=buildGeo(()=>{box('x',0,0,0,.42,.16,.62,'#17181A');for(let i=0;i<10;i++)box('x',0,.14,-.27+i*.06,.32,.13,.02,'#D5D9DC');});
  g.setAttribute('aTag',new T.BufferAttribute(new Float32Array(g.attributes.position.count),1));
  const m=new T.Group(),a=new T.Mesh(g,MAT.gloss);m.add(a);
  const mk=new T.Mesh(new T.ConeGeometry(.2,.34,4).rotateX(Math.PI),new T.MeshBasicMaterial({color:'#FF7A1A',toneMapped:false}));mk.position.y=.72;m.add(mk);F.mark=mk;
  m.visible=false;scene.add(m);F.hero=m;
}
function route(){
  const y=TY,c=(...pts)=>pts.map(p=>[p[0],y,p[1]]);
  const slotOf=(proc,cr,zz,tier)=>{const list=SLOTS.filter(s=>s.proc===proc&&Math.abs(s.x-cr.x)<2);let b=list[0],d=1e9;for(const s of list){const q=Math.abs(s.z-zz)+Math.abs(s.y-tier);if(q<d){d=q;b=s;}}return b;};
  const A=CRANES[0],B=CRANES[1],Wh=CRANES[2];
  const s13=slotOf(13,A,-30,6),s15=slotOf('charge',A,-42,5.6),s16=slotOf(16,A,-60,8),s18=slotOf('charge',A,-48,7),sW=slotOf('wait',A,WZ-.75,5),s21=slotOf(21,B,-50,8),s24=slotOf(24,Wh,-30,6);
  const S=[];
  const st=(p,dur,pts,cam,h)=>S.push({p,dur,pts,cam,h:h||0});
  const cr=(p,dur,c0,from,to,h,dwell)=>S.push({p,dur,crane:c0,from,to,cam:'aisle',h:h||0,dwell:dwell||0});
  const mouth=(cn,f)=>({z:cn.zm,y:.86,f});
  const at=(sl,cn)=>({z:sl.z,y:sl.y+.08,f:sl.x-cn.x,slot:sl});
  const z=ZC;
  st(8,3.2,c([-14,z],[-7,z]),'near',.27);st(9,2,c([-7,z],[10,z]),'near',.05);st(10,2,c([10,z],[22,z]),'near',.05);st(11,2.4,c([22,z],[38,z]),'near',.1);st(12,2.4,c([38,z],[64,z]),'near',.27);
  st(0,4.2,c([64,z],[AQ,z],[AQ,1.2],[I0,1.2],[I0,-25]),'high');
  cr(13,3.2,A,mouth(A,-1.5),at(s13,A),24,.6);
  cr(14,2.2,A,at(s13,A),at(s15,A),3);cr(15,1.8,A,at(s15,A),at(s15,A),12);
  cr(16,2.6,A,at(s15,A),at(s16,A),24,.5);
  cr(0,2,A,at(s16,A),mouth(A,1.5));
  st(0,3.2,c([O0,-25],[O0,-1.2],[PA,-1.2],[PA,-10]),'high');
  st(17,2.2,c([PA,-10],[PA,-40]),'near',.2);
  st(0,3.2,c([PA,-40],[PA,-46],[PB,-46],[PB,1.2],[I0,1.2],[I0,-25]),'high');
  cr(18,2.6,A,mouth(A,-1.5),at(s18,A),6);cr(19,1.6,A,at(s18,A),at(s18,A),1);
  cr(0,2.4,A,at(s18,A),at(sW,A),4,.4);
  cr(0,1.8,A,at(sW,A),mouth(A,1.5));
  st(0,3,c([O0,-25],[O0,-1.2],[PC,-1.2],[PC,-10]),'high');
  st(20,1.8,c([PC,-10],[PC,-27]),'near',.03);
  st(0,3,c([PC,-27],[PC,-30],[PB,-30],[PB,1.2],[I0,1.2],[I1,1.2],[I1,-25]),'high');
  cr(21,3.4,B,mouth(B,-1.5),at(s21,B),168,.9);
  cr(0,1.8,B,at(s21,B),mouth(B,1.5));
  st(0,3,c([O1,-25],[O1,-1.2],[PC,-1.2],[PC,-10]),'high');
  st(22,1.8,c([PC,-10],[PC,-27]),'near',.03);
  st(0,1.4,c([PC,-27],[PC,-36]),'near2');
  st(23,1.8,c([PC,-36],[PC,-57]),'near',.1);
  st(0,2.4,c([PC,-57],[PC,-70],[PB,-70],[PB,-1.2],[WI,-1.2],[WI,-25]),'high');
  cr(24,2.6,Wh,mouth(Wh,-1.5),at(s24,Wh),24,.4);
  cr(0,1.6,Wh,at(s24,Wh),mouth(Wh,1.5));
  st(25,3,c([WO,-25],[WO,-14],[59.4,-14]),'near2');
  let tot=0;S.forEach(s=>{s.t0=tot;tot+=s.dur;});const k=60/tot;S.forEach(s=>{s.t0*=k;s.dur*=k;});
  return S;
}
function polyAt(pts,u,o){let L=0;const seg=[];for(let i=1;i<pts.length;i++){const d=Math.hypot(pts[i][0]-pts[i-1][0],pts[i][2]-pts[i-1][2]);seg.push(d);L+=d;}let s=u*L;for(let i=0;i<seg.length;i++){if(s<=seg[i]||i===seg.length-1){const t=seg[i]?s/seg[i]:0,a=pts[i],b=pts[i+1];o.set(lerp(a[0],b[0],t),a[1],lerp(a[2],b[2],t));return o;}s-=seg[i];}return o;}
function startFollow(){
  if(Q.on)qStop();clearSel();UI.iso=false;$('btnIso').setAttribute('aria-pressed','false');applyVis();
  F.steps=route();F.on=true;F.t=0;F.i=-1;F.clock=0;F.done=new Set();F.free=0;F.hero.visible=true;
  F.step=REDUCED;$('btnFollow').setAttribute('aria-pressed','true');$('followHud').hidden=false;
  F.pos=new T.Vector3(-14,TY,ZC);F.eye=camera.position.clone();F.tg=controls.target.clone();
  renderHud();followGo(0);
}
function stopFollow(){
  F.on=false;F.hero.visible=false;$('btnFollow').setAttribute('aria-pressed','false');$('followHud').hidden=true;setStrip(null);
  CRANES.forEach(c=>{c.hero=false;c.seq.forEach(s=>{delete s.t;});});
  if(F.slot){setTray(F.slot,true);F.slot=null;}
  viewAll(1.4);
}
function renderHud(){
  const h=$('followHud'),s=F.steps[Math.max(0,F.i)]||{},p=F.lastP||8,d=PBYID(p);
  h.innerHTML=`<div class="fh"><span class="fp">P${String(p).padStart(2,'0')}</span><span class="fn">${d.k}</span><span class="ft" id="fClock">공장 시간 +${F.clock.toFixed(1)}시간</span>${F.step?'<button class="stop" id="fNext">다음 공정</button>':''}<button class="stop" id="fStop">멈춤</button></div><div class="fb"><i id="fBar"></i></div><p class="fs">공장 시간을 압축했습니다. 화면 이동은 표시용입니다.</p>`;
  $('fStop').onclick=stopFollow;const n=$('fNext');if(n)n.onclick=()=>stepNext();
}
function stepNext(){let j=F.i+1;while(j<F.steps.length&&!F.steps[j].p)j++;if(j>=F.steps.length){stopFollow();return;}F.t=F.steps[j].t0+F.steps[j].dur*.99;followGo(0);}
function followGo(dt){
  if(!F.on)return;if(!F.step)F.t+=dt;
  if(F.t>=60){finishFollow();return;}
  let i=F.steps.findIndex(s=>F.t<s.t0+s.dur);if(i<0)i=F.steps.length-1;const s=F.steps[i],u=clamp((F.t-s.t0)/s.dur,0,1);
  if(i!==F.i){
    /* finish previous steps: crane release, clock */
    for(let k=Math.max(0,F.i);k<i;k++){const o=F.steps[k];if(o.crane){o.crane.hero=false;o.crane.seq.forEach(x=>{delete x.t;});}F.clock=F.steps.slice(0,k+1).reduce((a,x)=>a+x.h,0);if(o.p)F.done.add(o.p);}
    F.i=i;if(s.p){F.lastP=s.p;renderHud();setStrip(s.p,F.done);}
    if(s.crane)s.crane.hero=true;
  }
  const clk=F.steps.slice(0,i).reduce((a,x)=>a+x.h,0)+s.h*u;const c=$('fClock');if(c)c.textContent=`공장 시간 +${clk.toFixed(1)}시간`;
  const b=$('fBar');if(b)b.style.width=(F.t/60*100).toFixed(1)+'%';
  const p=F.pos;
  if(s.crane){const cr=s.crane,mv=.2,e=u<mv?0:u>1-mv?1:(u-mv)/(1-2*mv),uu=smooth(e);
    const f=u<mv?lerp(s.from.f,0,smooth(u/mv)):u>1-mv?lerp(0,s.to.f,smooth((u-1+mv)/mv)):0;
    cr.z=lerp(s.from.z,s.to.z,uu);cr.y=lerp(s.from.y,s.to.y,uu);cr.f=f;cr.has=false;p.set(cr.x+f,cr.y+.03,cr.z);
  }else{polyAt(s.pts,smooth(u)*.5+u*.5,p);}
  F.hero.position.copy(p);if(!REDUCED)F.mark.rotation.y+=dt*2;
  /* camera modes */
  const eg=_fe.copy(p),tg=_ft.copy(p);
  if(s.cam==='near')eg.add(_fo.set(-5.5,4.2,9));
  else if(s.cam==='near2')eg.add(_fo.set(-7,6,10));
  else if(s.cam==='high')eg.add(_fo.set(14,46,62));
  else if(s.cam==='aisle'){const x=s.crane.x;eg.set(x+.5,clamp(p.y-1.2,1.6,8.4),p.z+7.6);tg.set(x-.2,p.y+.3,p.z-1.5);}
  if(F.free&&performance.now()-F.free<2500){return;}
  const ke=F.step?1:1-Math.exp(-dt*2.8),kt=F.step?1:1-Math.exp(-dt*5);
  F.eye.lerp(eg,ke);F.tg.lerp(tg,kt);camera.position.copy(F.eye);controls.target.copy(F.tg);
}
const _fe=new T.Vector3(),_ft=new T.Vector3(),_fo=new T.Vector3();
function finishFollow(){
  F.done.add(25);CRANES.forEach(c=>{c.hero=false;});F.on=false;F.hero.visible=false;
  const h=$('followHud');h.innerHTML=`<div class="fh"><span class="fp">P25</span><span class="fn">출하까지 끝났습니다</span><span class="ft">공장 시간 약 ${F.steps.reduce((a,x)=>a+x.h,0).toFixed(0)}시간 [계산]</span><button class="stop" id="fStop">닫기</button></div><p class="fs">공정 시간 합입니다. 대기와 이동은 뺐습니다. 화면 이동은 표시용입니다.</p>`;
  $('fStop').onclick=()=>{h.hidden=true;setStrip(null);viewAll(1.4);};$('btnFollow').setAttribute('aria-pressed','false');
}

/* ---------- chrome ---------- */
function buildChrome(){
  const z=$('zones');[['all','전체'],['elec','전극'],['asm','조립'],['form','화성'],['ware','창고']].forEach(([k,t],i)=>{const b=document.createElement('button');b.textContent=t;b.dataset.z=k;b.setAttribute('aria-pressed',k==='all');b.onclick=()=>{if(F.on)stopFollow();if(Q.on)qStop();clearSel();goZone(k);};z.appendChild(b);});
  const v=$('views');[['roof','지붕'],['walls','벽 낮추기'],['bg','배경 라인'],['ceil','천장 설비']].forEach(([k,t])=>{const b=document.createElement('button');b.textContent=t;b.setAttribute('aria-pressed',UI[k]);b.onclick=()=>{UI[k]=!UI[k];b.setAttribute('aria-pressed',UI[k]);applyVis();};v.appendChild(b);});
  $('btnViews').onclick=e=>{const o=v.classList.toggle('open');e.currentTarget.setAttribute('aria-expanded',o);};
  $('btnIso').onclick=e=>{UI.iso=!UI.iso;e.currentTarget.setAttribute('aria-pressed',UI.iso);if(UI.iso&&UI.zone==='all'){goZone('form');}else applyVis();};
  $('btnFollow').onclick=()=>{F.on?stopFollow():startFollow();};
  $('btnQuar').onclick=()=>{Q.on?qStop():qStart();};
  addEventListener('keydown',e=>{if(e.key==='Escape'){if(F.on)stopFollow();else if(Q.on)qStop();else if(!$('panel').hidden)clearSel();$('views').classList.remove('open');}});
  $('bgnote').textContent=`조립 8라인 공장입니다. 데이터로 움직이는 것은 라인 1뿐입니다. 회색으로 어둡게 둔 라인 2~8(화성 통로 ${NA}줄 중 ${NA-2}줄, 창고 2줄 중 1줄 포함)은 다른 라인 배경이고 시뮬레이션 밖입니다.`;
  buildStrip();
}
