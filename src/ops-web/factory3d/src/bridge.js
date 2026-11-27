/* ---------- link to the operator screens (ops-web) ----------
   The page is embedded in ops-web. The parent sends real equipment states from MES
   (/api/v1/live/snapshot) and asks to show an operation or a machine. Beacons of machines
   MES knows follow MES; the rest keep the scene's display state. */
const MES_STATE={productive:'run',standby:'idle',engineering:'idle',nonscheduled:'idle',scheduled_down:'idle',unscheduled_down:'alarm'};
let LIVE=null;
function setBeacon(i,state){
  const b=BEACONS[i];if(b.state===state)return;b.state=state;b.on=undefined;poke();
  const lvl=state==='run'?.14:state==='idle'?.07:0,m=new T.Matrix4().makeTranslation(b.w.x,b.w.y+lvl,b.w.z);
  beaconMesh.setMatrixAt(i,m);beaconMesh.setColorAt(i,BCOL[state]);
}
function applyLive(states){
  LIVE=states;
  BEACONS.forEach((b,i)=>{const s=b.unit&&states[b.unit];if(s)setBeacon(i,MES_STATE[s]||'idle');});
  beaconMesh.instanceMatrix.needsUpdate=true;if(beaconMesh.instanceColor)beaconMesh.instanceColor.needsUpdate=true;
}
/* on-duty names (spec D11): the parent sends {modelId:{name,substitute}} for the selected machine and the stopped ones;
   each gets a small tag over the machine, placed every frame like the selection anchor. */
let DUTY=[],DUTYKEY='';
function applyDuty(tags){
  const key=JSON.stringify(tags);if(REDUCED&&key===DUTYKEY)return;DUTYKEY=key;poke(); // reduced motion: the screens resend the same tags every refresh, which must not wake the scene
  const box=$('dutyTags');box.replaceChildren();DUTY=[];
  for(const [id,t] of Object.entries(tags)){
    const e=EQ.find(x=>x.id===id);if(!e||!t||!t.name)continue;
    const el=document.createElement('div');el.dataset.model=id;el.hidden=true;el.textContent=t.name;
    if(t.substitute){const b=document.createElement('span');b.textContent='대체';el.appendChild(b);}
    box.appendChild(el);DUTY.push({e,el});
  }
}
const _dp=new T.Vector3();
function dutyDraw(){
  for(const {e,el} of DUTY){
    const b=e.box;_dp.set((b.min.x+b.max.x)/2,b.max.y,(b.min.z+b.max.z)/2).project(camera);
    if(_dp.z<1&&Math.abs(_dp.x)<1.05&&Math.abs(_dp.y)<1.05){
      const x=(_dp.x+1)/2*stage.clientWidth,y=(1-_dp.y)/2*stage.clientHeight,sel=SEL.e===e;
      el.hidden=false;el.classList.toggle('sel',sel);el.style.transform=`translate(${x.toFixed(1)}px,${(y-(sel?70:30)).toFixed(1)}px)`;
    }else el.hidden=true;
  }
}
/* the parent shows the selected machine's on-duty card */
function announceSel(){if(parent!==window)parent.postMessage({type:'pl-selected',code:SEL.e?SEL.e.id:null},location.origin);}
addEventListener('message',ev=>{
  if(ev.origin!==location.origin)return;
  const d=ev.data||{};
  if(d.type==='pl-status'&&d.equipment)applyLive(d.equipment);
  if(d.type==='pl-duty'&&d.tags)applyDuty(d.tags);
  if(d.type==='pl-op'||d.type==='pl-equipment')poke();
  if(d.type==='pl-op'&&d.op>=1&&d.op<=25){if(F.on)stopFollow();if(Q.on)qStop();selectProc(d.op);}
  if(d.type==='pl-equipment'&&d.code){const e=EQ.find(x=>x.id===d.code);if(e){if(F.on)stopFollow();if(Q.on)qStop();selectUnit(e);}}
});
if(parent!==window)parent.postMessage({type:'pl-ready',equipment:EQ.filter(e=>e.p).map(e=>e.id)},location.origin);
