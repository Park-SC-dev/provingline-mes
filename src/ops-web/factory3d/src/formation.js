/* ---------- formation block, post-process, warehouse ---------- */
/* spec 3: crane aisle 1.8, bay 0.75, tier 0.5 (aging) / 1.4 (charge), 20 tiers, rack 11 m.
   Two rack types: aging rows 1.0 deep (back to back or against a wall), charge-aisle rows 2.2 deep = cells 1.5 + grey power cabinet 0.7, never back to back */
const RK={A:1.8,pz:.75,py:.5,y0:.7,z0:-26.4,Dc:2.2,Da:1};
const PLA=window.__PL.A,AL=PLA.list,NA=AL.length,FWX=PLA.fw;
/* index = floor number - 1: AX(0) is A01 (line 1 charge aisle), AX(1) is A02 (line 1 aging aisle) */
const AX=k=>AL[k].x;
const ROFF={c:2,a:1.4},RDEP={c:RK.Dc,a:RK.Da};
const WH_X=PLA.wh,WHD=PLA.whData,WHB=WH_X.find(x=>x!==WHD);
/* charge aisle sections, same for line 1 and the background copies */
/* Pre-aging rows: 2 rows x 18 tiers x 15 bays = 540 slots (36 h pre-aging, 510 needed [계산]); 15 x 0.75 m = 11.25 m long */
const PRE={bays:15,tiers:18},PREL=PRE.bays*RK.pz;
const CZ0=RK.z0-PREL-1.6,HZ=CZ0-6*3.4+.4-1.6,WZ=HZ-7.6-1.4;
const SLOTS=[],BGFACE=[],BGFC=[],BGEND=[],CHG=[],TOPS=[],CAB=[],BGEQ=[];
const FRAME={l1:{up:[],beam:[],tie:[],brace:[]},bg:{up:[],beam:[],tie:[],brace:[]}};
const _m=new T.Matrix4(),_q=new T.Quaternion(),_v=new T.Vector3(),_s=new T.Vector3();
const mBox=(x,y,z,sx,sy,sz)=>new T.Matrix4().makeScale(sx,sy,sz).setPosition(x,y,z);
function mBar(a,b,w){_v.set(b[0]-a[0],b[1]-a[1],b[2]-a[2]);const l=_v.length();_v.normalize();_q.setFromUnitVectors(UP,_v);return new T.Matrix4().compose(new T.Vector3(a[0],a[1],a[2]),_q,_s.set(w,l,w));}
function bgBox(id,zone,x0,x1,z0,z1,h){BGEQ.push({id,zone,bgEq:true,box:new T.Box3(new T.Vector3(x0,0,z0),new T.Vector3(x1,h,z1))});}
/* background row: end frames, aisle-face uprights, top. The slot faces are textured quads (one per bay column) */
function bgRow(o){
  const {x,z0,bays,tiers,side,D=RK.Dc,py=RK.py,every=8,outer=false,chg=false,zone='form'}=o,y0=RK.y0,pz=RK.pz,L=bays*pz,H=y0+tiers*py,g=FRAME.bg,push=(arr,m)=>arr.push({m,tag:0});
  TOPS.push({x,z:z0-L/2,L,H,D,group:'bg',zone});
  AO.push({zone,x,z:z0-L/2,w:D,d:L,k:.5,bg:true});
  const marks=[];for(let b=0;b<bays;b+=every)marks.push(b);marks.push(bays);
  for(const b of marks){const z=z0-b*pz,end=b===0||b===bays;
    if(end){for(const s of[-1,1])push(g.up,mBox(x+s*D/2,0,z,.16,H+.4,.12));for(let t=0;t<=tiers;t+=Math.max(1,Math.round(tiers/4)))push(g.tie,mBox(x,y0+t*py-.04,z,D,.07,.07));}
    else{push(g.up,mBox(x+side*D/2,0,z,.16,H+.4,.12));if(outer)push(g.up,mBox(x-side*D/2,0,z,.16,H+.4,.12));}
    push(g.tie,mBox(x,H+.32,z,D,.09,.09));
  }
  for(const s of[-1,1])push(g.beam,mBox(x+s*D/2,H-.035,z0-L/2,.06,.09,L));
  push(g.beam,mBox(x+side*D/2,y0-.035,z0-L/2,.06,.09,L));if(outer)push(g.beam,mBox(x-side*D/2,y0-.035,z0-L/2,.06,.09,L));
  push(g.beam,mBox(x,H+.3,z0-L/2,D+.1,.05,L));
  const fy=y0-.035+tiers*py/2,list=chg?BGFC:BGFACE;
  for(let b=0;b<bays;b++){const z=z0-(b+.5)*pz;list.push(x+side*(D/2-.08),fy,z,side,tiers);if(outer)list.push(x-side*(D/2-.08),fy,z,-side,tiers);}
  if(!chg){BGEND.push(x,fy,z0-.07,side,1,tiers,D);BGEND.push(x,fy,z0-L+.07,side,-1,tiers,D);}
}
function rackRow(o){
  if(o.group==='bg')return bgRow(o);
  const {x,z0,bays,tiers,side,proc=0,py=RK.py,y0=RK.y0,group='l1',slot=true,tag=0,D=RK.Dc,zone='form'}=o;const every=o.every||4,bs=1;
  const pz=RK.pz,L=bays*pz,H=y0+tiers*py,g=FRAME[group],push=(arr,m)=>arr.push({m,tag}),sx=x+side*(D/2-.36);
  TOPS.push({x,z:z0-L/2,L,H,D,group,zone});
  AO.push({zone,x,z:z0-L/2,w:D,d:L,k:.5});
  const marks=[];for(let b=0;b<bays;b+=every)marks.push(b);marks.push(bays);
  for(const b of marks){const z=z0-b*pz;
    for(const s of[-1,1])push(g.up,mBox(x+s*D/2,0,z,.16,H+.4,.12));
    for(let t=0;t<=tiers;t+=Math.max(1,Math.round(tiers/4)))push(g.tie,mBox(x,y0+t*py-.04,z,D,.07,.07));
    push(g.tie,mBox(x,H+.32,z,D,.09,.09));
    if(b<bays&&b%(every*2)===0&&!o.cab){const zb=z-every*pz,o2=x-side*D/2;
      for(let t=0;t<tiers;t+=Math.round(tiers/3)){const y=y0+t*py,y2=y0+(t+Math.round(tiers/3))*py;push(g.brace,mBar([o2,y,z],[o2,Math.min(y2,H),zb],.05));push(g.brace,mBar([o2,y,zb],[o2,Math.min(y2,H),z],.05));}}
    if(b<bays&&(b/every)%2===1){const zb=z-every*pz;push(g.brace,mBar([x-D/2,y0,z],[x+D/2,y0+tiers*py*.33,z],.04));}
  }
  for(let t=0;t<=tiers;t+=bs){const y=y0+t*py-.035;for(const s of[-1,1])push(g.beam,mBox(x+s*D/2,y,z0-L/2,.06,.09,L));push(g.beam,mBox(sx-side*.36,y,z0-L/2,.05,.06,L));}
  push(g.beam,mBox(x,H+.3,z0-L/2,D+.1,.05,L));
  if(!slot)return;
  for(let b=0;b<bays;b++)for(let t=0;t<tiers;t++){
    const z=z0-(b+.5)*pz,y=y0+t*py+.02;
    SLOTS.push({i:SLOTS.length,proc,x:sx,y,z,side,occ:true,tag,bk:D-.36});
  }
}
function rackEq(id,p,zone,x0,x1,z0,z1,h,view){EQ.push({id,p,zone,box:new T.Box3(new T.Vector3(x0,0,z0),new T.Vector3(x1,h,z1)),view:view||null,rack:true});AO.push({zone,x:(x0+x1)/2,z:(z0+z1)/2,w:x1-x0,d:z1-z0});}

function aisleDeco(x,z0,L,H,dim){
  const c=dim?'#70767A':'#2C3034',z=z0-L/2;
  if(!dim)for(let i=0;i<4;i++){const zz=z0-5-i*12,s=i%2?1:-1;box('paint',x+s*.86,6.4+i*.5,zz,.2,.72,.56,'#CDD0D1');box('paint',x+s*.75,6.92+i*.5,zz,.01,.1,.1,'#F2C400');box('metal',x+s*.86,3,zz,.05,3.4,.05,'#B4BABE');}
  box('metal',x,0,z,.16,.13,L+2,c);
  box('gloss',x+.62,0,z,.26,.1,L,dim?'#7E9186':'#1F6B3A');
  box('metal',x,H+.34,z,.14,.12,L+1,dim?'#8B9092':'#6F767A');
}
function rowEndCabinets(x,off,dim){
  /* grey electrical cabinets at the row ends, on the front cross-aisle (note card 1, part 6) */
  const gc=dim?'#9EA2A3':'#CFD2D3',zs=RK.z0+.9;
  for(const s of[-1,1]){const cx=x+s*off;
    box('paint',cx,0,zs+.05,1.1,2.1,.5,gc);box('paint',cx,.9,zs+.31,.5,.8,.02,dim?'#8E9293':'#BFC3C4');
    if(!dim)box('paint',cx+.4,1.8,zs+.32,.12,.12,.02,'#F2C400');
  }
}
function fenceLine(a,b,h=2.2){const L=Math.hypot(b[0]-a[0],b[1]-a[1]),n=Math.max(1,Math.round(L/2.2)),ang=Math.atan2(b[0]-a[0],b[1]-a[1])-Math.PI/2;
  for(let i=0;i<=n;i++){const t=i/n,x=lerp(a[0],b[0],t),z=lerp(a[1],b[1],t);box('paint',x,0,z,.07,h,.07,'#E7BC00');}
  quad('fence',(a[0]+b[0])/2,h/2+.1,(a[1]+b[1])/2,L,h-.2,ang,'#FFFFFF',[0,0,L/.8,(h-.2)/.8]);
}
/* aisle mouth: yellow mesh between the transfer station and the row backs, STOP and helmet signs */
function aisleMouth(x,zm,back,signDx){
  if(back-2.1>.3){fenceLine([x-back,zm+.2],[x-2.1,zm+.2]);fenceLine([x+2.1,zm+.2],[x+back,zm+.2]);}
  const sx=x+signDx;
  box('paint',sx,0,zm+.16,.9,1.8,.05,'#F1C40F');
  cyl('gloss',sx,1.42,zm+.19,.21,.02,'#FFFFFF',{axis:'z',seg:18});cyl('gloss',sx,1.42,zm+.2,.17,.02,'#C4261D',{axis:'z',seg:18});
  box('paint',sx,.5,zm+.19,.5,.46,.01,'#1E4FA0');
}
/* charge rack backs: green LED strip along the top of the cabinets */
function ledStrip(a,s,dim){const x=a+s*3.12,L=6*3.4-.4;box(dim?'paint':'glow',x,10.42,CZ0-L/2,.04,.06,L,dim?'#7E9488':'#3BE07A');}
/* HT chamber: insulated panels round the HT section, roof, entrance shutter (line 1 only) */
function htShell(X,dim){
  const cz=HZ-3.4,c=dim?'#8F9394':'#E6E8E8',half=3.19;
  for(const s of[-1,1]){box('shell',X+s*half,0,cz,.12,11.7,8.4,c);if(!dim)for(let i=0;i<8;i++)box('shell',X+s*(half+.08),0,cz-3.7+i*1.06,.02,11.7,.03,'#C5C9CA');
    box('shell',X+s*2.02,0,cz+4.2,2.34,11.7,.12,c);box('shell',X+s*2.02,0,cz-4.2,2.34,11.7,.12,c);}
  box('shell',X,11.7,cz,2*half+.12,.14,8.5,dim?'#868A8B':'#DDE0E0');
  /* line 1: the crane passes through to the rest rows, so both ends are roll shutters */
  if(dim){box('shell',X,0,cz-4.2,1.8,11.7,.12,c);box('shell',X,0,cz+4.2,1.72,11.3,.08,'#858989');}
}

function degasser(id,x,z,i){unit(id,17,'post',x,z,3,2.8,8,Math.PI/2,()=>{
  frameBox(8,3,2.8,.56,'#EDEFF0');glassSides(8,3,2.8,.56);
  box('metal',0,.56,-.95,7.4,.5,.9,'#D2D5D7');
  /* silver chamber with opening lid */
  box('ss',-1.2,1.05,0,3.2,.55,2,'#BFC4C8');lin('platSteel',-1.2,1.6,0,3.2,.2,2,[0,1,0],.55,6,i*1.3,{shape:'slow'});
  for(const a of[-2.5,.1])cyl('metal',a,1.6,.8,.05,.8,'#D5D8DA',{seg:8});
  box('ss',2.4,1.05,-.6,1.6,.9,.9,'#C9CED2');pipe('ss',[[2.4,1.95,-.6],[2.4,3.2,-.6],[-1,3.2,-.6]],.08,SSC);
  hmi(4.6,0,-1.8,Math.PI,i);beacon(3.6,2.86,1.3,'run');
});}
function ocv(id,x,z,i){unit(id,20,'post',x,z,3,3,5,Math.PI/2,()=>{
  frameBox(5,3,3,.52,'#E6E9EA');for(const s of[-1,1])box('glass',0,.52,s*1.5,5,2.42,.02,'#BFD6DC');
  box('glass',-2.5,1.5,0,.02,1.44,3,'#BFD6DC');box('glass',2.5,1.5,0,.02,1.44,3,'#BFD6DC');
  box('metal',0,2.3,0,3,.1,.16,'#AEB4B8');lin('probe',0,1.5,0,1,1,1,[0,-1,0],.34,4,i*1.4,{shape:'press'});
  cyl('glow',2.3,3.06,1.2,.05,.05,'#58D68D',{seg:8});cyl('glow',2,3.06,1.2,.05,.05,'#F2C400',{seg:8});
  hmi(3,0,-1.9,Math.PI,i+2);beacon(-2.2,3.06,-1.2,'run');
});}
function finalCell(id,x,z,i){unit(id,23,'post',x,z,4,3,8,Math.PI/2,()=>{
  box('paint',0,.78,1.4,7.4,.06,1.1,'#2F5FBF');for(const a of[-3.6,-1.2,1.2,3.6])for(const b of[.95,1.85])box('metal',a,0,b,.06,.78,.06,'#BFC4C8');
  box('paint',-1.4,.84,1.5,.56,.42,.05,'#23282C');quad('screen',-1.4,1.05,1.53,.5,.36,0,WHITE,[.5,0,.5,.5]);
  /* stacks of white foam trays and brown cartons */
  for(let a=0;a<3;a++)for(let k=0;k<6+a;k++)box('paint',-3+a*.9,.84+k*.09,1.4,.8,.08,.6,k%2?'#F2F3F4':'#E8EAEB');
  for(let a=0;a<3;a++)for(let b=0;b<2;b++)for(let c=0;c<3-a;c++)box('paint',2.2+b*.72,c*.5,-1.3+a*.72,.7,.48,.7,c%2?'#B58A5C':'#A97D50');
  box('metal',0,2.8,1.4,7.6,.08,1.2,'#D7DADC');for(const a of[-3.7,3.7])box('metal',a,.84,1.4,.07,2,.07,'#BFC4C8');
  box('glow',0,2.77,1.4,6.8,.03,.14,'#EEF4FF');
  beacon(3.7,2.88,1.9,'run');
});}

/* post line 1 lanes: A up through the degassers, B down (returns, and the way out to the warehouse), C up through OCV, final, grade split */
const PXL=window.__PL.PX,PA=PXL[0]-2.6,PB=PXL[0],PC=PXL[0]+2.6;
function buildFormation(){
  ZONE='form';
  const a0=AX(0),a1=AX(1),Dc=RK.Dc,Da=RK.Da;
  /* line 1, A01 charge aisle: Pre-aging, 12 charge racks with power cabinets behind, HT chamber, rest */
  for(const s of[-1,1])rackRow({x:a0+s*2,z0:RK.z0,bays:PRE.bays,tiers:PRE.tiers,side:-s,proc:13,tag:13,D:Dc});
  rackEq('RACK-P13',13,'form',a0-3.2,a0+3.2,RK.z0-PREL,RK.z0,10,{aisle:0,z:RK.z0-PREL/2});
  let rk=0;
  for(const s of[-1,1])for(let r=0;r<6;r++){
    const z0=CZ0-r*3.4,x=a0+s*2;rk++;
    rackRow({x,z0,bays:4,tiers:7,py:1.4,side:-s,proc:'charge',tag:15,every:4,D:Dc,cab:true});
    rackEq('RACK-'+String(rk).padStart(2,'0'),15,'form',x-1.1,x+1.1,z0-3,z0,10.6,{aisle:0,z:z0-1.5});
    for(let b=0;b<4;b++)for(let t=0;t<7;t++)CHG.push({x:x-s*.74,y:.7+t*1.4,z:z0-(b+.5)*.75,side:-s});
    CAB.push({x:a0+s*2.75,z:z0-1.5,s,bg:false});
    TAG=15;quad('cable',a0+s*2.38,5.6,z0-1.5,3,9.8,s<0?Math.PI/2:-Math.PI/2,'#FFFFFF',[0,0,1,3]);TAG=0;
  }
  for(const s of[-1,1])rackRow({x:a0+s*2,z0:HZ,bays:9,tiers:20,side:-s,proc:16,tag:16,D:Dc});
  rackEq('HT-CHAMBER',16,'form',a0-3.25,a0+3.25,HZ-7.6,HZ+.8,11.8,{aisle:0,z:HZ-3});
  HTZ.z0=HZ;
  /* rest (정치) after Shipping SoC, at the end of the charge aisle (spec 3: A01 type holds P13, charge, HT, rest) */
  for(const s of[-1,1])rackRow({x:a0+s*2,z0:WZ,bays:2,tiers:20,side:-s,proc:'wait',tag:0,every:2,D:Dc});
  /* line 1, A02 aging aisle: RT aging only, rows 1.0 deep */
  for(const s of[-1,1])rackRow({x:a1+s*1.4,z0:RK.z0,bays:60,tiers:20,side:-s,proc:21,tag:21,D:Da});
  rackEq('RACK-RT',21,'form',a1-1.9,a1+1.9,RK.z0-45,RK.z0,11,{aisle:1,z:RK.z0-12});
  /* lines 2-8: the same two aisles as background. Aging rows against a wall get no back face */
  for(let k=2;k<NA;k++){const a=AL[k],x=a.x;
    if(a.t==='c'){for(const s of[-1,1]){const rx=x+s*2,side=-s;
        bgRow({x:rx,z0:RK.z0,bays:PRE.bays,tiers:PRE.tiers,side,D:Dc,outer:true});
        bgRow({x:rx,z0:CZ0,bays:27,tiers:7,py:1.4,side,D:Dc,every:4,chg:true});
        bgRow({x:rx,z0:HZ,bays:9,tiers:20,side,D:Dc,outer:true});
        bgRow({x:rx,z0:WZ,bays:2,tiers:20,side,D:Dc,every:2,outer:true});
        for(let r=0;r<6;r++)CAB.push({x:x+s*2.75,z:CZ0-r*3.4-1.5,s,bg:true});}
      bgBox('화성 통로 A'+String(a.n).padStart(2,'0')+' (라인 '+a.line+' 충방전)','form',x-3.1,x+3.1,WZ-1.5,RK.z0,11);}
    else{/* aging aisle: the row on the compartment-edge side stands against the wall */
      for(const s of[-1,1]){const toWall=(s===-1)===(AL[k-1].x>x);bgRow({x:x+s*1.4,z0:RK.z0,bays:60,tiers:20,side:-s,D:Da,outer:!toWall});}
      bgBox('화성 통로 A'+String(a.n).padStart(2,'0')+' (라인 '+a.line+' 에이징)','form',x-1.9,x+1.9,RK.z0-45,RK.z0,11);}
  }
  /* warehouse: data aisle (9 bays P24, background behind) and one background aisle, back to back */
  for(const s of[-1,1]){rackRow({x:WHD+s*1.4,z0:RK.z0,bays:9,tiers:20,side:-s,proc:24,tag:24,D:Da,zone:'ware'});
    bgRow({x:WHD+s*1.4,z0:RK.z0-7.5,bays:53,tiers:20,side:-s,D:Da,zone:'ware'});
    bgRow({x:WHB+s*1.4,z0:RK.z0,bays:62,tiers:20,side:-s,D:Da,outer:s===1,zone:'ware'});}
  rackEq('STOCKER-W1',24,'ware',WHD-1.95,WHD+1.95,RK.z0-6.75,RK.z0,11,{aisle:'w',z:RK.z0-3});
  bgBox('창고 통로 (라인 2~8 몫)','ware',WHD-1.95,WHD+1.95,RK.z0-46.5,RK.z0-7.5,11);
  bgBox('창고 통로 2 (라인 2~8 몫)','ware',WHB-1.95,WHB+1.95,RK.z0-46.5,RK.z0,11);

  /* slatted tops */
  inZone('form',()=>{LAYER='bg';for(const t of TOPS)if(t.group==='bg')flat('ladder',t.x,t.H+.37,t.z,t.D,t.L,'#7E8487',[0,0,1,t.L/.3]);LAYER='main';for(const t of TOPS)if(t.group==='l1')flat('ladder',t.x,t.H+.37,t.z,t.D,t.L,'#6C8579',[0,0,1,t.L/.3]);});
  /* aisle hardware */
  inZone('form',()=>{
    for(let k=0;k<NA;k++){const a=AL[k],x=a.x,dim=k>1;TAG=k===0?13:k===1?21:0;if(dim)LAYER='bg';
      aisleDeco(x,RK.z0,a.t==='c'?41:45.5,10.7,dim);rowEndCabinets(x,ROFF[a.t],dim);
      if(a.t==='c'){for(const s of[-1,1])ledStrip(x,s,dim);if(dim)htShell(x,true);}
      if(!dim)aisleMouth(x,RK.z0+1.5,a.t==='c'?3.1:1.9,a.t==='c'?2.9:1.7);TAG=0;LAYER='main';}
    /* line 1 HT chamber shell */
    TAG=16;LAYER='ht';htShell(a0,false);LAYER='main';
    HTZ.shut=reg('shutter',a0,0,HZ-3.4+4.22,1.72,11.3,.08,{mode:'roll',open:0,hBase:11.3});
    HTZ.shut2=reg('shutter',a0,0,HZ-3.4-4.22,1.72,11.3,.08,{mode:'roll',open:0,hBase:11.3});
    TAG=0;
    /* end ladders at the aisle ends */
    for(let k=0;k<NA;k++){const x=AX(k),ze=AL[k].t==='c'?WZ-2.4:-73;if(k>1)LAYER='bg';rod('metal',[x-.75,0,ze],[x-.75,11,ze],.03,'#B9BEC2',6);rod('metal',[x-.35,0,ze],[x-.35,11,ze],.03,'#B9BEC2',6);LAYER='main';}
    /* fire shutter boxes where the background feeder passes the fire walls */
    LAYER='bg';for(const fx of FWX)for(const s of[-1,1]){box('paint',fx+s*.32,1.15,-16,.34,.62,1.5,'#8F9395');box('metal',fx+s*.2,0,-16.78,.08,1.8,.08,'#7C8184');box('metal',fx+s*.2,0,-15.22,.08,1.8,.08,'#7C8184');}LAYER='main';
  });
  inZone('ware',()=>{
    TAG=24;
    for(const wx of WH_X){const dim=wx!==WHD;if(dim)LAYER='bg';aisleDeco(wx,RK.z0,47.4,10.7,dim);if(!dim)aisleMouth(wx,RK.z0+1.5,1.9,-1.7);LAYER='main';}
    fenceLine([25.4,-22],[34.6,-22],2.4);
    /* yellow steel posts at the warehouse front: outer row ends and the flue between the two aisles */
    for(const px of[WHD-1.9,(WHD+WHB)/2,WHB+1.9])box('paint',px,0,RK.z0+.3,.16,11.2,.16,'#F2C400');
    TAG=0;
  });
  degasser('DEG-1',PA,-15,0);degasser('DEG-2',PA,-26,1);degasser('DEG-3',PA,-37,2);
  ocv('OCV-1',PC,-15,0);ocv('OCV-2',PC,-24,1);
  finalCell('FIN-1',PC,-41,0);finalCell('FIN-2',PC,-53,1);
  EQ.push({id:'DOCK-1',p:25,zone:'ware',box:new T.Box3(new T.Vector3(57,0,-19),new T.Vector3(78,4.2,-9)),view:null});
}
const HTZ={z0:0,shut:null,shut2:null};

/* crane kinds */
const craneGeo=(O,O2,G1,scr,lite)=>()=>buildGeo(()=>{
  box('x',0,.12,0,.5,.3,2.1,O2);for(const s of[-1,1])cyl('x',0,.14,s*.86,.14,.2,'#2B2D30',{axis:'x',seg:lite?6:10});
  box('x',0,.42,0,.3,11.15,.42,O);
  /* mast ladder only on line 1 cranes; background cranes stand still deep in the aisle */
  if(!lite){for(let i=0;i<22;i++)box('x',-.2,.7+i*.5,.06,.06,.02,.26,G1);rod('x',[-.2,.4,-.08],[-.2,11.4,-.08],.012,G1,5);rod('x',[-.2,.4,.2],[-.2,11.4,.2],.012,G1,5);}
  box('x',0,11.55,0,lite?4:6.5,.16,.42,O);box('x',0,11.45,0,.5,.3,.7,O2);
  bar('x',[0,9.8,0],[lite?1.9:3.1,11.55,0],.12,.14,O);bar('x',[0,9.8,0],[lite?-1.9:-3.1,11.55,0],.12,.14,O);
  if(!lite){box('x',3.2,11.0,0,.12,.6,.3,O);box('x',-3.2,11.0,0,.12,.6,.3,O);}
  box('x',0,.42,.78,.56,1.65,.6,O2);box('x',0,1.45,1.085,.3,.2,.02,scr);
  box('x',.1,.8,1.085,.08,.08,.02,'#D32F2F');
  cyl('x',-.12,11.58,.1,.06,.1,'#D32F2F',{seg:8});
});
kind('crane',MAT.paint,craneGeo('#EE7D14','#DE6F10','#2A2C2F','#3FB56A'));
kind('craneDim',MAT.paint,craneGeo('#A1978F','#958D86','#6E7275','#8E9A93',true));
const carriageGeo=(c)=>()=>buildGeo(()=>{box('x',0,0,0,.62,.14,.86,c);box('x',0,.1,-.33,.5,.7,.16,c);box('x',0,.1,.33,.5,.7,.16,c);box('x',0,.72,0,.5,.1,.86,c);});
kind('carriage',MAT.paint,carriageGeo('#D9630F'));
kind('carriageDim',MAT.paint,carriageGeo('#958D86'));
kind('fork',MAT.metal,()=>buildGeo(()=>{box('x',0,0,-.13,.84,.035,.09,'#C9CED2');box('x',0,0,.13,.84,.035,.09,'#C9CED2');box('x',0,-.02,0,.18,.03,.4,'#7F868B');}));
