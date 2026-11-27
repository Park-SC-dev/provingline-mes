/* ---------- instanced moving parts registry ---------- */
const KINDS={};
function kind(name,mat,geoFn){KINDS[name]={name,mat,geoFn,items:[],mesh:null};}
const WHITE='#FFFFFF';
kind('rollChrome',MAT.chrome,()=>buildGeo(()=>{cyl('x',0,0,0,1,1,'#D7DBDE',{axis:'z',seg:28});}));
kind('rollSteel',MAT.metal,()=>buildGeo(()=>{cyl('x',0,0,0,1,1,'#B9BEC2',{axis:'z',seg:14});}));
kind('hub',MAT.metal,()=>buildGeo(()=>{cyl('x',0,0,0,.3,1.06,'#8C9398',{axis:'z',seg:12});for(let i=0;i<3;i++){const a=i*2.094;bar('x',[0,0,0],[Math.cos(a)*.86,Math.sin(a)*.86,0],.2,1.05,'#3C4246');}}));
const wound=e=>()=>buildGeo(()=>{cyl('x',0,0,0,1,1,'#222326',{axis:'z',seg:28});cyl('x',0,0,0,.27,1.03,'#ECEEEF',{axis:'z',seg:14});for(const s of[-1,1])cyl('x',0,0,s*.482,1.002,.044,e,{axis:'z',seg:28});cyl('x',0,0,0,.42,1.02,'#57483F',{axis:'z',seg:14});});
kind('woundA',MAT.paint,wound('#C97B5A'));
kind('woundC',MAT.paint,wound('#C9CDD1'));
kind('foilA',MAT.ss,()=>buildGeo(()=>{cyl('x',0,0,0,1,1,'#C97B5A',{axis:'z',seg:28});cyl('x',0,0,0,.25,1.02,'#E9EBEC',{axis:'z',seg:12});}));
kind('foilC',MAT.ss,()=>buildGeo(()=>{cyl('x',0,0,0,1,1,'#D3D7DA',{axis:'z',seg:28});cyl('x',0,0,0,.25,1.02,'#E9EBEC',{axis:'z',seg:12});}));
kind('slitRoll',MAT.paint,()=>buildGeo(()=>{cyl('x',0,0,0,1,1,'#202124',{axis:'z',seg:20});cyl('x',0,0,0,.34,1.02,'#6FD13E',{axis:'z',seg:12});}));
kind('knife',MAT.chrome,()=>buildGeo(()=>{cyl('x',0,0,0,1,1,'#D3D7DA',{axis:'z',seg:24});box('x',.5,-.06,0,.5,.12,1.02,'#646A6E');}));
kind('shaft',MAT.metal,()=>buildGeo(()=>{cyl('x',0,0,0,.09,1,'#C3C8CB',{seg:8});box('x',0,.6,0,.34,.1,.1,'#2F5FA8');box('x',0,.2,0,.1,.08,.3,'#2F5FA8');}));
/* linear parts: unit box scaled per instance */
const unitBox=c=>()=>buildGeo(()=>box('x',0,0,0,1,1,1,c));
kind('platSteel',MAT.ss,unitBox('#C6CACD'));
kind('platDark',MAT.metal,unitBox('#4A4F54'));
kind('platCream',MAT.gloss,unitBox('#E4DECF'));
kind('platWhite',MAT.gloss,unitBox('#EEF0F0'));
kind('platGold',MAT.metal,unitBox('#C69A38'));
kind('shutter',MAT.gloss,()=>buildGeo(()=>{for(let i=0;i<10;i++)box('x',0,i*.1,0,1,.092,1,i%2?'#D8DBDC':'#CBCFD1');}));
kind('nozzle',MAT.ss,()=>buildGeo(()=>{cyl('x',0,0,0,.045,.42,'#D2D6D9',{seg:8});cyl('x',0,-.13,0,.012,.14,'#E3E6E8',{seg:6});cyl('x',0,.42,0,.012,.5,'#DCE8EC',{seg:6});}));
kind('horn',MAT.ss,()=>buildGeo(()=>{cyl('x',0,0,0,.13,.26,'#D0D4D7',{seg:14,ratio:.3});cyl('x',0,-.02,0,.04,.05,'#D0D4D7',{seg:8});cyl('x',0,.26,0,.1,.3,'#BFC4C8',{seg:12});}));
kind('probe',MAT.metal,()=>buildGeo(()=>{box('x',0,.08,0,.5,.12,.34,'#3F4449');for(let i=0;i<5;i++)cyl('x',-.2+i*.1,0,0,.012,.09,'#E4B422',{seg:6});rod('x',[0,.2,0],[0,.8,0],.03,'#C3C8CB',6);}));
kind('head',MAT.metal,()=>buildGeo(()=>{box('x',0,0,0,.7,.08,.28,'#C9CED2');for(let i=0;i<5;i++)cyl('x',-.28+i*.14,-.05,0,.03,.05,'#2B2D31',{seg:6});box('x',0,.08,0,.18,.3,.18,'#AEB4B8');rod('x',[.09,.2,0],[.3,.5,.1],.012,'#3F78C8',5);}));

const MOVERS=[];
const _b=new T.Matrix4(),_e=new T.Euler();
function reg(kindName,x,y,z,sx,sy,sz,o){
  const k=KINDS[kindName],base=M.clone().multiply(new T.Matrix4().makeTranslation(x,y,z));
  const item={k,base,s:new T.Vector3(sx,sy,sz),zone:ZONE,...o};item.i=k.items.length;item.tag=TAG;k.items.push(item);MOVERS.push(item);return item;
}
/* spin about local z */
function spin(kindName,x,y,z,r,len,w,o={}){return reg(kindName,x,y,z,r,r,len,{mode:'spin',w:w,ph:rnd()*6,...o});}
function spinY(kindName,x,y,z,s,w){return reg(kindName,x,y,z,s,s,s,{mode:'spinY',w:w,ph:rnd()*6});}
/* linear travel along local axis */
function lin(kindName,x,y,z,sx,sy,sz,ax,amp,per,ph,o={}){return reg(kindName,x,y,z,sx,sy,sz,{mode:'lin',ax:new T.Vector3(...ax),amp,per,ph:ph||0,shape:o.shape||'press',...o});}
const WEB={A:[],C:[]};
function webPath(pole,pts,z0,width,v0=0,v1=1){const m=M.clone();WEB[pole].push({pts,z0,width,v0,v1,m});}
const arc=(cx,cy,r,a0,a1,n=6)=>{const o=[];for(let i=0;i<=n;i++){const a=lerp(a0,a1,i/n);o.push([cx+Math.cos(a)*r,cy+Math.sin(a)*r]);}return o;};

/* ---------- electrode hall equipment ---------- */
const PANEL='#EDEEEB',ALU='#C9CED2',CREAM='#E8E2D4',SSC='#D0D4D7';

function mixer(id,x,z,pole){unit(id,1,'elec',x,z,6,7,6,0,()=>{
  /* deck on four legs, yellow rail, stair on the south side */
  for(const a of[-2.8,2.8])for(const b of[-2.8,2.8]){box('paint',a,0,b,.22,3.6,.22,'#D9DCDD');box('paint',a,0,b,.42,.04,.42,'#8E9396');}
  box('metal',0,3.6,0,6,.12,6,'#A9AFB3');flat('grate',0,3.74,0,6,6,'#FFFFFF',[0,0,10,10]);
  rail([[-3,3.72,-3],[3,3.72,-3],[3,3.72,3],[.6,3.72,3]]);rail([[-3,3.72,3],[-3,3.72,-3]]);
  /* vessel */
  cyl('ss',0,1.3,0,2,2.3,SSC,{seg:36});dome('ss',0,3.6,0,2,.75,SSC);
  cyl('ss',0,.6,0,2,.7,SSC,{seg:36,ratio:1});cyl('ss',0,0,0,.32,.7,SSC,{seg:14,ratio:4.2});
  cyl('metal',0,3.56,0,2.14,.1,'#B9BEC2',{seg:36});
  for(let i=0;i<14;i++){const a=i/14*6.28;cyl('metal',Math.cos(a)*2.09,3.5,Math.sin(a)*2.09,.05,.22,'#7F868B',{seg:6});}
  /* motor stack */
  cyl('metal',0,4.3,0,.42,.4,'#BFC4C8',{seg:16});box('paint',0,4.8,0,1.2,.7,.9,'#2F5FA8');cyl('paint',.95,5.15,0,.34,1.1,'#2F5FA8',{axis:'x',seg:14});cyl('paint',1.62,5.15,0,.3,.24,'#22282D',{axis:'x',seg:14});
  spinY('shaft',0,5.5,0,1.1,3.2);cyl('metal',0,6.65,0,.3,.28,'#BFC4C8',{seg:14});
  /* side ports, gauge, valves */
  cyl('ss',1.4,3.9,1,.16,.4,SSC,{seg:10});cyl('ss',-1.2,3.95,-.9,.2,.34,SSC,{seg:10});cyl('paint',-1.2,4.3,-.9,.14,.06,'#C0272D',{seg:10});
  cyl('metal',0,2.5,2.04,.17,.08,'#EDEFF0',{axis:'z',seg:14});
  hazard(-2.9,0,3.2,.1,.01,.1);
  stairs(.6,4.2,Math.PI/2+Math.PI,3.7,1);
  beacon(2.8,3.74,-2.8,'run');
  /* fill hopper line from ceiling */
  pipe('ss',[[.9,4.1,-.9],[.9,8.6,-.9]],.11,SSC);
  /* pipe to the tank */
  pipe('ss',[[0,.25,0],[0,.25,-3.4],[6.6,.25,-3.4],[6.6,.5,-3.4]],.07,SSC);
});}
function tank(id,x,z){unit(id,2,'elec',x,z,2.6,4.4,2.6,0,()=>{
  for(let i=0;i<4;i++){const a=.78+i*1.57;cyl('metal',Math.cos(a)*1.05,0,Math.sin(a)*1.05,.07,.8,'#BFC4C8',{seg:8});}
  cyl('ss',0,.5,0,1.25,.3,SSC,{seg:28,ratio:1});cyl('ss',0,.8,0,1.25,2.75,SSC,{seg:30});dome('ss',0,3.55,0,1.25,.5,SSC);
  cyl('paint',0,4.05,0,.17,.2,'#2F5FA8',{seg:10});
  cyl('metal',.8,4.,.5,.1,.3,'#C3C8CB',{seg:8});cyl('paint',.8,4.3,.5,.1,.04,'#C0272D',{seg:8});
  /* pressure gauge */
  rod('ss',[0,2.7,1.25],[0,2.7,1.5],.02,SSC,6);cyl('metal',0,2.7,1.52,.13,.05,'#F1F3F4',{axis:'z',seg:14});cyl('paint',0,2.7,1.555,.1,.01,'#FFFFFF',{axis:'z',seg:14});
  rod('paint',[0,2.7,1.562],[.07,2.76,1.562],.006,'#C0272D',4);
});}

function coater(id,z,pole){
  const foil=pole==='A'?'foilA':'foilC',wk=pole==='A'?'woundA':'woundC';
  unit(id,3,'elec',-84,z,80,7,8,0,()=>{at(-40,0,0,0,()=>{
    /* head end: unwinder, coating station in a glass cabinet */
    box('paint',4.4,0,0,8.8,.42,6,'#DADDDD');
    for(const s of[-1,1]){box('gloss',1.6,.42,s*1.05,.5,3,.3,PANEL);box('gloss',3.5,.42,s*1.05,.5,3.3,.3,PANEL);box('gloss',5.6,.42,s*1.05,1.5,2.9,.4,PANEL);}
    spin(foil,1.6,2.1,0,1.05,1.5,.5);spin('hub',1.6,2.1,0,.9,2.14,.5);
    spin('rollChrome',3.5,3.25,0,.18,1.6,3);
    spin('rollChrome',5.6,2.3,0,.62,1.62,1.1);spin('hub',5.6,2.3,0,.34,2.04,1.1);
    spin('rollChrome',7.5,3.0,0,.16,1.6,3.6);
    /* slot die: steel block with bolt rows at the roll */
    box('ss',4.45,1.98,0,.5,.62,1.7,'#C9CDD1');for(let i=0;i<9;i++){cyl('metal',4.68,2.44,-.72+i*.18,.024,.08,'#5A6066',{axis:'x',seg:6});}
    box('metal',3.9,1.86,0,.7,.9,1.4,'#AEB4B8');
    /* glass cabinet */
    const gy=.42,gh=3.6;for(const s of[-1,1]){for(let i=0;i<4;i++)box('metal',.5+i*2.65,gy,s*2.8,.09,gh,.09,ALU);box('metal',4.4,gy,s*2.8,8.1,.09,.09,ALU);box('metal',4.4,gy+gh-.09,s*2.8,8.1,.09,.09,ALU);box('glass',4.4,gy+.1,s*2.8,8,gh-.2,.02,'#DDEBEF');box('paint',4.4,gy+.09,s*2.8,8.1,.85,.03,'#CFD3D5');}
    box('glass',4.4,gy+gh,0,8.1,.02,5.6,'#DDEBEF');box('metal',.5,gy,0,.09,gh,5.6,ALU);
    box('paint',4.4,4.02,0,8.3,.5,3.2,'#E5E7E7');
    /* hoses and cables inside the cabinet, pump skid outside */
    for(let i=0;i<5;i++)pipe('rubber',[[6.6+i*.16,3.9,-1.6],[6.5+i*.14,2.9,-1.9],[7.1+i*.1,2.2,-1.7],[7.6,1,-1.6]],.018,['#C0392B','#E7E9EA','#2A2C2F','#C0392B','#2A2C2F'][i],6);
    for(let i=0;i<3;i++)pipe('rubber',[[2.6+i*.2,3.9,1.8],[2.8+i*.1,3,2.1],[2.5+i*.2,1.9,1.9]],.02,'#2A2C2F',6);
    box('metal',4.4,1,2.8,8.1,.06,.08,ALU);box('metal',4.4,1,-2.8,8.1,.06,.08,ALU);
    box('paint',-1.1,0,-3.4,1.6,1.3,1.1,'#EAECEC');cyl('metal',-1.1,1.3,-3.4,.32,.5,'#D5D8DA',{seg:14});box('paint',-1.1,1.8,-3.4,.56,.3,.42,'#2F5FA8');
    cyl('metal',7.4,4.5,1,.35,2.5,'#C9CED2',{seg:14});
    hmi(2,0.42,3.5,0,pole==='A'?2:1);
    beacon(.6,4.5,2.8,'run');
    /* oven: 24 zones in two tiers */
    const x0=9.4,zn=24,zw=61.2/zn,tiers=[[.55,2.56],[3.42,2.46]];
    box('paint',x0+30.6,0,0,61.4,.5,4.8,'#BCC0C2');
    for(let i=0;i<=zn/2;i++){box('paint',x0+i*zw*2,0,-2.45,.16,.5,.16,'#8C9195');box('paint',x0+i*zw*2,0,2.45,.16,.5,.16,'#8C9195');}
    for(const [y,h] of tiers){box('paint',x0+30.6,y,0,61.2,h,4.5,'#AFB3B3');
      for(let i=0;i<zn;i++){const cx=x0+zw*(i+.5);for(const s of[-1,1]){
        box('gloss',cx,y+.04,s*2.28,zw-.07,h-.08,.07,CREAM);
        box('ss',cx-.08,y+h*.62,s*2.325,.62,.5,.05,'#C7CBCD');
        quad('glow',cx-.08,y+h*.62+.25,s*2.355,.46,.34,s>0?0:Math.PI,'#CFE6FF');
        box('paint',cx+.58,y+1.0,s*2.325,.05,.34,.05,'#2A2D30');box('paint',cx+.58,y+.46,s*2.325,.05,.2,.05,'#2A2D30');
        if(i%3===0){box('paint',cx-.72,y+.5,s*2.325,.2,.2,.02,'#F2C400');box('paint',cx-.46,y+.5,s*2.325,.17,.28,.02,'#26282B');}
        if(i%6===2)box('paint',cx-.44,y+1,s*2.325,.2,.26,.02,'#C8342B');
      }}}
    /* deck between tiers and side walkways with yellow rail */
    box('metal',x0+30.6,3.12,0,61.4,.16,7.6,'#A6ACB0');flat('grate',x0+30.6,3.29,3.05,61.2,1.3,'#FFFFFF',[0,0,70,1.5]);flat('grate',x0+30.6,3.29,-3.05,61.2,1.3,'#FFFFFF',[0,0,70,1.5]);
    for(let i=0;i<=12;i++){box('paint',x0+i*5.1,0,3.72,.14,3.14,.14,'#B9BDBF');box('paint',x0+i*5.1,0,-3.72,.14,3.14,.14,'#B9BDBF');}
    rail([[x0,3.28,3.76],[x0+61.2,3.28,3.76]],1.05,2);rail([[x0,3.28,-3.76],[x0+61.2,3.28,-3.76]],1.05,2);
    stairs(x0+1.2,3.24,0,3.2,.8);stairs(x0+60,-3.24,Math.PI,3.2,.8);
    /* top: exhaust header and risers to the hall duct */
    box('metal',x0+30.6,5.9,0,61.2,.5,3.2,'#C2C7CA');for(let i=0;i<=20;i++)box('metal',x0+i*3.06,5.88,0,.05,.54,3.26,'#9AA0A4');
    /* exhaust fans on the oven top. The per-zone exhaust risers and the ceiling header are in facility.js (ceiling layer) */
    for(let i=0;i<4;i++){const cx=x0+8+i*15;cyl('metal',cx,6.4,0,.38,.6,'#C9CED2',{seg:14});cyl('paint',cx,7,0,.42,.08,'#ABB0B3',{seg:14});}
    box('paint',x0+6,6.4,.9,1.8,.6,1.1,'#EBEDED');box('paint',x0+50,6.4,-.9,1.8,.6,1.1,'#EBEDED');
    /* rewinder end */
    box('paint',75.4,0,0,9.2,.42,5,'#DADDDD');
    for(const s of[-1,1]){box('gloss',74.4,.42,s*1.05,.5,2.7,.3,PANEL);box('gloss',76.8,.42,s*1.05,.5,2.7,.3,PANEL);}
    spin('rollChrome',72.4,1.3,0,.16,1.6,3);spin('rollChrome',74.4,3,0,.16,1.6,3);
    spin(wk,76.8,1.95,0,1.2,1.5,-.45,{grow:.28});spin('hub',76.8,1.95,0,.5,2.1,-.45);
    box('glass',75.6,.42,2.1,7,2.8,.02,'#DDEBEF');box('metal',75.6,3.2,2.1,7.1,.07,.07,ALU);for(let i=0;i<4;i++)box('metal',72.1+i*2.35,.42,2.1,.07,2.8,.07,ALU);
    hmi(78.6,.42,2.9,0,pole==='A'?0:3);beacon(79.6,.42+2.6,1.6,'run');
    webPath(pole,[...arc(1.6,2.1,1.08,1.1,.3,3),[3.5,3.42],...arc(5.6,2.3,.66,2.4,.2,8),[7.5,3.16],[9.4,2.0],[71,2.0],[72.4,1.46],[74.4,3.16],[76.2,3.12]],0,1.32);
  });});
}

function press(id,cx,cz,pole,ang){
  const wk=pole==='A'?'woundA':'woundC';
  unit(id,4,'elec',cx,cz,12,4,5,Math.PI,()=>{
    box('paint',0,0,0,11.8,.36,3.4,'#D5D8DA');
    for(const s of[-1,1]){
      box('gloss',0,.36,s*1.15,2.5,3.1,.55,'#EFEFED');
      box('gloss',0,3.1,s*1.15,1.7,.6,.55,'#EFEFED',0);
      cyl('metal',0,2.66,s*1.45,.58,.1,'#D5D9DC',{axis:'z',seg:24});cyl('metal',0,1.54,s*1.45,.58,.1,'#D5D9DC',{axis:'z',seg:24});
      cyl('paint',0,2.66,s*1.5,.22,.08,'#2E59A6',{axis:'z',seg:12});cyl('paint',0,1.54,s*1.5,.22,.08,'#2E59A6',{axis:'z',seg:12});
    }
    box('gloss',0,3.7,0,2,.32,2.9,'#E9EAE9');for(const a of[-.6,.6])cyl('metal',a,3.42,.8,.13,.3,'#C3C8CB',{seg:10});
    spin('rollChrome',0,2.66,0,.55,1.75,-1.3);spin('rollChrome',0,1.54,0,.55,1.75,1.3);
    spin('hub',0,2.66,0,.42,2.96,-1.3);spin('hub',0,1.54,0,.42,2.96,1.3);
    /* acrylic cover with hazard tape */
    box('glass',-1.6,.36,0,.03,2.7,2.1,'#DDEBEF');box('glass',1.6,.36,0,.03,2.7,2.1,'#DDEBEF');box('metal',-1.6,3.06,0,.05,.05,2.1,ALU);box('metal',1.6,3.06,0,.05,.05,2.1,ALU);
    hazard(-1.62,.5,0,.03,.08,2.1);hazard(1.62,.5,0,.03,.08,2.1);
    /* unwind and rewind stands */
    for(const q of[-1,1]){box('paint',q*4.7,.36,-1.15,.5,2.3,.35,'#EDEDEB');box('paint',q*4.7,.36,1.15,.5,2.3,.35,'#EDEDEB');box('paint',q*2.55,.36,1.1,.3,2.5,.2,'#EDEDEB');box('paint',q*2.55,.36,-1.1,.3,2.5,.2,'#EDEDEB');
      spin('rollSteel',q*2.55,2.86,0,.09,1.7,3.2);spin('rollSteel',q*3.4,1.2,0,.09,1.7,3.2);}
    spin(wk,-4.7,1.95,0,1.0,1.6,-.7,{grow:-.28});spin('hub',-4.7,1.95,0,.5,1.72,-.7);
    spin(wk,4.7,1.95,0,.8,1.6,.7,{grow:.3});spin('hub',4.7,1.95,0,.5,1.72,.7);
    webPath(pole,[[-4.2,2.75],[-2.55,2.95],[-.7,2.16],[.7,2.04],[2.55,2.95],[4.2,2.6]],0,1.32);
    box('paint',-2.2,.36,2.05,.9,1.5,.5,'#F0F0EE');hmi(-3.4,.36,2.6,0,3);beacon(1,3.72+.3,1.3,'run');
  });
}

function slitter(id,cx,cz,pole,beaconState){
  unit(id,5,'elec',cx,cz,8,3,4,Math.PI,()=>{
    box('paint',0,0,0,7.8,.34,3,'#DADDDD');
    box('gloss',-3.9,.34,0,.28,2.4,3,'#F2F2F0');box('gloss',3.2,.34,1.35,1,2.5,.3,'#F2F2F0');box('gloss',.4,.34,1.35,5.8,2.7,.3,'#F2F2F0');box('gloss',.4,.34,-1.35,5.8,.5,.3,'#F2F2F0');
    for(const s of[-1,1])box('metal',.8,2.72,s*1.3,5,.1,.12,'#C9CED2');
    spin(pole==='A'?'woundA':'woundC',-2.9,1.6,0,.82,1.5,-.9,{grow:-.3});spin('hub',-2.9,1.6,0,.42,1.62,-.9);
    /* knives: one shaft of round blades */
    for(let i=0;i<5;i++)spin('knife',-.4,2.32,-.72+i*.36,.13,.03,6);
    spin('rollSteel',-.4,2.32,0,.05,1.9,6);spin('rollSteel',-.4,2.05,0,.09,1.9,4);
    /* web into the knives */
    webPath(pole,[[-2.9,2.45],[-1.2,2.34],[-.4,2.2]],0,1.32);
    /* four lanes, two up and two down */
    const zs=[-.54,-.18,.18,.54],sh=[[2.1,2.42,.42],[2.1,1.2,.42]];
    zs.forEach((z,i)=>{const s=sh[i%2];const ang=i%2?.92:-.15;
      webPath(pole,[[-.4,2.2],[.5,i%2?2.05:2.28],[s[0]-.1,s[1]+s[2]*(i%2?-.1:.9)]],z,.33,i%4/4,(i%4+1)/4);
      spin('slitRoll',s[0],s[1],z,s[2]+.02,.32,1.4,{grow:.26});
    });
    spin('rollSteel',2.1,2.42,0,.05,1.9,1.4);spin('rollSteel',2.1,1.2,0,.05,1.9,1.4);
    /* beige suction hose, yellow stop box */
    pipe('rubber',[[-.4,2.6,1.2],[-.4,3.1,1.7],[.8,3,1.75],[1.4,.8,1.75],[1.5,.2,1.75]],.17,'#C7A98B',10);
    box('paint',-3.5,.34,-1.6,.36,.5,.14,'#F1C40F');cyl('paint',-3.5,.68,-1.68,.06,.04,'#C0272D',{axis:'z',seg:10});
    hmi(3.4,.34,-1.8,Math.PI,1);beacon(3.5,2.86,1.3,beaconState||'run');
  });
}

function dryer(id,cx,cz,st){
  unit(id,6,'elec',cx,cz,8,3,3,0,()=>{
    box('gloss',0,.2,0,7.8,2.6,2.7,CREAM);box('paint',0,0,0,8,.2,2.9,'#A9ADAF');
    /* door faces with small windows */
    for(let i=0;i<3;i++){const x=-2.6+i*2.6;box('gloss',x,.34,1.37,2.46,2.3,.05,'#EEE8DA');box('ss',x,1.42,1.4,.56,.46,.04,'#C7CBCD');quad('glow',x,1.65,1.425,.4,.3,0,'#CFE6FF');box('paint',x+1,.9,1.4,.05,.5,.05,'#2A2D30');}
    box('paint',-3.7,1.5,1.4,.2,.2,.02,'#F2C400');
    /* roll carts inside show through the south door when it lifts */
    lin('platCream',0,.34,1.46,7.6,2.3,.08,[0,1,0],2.2,26,cx*.1,{shape:'slow'});
    for(const s of[-1,1])box('metal',s*3.9,.2,1.42,.1,5,.1,'#B9BEC2');
    box('metal',0,5.1,1.42,7.9,.12,.12,'#B9BEC2');
    /* vacuum line and pump */
    pipe('ss',[[-3.2,2.8,0],[-3.2,3.4,0],[-5,3.4,0]],.11,SSC);box('paint',-3.2,2.8,-.7,1,.5,.8,'#BFC3C5');
    hmi(4.6,0,1,Math.PI/2,0);beacon(3.7,2.8,1,st||'run');
  });
}

function notcher(id,cx,cz,pole,idx){
  unit(id,7,'elec',cx,cz,8,2.6,3,0,()=>{
    box('paint',0,0,0,7.8,.32,2.6,'#CFD3D5');
    /* metal frame with press head */
    for(const a of[-3.8,-1.4,1.4,3.8])for(const b of[-1.25,1.25])box('metal',a,.32,b,.09,2.2,.09,'#BFC4C8');
    for(const b of[-1.25,1.25])box('metal',0,2.48,b,7.7,.09,.09,'#BFC4C8');for(const a of[-3.8,-1.4,1.4,3.8])box('metal',a,2.48,0,.09,.09,2.5,'#BFC4C8');
    box('glass',0,.32,1.25,7.6,2.2,.02,'#DDEBEF');box('glass',0,.32,-1.25,7.6,2.2,.02,'#DDEBEF');
    /* die set: four posts, lower plate */
    box('metal',0,.32,0,1.8,.7,1.5,'#5A5E63');for(const a of[-.75,.75])for(const b of[-.55,.55])cyl('ss',a,1,b,.045,1.1,SSC,{seg:8});
    box('ss',0,1.02,0,1.5,.1,1.2,'#B8BCC0');box('gloss',0,2.1,0,1.7,.32,1.4,'#D6D9DB');
    lin('platSteel',0,1.3,0,1.5,.16,1.2,[0,-1,0],.14,.9,idx*.21,{shape:'tap'});
    /* web through the die */
    spin(pole==='A'?'woundA':'woundC',-2.9,1.25,0,.58,.42,-.6,{grow:-.22});spin('hub',-2.9,1.25,0,.3,.5,-.6);
    spin('slitRoll',2.9,1.25,0,.56,.42,.6,{grow:.2});
    webPath(pole,[[-2.5,1.72],[-1,1.2],[1,1.2],[2.5,1.68]],0,.33,idx%4/4,(idx%4+1)/4);
    /* blue pneumatic tubes, top monitor */
    for(let i=0;i<4;i++)pipe('paint',[[.6+i*.08,1.9,.5],[1.1+i*.09,2.25,.5],[2.3,2.42,.5-i*.08]],.012,'#2E7BD6',5);
    box('metal',-1.7,2.57,0,.08,.3,.08,'#BFC4C8');box('paint',-1.7,2.8,0,.72,.46,.05,'#23282C');quad('screen',-1.7,3.03,.03,.64,.38,0,WHITE,[0,.5,.5,.5]);
    beacon(3.7,2.57,1.2,'run');
  });
}

function buildElectrode(){
  ZONE='elec';
  mixer('MIX-C',-143,20,'C');tank('TANK-C1',-134.5,20);tank('TANK-C2',-129.5,20);
  mixer('MIX-A',-143,38,'A');tank('TANK-A1',-134.5,38);tank('TANK-A2',-129.5,38);
  inZone('elec',()=>{TAG=2;for(const z of[20,38]){pipe('ss',[[-128,.5,z-1.6],[-124.6,.5,z-1.6],[-124.6,1,z-1.6],[-119.6,2.3,z]],.07,SSC);box('paint',-126,0,z-1.6,.7,.5,.5,'#2F5FA8');}TAG=0;});
  coater('COAT-C',20,'C');coater('COAT-A',38,'A');
  press('PRESS-C',-60,56,'C');press('PRESS-A',-60,70,'A');
  slitter('SLIT-C',-78,56,'C');slitter('SLIT-A',-78,70,'A','idle');
  dryer('VDRY-1',-96,56);dryer('VDRY-2',-96,70,'idle');
  notcher('NOTCH-C1',-38,52.5,'C',0);notcher('NOTCH-C2',-38,58.5,'C',1);notcher('NOTCH-A1',-38,66.5,'A',2);notcher('NOTCH-A2',-38,72.5,'A',3);
  /* scale figures: a few white gowns, standing at HMIs or walking the aisles */
  inZone('elec',()=>{
    person(-121.6,24.3,Math.PI,{reach:1});person(-46.9,23.6,Math.PI*.9);person(-46.5,41.6,Math.PI,{reach:1});person(-110,44.6,-Math.PI/2);person(-109,45.6,-Math.PI/2+.2);
    person(-63.6,59.4,Math.PI,{reach:1});person(-75,63.5,.8);person(-140.5,24,1.2);person(-33,62.5,1.4,{reach:1});
    person(-121,72,1);
  });
}
