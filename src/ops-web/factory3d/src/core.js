/* ---------- core: renderer, materials, geometry batcher ---------- */
const REDUCED=matchMedia('(prefers-reduced-motion: reduce)').matches;
const $=id=>document.getElementById(id);
function fatal(t){const m=$('msg');m.textContent=t;m.hidden=false;document.body.classList.add('no3d');}
if(!window.THREE||!THREE.OrbitControls){fatal('3D 라이브러리를 불러오지 못했습니다. 뒤의 그림은 공장 배치입니다. 모든 업무는 2D 화면에서 됩니다.');window.__factoryFail='lib';return;}
const T=window.THREE;
T.ColorManagement.legacyMode=false;
const SMALL=Math.min(innerWidth,innerHeight)<560;
const stage=$('stage');
let renderer;
try{
  renderer=new T.WebGLRenderer({antialias:true,powerPreference:'high-performance',preserveDrawingBuffer:false});
}catch(e){fatal('이 기기에서는 3D를 켤 수 없습니다. 뒤의 그림은 공장 배치입니다. 모든 업무는 2D 화면에서 됩니다.');window.__factoryFail='webgl';return;}
renderer.setPixelRatio(Math.min(devicePixelRatio||1,SMALL?1.6:2));
renderer.outputEncoding=T.sRGBEncoding;
renderer.toneMapping=T.ACESFilmicToneMapping;
renderer.toneMappingExposure=.86;
renderer.shadowMap.enabled=true;
renderer.shadowMap.type=T.PCFSoftShadowMap;
renderer.shadowMap.autoUpdate=false;
renderer.info.autoReset=true;
renderer.domElement.setAttribute('aria-label','공장 3D 화면. 끌어서 돌리고, 두 손가락이나 휠로 확대합니다. 공정 띠로도 같은 설비를 고를 수 있습니다.');
renderer.domElement.setAttribute('role','img');
renderer.domElement.tabIndex=-1;
stage.insertBefore(renderer.domElement,stage.firstChild);

const scene=new T.Scene();
const SKY=new T.Color('#8F9391');
scene.background=SKY;
scene.fog=new T.Fog(SKY.getHex(),900,2400);
const camera=new T.PerspectiveCamera(28,innerWidth/innerHeight,.4,3200);

/* seeded random */
let _seed=20261108;
const rnd=()=>{_seed=(_seed*1664525+1013904223)>>>0;return _seed/4294967296;};
const lerp=(a,b,t)=>a+(b-a)*t;
const clamp=(v,a,b)=>Math.min(b,Math.max(a,v));
const smooth=t=>{t=clamp(t,0,1);return t*t*(3-2*t);};

/* canvas texture helper */
function canvasTex(w,h,draw,o={}){
  const c=document.createElement('canvas');c.width=w;c.height=h;const g=c.getContext('2d');draw(g,w,h);
  const t=new T.CanvasTexture(c);
  t.encoding=o.linear?T.LinearEncoding:T.sRGBEncoding;
  t.wrapS=t.wrapT=o.clamp?T.ClampToEdgeWrapping:T.RepeatWrapping;
  t.anisotropy=Math.min(8,renderer.capabilities.getMaxAnisotropy());
  return t;
}
const noise=(g,w,h,a,n)=>{for(let i=0;i<n;i++){const v=rnd()>.5?255:0;g.fillStyle=`rgba(${v},${v},${v},${a*rnd()})`;g.fillRect(rnd()*w,rnd()*h,1+rnd()*2,1+rnd()*2);}};

/* textures */
const TX={};
TX.wall=canvasTex(512,128,(g,w,h)=>{g.fillStyle='#EEF0EF';g.fillRect(0,0,w,h);for(let i=0;i<=10;i++){g.fillStyle='#D3D7D7';g.fillRect(i*w/10,0,2,h);}g.fillStyle='#E1E4E4';g.fillRect(0,h*.9,w,h*.1);noise(g,w,h,.02,600);});
TX.tray=canvasTex(128,128,(g,w,h)=>{g.fillStyle='#17181A';g.fillRect(0,0,w,h);
  /* top half: 24 pouch cells standing in the tray */
  g.fillStyle='#232528';g.fillRect(2,2,w-4,60);for(let i=0;i<24;i++){g.fillStyle=i%2?'#C3C7CB':'#AEB3B8';g.fillRect(5+i*5,6,3.2,52);}
  /* bottom half: tray wall under the cell row */
  for(let i=0;i<24;i++){g.fillStyle=i%2?'#AEB3B8':'#9EA3A8';g.fillRect(i*5.33,66,3.6,22);}g.fillStyle='#1B1C1F';g.fillRect(0,88,w,40);g.fillStyle='#2D2F33';g.fillRect(0,92,w,3);});
/* background rack faces, drawn instead of per-slot geometry. One tile = one bay (0.75 m) x one tier (0.5 m), seen from the crane aisle */
TX.bgFace=canvasTex(128,128,(g,w,h)=>{g.fillStyle='#3A3E41';g.fillRect(0,0,w,h);
  /* tray front sitting on the step beam: cell tops above, tray wall below */
  const ty=h-Math.round(.325/.5*h),tb=h-Math.round(.055/.5*h),tm=Math.round((ty+tb)/2);
  g.fillStyle='#202124';g.fillRect(11,ty,w-22,tb-ty);
  for(let i=0;i<20;i++){g.fillStyle=i%2?'#A6ABAE':'#94999C';g.fillRect(13+i*5.1,ty+1,3.4,tm-ty);}
  g.fillStyle='#8F9497';g.fillRect(0,h-23,w,23);g.fillStyle='#A3A8AB';g.fillRect(0,h-23,w,3);g.fillStyle='#71767A';g.fillRect(0,h-4,w,4);
  g.fillStyle='#868B8E';g.fillRect(0,0,5,h);g.fillRect(w-5,0,5,h);
  sprinklerTile(g,w,h);});
/* in-rack sprinkler drawn on the bay face, not as geometry (spec 3 stage 2 row 11; Reliable full-scale test, FM 7-112 summary):
   a thin red branch line under every tier, one pendant head per bay (0.75 m apart, inside the 0.6-1.5 m rule), a light vertical barrier plate at the bay edge */
function sprinklerTile(g,w,h,plate){
  g.fillStyle=plate||'rgba(176,182,184,.9)';g.fillRect(5,0,2,h);
  g.fillStyle='#A8322B';g.fillRect(0,6,w,3);
  g.fillStyle='#B83A30';g.fillRect(w/2-2.5,9,5,3);g.fillStyle='#8E7A3A';g.fillRect(w/2-1.5,12,3,2);
}
TX.spr=canvasTex(128,128,(g,w,h)=>{g.clearRect(0,0,w,h);sprinklerTile(g,w,h,'rgba(112,120,122,.9)');});
/* background charge rack face: one cell (0.75 m x 1.4 m) seen from the crane aisle: probe box, red and black cables behind, tray at the bottom */
TX.bgFaceC=canvasTex(64,128,(g,w,h)=>{g.fillStyle='#2E3134';g.fillRect(0,0,w,h);
  for(let i=0;i<9;i++){g.fillStyle=i%3===2?'#1C1D1F':'#7A2A2C';g.fillRect(6+i*6,4,2.4,h-30);}
  g.fillStyle='#8D9294';g.fillRect(10,h-62,44,30);g.fillStyle='#6E7376';g.fillRect(10,h-36,44,4);
  g.fillStyle='#1F2022';g.fillRect(8,h-24,48,14);g.fillStyle='#9A9FA2';g.fillRect(10,h-23,44,6);
  g.fillStyle='#868B8E';g.fillRect(0,h-8,w,8);g.fillRect(0,0,3,h);g.fillRect(w-3,0,3,h);});
/* power cabinet front: 4 cells across, 7 tiers up, a 0.7 m plinth. Louvres, a label and a three-lamp row per cell */
TX.cab=canvasTex(256,1024,(g,w,h)=>{g.fillStyle='#BEC2C3';g.fillRect(0,0,w,h);
  const plinth=Math.round(h*.7/10.5),th=(h-plinth)/7,cw=w/4;
  g.fillStyle='#A9AEAF';g.fillRect(0,h-plinth,w,plinth);
  for(let t=0;t<7;t++)for(let c=0;c<4;c++){const x=c*cw,y=t*th;
    g.fillStyle='#8F9496';g.fillRect(x,y,2.5,th);g.fillRect(x,y+th-2.5,cw,2.5);
    for(let k=0;k<8;k++){g.fillStyle='#959A9C';g.fillRect(x+10,y+th*.45+k*8,cw-20,3);}
    g.fillStyle='#E9EBEB';g.fillRect(x+10,y+12,26,11);
    ['#3C9A5C','#B88A28','#A83A30'].forEach((col,i)=>{g.fillStyle='#55595B';g.fillRect(x+cw-38+i*9,y+12,7,7);g.fillStyle=col;g.fillRect(x+cw-37+i*9,y+13,5,5);});}
});
/* red and black cable bundles hanging behind the charge cells (KENGIC 0:57, 1:17) */
TX.cable=canvasTex(64,128,(g,w,h)=>{g.fillStyle='#232427';g.fillRect(0,0,w,h);
  for(let i=0;i<16;i++){const x=2+i*3.9+rnd()*1.2;g.strokeStyle=i%4===3?'#121315':'#A82A2E';g.lineWidth=2.2;g.beginPath();g.moveTo(x,0);g.bezierCurveTo(x+2,h*.3,x-2,h*.7,x,h);g.stroke();}
  g.fillStyle='rgba(0,0,0,.35)';g.fillRect(0,h*.48,w,4);});
/* row end: 2.04 m wide x one tier; the slot sits on the aisle side (right edge, u=1) */
TX.bgEnd=canvasTex(256,64,(g,w,h)=>{g.fillStyle='#4C5154';g.fillRect(0,0,w,h);
  const px=w/2.04,ty=h-Math.round(.325/.5*h),tb=h-Math.round(.055/.5*h),tm=Math.round((ty+tb)/2),x0=w-.57*px,tw=.42*px;
  g.fillStyle='#3E4245';g.fillRect(w*.42,0,w*.58,h);
  g.fillStyle='#202124';g.fillRect(x0,ty,tw,tb-ty);g.fillStyle='#A9AEB1';g.fillRect(x0+2,ty+1,tw-4,tm-ty);
  g.fillStyle='#8F9497';g.fillRect(0,h-9,w,9);g.fillStyle='#A3A8AB';g.fillRect(0,h-9,w,2);g.fillStyle='#64696C';g.fillRect(w*.42,0,4,h);});
TX.hatch=canvasTex(64,64,(g,w,h)=>{g.fillStyle='#E0261A';g.fillRect(0,0,w,h);g.strokeStyle='#FFD9D2';g.lineWidth=4.5;
  for(let i=-64;i<128;i+=30){g.beginPath();g.moveTo(i,h);g.lineTo(i+h,0);g.stroke();}});
TX.fence=canvasTex(64,64,(g,w,h)=>{g.clearRect(0,0,w,h);g.strokeStyle='#E7BC00';g.lineWidth=3;for(let i=0;i<=64;i+=16){g.beginPath();g.moveTo(i,0);g.lineTo(i,h);g.moveTo(0,i);g.lineTo(w,i);g.stroke();}});
TX.ladder=canvasTex(32,64,(g,w,h)=>{g.clearRect(0,0,w,h);g.fillStyle='#AEB4B8';g.fillRect(0,0,w,14);});
TX.grate=canvasTex(64,64,(g,w,h)=>{g.clearRect(0,0,w,h);g.strokeStyle='#8B9296';g.lineWidth=4;for(let i=0;i<=64;i+=12){g.beginPath();g.moveTo(i,0);g.lineTo(i,h);g.stroke();}g.lineWidth=2;for(let i=0;i<=64;i+=24){g.beginPath();g.moveTo(0,i);g.lineTo(w,i);g.stroke();}});
TX.screen=canvasTex(512,256,(g,w,h)=>{
  const s=(x,y,bg,fn)=>{g.fillStyle=bg;g.fillRect(x,y,256,128);fn(x,y);};
  s(0,0,'#0E2A47',(x,y)=>{g.fillStyle='#2F7FD1';g.fillRect(x+10,y+10,236,18);for(let i=0;i<5;i++){g.fillStyle='#4CC38A';g.fillRect(x+12+i*48,y+40,38,66-i*7);}});
  s(256,0,'#F2F5F7',(x,y)=>{g.fillStyle='#16324F';g.fillRect(x,y,256,16);g.fillStyle='#31B36E';for(let i=0;i<4;i++)g.fillRect(x+14+i*60,y+30,48,84);});
  s(0,128,'#10191F',(x,y)=>{g.strokeStyle='#58D68D';g.lineWidth=3;g.beginPath();for(let i=0;i<24;i++){g.lineTo(x+8+i*10,y+90-40*Math.sin(i*.5)*Math.exp(-i*.04));}g.stroke();});
  s(256,128,'#F4F6F7',(x,y)=>{for(let i=0;i<6;i++){g.fillStyle=i%2?'#D5DBE0':'#E8ECEF';g.fillRect(x+8,y+8+i*19,240,18);g.fillStyle='#2F7FD1';g.fillRect(x+12,y+11+i*19,60,12);}});
});

const webTex=(edge)=>canvasTex(256,128,(g,w,h)=>{
  g.fillStyle='#232427';g.fillRect(0,0,w,h);
  for(let i=0;i<7;i++){g.fillStyle=`rgba(255,255,255,${.018+.03*rnd()})`;g.fillRect(rnd()*w,0,3+rnd()*12,h);}
  g.fillStyle='rgba(255,255,255,.07)';g.fillRect(40,0,10,h);
  g.fillStyle=edge;g.fillRect(0,0,w,11);g.fillRect(0,h-11,w,11);
},{});
TX.webA=webTex('#C97B5A');  /* anode: copper foil edge */
TX.webC=webTex('#C9CDD1');  /* cathode: aluminium foil edge */
const HIQ=!SMALL;

/* environment for metal reflections */
function buildEnv(){
  const s=new T.Scene();s.background=new T.Color('#9EA6AB');
  const add=(x,y,z,w,h,d,c,e=1)=>{const m=new T.Mesh(new T.BoxGeometry(w,h,d),new T.MeshBasicMaterial({color:new T.Color(c).multiplyScalar(e)}));m.position.set(x,y,z);s.add(m);};
  add(0,-6,0,40,1,40,'#6E7477');add(0,14,0,40,1,40,'#B8BEC2');add(0,4,-20,40,20,1,'#D6DADC');add(0,4,20,40,20,1,'#7A8084');add(-20,4,0,1,20,40,'#BFC4C7');add(20,4,0,1,20,40,'#90969A');
  for(let i=-3;i<=3;i++)add(i*5,13,0,1,.4,34,'#FFFFFF',3.4);
  add(0,4,-19,30,1,1,'#FFFFFF',3.5);add(-19,6,0,1,1.2,26,'#FFFFFF',3);
  const p=new T.PMREMGenerator(renderer);const rt=p.fromScene(s,.03);p.dispose();return rt.texture;
}
scene.environment=buildEnv();

/* lights */
const sun=new T.DirectionalLight('#FFF6EA',.8);
sun.position.set(-165,300,135);sun.target.position.set(-5,0,-5);
sun.castShadow=true;sun.shadow.mapSize.set(SMALL?2048:4096,SMALL?2048:4096);
Object.assign(sun.shadow.camera,{left:-260,right:260,top:200,bottom:-190,near:80,far:680});
sun.shadow.bias=-.00035;sun.shadow.normalBias=.08;sun.shadow.radius=2.2;
scene.add(sun,sun.target);
scene.add(new T.HemisphereLight('#F4F8FF','#A4A9A7',.22));

/* selection uniforms shared by every patched material */
const U={uSel:{value:-1},uDim:{value:0},uDimC:{value:new T.Color(.42,.45,.47)},uDimK:{value:.62}};
function patch(mat){
  mat.onBeforeCompile=s=>{
    s.uniforms.uSel=U.uSel;s.uniforms.uDim=U.uDim;s.uniforms.uDimC=U.uDimC;s.uniforms.uDimK=U.uDimK;
    s.vertexShader='attribute float aTag;\nvarying float vTag;\n'+s.vertexShader.replace('#include <begin_vertex>','#include <begin_vertex>\n vTag=aTag;');
    s.fragmentShader='uniform float uSel;uniform float uDim;uniform vec3 uDimC;uniform float uDimK;varying float vTag;\n'+s.fragmentShader.replace('#include <color_fragment>',
`#include <color_fragment>
if(uDim>.001){float hit=1.-step(.5,abs(vTag-uSel));float gy=dot(diffuseColor.rgb,vec3(.3,.59,.11));vec3 dv=mix(vec3(gy),uDimC,uDimK);diffuseColor.rgb=mix(mix(diffuseColor.rgb,dv,uDim),diffuseColor.rgb,hit);}`);
  };
  mat.customProgramCacheKey=()=>'pl-patch';
  return mat;
}
const std=o=>patch(new T.MeshStandardMaterial(o));
const MAT={
  paint:std({vertexColors:true,roughness:.66,metalness:.02,envMapIntensity:.36}),
  gloss:std({vertexColors:true,roughness:.34,metalness:.02,envMapIntensity:.42}),
  metal:std({vertexColors:true,roughness:.42,metalness:.82,envMapIntensity:1.1}),
  ss:std({vertexColors:true,roughness:.2,metalness:1,envMapIntensity:1.25}),
  chrome:std({vertexColors:true,roughness:.06,metalness:1,envMapIntensity:1.5}),
  rubber:std({vertexColors:true,roughness:.85,metalness:0,envMapIntensity:.4}),
  glass:std({vertexColors:true,roughness:.08,metalness:.15,transparent:true,opacity:.24,depthWrite:false,side:T.DoubleSide,envMapIntensity:1.6}),
  glow:patch(new T.MeshBasicMaterial({vertexColors:true,toneMapped:false})),
  screen:patch(new T.MeshBasicMaterial({vertexColors:true,map:TX.screen,toneMapped:false})),
  fence:std({vertexColors:true,map:TX.fence,alphaTest:.45,side:T.DoubleSide,roughness:.6}),
  ladder:std({vertexColors:true,map:TX.ladder,alphaTest:.5,side:T.DoubleSide,roughness:.5,metalness:.6}),
  grate:std({vertexColors:true,map:TX.grate,alphaTest:.4,side:T.DoubleSide,roughness:.6,metalness:.4}),
  shell:std({vertexColors:true,roughness:.5,metalness:.02,envMapIntensity:.5}),
  wall:std({map:TX.wall,roughness:.7,metalness:0,envMapIntensity:.5}),
  cable:std({vertexColors:true,map:TX.cable,roughness:.7,metalness:.05})
};

/* batcher */
const nm=new T.Matrix3();
class Batch{
  constructor(){this.cap=2048;this.pos=new Float32Array(this.cap*3);this.nor=new Float32Array(this.cap*3);this.col=new Float32Array(this.cap*3);this.uvs=new Float32Array(this.cap*2);this.tag=new Float32Array(this.cap);this.idx=[];this.n=0;}
  grow(need){if(this.n+need<=this.cap)return;while(this.n+need>this.cap)this.cap*=2;
    for(const [k,s] of [['pos',3],['nor',3],['col',3],['uvs',2],['tag',1]]){const a=new Float32Array(this.cap*s);a.set(this[k]);this[k]=a;}}
  add(g,m,c,tag,uv){
    const P=g.attributes.position.array,N=g.attributes.normal.array,V=g.attributes.uv.array,I=g.index.array,cnt=P.length/3;
    this.grow(cnt);const e=m.elements;nm.getNormalMatrix(m);const ne=nm.elements;const b=this.n;
    let p=b*3,q=b*2;const pos=this.pos,nor=this.nor,col=this.col,uvs=this.uvs,tg=this.tag;
    for(let i=0;i<cnt;i++){
      const x=P[i*3],y=P[i*3+1],z=P[i*3+2],nx=N[i*3],ny=N[i*3+1],nz=N[i*3+2];
      pos[p]=e[0]*x+e[4]*y+e[8]*z+e[12];pos[p+1]=e[1]*x+e[5]*y+e[9]*z+e[13];pos[p+2]=e[2]*x+e[6]*y+e[10]*z+e[14];
      let ax=ne[0]*nx+ne[3]*ny+ne[6]*nz,ay=ne[1]*nx+ne[4]*ny+ne[7]*nz,az=ne[2]*nx+ne[5]*ny+ne[8]*nz;const l=1/Math.hypot(ax,ay,az);
      nor[p]=ax*l;nor[p+1]=ay*l;nor[p+2]=az*l;col[p]=c.r;col[p+1]=c.g;col[p+2]=c.b;
      if(uv){uvs[q]=uv[0]+V[i*2]*uv[2];uvs[q+1]=uv[1]+V[i*2+1]*uv[3];}else{uvs[q]=V[i*2];uvs[q+1]=V[i*2+1];}
      tg[b+i]=tag;p+=3;q+=2;
    }
    const idx=this.idx;for(let i=0;i<I.length;i++)idx.push(I[i]+b);
    this.n+=cnt;
  }
  geometry(){
    const g=new T.BufferGeometry(),n=this.n;
    g.setAttribute('position',new T.BufferAttribute(this.pos.subarray(0,n*3),3));
    g.setAttribute('normal',new T.BufferAttribute(this.nor.subarray(0,n*3),3));
    g.setAttribute('color',new T.BufferAttribute(this.col.subarray(0,n*3),3));
    g.setAttribute('uv',new T.BufferAttribute(this.uvs.subarray(0,n*2),2));
    g.setAttribute('aTag',new T.BufferAttribute(this.tag.subarray(0,n),1));
    g.setIndex(new T.BufferAttribute(new Uint32Array(this.idx),1));
    return g;
  }
}

/* builder state */
let ZONE='site',LAYER='main',TAG=0,FORCE=null,M=new T.Matrix4();
const GROUPS=new Map(),_stack=[];
const cur=mat=>{if(FORCE)return FORCE;const k=ZONE+'|'+LAYER+'|'+mat;let b=GROUPS.get(k);if(!b){b=new Batch();b.zone=ZONE;b.layer=LAYER;b.mat=mat;GROUPS.set(k,b);}return b;};
const _cc={};const C=h=>_cc[h]||(_cc[h]=new T.Color(h));
const tM=new T.Matrix4(),tQ=new T.Quaternion(),tV=new T.Vector3(),tS=new T.Vector3(),UP=new T.Vector3(0,1,0);
function at(x,y,z,ry,fn){_stack.push(M);const m=new T.Matrix4().makeRotationY(ry||0);m.setPosition(x,y,z);M=M.clone().multiply(m);fn();M=_stack.pop();}
function inZone(z,fn,layer){const a=ZONE,b=LAYER;ZONE=z;if(layer)LAYER=layer;fn();ZONE=a;LAYER=b;}

const G={box:new T.BoxGeometry(1,1,1).translate(0,.5,0),plane:new T.PlaneGeometry(1,1),flat:new T.PlaneGeometry(1,1).rotateX(-Math.PI/2)};
const _gc={};
function gCyl(seg,ratio,axis,open){const k=seg+'|'+ratio+'|'+axis+'|'+open;if(_gc[k])return _gc[k];
  const g=new T.CylinderGeometry(ratio,1,1,seg,1,open);g.translate(0,.5,0);
  if(axis==='x')g.rotateZ(-Math.PI/2);else if(axis==='z')g.rotateX(Math.PI/2);return _gc[k]=g;}
G.dome=new T.SphereGeometry(1,20,6,0,Math.PI*2,0,Math.PI/2);
G.ball=new T.SphereGeometry(1,10,6);

function box(mat,x,y,z,w,h,d,c,ry){tM.makeScale(w,h,d);if(ry){tQ.setFromAxisAngle(UP,ry);tM.compose(tV.set(x,y,z),tQ,tS.set(w,h,d));}else tM.setPosition(x,y,z);tM.premultiply(M);cur(mat).add(G.box,tM,C(c),TAG);}
function cyl(mat,x,y,z,r,len,c,o={}){const a=o.axis||'y',g=gCyl(o.seg||16,o.ratio===undefined?1:o.ratio,a,!!o.open);
  if(a==='y')tM.makeScale(r,len,r).setPosition(x,y,z);else if(a==='x')tM.makeScale(len,r,r).setPosition(x-len/2,y,z);else tM.makeScale(r,r,len).setPosition(x,y,z-len/2);
  tM.premultiply(M);cur(mat).add(g,tM,C(c),TAG);}
function dome(mat,x,y,z,r,h,c){tM.makeScale(r,h,r).setPosition(x,y,z).premultiply(M);cur(mat).add(G.dome,tM,C(c),TAG);}
function ball(mat,x,y,z,r,c){tM.makeScale(r,r,r).setPosition(x,y,z).premultiply(M);cur(mat).add(G.ball,tM,C(c),TAG);}
function bar(mat,a,b,w,d,c,round){tV.set(b[0]-a[0],b[1]-a[1],b[2]-a[2]);const l=tV.length();tV.normalize();tQ.setFromUnitVectors(UP,tV);
  tM.compose(new T.Vector3(a[0],a[1],a[2]),tQ,tS.set(w,l,d)).premultiply(M);cur(mat).add(round?gCyl(round,1,'y',true):G.box,tM,C(c),TAG);}
const rod=(mat,a,b,r,c,seg=8)=>bar(mat,a,b,r,r,c,seg);
function pipe(mat,pts,r,c,seg=8){for(let i=0;i+1<pts.length;i++){rod(mat,pts[i],pts[i+1],r,c,seg);if(i>0&&r>.05)ball(mat,pts[i][0],pts[i][1],pts[i][2],r*1.02,c);}}
/* vertical quad facing +z in local frame; ry turns it */
function quad(mat,x,y,z,w,h,ry,c,uv){tQ.setFromAxisAngle(UP,ry||0);tM.compose(tV.set(x,y,z),tQ,tS.set(w,h,1)).premultiply(M);cur(mat).add(G.plane,tM,C(c||'#FFFFFF'),TAG,uv);}
function flat(mat,x,y,z,w,d,c,uv){tM.makeScale(w,1,d).setPosition(x,y,z).premultiply(M);cur(mat).add(G.flat,tM,C(c||'#FFFFFF'),TAG,uv);}
function buildGeo(fn){const f=FORCE,m=M,t=TAG;FORCE=new Batch();M=new T.Matrix4();TAG=0;fn();const g=FORCE.geometry();FORCE=f;M=m;TAG=t;return g;}

/* equipment registry */
const EQ=[],AO=[];
let UNIT_ID=null;
function unit(id,p,zone,cx,cz,w,h,d,ry,fn,o={}){
  const a=ZONE,b=TAG,u=UNIT_ID;ZONE=zone;TAG=p;UNIT_ID=id;at(cx,o.y||0,cz,ry||0,fn);ZONE=a;TAG=b;UNIT_ID=u;
  const e={id,p,zone,box:new T.Box3(new T.Vector3(cx-w/2,o.y||0,cz-d/2),new T.Vector3(cx+w/2,(o.y||0)+h,cz+d/2)),view:o.view||null};
  EQ.push(e);if(!o.noAO)AO.push({zone,x:cx,z:cz,w,d});return e;
}

/* small shared parts */
function hmi(x,y,z,ry,n=0){const c=n%4;at(x,y,z,ry,()=>{box('metal',0,0,0,.1,1.05,.1,'#BFC4C8');box('paint',0,1.05,0,.62,.42,.07,'#23282C');
  quad('screen',0,1.26,.04,.54,.34,0,'#FFFFFF',[c%2*.5,(c>1?0:.5),.5,.5]);});}
const BEACONS=[];
function beacon(x,y,z,state){
  box('metal',x,y,z,.035,.34,.035,'#B9BEC2');
  const cs=['#5A1612','#6A4A0C','#124A2A'];
  for(let i=0;i<3;i++)cyl('gloss',x,y+.34+i*.07,z,.055,.066,cs[i],{seg:10});
  const w=new T.Vector3(x,y+.34,z).applyMatrix4(M);BEACONS.push({w,state:state||'run',unit:UNIT_ID});
}
function rail(pts,h=1.1,step=1.4,col='#F0C419'){
  for(let i=0;i+1<pts.length;i++){const a=pts[i],b=pts[i+1],L=Math.hypot(b[0]-a[0],b[2]-a[2]),n=Math.max(1,Math.round(L/step));
    for(let k=0;k<=n;k++){const t=k/n,x=lerp(a[0],b[0],t),y=lerp(a[1],b[1],t),z=lerp(a[2],b[2],t);rod('paint',[x,y,z],[x,y+h,z],.022,col,6);}
    rod('paint',[a[0],a[1]+h,a[2]],[b[0],b[1]+h,b[2]],.02,col,6);rod('paint',[a[0],a[1]+h*.52,a[2]],[b[0],b[1]+h*.52,b[2]],.016,col,6);}
}
function stairs(x,z,ry,rise,width=.9,col='#F0C419'){at(x,0,z,ry,()=>{
  const n=Math.round(rise/.2),run=n*.24;for(let i=0;i<n;i++)box('metal',i*.24+.12,(i+1)*.2-.03,0,.24,.03,width,'#B6BBBF');
  for(const s of[-1,1]){bar('paint',[0,0,s*width/2],[run,rise,s*width/2],.05,.14,col);rod('paint',[0,1,s*width/2],[run,rise+1,s*width/2],.022,col,6);
    for(let k=0;k<=3;k++){const t=k/3;rod('paint',[run*t,rise*t,s*width/2],[run*t,rise*t+1,s*width/2],.02,col,6);}}
});}
function hazard(x,y,z,w,h,d){const n=Math.max(2,Math.round(Math.max(w,d)/.3));for(let i=0;i<n;i++){const t=(i+.5)/n-.5;box('paint',x+(w>d?t*w:0),y,z+(d>w?t*d:0),w>d?w/n:w,h,d>w?d/n:d,i%2?'#F1C40F':'#1E1F21');}}
/* outfits per zone (spec 3 stage 2 people table). Default = white gown, blue booties and gloves (electrode, assembly) */
const PAL={
  gown:{w:'#F1F3F4',s:'#E4E7E9',b:'#2C67C9'},
  /* formation service walk: white suit with hood, grey booties */
  suit:{w:'#F1F3F4',s:'#E4E7E9',b:'#B4BABE',g:'#D5D9DC'},
  /* background line operator: the same gown, desaturated */
  gownBg:{w:'#B7BCBE',s:'#ADB2B4',b:'#7F8A96',f:'#5A6064'},
  /* final check and packing: blue workwear and cap */
  work:{w:'#3E6FA8',s:'#2F527E',b:'#2A2C2F',g:'#C8A285',h:'#C8A285',f:null,cap:'#2A4C82'},
  /* dock: dark workwear with a high-visibility vest (as in public tour footage) */
  dock:{w:'#4B5560',s:'#3A4048',b:'#26282B',g:'#C8A285',h:'#C8A285',f:null,cap:'#2E2A26',vest:'#C6E23A'}
};
function person(x,z,ry,o={}){
  const P=o.pal||PAL.gown,w=P.w,s=P.s,b=P.b;
  const a=o.y||0;at(x,a,z,ry,()=>{
    for(const q of[-1,1]){cyl('paint',q*.095,.09,0,.078,.72,s,{seg:8,ratio:1.18});box('paint',q*.095,0,.03,.12,.09,.26,b);}
    cyl('paint',0,.76,0,.165,.62,w,{seg:10,ratio:1.12});dome('paint',0,1.38,0,.185,.1,w);
    if(P.vest){cyl('paint',0,.95,0,.177,.4,P.vest,{seg:10,ratio:1.07});cyl('paint',0,1.05,0,.182,.05,'#E3E6E8',{seg:10,open:true});}
    const reach=o.reach?-.55:-.05;for(const q of[-1,1]){const dz=q===1?reach:-.03;rod('paint',[q*.2,1.36,0],[q*.25,1.0,dz*.5],.055,w,6);rod('paint',[q*.25,1.0,dz*.5],[q*.2,.84+(o.reach?.3:0),dz],.048,w,6);ball('paint',q*.2,.82+(o.reach?.3:0),dz,.05,P.g||b);}
    ball('paint',0,1.58,0,.115,P.h||w);if(P.f!==null)quad('paint',0,1.59,-.105,.13,.075,Math.PI,P.f||'#23292E');
    if(P.cap){dome('paint',0,1.6,0,.122,.09,P.cap);if(!P.vest)box('paint',0,1.6,-.13,.2,.02,.1,P.cap);}
  });
}
