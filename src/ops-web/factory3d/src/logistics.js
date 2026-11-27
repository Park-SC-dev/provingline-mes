/* ---------- conveyors, trays, cranes, AGVs ---------- */
const CY=.7,TY=.78;
const ROLL={};
/* line 1 aisle mouths: infeed at x-1.5, outfeed at x+1.5. A01 (charge) is AX(0), A02 (aging) is AX(1), west of it */
const I0=AX(0)-1.5,O0=AX(0)+1.5,I1=AX(1)-1.5,O1=AX(1)+1.5,WI=WHD-1.5,WO=WHD+1.5,AQ=75;
/* spine: westbound lane z=+1.2 (assembly and post returns to formation), eastbound z=-1.2 (formation to post and warehouse) */
const NET={
  a1:{zone:'asm',pts:[[-14,ZC],[AQ,ZC],[AQ,1.2]]},
  w:{zone:'spine',pts:[[AQ,1.2],[I0,1.2]]},
  w2:{zone:'spine',pts:[[I0,1.2],[I0,-25]]},
  f2:{zone:'spine',pts:[[I0,1.2],[I1,1.2],[I1,-25]]},
  e1:{zone:'spine',pts:[[O0,-25],[O0,-1.2]]},
  e2:{zone:'spine',pts:[[O1,-25],[O1,-1.2],[O0,-1.2]]},
  e3a:{zone:'spine',pts:[[O0,-1.2],[PA,-1.2]]},
  e3b:{zone:'spine',pts:[[PA,-1.2],[PC,-1.2]]},
  pA:{zone:'post',pts:[[PA,-1.2],[PA,-46],[PB,-46]]},
  pB1:{zone:'post',pts:[[PB,-70],[PB,-1.2]]},
  pB2:{zone:'spine',pts:[[PB,-1.2],[PB,1.2]]},
  pC:{zone:'post',pts:[[PC,-1.2],[PC,-70],[PB,-70]]},
  pX:{zone:'post',pts:[[PC,-30],[PB,-30]]},
  e5:{zone:'spine',pts:[[PB,-1.2],[WI,-1.2],[WI,-25]]},
  wo:{zone:'ware',pts:[[WO,-25],[WO,-14],[59,-14]]}
};
class Path{
  constructor(n){this.zone=n.zone;this.pts=n.pts;this.cum=[0];for(let i=1;i<n.pts.length;i++){const a=n.pts[i-1],b=n.pts[i];this.cum.push(this.cum[i-1]+Math.hypot(b[0]-a[0],b[1]-a[1]));}this.len=this.cum[this.cum.length-1];}
  at(s,o){const c=this.cum;let i=1;while(i<c.length-1&&s>c[i])i++;const t=(s-c[i-1])/(c[i]-c[i-1]),a=this.pts[i-1],b=this.pts[i];o.x=lerp(a[0],b[0],t);o.z=lerp(a[1],b[1],t);return o;}
}
const PATH={};for(const k in NET)PATH[k]=new Path(NET[k]);

function conveyor(pts,zone,dim){
  const rk=dim?'bg:'+zone:zone,list=ROLL[rk]||(ROLL[rk]=[]),rc=dim?'#878B8D':'#868E94',lc=dim?'#909496':'#9AA2A8';
  inZone(zone,()=>{
    for(let i=0;i+1<pts.length;i++){const a=pts[i],b=pts[i+1],L=Math.hypot(b[0]-a[0],b[1]-a[1]),ax=Math.abs(b[0]-a[0])>Math.abs(b[1]-a[1]),cx=(a[0]+b[0])/2,cz=(a[1]+b[1])/2,ux=(b[0]-a[0])/L,uz=(b[1]-a[1])/L;
      if(!dim)AO.push({zone,x:cx,z:cz,w:ax?L:1,d:ax?1:L,k:1});
      for(const s of[-1,1]){box('metal',cx+(ax?0:s*.4),CY-.13,cz+(ax?s*.4:0),ax?L:.05,.17,ax?.05:L,rc);box('metal',cx+(ax?0:s*.42),CY+.02,cz+(ax?s*.42:0),ax?L:.03,.05,ax?.03:L,dim?'#9DA2A4':'#BFC4C9');}
      const n=Math.floor(L/2.4);for(let k=0;k<=n;k++){const d=k*2.4+.4,x=a[0]+ux*d,z=a[1]+uz*d;if(d>L)break;for(const s of[-1,1])box('paint',x+(ax?0:s*.36),0,z+(ax?s*.36:0),.05,CY-.12,.05,lc);box('paint',x,.28,z,ax?.05:.72,.04,ax?.72:.05,lc);box('paint',x+(ax?0:-.36),0,z+(ax?-.36:0),.12,.02,.12,'#5A5E63');}
      const m=Math.floor(L/.34);for(let k=1;k<m;k++){const d=k*.34;list.push(a[0]+ux*d,a[1]+uz*d,ax?1:0);}
    }
    for(let i=1;i<pts.length-1;i++){const p=pts[i];box('metal',p[0],CY-.14,p[1],.94,.18,.94,'#B4BABE');box('paint',p[0],CY+.04,p[1],.8,.02,.8,'#8E959A');box('paint',p[0]+.44,CY+.05,p[1]+.44,.06,.12,.06,'#F2C400');}
  },dim?'bg':undefined);
}
function buildConveyors(){
  /* line 1, data colour. Drawn once per physical run; the paths above share them */
  conveyor([[-14,ZC],[AQ,ZC],[AQ,6]],'asm');conveyor([[AQ,6],[AQ,1.2],[I1,1.2],[I1,-25]],'spine');conveyor([[I0,1.2],[I0,-25]],'spine');
  conveyor([[O1,-25],[O1,-1.2],[WI,-1.2],[WI,-25]],'spine');conveyor([[O0,-25],[O0,-1.2]],'spine');
  conveyor([[PA,-1.2],[PA,-6]],'spine');conveyor([[PC,-1.2],[PC,-6]],'spine');conveyor([[PB,-6],[PB,1.2]],'spine');
  conveyor([[PA,-6],[PA,-46],[PB,-46]],'post');conveyor([[PB,-70],[PB,-6]],'post');conveyor([[PC,-6],[PC,-70],[PB,-70]],'post');conveyor([[PC,-30],[PB,-30]],'post');
  /* grade split after the final cells: two side ways off lane C */
  conveyor([[PC,-61],[PC+2,-61]],'post');conveyor([[PC,-65],[PC+2,-65]],'post');
  conveyor([[WO,-25],[WO,-14],[59,-14]],'ware');
  /* background feeders in the formation hall: static, dim, off the data. They pass the fire walls through shutters */
  const bgA=AL.slice(2);
  conveyor([[Math.min(...bgA.map(a=>a.x))-1.5,-16],[Math.max(...bgA.map(a=>a.x))+1.5,-16]],'form',true);
  for(const a of bgA){conveyor([[a.x-1.5,-16],[a.x-1.5,-25]],'form',true);conveyor([[a.x+1.5,-16],[a.x+1.5,-25]],'form',true);}
  /* crossing tables where lanes meet */
  inZone('spine',()=>{for(const [x,z] of [[I0,-1.2],[PB,-1.2],[AQ,1.2],[PA,-1.2],[PC,-1.2]]){box('metal',x,CY-.15,z,1,.2,1,'#AEB4B8');box('paint',x,CY+.05,z,.84,.02,.84,'#7F868B');}});
  /* tray transfer gantries at L1 aisle mouths */
  inZone('form',()=>{TAG=0;for(const k of[0,1]){const x=AX(k);for(const a of[-1,1]){box('metal',x+a*1.5-.55,0,-23.5,.08,3.1,.08,'#C9CED2');box('metal',x+a*1.5+.55,0,-23.5,.08,3.1,.08,'#C9CED2');box('metal',x+a*1.5-.55,0,-21,.08,3.1,.08,'#C9CED2');box('metal',x+a*1.5+.55,0,-21,.08,3.1,.08,'#C9CED2');box('metal',x+a*1.5,3,-22.25,1.3,.1,2.7,'#C9CED2');box('paint',x+a*1.5,2.5,-22.25,.9,.5,.7,'#E6E8E9');}
      beacon(x+.2,3.1,-22.2,'run');}});
}
function buildRollers(){
  const g=new T.CylinderGeometry(.038,.038,.74,4,1,true).rotateX(Math.PI/2);
  g.setAttribute('aTag',new T.BufferAttribute(new Float32Array(g.attributes.position.count),1));
  const mat=std({color:'#BFC5C9',roughness:.36,metalness:.85}),m=new T.Matrix4(),q=new T.Quaternion().setFromAxisAngle(new T.Vector3(0,1,0),Math.PI/2),q0=new T.Quaternion(),one=new T.Vector3(1,1,1),p=new T.Vector3();
  const matBg=std({color:'#9EA3A6',roughness:.6,metalness:.4});
  for(const z in ROLL){const a=ROLL[z],n=a.length/3,bg=z.startsWith('bg:'),im=new T.InstancedMesh(g,bg?matBg:mat,n);im.instanceMatrix.setUsage(T.StaticDrawUsage);
    for(let i=0;i<n;i++){m.compose(p.set(a[i*3],CY,a[i*3+1]),a[i*3+2]?q0:q,one);im.setMatrixAt(i,m);}
    im.frustumCulled=false;im.userData={zone:bg?z.slice(3):z,bg};scene.add(im);INST.push(im);}
}
const INST=[];

/* ---------- tray streams ---------- */
const STREAM=[
  {route:[['a1',0],['w',0],['w2',0]],every:11,ph:0},
  {route:[['a1',0],['w',0],['f2',0]],every:11,ph:5.5},
  {route:[['e1',0],['e3a',0],['pA',0],['pB1',24],['pB2',0],['w',AQ-PB],['w2',0]],every:6.2,ph:1.7},
  {route:[['e2',0],['e3a',0],['e3b',0],['pC',0],['pB1',0],['e5',0]],every:6.2,ph:3.9},
  {route:[['wo',0]],every:7,ph:2}
];
const TRAYS=[];let trayMesh,conveyMax=420;
function trayStep(dt,t){
  const v=2.2;
  for(const s of STREAM){s.acc=(s.acc===undefined?s.ph:s.acc)+dt;if(s.acc>=s.every){s.acc-=s.every;TRAYS.push({st:s,i:0,s:s.route[0][1]});}}
  for(let i=TRAYS.length-1;i>=0;i--){const c=TRAYS[i];c.s+=v*dt;const r=c.st.route[c.i],pth=PATH[r[0]];
    if(c.s>=pth.len){c.i++;if(c.i>=c.st.route.length){TRAYS[i]=TRAYS[TRAYS.length-1];TRAYS.pop();continue;}c.s=c.st.route[c.i][1];}}
}
const _p={x:0,z:0},_tm=new T.Matrix4();
function trayDraw(){
  let n=0;const vis=ISO_SET;
  for(const c of TRAYS){if(n>=conveyMax)break;const pth=PATH[c.st.route[c.i][0]];if(vis&&!vis.has(pth.zone))continue;pth.at(c.s,_p);_tm.makeTranslation(_p.x,TY,_p.z);trayMesh.setMatrixAt(n++,_tm);}
  for(const cr of CRANES){if(vis&&!vis.has(cr.zone))continue;
    if(cr.stubIn>0){_tm.makeTranslation(cr.x-1.5,TY,cr.zm);trayMesh.setMatrixAt(n++,_tm);}
    if(cr.stubOut>0){_tm.makeTranslation(cr.x+1.5,TY,cr.zm);trayMesh.setMatrixAt(n++,_tm);}
    if(cr.has){_tm.makeTranslation(cr.x+cr.f,cr.y+.03,cr.z);trayMesh.setMatrixAt(n++,_tm);}
  }
  trayMesh.count=n;trayMesh.instanceMatrix.needsUpdate=true;
}

/* ---------- stacker cranes ---------- */
const CRANES=[];
class Crane{
  constructor(x,zm,slots,zone){this.x=x;this.zm=zm;this.z=zm;this.y=.86;this.f=0;this.slots=slots;this.zone=zone;this.seq=[];this.has=false;this.hero=false;this.phase='out';this.stubIn=1;this.stubOut=0;this.freeSlot=null;this.sp=1;
    this.iC=reg('crane',0,0,0,1,1,1,{mode:'manual'});this.iK=reg('carriage',0,0,0,1,1,1,{mode:'manual'});this.iF=reg('fork',0,0,0,1,1,1,{mode:'manual'});}
  move(z,y){this.seq.push({k:'mv',z,y});}
  fork(f,fn){this.seq.push({k:'fk',f,fn});}
  plan(){
    const R=this.slots;
    if(this.phase==='out'){let s;for(let n=0;n<40;n++){s=R[Math.floor(rnd()*R.length)];if(s.occ)break;}
      this.pick=s;this.phase='in';
      this.move(s.z,s.y+.08);this.fork(s.x-this.x,()=>{setTray(s,false);this.has=true;});this.fork(0);this.move(this.zm,.86);this.fork(1.5,()=>{this.has=false;this.stubOut=3;});this.fork(0);
    }else{let s=this.pick&&!this.pick.occ?this.pick:null;for(let n=0;n<40&&!s;n++){const c=R[Math.floor(rnd()*R.length)];if(!c.occ)s=c;}
      this.phase='out';
      if(!s)return;
      this.fork(-1.5,()=>{this.stubIn=-2.5;this.has=true;});this.fork(0);this.move(s.z,s.y+.08);this.fork(s.x-this.x,()=>{setTray(s,true);this.has=false;});this.fork(0);
    }
  }
  update(dt){
    this.stubOut-=dt;if(this.stubIn<1)this.stubIn+=dt;
    if(this.hero)return;
    if(!this.seq.length)this.plan();
    const s=this.seq[0];if(!s)return;
    if(s.t===undefined){s.t=0;s.z0=this.z;s.y0=this.y;s.f0=this.f;s.d=s.k==='mv'?Math.max(Math.abs(s.z-s.z0)/6.5,Math.abs(s.y-s.y0)/2.8,.6):1;}
    s.t+=dt;const u=smooth(s.t/s.d);
    if(s.k==='mv'){this.z=lerp(s.z0,s.z,u);this.y=lerp(s.y0,s.y,u);}else this.f=lerp(s.f0,s.f,u);
    if(s.t>=s.d){if(s.fn)s.fn();this.seq.shift();}
  }
  draw(){
    const hide=ISO_SET&&!ISO_SET.has(this.zone),z0=hide?-999:0;
    _tm.makeTranslation(this.x,z0,this.z);KINDS.crane.mesh.setMatrixAt(this.iC.i,_tm);
    _tm.makeTranslation(this.x,this.y+z0-.1,this.z);KINDS.carriage.mesh.setMatrixAt(this.iK.i,_tm);
    _tm.makeTranslation(this.x+this.f,this.y-.04+z0,this.z);KINDS.fork.mesh.setMatrixAt(this.iF.i,_tm);
  }
}
function setTray(s,on){s.occ=on;RM.tray.setMatrixAt(s.i,on?mTray(s):ZERO);RM.tray.instanceMatrix.needsUpdate=true;
  const c=on?LED_ON:LED_OFF;RM.led.setColorAt(s.i*2,c);RM.led.setColorAt(s.i*2+1,c);RM.led.instanceColor.needsUpdate=true;}
const ZERO=new T.Matrix4().makeScale(0,0,0);
const LED_ON=new T.Color('#2BE079'),LED_OFF=new T.Color('#3A3F42'),LED_RUN=new T.Color('#FFB020');
const mTray=s=>new T.Matrix4().makeTranslation(s.x,s.y,s.z);

/* ---------- rack instancing ---------- */
const RM={};
function buildRacks(){
  const frameG=new T.BoxGeometry(1,1,1).translate(0,.5,0);
  const inst=(list,mat,zone)=>{const n=list.length,g=frameG.clone(),tags=new Float32Array(n);const im=new T.InstancedMesh(g,mat,n);list.forEach((o,i)=>{im.setMatrixAt(i,o.m);tags[i]=o.tag;});g.setAttribute('aTag',new T.InstancedBufferAttribute(tags,1));im.userData={zone};im.frustumCulled=false;return im;};
  RM.l1Mat=std({color:'#587266',roughness:.5,metalness:.25,envMapIntensity:.6});
  RM.bgMat=std({color:'#7F8486',roughness:.66,metalness:.1,envMapIntensity:.45});
  const F=FRAME,l=[...F.l1.up,...F.l1.beam,...F.l1.tie,...F.l1.brace],b=[...F.bg.up,...F.bg.beam,...F.bg.tie,...F.bg.brace];
  RM.frameL1=inst(l,RM.l1Mat,'form');RM.frameBg=inst(b,RM.bgMat,'bg');scene.add(RM.frameL1,RM.frameBg);RM.frameL1.castShadow=false;
  /* L1 trays: one instance per slot */
  const tg=new T.BoxGeometry(.42,.27,.62).translate(0,.135,0),uv=tg.attributes.uv;
  for(let i=0;i<uv.count;i++){const top=i>=8&&i<12;uv.setY(i,top?.52+uv.getY(i)*.46:uv.getY(i)*.48);}
  tg.setAttribute('aTag',new T.InstancedBufferAttribute(new Float32Array(SLOTS.map(s=>s.tag)),1));
  RM.trayMat=std({map:TX.tray,roughness:.55,metalness:.05});
  RM.tray=new T.InstancedMesh(tg,RM.trayMat,SLOTS.length);RM.tray.userData={zone:'form'};RM.tray.frustumCulled=false;
  /* LED on both faces of each slot */
  const lg=new T.PlaneGeometry(.05,.035);lg.setAttribute('aTag',new T.BufferAttribute(new Float32Array(4),1));
  RM.led=new T.InstancedMesh(lg,patch(new T.MeshBasicMaterial({toneMapped:false})),SLOTS.length*2);RM.led.userData={zone:'form'};RM.led.frustumCulled=false;
  const q=new T.Quaternion(),p=new T.Vector3(),one=new T.Vector3(1,1,1),m=new T.Matrix4();
  SLOTS.forEach(s=>{
    const occ=rnd()<(s.proc===24?.944:.979);s.occ=occ;RM.tray.setMatrixAt(s.i,occ?mTray(s):ZERO);
    const c=occ?(s.proc==='charge'&&rnd()<.3?LED_RUN:LED_ON):LED_OFF;
    q.setFromAxisAngle(UP,s.side>0?Math.PI/2:-Math.PI/2);m.compose(p.set(s.x+s.side*.385,s.y-.05,s.z),q,one);RM.led.setMatrixAt(s.i*2,m);RM.led.setColorAt(s.i*2,c);
    /* back lamp: on the power cabinet front for charge cells (spec 3 "칸마다 램프 줄"), on the row back otherwise */
    q.setFromAxisAngle(UP,s.side>0?-Math.PI/2:Math.PI/2);m.compose(p.set(s.x-s.side*(s.bk+.012),s.y-.05,s.z),q,one);RM.led.setMatrixAt(s.i*2+1,m);RM.led.setColorAt(s.i*2+1,c);
  });
  scene.add(RM.tray,RM.led);
  /* background slot faces: one textured quad per bay column (all tiers in the texture), end caps per row */
  const pz=RK.pz,fc=new T.Color();
  const faces=(L,py)=>buildGeo(()=>{for(let i=0;i<L.length;i+=5){const x=L[i],y=L[i+1],z=L[i+2],s=L[i+3],t=L[i+4],k=.8+.2*rnd();
    fc.setRGB(k,k,k);quad('x',x,y,z,pz,t*py,s>0?Math.PI/2:-Math.PI/2,'#'+fc.getHexString(),[0,0,1,t]);}});
  const endG=buildGeo(()=>{for(let i=0;i<BGEND.length;i+=7){const x=BGEND[i],y=BGEND[i+1],z=BGEND[i+2],s=BGEND[i+3],d=BGEND[i+4],t=BGEND[i+5],w=BGEND[i+6]-.16,u=w/2.04,flip=(s>0)!==(d>0);
    quad('x',x,y,z,w,t*RK.py,d>0?0:Math.PI,'#FFFFFF',flip?[1,0,-u,t]:[1-u,0,u,t]);}});
  RM.bgSlot=new T.Mesh(faces(BGFACE,RK.py),patch(new T.MeshLambertMaterial({vertexColors:true,map:TX.bgFace})));RM.bgSlot.userData={zone:'bg'};
  RM.bgSlotC=new T.Mesh(faces(BGFC,1.4),patch(new T.MeshLambertMaterial({vertexColors:true,map:TX.bgFaceC})));RM.bgSlotC.userData={zone:'bg'};
  RM.bgEnd=new T.Mesh(endG,patch(new T.MeshLambertMaterial({vertexColors:true,map:TX.bgEnd})));RM.bgEnd.userData={zone:'bg'};
  scene.add(RM.bgSlot,RM.bgSlotC,RM.bgEnd);
  /* charge rack power boxes and probes */
  const cg=buildGeo(()=>{box('x',.5,.12,0,.76,1.02,.68,'#BFC4C5');box('x',.885,.3,0,.01,.6,.5,'#7E8488');box('x',.885,.98,.2,.012,.06,.06,'#2BE079');box('x',-.02,.62,0,.5,.07,.66,'#4A4F54');box('x',-.05,.56,0,.3,.06,.6,'#C69A38');box('x',.2,.68,.2,.4,.03,.03,'#2A2C2F');box('x',.2,.68,-.2,.4,.03,.03,'#2A2C2F');});
  cg.setAttribute('aTag',new T.InstancedBufferAttribute(new Float32Array(CHG.length).fill(15),1));
  RM.chgMat=patch(new T.MeshStandardMaterial({vertexColors:true,roughness:.55,metalness:.1}));
  RM.chg=new T.InstancedMesh(cg,RM.chgMat,CHG.length);RM.chg.userData={zone:'form'};RM.chg.frustumCulled=false;
  CHG.forEach((c,i)=>{q.setFromAxisAngle(UP,c.side>0?Math.PI:0);m.compose(p.set(c.x,c.y,c.z),q,one);RM.chg.setMatrixAt(i,m);});scene.add(RM.chg);
  /* grey power cabinets behind the 12 charge racks, facing the service walk: louvres and a lamp row per cell in the texture */
  const cabG=new T.BoxGeometry(.7,10.5,3).translate(0,5.25,0),cuv=cabG.attributes.uv;
  for(let i=4;i<cuv.count;i++)cuv.setXY(i,.5,.01);
  const mkCab=(list,bg)=>{const g=cabG.clone();g.setAttribute('aTag',new T.InstancedBufferAttribute(new Float32Array(list.length).fill(bg?0:15),1));
    const im=new T.InstancedMesh(g,RM.cabMat,list.length);list.forEach((c,i)=>{q.setFromAxisAngle(UP,c.s>0?0:Math.PI);m.compose(p.set(c.x,0,c.z),q,one);im.setMatrixAt(i,m);if(bg)im.setColorAt(i,fc.set('#8A8F91'));});
    im.castShadow=true;im.receiveShadow=true;im.frustumCulled=false;scene.add(im);return im;};
  RM.cabMat=patch(new T.MeshStandardMaterial({map:TX.cab,roughness:.6,metalness:.15,envMapIntensity:.5}));
  RM.cab=mkCab(CAB.filter(c=>!c.bg),false);RM.cab.userData={zone:'form'};RM.cabBg=mkCab(CAB.filter(c=>c.bg),true);RM.cabBg.userData={zone:'bg'};
  /* solid shadow proxies for every rack row */
  const proxy=[],proxyBg=[];
  for(const t of TOPS)(t.group==='bg'?proxyBg:proxy).push(mBox(t.x,0,t.z,t.D,t.H+.4,t.L));
  const mkP=(list)=>{const pm=new T.InstancedMesh(frameG.clone(),new T.MeshBasicMaterial({colorWrite:false,depthWrite:false}),list.length);list.forEach((m2,i)=>pm.setMatrixAt(i,m2));pm.castShadow=true;pm.frustumCulled=false;scene.add(pm);return pm;};RM.proxy=mkP(proxy);RM.proxyBg=mkP(proxyBg);
  /* tray stream mesh shares the tray look */
  const cgt=tg.clone();cgt.setAttribute('aTag',new T.InstancedBufferAttribute(new Float32Array(conveyMax+12),1));
  trayMesh=new T.InstancedMesh(cgt,RM.trayMat.clone(),conveyMax+12);patch(trayMesh.material);trayMesh.instanceMatrix.setUsage(T.DynamicDrawUsage);trayMesh.frustumCulled=false;scene.add(trayMesh);
  RM.conv=trayMesh;
}

/* ---------- AGVs ---------- */
/* dryer -> notching -> through the corridor to line 1 stacking, back along the south wall of the electrode hall */
const AGV_LOOP=[[-100,63],[-92,63,'dry'],[-46,63],[-46,57,'notch'],[-46,48],[-30,48],[-30,57],[-15.5,57],[-15.5,ZC,'stack'],[-15.5,63.6],[-27,63.6],[-27,79.2],[-104,79.2],[-104,63]];
kind('agv',MAT.paint,()=>buildGeo(()=>{
  box('x',0,.14,0,1.5,.46,2.5,'#F2C400');box('x',0,.58,0,1.46,.04,2.46,'#1E1F21');
  for(const a of[-.62,.62])for(const b of[-.8,.8])cyl('x',a,.12,b,.12,.14,'#1E1F21',{axis:'x',seg:10});
  box('x',0,.3,1.255,.8,.06,.02,'#2BE079');box('x',0,.4,1.255,1.2,.12,.03,'#2A2C2F');
  for(const s of[-1,1]){box('x',s*.55,.6,0,.1,1.25,.12,'#E4B800');box('x',s*.55,1.7,0,.16,.12,.26,'#3A3D40');}
  box('x',0,.6,-1,1.2,.5,.3,'#E9B900');cyl('x',0,1.1,-1,.03,.3,'#3A3D40',{seg:6});
}));
kind('reel',MAT.paint,()=>buildGeo(()=>{cyl('x',0,0,0,.72,.46,'#222326',{axis:'x',seg:22});cyl('x',0,0,0,.2,.5,'#ECEEEF',{axis:'x',seg:10});for(const s of[-1,1])cyl('x',s*.218,0,0,.722,.044,'#C97B5A',{axis:'x',seg:22});}));
const AGVS=[];
function buildAgvs(){
  const pts=AGV_LOOP,cum=[0],seg=[];for(let i=0;i<pts.length;i++){const a=pts[i],b=pts[(i+1)%pts.length],L=Math.hypot(b[0]-a[0],b[1]-a[1]);seg.push(L);cum.push(cum[i]+L);}
  const tot=cum[cum.length-1],stops=pts.map((p,i)=>p[2]?{s:cum[i],k:p[2]}:null).filter(Boolean);
  AGVLOOP.tot=tot;AGVLOOP.cum=cum;AGVLOOP.stops=stops;
  for(let i=0;i<4;i++){const a={s:tot*i/4+6,wait:0,loaded:true,h:0,iA:reg('agv',0,0,0,1,1,1,{mode:'manual'}),iR:reg('reel',0,0,0,1,1,1,{mode:'manual'}),lastStop:null};a.h=null;AGVS.push(a);}
}
const AGVLOOP={};
function agvPos(s,o){const c=AGVLOOP.cum,p=AGV_LOOP;s=(s%AGVLOOP.tot+AGVLOOP.tot)%AGVLOOP.tot;let i=0;while(i<c.length-2&&s>=c[i+1])i++;const a=p[i],b=p[(i+1)%p.length],t=(s-c[i])/(c[i+1]-c[i]);o.x=lerp(a[0],b[0],t);o.z=lerp(a[1],b[1],t);o.h=Math.atan2(b[0]-a[0],b[1]-a[1]);return o;}
const _ap={x:0,z:0,h:0},_aq=new T.Quaternion(),_ae=new T.Vector3(1,1,1),_av=new T.Vector3();
function agvStep(dt){
  for(const a of AGVS){
    if(a.wait>0){a.wait-=dt;}else{
      const prev=a.s;let ns=a.s+2.6*dt;
      for(const st of AGVLOOP.stops){const lap=Math.floor(prev/AGVLOOP.tot)*AGVLOOP.tot,target=lap+st.s;if(prev<target&&ns>=target){ns=target+.001;a.wait=st.k==='stack'?5:4;if(st.k==='dry')a.loaded=true;if(st.k==='stack')a.loaded=false;}}
      a.s=ns;
      /* keep distance from the AGV ahead */
      for(const b of AGVS){if(b===a)continue;const d=((b.s-a.s)%AGVLOOP.tot+AGVLOOP.tot)%AGVLOOP.tot;if(d<7){a.s=prev;break;}}
    }
    agvPos(a.s,_ap);if(a.h===null)a.h=_ap.h;let d=_ap.h-a.h;while(d>Math.PI)d-=6.2832;while(d<-Math.PI)d+=6.2832;a.h+=d*Math.min(1,dt*4);
  }
}
function agvDraw(){
  for(const a of AGVS){agvPos(a.s,_ap);const hide=ISO_SET&&!ISO_SET.has('elec');_aq.setFromAxisAngle(UP,a.h===null?_ap.h:a.h);_tm.compose(_av.set(_ap.x,hide?-99:0,_ap.z),_aq,_ae);KINDS.agv.mesh.setMatrixAt(a.iA.i,_tm);
    _tm.compose(_av.set(_ap.x,(a.loaded&&!hide)?1.45:-99,_ap.z),_aq,_ae);KINDS.reel.mesh.setMatrixAt(a.iR.i,_tm);}
}

/* ---------- finalize kinds, movers ---------- */
function finalizeKinds(){
  for(const n in KINDS){const k=KINDS[n];if(!k.items.length)continue;const g=k.geoFn(),c=k.items.length,tags=new Float32Array(c);k.items.forEach((it,i)=>tags[i]=it.tag||0);
    g.setAttribute('aTag',new T.InstancedBufferAttribute(tags,1));
    const m=new T.InstancedMesh(g,k.mat,c);m.frustumCulled=false;m.instanceMatrix.setUsage(T.DynamicDrawUsage);k.mesh=m;scene.add(m);}
}
const shape={press:u=>u<.34?0:u<.46?smooth((u-.34)/.12):u<.7?1:u<.84?1-smooth((u-.7)/.14):0,tap:u=>Math.max(0,Math.sin(u*6.2832)),slow:u=>u<.1?smooth(u/.1):u<.5?1:u<.6?1-smooth((u-.5)/.1):0,sine:u=>Math.sin(u*6.2832)};
const _mt=new T.Matrix4(),_mr=new T.Matrix4(),_ms=new T.Matrix4();
function updateMovers(t){
  const iso=ISO_SET;
  for(let i=0;i<MOVERS.length;i++){const m=MOVERS[i];if(m.mode==='manual')continue;
    const mesh=m.k.mesh;if(iso&&m.zone&&!iso.has(m.zone)){mesh.setMatrixAt(m.i,ZERO);continue;}
    if(m.mode==='spin'){let r=m.s.x;if(m.grow){const c=((t*.025+m.ph)%1),f=m.grow>0?c:1-c;r=m.s.x*(1-Math.abs(m.grow)+Math.abs(m.grow)*2*f);}
      _mr.makeRotationZ(m.ph+t*m.w);_ms.makeScale(r,r,m.s.z);_mt.copy(m.base).multiply(_mr).multiply(_ms);}
    else if(m.mode==='spinY'){_mr.makeRotationY(m.ph+t*m.w);_ms.makeScale(m.s.x,m.s.y,m.s.z);_mt.copy(m.base).multiply(_mr).multiply(_ms);}
    else if(m.mode==='lin'){const d=m.amp*shape[m.shape](((t/m.per+m.ph)%1+1)%1);_ms.makeScale(m.s.x,m.s.y,m.s.z);_mr.makeTranslation(m.ax.x*d,m.ax.y*d,m.ax.z*d);_mt.copy(m.base).multiply(_mr).multiply(_ms);}
    else if(m.mode==='roll'){const h=lerp(m.hBase,.5,m.open);_ms.makeScale(m.s.x,h,m.s.z);_mr.makeTranslation(0,m.hBase-h,0);_mt.copy(m.base).multiply(_mr).multiply(_ms);}
    mesh.setMatrixAt(m.i,_mt);
  }
  for(const n in KINDS){const k=KINDS[n];if(k.mesh)k.mesh.instanceMatrix.needsUpdate=true;}
}
/* beacons as small lit caps */
let beaconMesh;const BCOL={run:new T.Color('#28E07A'),idle:new T.Color('#FFB81F'),alarm:new T.Color('#FF3B30')};
function buildBeacons(){
  const g=new T.CylinderGeometry(.062,.062,.07,10).translate(0,.035,0);g.setAttribute('aTag',new T.BufferAttribute(new Float32Array(g.attributes.position.count),1));
  beaconMesh=new T.InstancedMesh(g,patch(new T.MeshBasicMaterial({toneMapped:false})),BEACONS.length);const m=new T.Matrix4();
  BEACONS.forEach((b,i)=>{const lvl=b.state==='run'?.14:b.state==='idle'?.07:0;m.makeTranslation(b.w.x,b.w.y+lvl,b.w.z);beaconMesh.setMatrixAt(i,m);beaconMesh.setColorAt(i,BCOL[b.state]);});
  beaconMesh.frustumCulled=false;scene.add(beaconMesh);
}
function beaconBlink(t){let ch=false;BEACONS.forEach((b,i)=>{if(b.state==='run')return;const on=Math.sin(t*(b.state==='alarm'?6:3.1))>-.1;if(on!==b.on){b.on=on;beaconMesh.setColorAt(i,on?BCOL[b.state]:BDIM);ch=true;}});if(ch)beaconMesh.instanceColor.needsUpdate=true;}
const BDIM=new T.Color('#3A3232');
/* web ribbons */
const WEBM={};
function buildWebs(){
  for(const pole of['A','C']){
    const list=WEB[pole],pos=[],uv=[],idx=[],nor=[];let n=0;const v=new T.Vector3(),nv=new T.Vector3();
    for(const w of list){let s=0;
      for(let i=0;i<w.pts.length;i++){const p=w.pts[i],q=w.pts[Math.min(i+1,w.pts.length-1)],r=w.pts[Math.max(i-1,0)];
        if(i>0)s+=Math.hypot(p[0]-r[0],p[1]-r[1]);
        const dx=q[0]-r[0],dy=q[1]-r[1],L=Math.hypot(dx,dy)||1;
        for(const e of[-1,1]){v.set(p[0],p[1],w.z0+e*w.width/2).applyMatrix4(w.m);pos.push(v.x,v.y,v.z);nv.set(-dy/L,dx/L,0).transformDirection(w.m);nor.push(nv.x,nv.y,nv.z);uv.push(s/2.2,e<0?w.v0:w.v1);}
        if(i>0){idx.push(n-2,n-1,n,n-1,n+1,n);}n+=2;}
    }
    const g=new T.BufferGeometry();g.setAttribute('position',new T.Float32BufferAttribute(pos,3));g.setAttribute('normal',new T.Float32BufferAttribute(nor,3));g.setAttribute('uv',new T.Float32BufferAttribute(uv,2));g.setIndex(idx);
    g.setAttribute('aTag',new T.BufferAttribute(new Float32Array(n),1));
    const m=new T.Mesh(g,std({map:pole==='A'?TX.webA:TX.webC,roughness:.5,metalness:.15,side:T.DoubleSide}));m.userData={zone:'elec'};scene.add(m);WEBM[pole]=m;INST.push(m);
  }
}
