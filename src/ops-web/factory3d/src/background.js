/* ---------- other lines as background (spec 3 "라인 1과 배경 라인").
   Desaturated and darker than line 1, no equipment code, outside the simulation. One model per kind, instanced.
   The single "배경 라인" switch hides all of it. ---------- */
const BGMAT=patch(new T.MeshStandardMaterial({vertexColors:true,roughness:.8,metalness:.04,envMapIntensity:.28}));
const BGK=[];
const BGC={body:'#A0A6A9',base:'#7E8487',top:'#B0B5B7',lamp:'#6E957E',conv:'#878D90',ss:'#A7ACAF'};
function bgKind(zone,geoFn,list,names,size){
  const g=buildGeo(geoFn),im=new T.InstancedMesh(g,BGMAT,list.length),m=new T.Matrix4();
  list.forEach((p,i)=>{m.makeRotationY(p[2]||0);m.setPosition(p[0],0,p[1]);im.setMatrixAt(i,m);
    if(size){const s=size(p);bgBox(names(i),zone,s[0],s[1],s[2],s[3],s[4]);AO.push({zone,x:(s[0]+s[1])/2,z:(s[2]+s[3])/2,w:s[1]-s[0],d:s[3]-s[2],k:.6,bg:true});}});
  im.castShadow=true;im.receiveShadow=true;im.frustumCulled=false;im.userData={zone,bg:true};scene.add(im);BGK.push(im);return im;
}
/* a machine as a desaturated box on a darker base, with one small lamp */
const bgLamp=(x,y,z)=>box('x',x,y,z,.12,.13,.12,BGC.lamp);
function bgUnit(x,z,L,W,H){box('x',x,0,z,L,.32,W,BGC.base);box('x',x,.32,z,L-.05,H-.32,W-.05,BGC.body);bgLamp(x+L/2-.45,H,z+W/2-.45);}

function buildBackground(){
  /* assembly: lines 2-8, each the line 1 set (stacking 4, Hi-pot 2, tab 2, packing 2, filling 4) on a covered conveyor out to the collector */
  bgKind('asm',()=>{
    for(const x of[-10,-3])for(const s of[-1,1])bgUnit(x,s*FLK,6,3,3);
    for(const x of[6,10])bgUnit(x,0,3,2,2.2);
    for(const x of[16.5,22])bgUnit(x,0,4,2.5,2.5);
    for(const s of[-1,1])bgUnit(33,s*FLK,12,3,2.8);
    for(const x of[48,60])for(const s of[-1,1])bgUnit(x,s*FLK,10,3,2.8);
    box('x',30,.3,0,89,.7,.9,BGC.conv);
  },LZ.slice(1).map(z=>[0,z]),i=>'조립 라인 '+(i+2),p=>[-14,74.5,p[1]-3.5,p[1]+3.5,3]);
  /* post-process: lines 2-8. West lane: degassing 3. East lane: OCV 2, final 2, grade split into three */
  bgKind('post',()=>{
    box('x',-1.8,.3,-25.25,.9,.7,37.5,BGC.conv);box('x',1.8,.3,-35.25,.9,.7,57.5,BGC.conv);
    for(const z of[-15,-26,-37])bgUnit(-1.8,z,3,8,2.8);
    for(const z of[-15,-24])bgUnit(1.8,z,3,5,3);
    for(const z of[-38,-50])bgUnit(1.8,z,3.4,8,3);
    for(const z of[-58,-61.5])box('x',2.95,.3,z,1.4,.7,.9,BGC.conv);
    box('x',1.8,1,-59.75,1.1,.5,5,BGC.top);bgLamp(1.8,1.5,-57.6);
  },PXL.slice(1).map(x=>[x,0]),i=>'후공정 라인 '+(i+2),p=>[p[0]-3.4,p[0]+3.6,-64,-6.5,3]);
  /* electrode: the extra machines for 8 lines. Coaters, presses and slitters stay 2 each (spec 3) */
  const mix=[11,29,47,56,65,74].map(z=>[-143,z]);
  bgKind('elec',()=>{
    for(const a of[-2.8,2.8])for(const b of[-2.8,2.8])box('x',a,0,b,.22,3.6,.22,BGC.base);
    box('x',0,3.6,0,6,.12,6,BGC.base);
    cyl('x',0,.4,0,2,3.2,BGC.ss,{seg:12});cyl('x',0,3.6,0,2,.7,BGC.ss,{seg:12,ratio:.35});
    box('x',0,4.3,0,1.2,.7,.9,BGC.top);bgLamp(2.6,3.72,-2.6);
  },mix,()=>'믹서 (다른 라인 몫)',p=>[p[0]-3,p[0]+3,p[1]-3,p[1]+3,6]);
  bgKind('elec',()=>{cyl('x',0,0,0,1.25,3.5,BGC.ss,{seg:12});cyl('x',0,3.5,0,1.25,.5,BGC.ss,{seg:12,ratio:.4});},
    mix.flatMap(p=>[[-134.5,p[1]],[-129.5,p[1]]]),()=>'슬러리 탱크 (다른 라인 몫)',p=>[p[0]-1.3,p[0]+1.3,p[1]-1.3,p[1]+1.3,4]);
  bgKind('elec',()=>{bgUnit(0,0,7.8,2.7,2.8);box('x',0,.6,1.36,7.2,1.8,.03,BGC.top);},
    [[-112,49],[-112,55.5],[-112,62],[-112,68.5],[-112,75],[-96,49]],()=>'진공 건조기 (다른 라인 몫)',p=>[p[0]-4,p[0]+4,p[1]-1.5,p[1]+1.5,3]);
  bgKind('elec',()=>{bgUnit(0,0,7.8,2.6,2.3);box('x',0,2.3,0,1.7,.32,1.4,BGC.top);},
    [[-38,10.5],[-38,16.5],[-38,22.5],[-38,28.5],[-38,34.5],[-38,40.5],[-47,10.5],[-47,28.5],[-29.8,10.5],[-29.8,22.5]],()=>'노칭 (다른 라인 몫)',p=>[p[0]-4,p[0]+4,p[1]-1.5,p[1]+1.5,2.7]);
}
