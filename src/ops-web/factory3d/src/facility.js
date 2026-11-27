/* ---------- stage 2: facilities, site, people, vehicles ----------
   Nothing here is equipment: no code, no data. Only the forklifts move, slowly on fixed loops, for show; they stop with reduced motion.
   Clicking a facility shows a short note (FAC). People and vehicles are not clickable. */
const ROOF_AHU_X=[-6,16,38,60],ROOF_AHU_Z=[20,44];
const TRUCK_WAIT_X=96,TRUCK_WAIT_Z=[-70,-77];
const SUB={x0:-192,x1:-158,z0:-130,z1:-98};
const RAW={x:-137,w:4.2,h:4.6};
const PACK={x0:34.8,x1:42.6,z0:-66,z1:-26};
const LANES_Z=[-30,-46,-62],LANE_X0=46.4,LANE_X1=55.4;
/* electrical room row in the empty east strip of the post hall (row 9). Two runs around the column at z -46 */
const ER={x0:17.2,x1:23.2,h:4.6,runs:[[-84.6,-48.2],[-43.8,-8.4]],rooms:[],doors:[]};
for(const [a,b] of ER.runs){const n=4,L=(b-a)/n;for(let i=0;i<n;i++){const z0=a+i*L;ER.rooms.push([z0,z0+L]);ER.doors.push(z0+L/2);}}
/* electrode partition between the two coaters, along the coater axis (row 4). It stops short of the background mixers (x -127) and notchers (x -52) */
const EPART={z:28,x0:-127,x1:-52,h:13.4,low:2.6,doors:[-112,-88,-64]};
/* forklift loops: shipping (round the staging lanes, past the dock doors) and the electrode raw material door */
const FK_DOCK=[[44,-26],[44,-66],[57,-66],[57,-46,1],[57,-26]],FK_RAW=[[-146,85],[-137,85,1],[-128,85],[-128,90.2],[-146,90.2]];

/* textures and materials used only here */
TX.fenceG=canvasTex(64,64,(g,w,h)=>{g.clearRect(0,0,w,h);g.strokeStyle='#9CA2A5';g.lineWidth=2;for(let i=-64;i<=128;i+=16){g.beginPath();g.moveTo(i,0);g.lineTo(i+h,h);g.moveTo(i+h,0);g.lineTo(i,h);g.stroke();}});
/* transformer radiator: vertical fins (texture, not geometry) */
TX.rad=canvasTex(128,64,(g,w,h)=>{g.fillStyle='#8E9496';g.fillRect(0,0,w,h);for(let i=0;i<16;i++){g.fillStyle='#A9AFB2';g.fillRect(i*8+1,0,4,h);g.fillStyle='#6E7477';g.fillRect(i*8+5,0,2,h);}});
/* door warning sign: yellow triangle, black rim, black lightning bolt. No lettering */
TX.warn=canvasTex(64,64,(g,w,h)=>{g.clearRect(0,0,w,h);const tri=(p,c)=>{g.fillStyle=c;g.beginPath();g.moveTo(w/2,p);g.lineTo(w-p*.9,h-p*.6);g.lineTo(p*.9,h-p*.6);g.closePath();g.fill();};
  tri(3,'#1C1D1F');tri(9,'#F2C400');g.fillStyle='#1C1D1F';g.beginPath();g.moveTo(35,20);g.lineTo(25,40);g.lineTo(32,40);g.lineTo(28,53);g.lineTo(40,34);g.lineTo(33,34);g.lineTo(38,20);g.closePath();g.fill();},{clamp:true});
MAT.fenceG=std({vertexColors:true,map:TX.fenceG,alphaTest:.45,side:T.DoubleSide,roughness:.6,metalness:.3});
MAT.rad=std({vertexColors:true,map:TX.rad,roughness:.55,metalness:.3,envMapIntensity:.6});
MAT.sign=std({vertexColors:true,map:TX.warn,alphaTest:.5,roughness:.6});
/* unlit so the thin red line keeps its paint colour inside the shaded crane aisles */
MAT.spr=patch(new T.MeshBasicMaterial({vertexColors:true,map:TX.spr,alphaTest:.5}));

/* facility registry: picking boxes and the note */
const FAC=[];
const bx=(x0,x1,y0,y1,z0,z1)=>new T.Box3(new T.Vector3(x0,y0,z0),new T.Vector3(x1,y1,z1));
function fac(name,zone,layer,boxes,say,grade,o={}){const u=boxes[0].clone();boxes.forEach(b=>u.union(b));const f={id:name,name,zone,layer,boxes,box:u,say,grade,fac:true,...o};FAC.push(f);return f;}
const SPR_NOTE='랙 칸 면을 지나는 가는 빨간 선은 랙 스프링클러 배관과 물 꼭지입니다(시설). 불이 나면 그 칸 가까이에서 바로 물을 뿌립니다. 근거: 확인(Reliable 실물 시험, FM 7-112 요약). 충방전 랙 면과 HT 챔버 안에는 그리지 않았습니다.';

function buildFacilities(){
  buildRoofFacilities();buildMachineFloor();buildAirlocks();buildPartition();buildCoaterExhaust();
  buildNmp();buildChimneys();buildSubstation();buildElecRooms();buildTanks();buildSprinklerFaces();
  buildPacking();buildRawYard();buildPeople2();buildForklifts();
}

/* row 1: roof units are drawn in building.js (roof layer); here only their picking boxes */
function buildRoofFacilities(){
  const ar=12.4,er=15.4,b1=[],b2=[];
  for(const z of ROOF_AHU_Z)for(const x of ROOF_AHU_X)b1.push(bx(x-6.5,x+5.2,ar,ar+4.3,z-2,z+2));
  for(const z of[20,38,56])for(let x=-136;x<=-40;x+=16)b2.push(bx(x-1,x+1,er,er+1.8,z-1,z+1));
  fac('지붕 제습기·공조기','asm','roof',b1,'드라이룸에 아주 마른 공기를 만들어 보내는 큰 제습기입니다. 전지 재료는 물기에 약해서 사막보다 훨씬 마른 공기가 필요합니다. 상자 옆 굵은 관이 지붕을 뚫고 드라이룸으로 내려갑니다.','지붕 위 공조 상자와 제습기가 있다는 것은 확인(공개 배터리 공장 견학 영상), 크기와 대수(8대)는 추정입니다.');
  fac('전극동 지붕 배기팬','elec','roof',b2,'전극동 안의 더운 공기를 지붕 밖으로 빼내는 환풍기입니다. 오븐과 기계가 내는 열이 이리로 빠집니다.','지붕 위 설비가 있다는 것은 확인(공개 배터리 공장 견학 영상), 모양과 대수는 추정입니다.');
}

/* row 2: machine floor over the dry room (ceiling layer). Two air handlers on a deck in the north-east corner,
   a supply main along the east wall, three branches west, drops to ceiling diffusers. Kept north of line 1 so the default view still sees line 1 */
function buildMachineFloor(){
  const Y=9,C='#D4D8DB',R='#B4BABE';
  inZone('asm',()=>{
    box('metal',68.8,5,9.8,21.6,.2,7,'#A9AFB3');flat('grate',68.8,5.21,9.8,21.6,7,'#FFFFFF',[0,0,36,12]);
    for(const x of[58.3,68.5])box('metal',x,0,13.45,.22,5,.22,'#B9BEC2');
    rail([[58,5.2,13.2],[79.6,5.2,13.2]],1.05,2.2);
    for(const cx of[64.5,74.5]){box('paint',cx,5.2,9.6,9.6,3.2,4.2,'#EEF0F0');for(let k=-4;k<=4;k+=2)box('paint',cx+k,5.25,11.71,.05,3.1,.02,'#D2D6D8');
      box('paint',cx-2.6,5.6,11.72,2.2,1.6,.03,'#C9CED1');box('paint',cx+3,5.25,11.71,.5,.5,.03,'#F2C400');}
    /* supply main up from the east unit and along the east wall */
    cyl('metal',78.4,8.4,9.6,.6,.6,C,{seg:12,open:true});
    cyl('metal',78.4,Y,30,.6,41,C,{axis:'z',seg:12,open:true});
    for(let z=12;z<=48;z+=6)cyl('metal',78.4,Y,z,.64,.06,R,{axis:'z',seg:12,open:true});
    /* return duct back to the west unit along the north wall */
    cyl('metal',22,Y,9.6,.5,76,C,{axis:'x',seg:12,open:true});pipe('metal',[[60,Y,9.6],[60,8.4,9.6]],.5,C,12);
    for(const z of[20.7,35.1,49.5]){
      cyl('metal',31.2,Y,z,.45,94.4,C,{axis:'x',seg:12,open:true});ball('metal',78.4,Y,z,.6,C);ball('metal',-16,Y,z,.45,C);
      for(let x=-12;x<=76;x+=6)cyl('metal',x,Y,z,.49,.06,R,{axis:'x',seg:12,open:true});
    }
    /* hangers up to the roof steel */
    for(const z of[9.6,20.7,35.1,49.5])for(let x=-14;x<=74;x+=8)rod('metal',[x,Y+.45,z],[x,12,z],.02,'#9AA0A4',4);
    for(let z=14;z<=48;z+=8)rod('metal',[78.4,Y+.6,z],[78.4,12,z],.02,'#9AA0A4',4);
  },'ceil');
  const bs=[bx(57.5,79.8,4.8,8.6,6.3,13.6),bx(77.6,79.2,8.2,9.8,9,50.5),bx(-16,60,8.4,9.6,9,10.2)];
  for(const z of[20.7,35.1,49.5])bs.push(bx(-16.5,78.4,8.4,9.6,z-.55,z+.55));
  fac('기계층 공조기와 덕트','asm','ceil',bs,'드라이룸 천장 위 층입니다. 큰 흰 공조기가 만든 마른 공기를 은색 둥근 관이 방 곳곳으로 나릅니다. 방 안 천장의 덕트와 이어져 공기를 뿜습니다.','모양은 확인(공개 배터리 공장 견학 영상), 자리는 추정입니다.');
}

/* row 3: dry room airlocks. A small white room with a windowed white door at each end.
   Electrode side: through the dry-room west wall next to the AGV corridor. Spine side: through the north partition */
function airlockDoor(x,z,ry){at(x,0,z,ry,()=>{box('paint',0,0,.03,1.28,2.3,.06,'#C9CED2');box('paint',0,0,.06,1.1,2.2,.04,'#F6F7F7');box('paint',0,1.3,.085,.4,.52,.02,'#4E6C7A');box('paint',.38,.98,.09,.04,.14,.04,'#8E9497');box('glow',0,2.42,.07,.12,.08,.03,'#3BE07A');});}
function buildAirlocks(){
  inZone('asm',()=>{
    /* electrode side: x -18.9..-15.4, z 50.9..54.1 */
    box('gloss',-17.15,0,52.5,3.5,2.8,3.2,'#F2F4F4');box('paint',-17.15,2.8,52.5,3.6,.08,3.3,'#E2E5E6');
    airlockDoor(-15.4,52.5,Math.PI/2);airlockDoor(-18.9,52.5,-Math.PI/2);
    for(const s of[-1,1])box('paint',-17.15,1.3,52.5+s*1.61,1.6,.7,.02,'#5E7A88');
    /* spine side: x -18..-14.8, z 3.6..9.0, the 2.6 m partition passes inside it */
    box('gloss',-16.4,0,6.3,3.2,2.8,5.4,'#F2F4F4');box('paint',-16.4,2.8,6.3,3.3,.08,5.5,'#E2E5E6');
    airlockDoor(-16.4,9.0,0);airlockDoor(-16.4,3.6,Math.PI);
    box('paint',-14.79,1.3,7.6,.02,.7,1.6,'#5E7A88');
  });
  const say='드라이룸에 들어가는 작은 방입니다. 한쪽 문이 닫혀야 다른 쪽 문이 열려서, 바깥의 축축한 공기가 따라 들어오지 못합니다.',gr='추정입니다. 영상에서 출입구 모양을 직접 보지 못했습니다.';
  fac('드라이룸 에어락 (전극동 쪽)','asm','main',[bx(-19,-15.3,0,2.9,50.8,54.2)],say,gr);
  fac('드라이룸 에어락 (척추 쪽)','asm','main',[bx(-18.1,-14.7,0,2.9,3.5,9.1)],say,gr);
}

/* row 4: electrode partition. A wall like the others (lowers on the camera side and with "벽 낮추기"); its doors hide when the wall is low */
function buildPartition(){
  const m=wall(EPART.x0,EPART.z,EPART.x1,EPART.z,EPART.h,'elec',0,1);
  Object.assign(m.userData,{low:EPART.low,doorH:2.45,doorLayer:'epart'});
  inZone('elec',()=>{for(const x of EPART.doors)for(const s of[-1,1])airlockDoor(x,EPART.z+s*.12,s>0?0:Math.PI);},'epart');
  fac('전극 칸막이','elec','wall',[bx(EPART.x0,EPART.x1,0,EPART.h,EPART.z-.3,EPART.z+.3)],'양극 코터와 음극 코터 사이를 나누는 흰 벽입니다. 두 쪽은 필요한 공기 조건이 달라서 방을 나누고, 창 달린 문으로 오갑니다.','추정입니다. 근거: 한 실제 공장은 음극 쪽 공기만 이슬점 −40°C로 관리합니다(확인, 공개 견학 영상).',{wall:m});
}

/* row 5: coater exhaust. One riser per oven zone (12 per coater, one per two door panels, 5.1 m) into a thick header under the roof steel.
   Cathode (C, NMP) header leaves through the west wall to the NMP recovery; anode (A, water) header to a wall chimney */
function buildCoaterExhaust(){
  const zw=61.2/24,x0=-124+9.4,xe=x0+61.2+.6,Y=11.6,C='#C3C8CB';
  inZone('elec',()=>{for(const z of[20,38]){
    for(let i=0;i<12;i++)cyl('metal',x0+zw*(2*i+1),6.4,z,.2,Y-6.4,C,{seg:8,open:true});
    cyl('metal',(-150+xe)/2,Y,z,.62,xe+150,'#CDD1D4',{axis:'x',seg:12,open:true});cyl('metal',xe,Y,z,.62,.06,'#B4BABE',{axis:'x',seg:12});
    for(let x=-146;x<xe;x+=6)cyl('metal',x,Y,z,.67,.08,'#B4BABE',{axis:'x',seg:12,open:true});
    for(let x=-144;x<xe;x+=12)rod('metal',[x,Y+.6,z],[x,15,z],.025,'#9AA0A4',4);
  }
  /* the hall exhaust duct (z 62.5) carried on to the west wall chimney */
  duct([[-150,62.5,8.8],[-140,62.5,8.8]],1,.7,'#AEB4B8');},'ceil');
  fac('코터 배기 덕트','elec','ceil',[bx(-150,xe,10.9,12.3,19.3,20.7),bx(-150,xe,10.9,12.3,37.3,38.7)],'코터 오븐에서 용매가 증발한 뜨거운 공기를 칸마다 빨아올려 천장의 굵은 관으로 모읍니다. 양극 쪽 공기는 바깥 NMP 회수 설비로, 음극 쪽 공기는 굴뚝으로 갑니다.','확인(6U6i 0:30, 오븐 위 배기 덕트). 구역 수(코터마다 12개)는 추정입니다.');
}

/* row 6: NMP recovery outside the electrode west wall, on the cathode coater side (z 20) */
function buildNmp(){
  inZone('site',()=>{
    const C='#CDD1D4';
    /* header out of the wall, down into the condenser; a steel stand carries it */
    cyl('metal',-153.8,11.6,20,.62,7.6,C,{axis:'x',seg:12,open:true});ball('metal',-157.6,11.6,20,.62,C);cyl('metal',-157.6,5.6,20,.62,6,C,{seg:12,open:true});
    for(const s of[-1,1])box('metal',-154,0,20+s*.8,.2,11,.2,'#9AA0A4');box('metal',-154,10.9,20,.3,.2,1.9,'#9AA0A4');
    /* condenser and adsorption rotor boxes on a plinth */
    box('paint',-164.5,0,20,15.6,.3,8.4,'#B8BBB8');
    box('paint',-160.5,.3,20,6.6,5.3,6.6,'#D9DCDD');for(const s of[-1,1])box('paint',-160.5,.6,20+s*3.31,6,4.4,.02,'#C6CACC');
    for(const dx of[-1.6,1.6])cyl('metal',-160.5+dx,5.6,18.3,.9,.5,'#C9CDCF',{seg:12,open:true});
    box('paint',-168.3,.3,20,6.4,5.8,6.6,'#E3E5E5');cyl('metal',-168.3,3.3,23.9,2.4,1,'#C2C6C8',{axis:'z',seg:12});cyl('paint',-168.3,3.3,24.45,.5,.12,'#6E7477',{axis:'z',seg:10});
    /* blower and duct to the NMP stack */
    box('paint',-172.6,.3,15.6,2.2,1.8,2.2,'#BFC4C6');pipe('metal',[[-170,6.1,17.5],[-170,8,17.5],[-173.5,8,17.5],[-173.5,8,14.6]],.36,C,10);
    /* distillation column with two platforms and a caged ladder */
    cyl('paint',-179,0,20,.95,1.5,'#A9AEB0',{seg:12});cyl('metal',-179,1.5,20,.8,14.5,'#D5D9DB',{seg:12});cyl('metal',-179,16,20,.8,.5,'#C9CDCF',{seg:12,ratio:.3});
    for(const y of[7,13.4]){cyl('metal',-179,y,20,1.6,.08,'#9AA0A4',{seg:12});for(const k of[.55,1.05])cyl('paint',-179,y+k,20,1.6,.05,'#F0C419',{seg:12,open:true});}
    box('metal',-178.1,1.5,20,.08,14.6,.6,'#B4BABE');
    pipe('metal',[[-179,16.4,20],[-179,17,20],[-187,17,20],[-187,6.1,18]],.14,'#C9CED2',8);
    /* NMP tanks in a low bund, return pipe back into the building on a small rack */
    for(const [x0,x1,z0,z1] of [[-189.6,-189.4,9.4,26.6],[-184.6,-184.4,9.4,26.6],[-189.6,-184.4,9.4,9.6],[-189.6,-184.4,26.4,26.6]])box('paint',(x0+x1)/2,0,(z0+z1)/2,x1-x0,.9,z1-z0,'#B5B8B4');
    for(const z of[12.4,18,23.6]){cyl('metal',-187,0,z,1.4,5.6,'#DADDDF',{seg:12});cyl('metal',-187,5.6,z,1.4,.5,'#CDD1D4',{seg:12,ratio:.25});}
    pipe('metal',[[-187,4.8,23.6],[-187,5.6,27.5],[-187,5.6,30],[-150,5.6,30]],.12,'#C9CED2',8);
    pipe('metal',[[-179,1,21],[-183,1,21],[-185.5,1,23.6]],.1,'#C9CED2',8);
    for(const x of[-181,-169,-157]){for(const s of[-1,1])box('paint',x,0,30+s*.6,.18,5.4,.18,'#B8BCBE');box('paint',x,5.3,30,.2,.16,1.5,'#B8BCBE');}
  });
  for(const a of[[-160.5,20,6.6,6.6],[-168.3,20,6.4,6.6],[-187,18,5.2,17.2],[-179,20,2,2]])AO.push({zone:'site',x:a[0],z:a[1],w:a[2],d:a[3],k:.8});
  fac('NMP 회수 설비','site','main',[bx(-172.4,-156.6,0,6.2,15.6,24.6),bx(-180,-178,0,17.2,19,21),bx(-189.7,-184.3,0,6.2,9.3,26.7),bx(-158.3,-150,0,12.3,19,21),bx(-187.6,-150,0,6,29.2,30.8)],'양극 반죽에 쓴 용매(NMP)를 배기에서 다시 거두는 설비입니다. 공기를 식혀 용매를 물방울처럼 맺히게 하고, 높은 탑에서 끓여 깨끗하게 만든 뒤 탱크에 모아 다시 씁니다.','회수와 증류 방식, 배기량은 확인(Dürr 자료), 겉모습과 자리는 추정입니다.');
}

/* row 7: stacks standing on the ground, tied to a wall where there is one. 5-10 m above the roof next to them */
function stack(x,z,r,h,tie){
  box('paint',x,0,z,r*2+.8,.5,r*2+.8,'#A9ADAA');cyl('metal',x,.5,z,r,h-.5,'#C9CDCF',{seg:12,open:true});
  for(const y of[h*.35,h*.7])cyl('metal',x,y,z,r+.05,.25,'#A3A9AC',{seg:12,open:true});
  cyl('paint',x,h-.6,z,r+.03,.6,'#5E6366',{seg:12,open:true});
  if(tie)for(const y of[5,10,15,19])box('metal',(x+tie)/2,y,z,Math.abs(x-tie)+.1,.15,.15,'#9AA0A4');
}
function buildChimneys(){
  const say='공장 안 배기를 지붕보다 높은 곳에서 내보내는 굴뚝입니다. 높이 올려야 배기가 건물 주변에 머물지 않고 멀리 흩어집니다.',gr='있다는 것은 확인(공개 배터리 공장 견학 영상), 자리와 개수는 추정입니다.';
  inZone('site',()=>{
    stack(-151.2,38,.7,22.5,-150.1);cyl('metal',-150.3,11.6,38,.62,.6,'#CDD1D4',{axis:'x',seg:12,open:true});
    stack(-151.2,62.5,.6,22,-150.1);box('metal',-150.3,8.8,62.5,.6,.7,1,'#AEB4B8');
    stack(-173.5,14,.5,22);
    stack(141,34,.8,20.5);
  });
  for(const [n,x,z,h] of [['굴뚝 (음극 코터 배기)',-151.2,38,22.5],['굴뚝 (전극동 배기)',-151.2,62.5,22],['굴뚝 (NMP 회수 옆)',-173.5,14,22],['굴뚝 (냉각탑 옆)',141,34,20.5]])fac(n,'site','main',[bx(x-1.2,x+1.2,0,h,z-1.2,z+1.2)],say,gr);
}

/* row 8: substation in the north-west corner of the site, next to the formation block */
function buildSubstation(){
  const S=SUB,cx=(S.x0+S.x1)/2;
  inZone('site',()=>{
    /* chain-link fence */
    const fz=(a,b,z)=>{const L=b-a;quad('fenceG',(a+b)/2,1.3,z,L,2.4,0,'#FFFFFF',[0,0,L/1.2,2]);for(let x=a;x<=b+.01;x+=3)box('metal',x,0,z,.08,2.6,.08,'#8E9497');};
    const fx=(a,b,x)=>{const L=b-a;quad('fenceG',x,1.3,(a+b)/2,L,2.4,Math.PI/2,'#FFFFFF',[0,0,L/1.2,2]);for(let z=a;z<=b+.01;z+=3)box('metal',x,0,z,.08,2.6,.08,'#8E9497');};
    fz(S.x0,cx-3,S.z1);fz(cx+3,S.x1,S.z1);fz(S.x0,S.x1,S.z0);fx(S.z0,S.z1,S.x0);fx(S.z0,S.z1,S.x1);
    /* three grey transformers, radiators on the long sides (texture), bushings and a conservator on top */
    for(const x of[-184,-175,-166]){const z=-108;
      box('paint',x,0,z,6.2,.4,4.4,'#A8ACA9');box('paint',x,.4,z,4.2,3.6,2.4,'#9EA4A7');box('paint',x,4,z,4.4,.15,2.6,'#8F9599');
      for(const s of[-1,1])box('rad',x,.6,z+s*1.6,3.8,3.2,.8,'#FFFFFF');
      for(const s of[-1,1])box('metal',x+2.3,.4,z+s*.9,.2,4.3,.2,'#8F9599');cyl('paint',x+.4,4.7,z-.9,.42,3.2,'#9EA4A7',{axis:'x',seg:12});
      for(const k of[-1,0,1]){cyl('paint',x-1+k*1,4.15,z+.5,.14,1.5,'#8A7E70',{seg:8});cyl('paint',x+1.2,4.15,z+.4+k*.5,.1,.7,'#8A7E70',{seg:8});}
    }
    /* steel gantry for the incoming line: two lattice columns and a beam */
    const lat=(x,z,h)=>{for(const a of[-.5,.5])for(const b of[-.5,.5])box('metal',x+a,0,z+b,.12,h,.12,'#A7ADB0');
      for(let y=0;y<h-.5;y+=2){bar('metal',[x-.5,y,z+.5],[x+.5,y+2,z+.5],.06,.06,'#A7ADB0');bar('metal',[x-.5,y,z-.5],[x+.5,y+2,z-.5],.06,.06,'#A7ADB0');}};
    lat(-188,-120,12);lat(-162,-120,12);
    for(const y of[11.4,12.2])box('metal',-175,y,-120,26.6,.14,.14,'#A7ADB0');for(let x=-187;x<-163;x+=2)bar('metal',[x,11.4,-120],[x+1,12.2,-120],.05,.05,'#A7ADB0');
    /* thin lattice pylon */
    const px=-188,pz=-127,H=24,leg=(a,b)=>bar('metal',[px+a*1.6,0,pz+b*1.6],[px+a*.45,H,pz+b*.45],.1,.1,'#9AA0A4');
    for(const a of[-1,1])for(const b of[-1,1])leg(a,b);
    for(let y=4;y<H;y+=4){const k=1.6-(1.15*y/H);for(const s of[-1,1]){box('metal',px,y,pz+s*k,2*k,.08,.08,'#9AA0A4');box('metal',px+s*k,y,pz,.08,.08,2*k,'#9AA0A4');}
      bar('metal',[px-k,y,pz+k],[px+k-.3,y+4,pz+k-.3],.05,.05,'#9AA0A4');bar('metal',[px-k,y,pz-k],[px+k-.3,y+4,pz-k+.3],.05,.05,'#9AA0A4');}
    for(const y of[17,20.5])box('metal',px,y,pz,7,.18,.18,'#9AA0A4');
    /* conductors: pylon arms to the gantry beam, gantry down to each transformer */
    for(const [ax,ay] of [[-3.3,17],[3.3,17],[-3.3,20.5]])rod('metal',[px+ax,ay-.4,pz],[-180+ax*1.2,11.4,-120],.025,'#3A3D40',4);
    for(const x of[-184,-175,-166])for(const k of[-1,0,1])rod('metal',[x-1+k,11.4,-120],[x-1+k,5.6,-107.5],.02,'#3A3D40',4);
  });
  for(const x of[-184,-175,-166])AO.push({zone:'site',x,z:-108,w:6.2,d:4.4,k:.8});
  fac('변전소','site','main',[bx(S.x0,S.x1,0,24.5,S.z0,S.z1)],'송전선의 아주 높은 전압을 공장에서 쓰는 전압으로 낮추는 곳입니다. 회색 변압기 옆면의 주름판이 열을 식힙니다. 이 공장은 평균 약 30MW를 쓴다고 추정합니다.','추정입니다. 필요 전력 약 30MW는 공개 자료(셀 1Wh당 에너지)로 계산한 값입니다.');
}

/* row 9: electrical rooms, grey panel rooms 4.6 m high, a warning triangle (no lettering) on each door */
function buildElecRooms(){
  const cx=(ER.x0+ER.x1)/2,dp=ER.x1-ER.x0;
  inZone('post',()=>{
    ER.rooms.forEach(([z0,z1],i)=>{const zc=(z0+z1)/2,L=z1-z0-.2,d=ER.doors[i];
      box('paint',cx,0,zc,dp,ER.h,L,'#B9BEC0');box('paint',cx,ER.h,zc,dp+.1,.12,L+.1,'#A6ABAD');
      for(let z=z0+1.5;z<z1-.5;z+=1.5)if(Math.abs(z-d)>.9)box('paint',ER.x0-.01,0,z,.02,ER.h,.04,'#A3A8AA');
      box('paint',ER.x0-.02,0,d,.06,2.32,1.3,'#878D90');box('paint',ER.x0-.05,0,d,.04,2.2,1.1,'#9DA3A6');box('paint',ER.x0-.08,.98,d+.38,.04,.14,.04,'#55595D');
      quad('sign',ER.x0-.09,2.68,d,.46,.42,-Math.PI/2,'#FFFFFF');
      box('paint',ER.x0-.03,3.1,d+2.2,.04,.8,1.4,'#8A9092');for(let k=0;k<4;k++)box('paint',ER.x0-.06,3.2+k*.18,d+2.2,.03,.05,1.3,'#6E7477');
    });
  });
  fac('전기실','post','main',[bx(ER.x0-.1,ER.x1,0,ER.h+.2,ER.runs[0][0],ER.runs[1][1])],'변전소에서 온 전기를 화성 충방전 기계와 다른 설비에 나눠 주는 배전반 방입니다. 문의 노란 삼각 표지는 감전 위험 표시입니다.','추정입니다.');
}

/* row 10: fire water tank at the far end of every formation aisle (the crane's travel end, away from in/out).
   Line 1's two stay with line 1; the 14 background ones follow the background switch */
function buildTanks(){
  const say='불이 난 트레이를 크레인이 물에 담가 끄는 곳입니다. 특허에 있는 방식이고, 실제 공장에 있는지는 추정입니다.',gr='방식은 확인(Daifuku US8807234B2, Murata US12338111B2 특허), 실제 설치는 추정입니다.';
  inZone('form',()=>{for(let k=0;k<NA;k++){const a=AL[k],x=a.x,z=a.t==='c'?WZ-3.95:-74.6,dim=k>1,c=dim?'#8C9294':'#7E888D';LAYER=dim?'bg':'main';TAG=0;
    box('paint',x,0,z,.9,1,1.2,dim?'#7E8486':'#566770');box('paint',x,.96,z,1,.06,1.3,dim?'#8E9395':'#6E7B82');box('paint',x,.84,z,.8,.02,1.1,dim?'#728088':'#3C6E88');
    if(!dim)hazard(x,.62,z+.62,.9,.12,.02);
    for(const s of[-1,1])box('metal',x+s*.52,0,z-.72,.08,2.5,.08,c);box('metal',x,2.42,z-.72,1.12,.1,.1,c);
    box('metal',x,1.22,z,.84,.05,1.1,dim?'#8E9395':'#9AA3A8');for(const s of[-1,1])rod('metal',[x+s*.36,1.27,z-.5],[x+s*.36,2.42,z-.7],.012,'#7E8487',4);
    fac('소화 수조 (통로 A'+String(a.n).padStart(2,'0')+')','form',dim?'bg':'main',[bx(x-.6,x+.6,0,2.6,z-.8,z+.7)],say,gr);
  }LAYER='main';});
}

/* row 11: line 1 rack faces get a transparent sprinkler overlay (the background faces have it in their texture, core.js) */
function buildSprinklerFaces(){
  /* tagged like the rack under it, so a selected rack keeps its red lines and the rest dim with everything else */
  const face=(x,z0,bays,tiers,side,D,tag)=>{const L=bays*RK.pz,H=tiers*RK.py;TAG=tag;quad('spr',x+side*(D/2+.045),RK.y0-.035+H/2,z0-L/2,L,H,side>0?Math.PI/2:-Math.PI/2,'#FFFFFF',[0,0,bays,tiers]);TAG=0;};
  const a0=AX(0),a1=AX(1);
  inZone('form',()=>{for(const s of[-1,1]){face(a0+s*2,RK.z0,9,20,-s,RK.Dc,13);face(a0+s*2,WZ,2,20,-s,RK.Dc,0);face(a1+s*1.4,RK.z0,60,20,-s,RK.Da,21);}});
  inZone('ware',()=>{for(const s of[-1,1])face(WHD+s*1.4,RK.z0,9,20,-s,RK.Da,24);});
}

/* row 12: shipping pack area on the empty east floor of the warehouse */
function pallet(x,z,load){box('paint',x,0,z,1.2,.15,1,'#2F5FA8');box('paint',x,.02,z,1.22,.06,.2,'#24497F');
  if(load==='wrap'){box('gloss',x,.15,z,1.1,1.05,.92,'#C4A57C');box('gloss',x,1.2,z,1.12,.02,.94,'#E6E2DA');}
  else if(load==='foam'){for(const a of[-.3,.3])for(const b of[-.22,.22])for(let k=0;k<3;k++)box('paint',x+a,.15+k*.38,z+b,.58,.37,.42,k%2?'#F3F4F4':'#E3E6E7');}}
function buildPacking(){
  inZone('ware',()=>{
    for(const z of[-32,-40]){box('paint',38.7,.84,z,1.4,.06,3.2,'#2F5FBF');for(const a of[-.6,.6])for(const b of[-1.5,1.5])box('metal',38.7+a,0,z+b,.06,.84,.06,'#BFC4C8');
      for(let k=0;k<4;k++)box('paint',38.6,.9+k*.12,z-.9,.6,.11,.4,k%2?'#F3F4F4':'#E3E6E7');
      for(let a=0;a<2;a++)for(let c=0;c<2;c++)box('paint',38.7,.9+c*.42,z+.6+a*.62,.58,.4,.58,c?'#B58A5C':'#A97D50');
      pallet(36.2,z,'foam');}
    for(const z of[-48,-50.4,-52.8])pallet(36.2,z,'foam');
    for(let a=0;a<3;a++)for(let b=0;b<2;b++)for(let c=0;c<3-a;c++)box('paint',40.6+b*.66,c*.5,-46+a*.66,.62,.48,.62,c%2?'#B58A5C':'#A97D50');
    const lanes=[[48.2,50.9,53.6],[48.2,50.9],[48.2,50.9,53.6]];LANES_Z.forEach((z,i)=>lanes[i].forEach(x=>pallet(x,z,'wrap')));
  });
  for(const z of LANES_Z)AO.push({zone:'ware',x:51,z,w:7.2,d:1.1,k:.5});
  fac('출하 포장','ware','main',[bx(PACK.x0,LANE_X1+.4,0,1.9,PACK.z0,PACK.z1)],'다 만든 셀을 흰 폼 트레이에 담고 상자에 넣어 팔레트에 쌓는 곳입니다. 비닐로 감은 팔레트가 문 앞 줄에서 트럭을 기다립니다.','흰 폼 트레이 더미는 확인(공개 배터리 공장 견학 영상), 배치는 추정입니다.');
  const dz=[-30,-46,-62];fac('도크 문','site','main',dz.map(z=>bx(59.8,61.9,0,3.9,z-2.1,z+2.1)),'트럭 뒷문을 건물 문에 딱 붙여 짐을 싣는 곳입니다. 검은 쿠션이 틈을 막고, 바닥 판이 트럭 바닥까지 다리를 놓습니다. 맨 앞 문은 데이터 설비 도크 1입니다.','도크 옆 트럭 줄은 확인(공개 배터리 공장 견학 영상), 문 모양은 추정입니다.');
}

/* row 14 (part): electrode raw material door, white bulk bags on blue pallets. The roll shutter hides when the south wall is low */
function buildRawYard(){
  const m=WALL_E_SOUTH;Object.assign(m.userData,{doorH:RAW.h+.15,doorLayer:'eraw'});
  inZone('elec',()=>{const x=RAW.x,z=81.13,W=RAW.w;
    box('paint',x,0,z+.02,W+.5,RAW.h+.3,.08,'#6E7477');box('paint',x,0,z+.06,W,RAW.h,.05,'#B9BEC0');for(let k=1;k<12;k++)box('paint',x,k*RAW.h/12,z+.09,W,.03,.02,'#9DA3A6');
    box('paint',x,RAW.h,z+.12,W+.3,.4,.4,'#8E9497');},'eraw');
  inZone('elec',()=>{
    for(const s of[-1,1])cyl('paint',RAW.x+s*2.6,0,81.75,.12,1.1,'#F2C400',{seg:8});
    for(const [x,z] of [[-125.4,83.1],[-124,83.1],[-122.6,83.1],[-125.4,84.6],[-124,84.6]]){box('paint',x,0,z,1.15,.14,1.15,'#2F5FA8');box('paint',x,.14,z,1,1.1,1,'#EEF0EF');
      for(const a of[-.38,.38])for(const b of[-.38,.38])box('paint',x+a,1.24,z+b,.06,.22,.06,'#E3E6E8');}
  });
  AO.push({zone:'site',x:-124,z:83.85,w:4.2,d:2.8,k:.6});
}

/* row 15: people (spec 3 stage 2 people table). Electrode and assembly keep their 16; these are the new ones */
function buildPeople2(){
  /* background assembly lines: one operator per line at a panel, same gown desaturated. Background switch hides them */
  inZone('asm',()=>{for(let i=1;i<LZ.length;i++){const z=LZ[i];person(13.2,z+2.6,0,{pal:PAL.gownBg});box('paint',13.2,0,z+1.75,.1,1.05,.1,'#8E9497');box('paint',13.2,1.05,z+1.75,.62,.42,.07,'#4A5054');}},'bg');
  /* formation: technicians only in the service walks behind the charge racks, never in a crane aisle */
  inZone('form',()=>{person(-144.5,-53,-Math.PI/2,{pal:PAL.suit,reach:1});person(-136.9,-50.5,Math.PI,{pal:PAL.suit});});
  /* final check and packing: blue workwear and cap */
  inZone('post',()=>{person(-35,-46,Math.PI,{pal:PAL.work,reach:1});person(-35,-58.3,Math.PI,{pal:PAL.work,reach:1});});
  inZone('ware',()=>{person(37.4,-32,-Math.PI/2,{pal:PAL.work,reach:1});person(58.4,-38,-Math.PI/2,{pal:PAL.dock});});
  inZone('site',()=>{person(62.3,-49.4,0,{pal:PAL.dock});});
}

/* row 14: yellow electric forklifts (orange is for cranes only), about 3 x 1.2 x 2.2 m, a seated driver in a vest */
kind('forklift',MAT.paint,()=>buildGeo(()=>{
  const Y='#F2C400',D='#2A2C2F',G='#3A3D40';
  box('x',0,.2,-.3,1.12,.8,1.9,Y);box('x',0,.2,-1.25,1.12,1,.5,'#E0B300');
  for(const [z,r] of [[.42,.3],[-1,.26]])for(const s of[-1,1])cyl('x',s*.5,r,z,r,.22,D,{axis:'x',seg:10});
  for(const sx of[-.5,.5])for(const z of[.45,-.8])box('x',sx,1,z,.06,1.15,.06,G);box('x',0,2.13,-.18,1.1,.06,1.35,G);
  box('x',0,1,-.6,.5,.12,.5,'#1E1F21');box('x',0,1.12,-.32,.36,.16,.5,'#3A4048');
  cyl('x',0,1.12,-.6,.17,.55,'#C6E23A',{seg:8});cyl('x',0,1.38,-.6,.172,.05,'#E3E6E8',{seg:8,open:true});ball('x',0,1.82,-.6,.11,'#C8A285');
  for(const s of[-1,1])rod('x',[s*.17,1.58,-.55],[s*.12,1.4,-.1],.045,'#4B5560',5);cyl('x',0,1.38,-.05,.15,.04,D,{seg:10});
  for(const s of[-1,1])box('x',s*.32,.1,.72,.09,2.3,.14,G);box('x',0,2.3,.72,.74,.08,.14,G);box('x',0,.6,.72,.74,.06,.12,G);
  box('x',0,.12,.84,.9,.75,.06,D);for(const s of[-1,1])box('x',s*.26,.1,1.35,.1,.05,1,'#55595D');
}));
kind('fkLoad',MAT.paint,()=>buildGeo(()=>{box('x',0,.15,1.35,1,.14,1.15,'#2F5FA8');box('x',0,.29,1.35,.95,.95,1.05,'#C4A57C');box('x',0,1.24,1.35,.97,.02,1.07,'#E6E2DA');}));
kind('fkBag',MAT.paint,()=>buildGeo(()=>{box('x',0,.15,1.35,1,.14,1.1,'#2F5FA8');box('x',0,.29,1.35,.95,1.05,.95,'#EEF0EF');for(const a of[-.36,.36])box('x',a,1.34,1.35,.06,.2,.06,'#E3E6E8');}));
const FORKS=[],FK_V=1.8;
function loopOf(pts){const cum=[0];for(let i=0;i<pts.length;i++){const a=pts[i],b=pts[(i+1)%pts.length];cum.push(cum[i]+Math.hypot(b[0]-a[0],b[1]-a[1]));}
  return {pts,cum,tot:cum[pts.length],stops:pts.map((p,i)=>p[2]?cum[i]:null).filter(v=>v!==null)};}
function loopPos(L,s,o){s=((s%L.tot)+L.tot)%L.tot;let i=0;while(i<L.pts.length-1&&s>=L.cum[i+1])i++;const a=L.pts[i],b=L.pts[(i+1)%L.pts.length],t=(s-L.cum[i])/(L.cum[i+1]-L.cum[i]);
  o.x=lerp(a[0],b[0],t);o.z=lerp(a[1],b[1],t);o.h=Math.atan2(b[0]-a[0],b[1]-a[1]);return o;}
function buildForklifts(){
  const D=loopOf(FK_DOCK),R=loopOf(FK_RAW);
  const add=(L,s,zone,load)=>FORKS.push({L,s,zone,wait:0,h:null,lk:load,iF:reg('forklift',0,0,0,1,1,1,{mode:'manual'}),iL:load?reg(load,0,0,0,1,1,1,{mode:'manual'}):null});
  add(D,4,'ware','fkLoad');add(D,4+D.tot/2,'ware',null);add(R,4,'elec','fkBag');
  for(let i=0;i<30;i++)forkStep(.5);
}
const _kp={x:0,z:0,h:0},_kq=new T.Quaternion(),_kv=new T.Vector3(),_ke=new T.Vector3(1,1,1),_km=new T.Matrix4();
function forkStep(dt){
  for(const f of FORKS){const L=f.L;
    if(f.wait>0)f.wait-=dt;
    else{const prev=f.s;let ns=prev+FK_V*dt;
      for(const st of L.stops){const t=Math.floor(prev/L.tot)*L.tot+st;if(prev<t&&ns>=t){ns=t+.001;f.wait=3;}}
      for(const g of FORKS){if(g===f||g.L!==L)continue;const d=((g.s-ns)%L.tot+L.tot)%L.tot;if(d<6){ns=prev;break;}}
      f.s=ns;}
    loopPos(L,f.s,_kp);if(f.h===null)f.h=_kp.h;let d=_kp.h-f.h;while(d>Math.PI)d-=6.2832;while(d<-Math.PI)d+=6.2832;f.h+=d*Math.min(1,dt*3);}
}
function forkDraw(){
  for(const f of FORKS){loopPos(f.L,f.s,_kp);const hide=ISO_SET&&!ISO_SET.has(f.zone);_kq.setFromAxisAngle(UP,f.h);_km.compose(_kv.set(_kp.x,hide?-99:0,_kp.z),_kq,_ke);
    KINDS.forklift.mesh.setMatrixAt(f.iF.i,_km);if(f.iL)KINDS[f.lk].mesh.setMatrixAt(f.iL.i,_km);}
}
/* link the door meshes to their walls (they show only while the wall stands higher than the door) */
function linkWallDoors(){for(const w of WALLS){const u=w.userData;if(u.doorLayer)u.doors=STATIC.filter(m=>m.userData.layer===u.doorLayer);}}
