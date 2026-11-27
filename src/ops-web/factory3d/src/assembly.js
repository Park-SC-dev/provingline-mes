/* ---------- dry-room assembly equipment. Closed boxes and glass doors, small motion inside. ---------- */
const WP='#F2F3F4',WP2='#E4E7E9',AF='#C9CED2';
/* spec 3: 8 lines, 7.2 m apart. Line 1 keeps its 14 machines in one band: stackers, packers and fillers on both sides of the tray conveyor, Hi-pot and tab welders on it */
const LZ=window.__PL.LZ,ZC=LZ[0],FLK=2;
function frameBox(L,W,H,base=.5,c=WP){
  /* cabinet base + aluminium frame + glass upper */
  box('gloss',0,0,0,L,base,W,c);box('paint',0,0,0,L+.02,.08,W+.02,'#BFC4C8');
  for(const s of[-1,1]){const n=Math.max(1,Math.round(L/2));for(let i=0;i<=n;i++)box('metal',-L/2+i*L/n,base,s*W/2,.07,H-base,.07,AF);box('metal',0,H-.07,s*W/2,L,.07,.07,AF);box('metal',0,base,s*W/2,L,.05,.07,AF);}
  for(const q of[-1,1]){box('metal',q*L/2,base,0,.07,H-base,W,AF);box('metal',q*L/2,H-.07,0,.07,.07,W,AF);}
  box('gloss',0,H,0,L,.06,W,c);
}
function glassSides(L,W,H,base=.5){for(const s of[-1,1])box('glass',0,base,s*W/2,L,H-base-.05,.02,'#E4F0F3');for(const q of[-1,1])box('glass',q*L/2,base,0,.02,H-base-.05,W,'#E4F0F3');}

function stacker(id,cx,cz,i,n){const hz=n?-1:1;unit(id,8,'asm',cx,cz,6,3,3,0,()=>{
  frameBox(6,3,2.75);glassSides(6,3,2.75);
  /* red inspection light: it falls on the mechanism, not on a flat ceiling */
  box('gloss',0,.5,-1.25,5.8,2.2,.04,'#2A1010');box('glow',0,2.62,-.2,4.6,.02,.12,'#FF4A3D');box('glass',0,.56,0,5.8,2.14,2.86,'#FF2A1C');box('glass',0,.56,0,5.7,2.1,2.7,'#FF2A1C');
  for(const x of[-2.4,-.8,.8,2.4]){box('glow',x,.72,-1.2,.1,1.8,.02,'#E6352B');}
  box('paint',0,.5,0,4.6,.5,1.8,'#8E5650');
  for(let k=0;k<4;k++){const x=-1.5+k;box('gloss',x,1,0,.5,.1,.5,'#D9A49C');box('paint',x,1.1,0,.38,.22+.03*k,.3,'#6E5456');for(let q=0;q<5;q++)box('paint',x-.18,1.13+q*.05,.16,.34,.012,.02,'#F0C4BC');}
  for(const x of[-1.7,0,1.7]){cyl('rubber',x,1.72,-.95,.42,.26,'#1A1C1F',{axis:'z',seg:18});cyl('metal',x,1.72,-.8,.12,.08,'#C9B6B4',{axis:'z',seg:12});bar('metal',[x-.5,.98,-.7],[x-.5,2.3,-.7],.08,.08,'#B9A5A3');bar('metal',[x+.5,.98,-.7],[x+.5,2.3,-.7],.08,.08,'#B9A5A3');}
  box('metal',0,2.2,0,5.2,.12,.14,'#AEB4B8');
  for(let k=0;k<3;k++)pipe('paint',[[-2.6+k*.12,2.3,-.5],[-1.8,2.2,.2],[-.6+k*.1,2.36,.1]],.012,'#3F78C8',5);
  lin('head',0,1.92,0,1,1,1,[1,0,0],2.2,3.4,i*.3,{shape:'sine'});
  /* separator roll */
  spin('slitRoll',-2.2,.95,-.8,.32,.5,.8);
  /* yellow door markers, roof monitor */
  for(const x of[-1.9,0,1.9]){for(const [dx,dy,w,h] of [[0,0,.2,.03],[0,.17,.2,.03],[-.085,0,.03,.2],[.085,0,.03,.2]])box('paint',x+dx,1.5+dy,1.53,w,h,.02,'#F2C400');}
  for(const x of[-1.5,.4])box('paint',x,2.56,1.53,.6,.1,.03,'#C96A2B');box('paint',0,2.72,.7,3,.1,.16,'#E08A2F');
  box('metal',-1.8,2.81,.6,.08,.34,.08,'#BFC4C8');box('paint',-1.8,3.1,.6,1.05,.52,.06,'#23282C');quad('screen',-1.8,3.36,.635,.98,.45,0,WHITE,[.5,.5,.5,.5]);
  hmi(3.5,0,1.6*hz,n?Math.PI:0,i);beacon(2.8,2.81,-1.3*hz,i===2?'idle':'run');
});}
function hipot(id,cx,cz,i){unit(id,9,'asm',cx,cz,3,2.2,2,0,()=>{
  frameBox(3,2,2.2,.8,WP2);glassSides(3,2,2.2,.8);
  lin('probe',0,1.2,0,1,1,1,[0,-1,0],.3,1.8,i*.5,{shape:'press'});
  box('metal',0,1.95,0,.8,.1,.8,'#BFC4C8');
  cyl('glow',1.2,2.26,.7,.05,.05,'#58D68D',{seg:8});
});}
function welder(id,cx,cz,i){unit(id,10,'asm',cx,cz,4,2.5,2.5,0,()=>{
  frameBox(4,2.5,2.5,.7,WP2);glassSides(4,2.5,2.5,.7);
  box('metal',0,1.5,-.6,.35,.8,.4,'#BFC4C8');cyl('metal',0,2.1,-.3,.1,.3,'#C3C8CB',{seg:12});
  lin('horn',0,1.42,.05,1,1,1,[0,-1,0],.16,1.4,i*.4,{shape:'press'});
  box('glass',0,.98,.05,.9,.14,.6,'#DDEBEF');for(const a of[-.3,-.1,.1,.3])cyl('metal',a,1.12,.3,.02,.04,'#2B2D31',{seg:6});
  /* jointed hose */
  let p=[1.2,2.3,-.8];for(let k=0;k<7;k++){const q=[1.2-k*.16,2.25-Math.sin(k*.5)*.5,-.8+k*.12];ball('paint',q[0],q[1],q[2],.05,'#E3E5E6');}
  beacon(1.75,2.56,1,'run');
});}
/* closed line section: solid base and roof, back wall, hollow middle seen through the south glass */
function hollowLine(L,W,H,c,baseH=1){
  box('gloss',0,0,0,L,baseH,W,c);box('paint',0,0,0,L+.02,.09,W+.02,'#BFC4C8');
  box('gloss',0,H-.42,0,L,.42,W,c);box('gloss',0,baseH,-W/2+.06,L,H-baseH-.4,.12,'#D9DDDF');
  box('gloss',-L/2+.05,baseH,0,.1,H-baseH-.4,W,c);box('gloss',L/2-.05,baseH,0,.1,H-baseH-.4,W,c);
}
function packer(id,cx,cz,i,n){const hz=n?-1:1;unit(id,11,'asm',cx,cz,12,2.8,3,0,()=>{
  hollowLine(12,3,2.78,WP);
  box('paint',0,1,-.2,11.8,1.3,.04,'#6C7378');
  /* row of glass windows, south side */
  for(let k=0;k<6;k++){const x=-5+k*2;box('metal',x-.92,1,1.47,.08,1.38,.06,AF);box('glass',x,1.02,1.48,1.78,1.34,.02,'#E4F0F3');box('glow',x,2.3,.9,1.5,.03,.08,'#EEF4FF');}
  box('metal',5.92,1,1.47,.08,1.38,.06,AF);box('metal',0,1,1.47,12,.07,.08,AF);box('metal',0,2.34,1.47,12,.07,.08,AF);
  /* heat presses along the line, red tray and film */
  for(const x of[-3,1,5]){box('metal',x,1,.75,1.5,.14,1.2,'#AEB4B8');box('paint',x,1.14,.75,1.2,.05,.9,'#C8402E');box('metal',x,1.19,.75,.9,.012,.6,'#D5D9DD');
    for(const a of[-.62,.62])cyl('metal',x+a,1.14,.3,.04,1.1,'#D5D8DA',{seg:8});box('metal',x,2.2,.75,1.5,.1,1.1,'#7F868B');
    lin('platGold',x,1.72,.75,1.2,.2,.8,[0,-1,0],.42,2.6,i*.7+x*.07,{shape:'press'});}
  for(let k=0;k<3;k++){pipe('paint',[[-1.2+k*.1,2.2,.3],[-.8,1.6,.25],[-.2+k*.1,1.3,.3]],.012,'#2E7BD6',5);}
  box('paint',-6.06,.9,0,.03,.5,.9,'#3D444A');box('paint',6.06,.9,0,.03,.5,.9,'#3D444A');
  hmi(-3,0,2*hz,n?Math.PI:0,i+1);beacon(5.8,2.78,1.3,'run');
  for(const x of[-5.5,-2,2.2])box('paint',x,2.78,0,.8,.28,1.2,'#E8EAEB');
  pipe('metal',[[-3,3,0],[-3,4.3,0]],.1,'#C9CED2',10);
});}
function filler(id,cx,cz,i,n){const hz=n?-1:1;unit(id,12,'asm',cx,cz,10,2.8,3,0,()=>{
  box('gloss',0,0,0,10,2.75,3,'#F2F4F5');box('paint',0,0,0,10.02,.09,3.02,'#BFC4C8');box('gloss',0,.1,1.5,10,.8,.03,'#E7EAEB');
  /* round port windows with the nozzle row behind each glass */
  for(let k=0;k<6;k++){const x=-4+k*1.6;box('paint',x,1,1.5,1.45,1.55,.015,'#E3E6E8');
    cyl('paint',x,1.75,1.522,.5,.012,'#2C343A',{axis:'z',seg:28});
    cyl('metal',x,1.75,1.562,.56,.03,'#C9CED2',{axis:'z',seg:28,open:true});
    box('metal',x,2.02,1.54,.86,.05,.02,'#AEB4B8');
    box('paint',x,1.42,1.54,.8,.1,.02,'#26292D');for(let q=0;q<8;q++)box('metal',x-.32+q*.09,1.52,1.542,.05,.12,.012,'#D5D9DD');
    for(const q of[-.24,-.08,.08,.24])lin('nozzle',x+q,1.78,1.535,1,.5,1,[0,-1,0],.14,3.4,i*.6+k*.12,{shape:'press'});
    cyl('glass',x,1.75,1.57,.5,.012,'#E4F0F3',{axis:'z',seg:28});
    cyl('paint',x+.62,2.34,1.53,.05,.05,'#D83A3A',{axis:'z',seg:10});
  }
  cyl('paint',-4.9,1.6,1.52,.07,.05,'#D83A3A',{axis:'z',seg:12});
  for(const x of[-4.2,0,4])pipe('ss',[[x,2.75,0],[x,3.3,0],[x+2.4,3.3,0]],.05,'#D0D4D7',8);
  hmi(-5.6,0,2*hz,n?Math.PI:0,i);beacon(4.8,2.75,1.3,i===3?'alarm':'run');
});}

function buildAssembly(){
  ZONE='asm';
  const z=ZC;
  stacker('STK-1',-10,z-FLK,0,1);stacker('STK-2',-10,z+FLK,1);stacker('STK-3',-3,z-FLK,2,1);stacker('STK-4',-3,z+FLK,3);
  hipot('HIPOT-1',6,z,0);hipot('HIPOT-2',10,z,1);
  welder('TAB-1',16.5,z,0);welder('TAB-2',22,z,1);
  packer('PACK-1',33,z-FLK,0,1);packer('PACK-2',33,z+FLK,1);
  filler('FILL-1',48,z-FLK,0,1);filler('FILL-2',48,z+FLK,1);filler('FILL-3',60,z-FLK,2,1);filler('FILL-4',60,z+FLK,3);
  inZone('asm',()=>{
    person(-6.5,z+4.1,Math.PI,{reach:1});person(14,z+4.4,2.6);person(30.1,z+4.5,Math.PI,{reach:1});person(55.4,z+4.4,-.4);
    person(42.6,z+4.45,Math.PI,{reach:1});person(25.5,z-.95,-1.3);
  });
}
