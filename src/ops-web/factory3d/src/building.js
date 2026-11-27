/* ---------- building shell ---------- */
const W=window.__PL.W,zr=k=>({x0:W[k][0],x1:W[k][1],z0:W[k][2],z1:W[k][3],h:W[k][4]});
const WALLS=[];let WALL_E_SOUTH=null;
const wmat=MAT.wall;
/* fire walls: grey concrete, 0.3 m (spec 3) */
const fwMat=std({color:'#B9BBB6',emissive:'#5E605C',roughness:.9,metalness:0,envMapIntensity:.4});
function wall(x0,z0,x1,z1,h,zone,nx,nz,partition,mat,th){
  const L=Math.hypot(x1-x0,z1-z0),g=new T.BoxGeometry(L,1,th||.24).translate(0,.5,0),m=new T.Mesh(g,mat||wmat);
  const uv=g.attributes.uv;for(let i=0;i<uv.count;i++)uv.setX(i,uv.getX(i)*L/12);
  m.position.set((x0+x1)/2,0,(z0+z1)/2);m.rotation.y=Math.atan2(-(z1-z0),x1-x0);m.scale.y=h;m.receiveShadow=false;
  m.userData={zone,h,low:1.5,n:new T.Vector3(nx,0,nz),partition};scene.add(m);WALLS.push(m);
  g.setAttribute('aTag',new T.BufferAttribute(new Float32Array(uv.count),1));
  return m;
}
function truss(x,z0,z1,y,col){
  const n=Math.round((z1-z0)/2.6),p=(z1-z0)/n,h=1.5;
  box('metal',x,y-.14,(z0+z1)/2,.2,.14,z1-z0,col);box('metal',x,y-h,(z0+z1)/2,.18,.12,z1-z0,col);
  for(let i=0;i<n;i++){const a=z0+i*p;bar('metal',[x,y-h,a],[x,y,a+p/2],.07,.07,col);bar('metal',[x,y,a+p/2],[x,y-h,a+p],.07,.07,col);}
}
function duct(pts,w,h,c){ /* rectangular run with flanges */
  for(let i=0;i+1<pts.length;i++){const a=pts[i],b=pts[i+1],L=Math.hypot(b[0]-a[0],b[1]-a[1]),alongX=Math.abs(b[0]-a[0])>Math.abs(b[1]-a[1]),cx=(a[0]+b[0])/2,cz=(a[1]+b[1])/2,y=a[2];
    box('metal',cx,y,cz,alongX?L:w,h,alongX?w:L,c);
    for(let t=1.5;t<L;t+=3){const f=t/L,fx=lerp(a[0],b[0],f),fz=lerp(a[1],b[1],f);box('metal',fx,y-.03,fz,alongX?.06:w+.08,h+.06,alongX?w+.08:.06,'#A7ADB1');}}
}
function ladder(x0,z0,x1,z1,y,w=.6){const alongX=Math.abs(x1-x0)>Math.abs(z1-z0),L=alongX?Math.abs(x1-x0):Math.abs(z1-z0),cx=(x0+x1)/2,cz=(z0+z1)/2;
  if(alongX){for(const s of[-1,1])box('metal',cx,y,cz+s*w/2,L,.08,.03,'#AEB4B8');tM.makeScale(L,1,w).setPosition(cx,y+.03,cz);tM.premultiply(M);cur('ladder').add(G.flat,tM,C('#FFFFFF'),TAG,[0,0,L/.3,1]);}
  else{for(const s of[-1,1])box('metal',cx+s*w/2,y,cz,.03,.08,L,'#AEB4B8');tM.makeScale(w,1,L).setPosition(cx,y+.03,cz);tM.premultiply(M);cur('ladder').add(G.flat,tM,C('#FFFFFF'),TAG,[0,0,1,L/.3]);}
}
function pipeRun(x0,x1,z,y,list){list.forEach((p,i)=>cyl(p[1],(x0+x1)/2,y+(p[2]||0),z+i*.34,p[0],x1-x0,p[3],{axis:'x',seg:8,open:true}));}
function columns(xs,zs,h,c,zone){inZone(zone,()=>{for(const x of xs)for(const z of zs){box('paint',x,0,z,.34,h,.46,c);box('paint',x,0,z,.14,h,.5,c);box('paint',x,0,z,.56,.14,.7,'#8E9396');}});}

function buildShell(){
  /* walls. spec 3: electrode 15 m, assembly 12 m with the dry room (5 m) inside, formation, post and warehouse 18 m.
     The walls toward the spine stay low partitions so the spine reads from the default camera */
  const e=zr('elec'),a=zr('asm'),f=zr('form'),p=zr('post'),w=zr('ware'),CO=[56,64.6];
  WALL_E_SOUTH=wall(e.x0,e.z1,e.x1,e.z1,e.h,'elec',0,1);wall(e.x0,e.z0,e.x0,e.z1,e.h,'elec',-1,0);
  wall(e.x1,e.z0,e.x1,CO[0],e.h,'elec',1,0);wall(e.x1,CO[1],e.x1,e.z1,e.h,'elec',1,0);wall(e.x0,e.z0,e.x1,e.z0,2.6,'elec',0,-1,true);
  wall(a.x0,a.z1,a.x1,a.z1,a.h,'asm',0,1);wall(a.x1,a.z0,a.x1,a.z1,a.h,'asm',1,0);
  wall(a.x0,a.z0,a.x0,CO[0],a.h,'asm',-1,0);wall(a.x0,CO[1],a.x0,a.z1,a.h,'asm',-1,0);wall(a.x0,a.z0,a.x1,a.z0,2.6,'asm',0,-1,true);
  /* the dry room: a white room 5 m high inside the 12 m building. Above it is the (empty) machine floor */
  const D={x0:a.x0+1,x1:a.x1-1.2,z1:a.z1-.9};
  wall(D.x0,D.z1,D.x1,D.z1,5,'asm',0,1);wall(D.x1,a.z0+.2,D.x1,D.z1,5,'asm',1,0);wall(D.x0,a.z0+.2,D.x0,CO[0],5,'asm',-1,0);wall(D.x0,CO[1],D.x0,D.z1,5,'asm',-1,0);
  wall(f.x0,f.z0,w.x1,f.z0,f.h,'form',0,-1);wall(f.x0,f.z0,f.x0,f.z1,f.h,'form',-1,0);wall(w.x1,f.z0,w.x1,f.z1,w.h,'ware',1,0);
  wall(f.x0,f.z1,w.x1,f.z1,f.h,'form',0,1);
  wall(p.x0,f.z0,p.x0,f.z1,3.2,'post',1,0,true);wall(p.x1,f.z0,p.x1,f.z1,3.2,'ware',1,0,true);
  /* three fire walls between the four compartments, up to the 16 m ceiling */
  for(const x of FWX)wall(x,f.z0+.12,x,f.z1-.12,16,'form',1,0,true,fwMat,.3);
  /* columns */
  const xsE=[];for(let x=-126;x<=-26;x+=24)xsE.push(x);
  columns(xsE,[6.5,80.5],15,'#E4E6E6','elec');columns([-126,-102,-78,-54],[46.5],15,'#E4E6E6','elec');
  columns([-149,-25.5],[12,36,52],15,'#E4E6E6','elec');
  const xsA=[];for(let x=5;x<=77;x+=24)xsA.push(x);columns(xsA,[6,65.6],12,'#ECEEEE','asm');columns([-18.6,80.6],[24,48],12,'#ECEEEE','asm');
  /* formation columns: in the fire walls and along the outer walls */
  inZone('form',()=>{for(const x of[f.x0+.3,...FWX,f.x1-.3])for(const z of[-6.6,-26,-46,-66,-85.4]){box('paint',x,0,z,.46,18,.46,'#7C8580');box('paint',x,0,z,.2,18,.6,'#7C8580');}});
  columns([-35,-20.5,-6.1,8.3,20],[-6.4,-85.6],18,'#7C8580','post');columns([20],[-46],18,'#7C8580','post');columns([42.5],[-6.6,-85.4],18,'#7C8580','ware');
  /* formation: trusses over the fire walls and the middle service walk, cable ladders over the walks, a line light over every crane aisle */
  inZone('form',()=>{for(const x of[...FWX,...[0,1,2,3].map(c=>AL[4*c].x+3.8)])truss(x,f.z0,f.z1,16,'#6C7873');
    for(let c=0;c<4;c++){const xs=AL[4*c+1].x-1.9;for(const d of[4.5,12.1,19.7])ladder(xs+d,-84,xs+d,-8,12.6,.4);}
    for(let k=0;k<NA;k++)box('glow',AX(k),13.2,-49,.1,.04,46,'#FFFFFF');
    ladder(f.x0,-20,f.x1,-20,11.8,.7);
    pipeRun(f.x0,f.x1,-9,11.4,[[.14,'metal',0,'#C9CED2'],[.1,'metal',0,'#B8BEC2'],[.1,'paint',0,'#E6E8E9'],[.08,'metal',0,'#C9CED2']]);
  },'ceil');
  inZone('post',()=>{for(const x of[-30,-6,18])truss(x,f.z0,f.z1,16,'#6C7873');ladder(p.x0+1,-20,p.x1-1,-20,11.8,.7);for(let x=-40;x<=20;x+=10)box('glow',x,13.2,-46,.1,.04,76,'#FFFFFF');},'ceil');
  inZone('ware',()=>{truss(42.5,f.z0,f.z1,16,'#6C7873');for(const x of WH_X)box('glow',x,13.2,-49,.1,.04,46,'#FFFFFF');},'ceil');
  /* electrode: exposed ducts, ladders, parallel pipes */
  inZone('elec',()=>{
    duct([[-146,10.5,8.8],[-34,10.5,8.8]],1,.7,'#AEB4B8');duct([[-146,29,8.8],[-34,29,8.8]],1,.7,'#AEB4B8');
    duct([[-140,62.5,8.8],[-30,62.5,8.8]],1,.7,'#AEB4B8');
    duct([[-30,10.5,8.9],[-30,62.5,8.9]],.8,.6,'#AEB4B8');
    for(let x=-126;x<=-30;x+=24)for(const z of[27.6,30.4])box('metal',x,8,z,.05,2,.05,'#9AA0A4');
    pipeRun(-148,-27,31.4,8.2,[[.12,'ss',0,'#D0D4D7'],[.12,'ss',0,'#D0D4D7'],[.08,'paint',0,'#F2F3F4'],[.08,'paint',0,'#DDE0E2'],[.08,'metal',0,'#B8BEC2'],[.06,'ss',0,'#D0D4D7']]);
    pipeRun(-148,-27,47,8.2,[[.12,'ss',0,'#D0D4D7'],[.1,'paint',0,'#F2F3F4'],[.08,'metal',0,'#B8BEC2'],[.06,'ss',0,'#D0D4D7']]);
    ladder(-148,27,-27,27,8.2,.4);ladder(-148,49,-27,49,8.2,.4);
    ladder(-106,49,-106,76,7.8,.3);
    for(let x=-144;x<=-30;x+=8){for(const z of[10,29,46,63,77])box('glow',x,9.4,z,5.5,.04,.14,'#FFFFFF');}
    for(let x=-126;x<=-30;x+=48)truss(x,e.z0,e.z1,15,'#B9BEC0');
  },'ceil');
  /* dry room: spiral ducts between line pairs, LED lines over each line, all under the 5 m ceiling */
  inZone('asm',()=>{
    for(const z of[13.5,27.9,42.3,56.7]){cyl('metal',31,4.2,z,.42,98,'#D4D8DB',{axis:'x',seg:14,open:true});for(let x=-18;x<=80;x+=2.4)cyl('metal',x,4.2,z,.44,.06,'#B4BABE',{axis:'x',seg:14,open:true});}
    ladder(-17,6.9,79,6.9,3.9,.5);
    pipeRun(-17,79,64.6,3.9,[[.07,'ss',0,'#D0D4D7'],[.05,'metal',0,'#B8BEC2'],[.05,'ss',0,'#D0D4D7']]);
    for(const z of LZ)for(let x=-14;x<=70;x+=12){box('paint',x,4.76,z,8,.05,.14,'#D9DCDE');box('glow',x,4.73,z,7.8,.03,.12,'#F5F8FF');}
    /* ceiling trim along the top of the dry room walls */
    box('paint',(D.x0+D.x1)/2,4.9,D.z1-.1,D.x1-D.x0,.1,.3,'#E8EAEB');
  },'ceil');
  /* spine: two bent rows of light */
  inZone('spine',()=>{for(let x=-142;x<=78;x+=11){box('metal',x,0,5.7,.22,6,.22,'#BFC4C6');box('metal',x,0,-5.7,.22,6,.22,'#BFC4C6');box('metal',x,5.9,0,.18,.16,11.6,'#BFC4C6');}
    box('metal',-34.5,5.9,5.7,231,.14,.14,'#BFC4C6');box('metal',-34.5,5.9,-5.7,231,.14,.14,'#BFC4C6');},'ceil');
  /* roof, off by default */
  inZone('roof',()=>{
    /* small vents on every roof (spec 3 stage 2 row 1). Loose air-handling boxes only on the north block and the spine; the assembly and electrode roofs get their own units below */
    const roof=(r,c='#E6E8E8',boxes=true)=>{const cx=(r.x0+r.x1)/2,cz=(r.z0+r.z1)/2,w=r.x1-r.x0,d=r.z1-r.z0,y=r.h;
      box('paint',cx,y,cz,w,.4,d,c);box('paint',cx,y+.4,r.z0+.2,w,.5,.4,'#D9DCDC');box('paint',cx,y+.4,r.z1-.2,w,.5,.4,'#D9DCDC');box('paint',r.x0+.2,y+.4,cz,.4,.5,d,'#D9DCDC');box('paint',r.x1-.2,y+.4,cz,.4,.5,d,'#D9DCDC');
      const n=Math.round(w*d/1400);if(boxes)for(let i=0;i<n;i++){const hx=r.x0+8+rnd()*(w-22),hz=r.z0+6+rnd()*(d-14);box('paint',hx,y+.4,hz,3.5+rnd()*3,1.5+rnd(),2+rnd()*2,'#F0F1F1');cyl('metal',hx+1,y+2.2,hz,.5,.3,'#BFC4C6',{seg:10});}
      for(let i=0;i<n*3;i++)cyl('metal',r.x0+4+rnd()*(w-8),y+.4,r.z0+4+rnd()*(d-8),.25,.5,'#C9CCCD',{seg:8});};
    roof(zr('elec'),undefined,false);roof(zr('asm'),undefined,false);roof({x0:f.x0,x1:w.x1,z0:f.z0,z1:f.z1,h:f.h});roof({x0:-150,x1:81,z0:-6,z1:6,h:7},'#DDE0E0');
    /* assembly roof: dry-room dehumidifiers and air handlers, 8 white boxes about 10 x 3.5 x 3.5 m on steel frames, each with a duct down into the roof
       (row 1: existence confirmed in public battery-plant tour footage; size and count estimated) */
    const ar=a.h+.4;
    for(const z of ROOF_AHU_Z)for(const x of ROOF_AHU_X){
      box('metal',x,ar,z,10.4,.35,3.9,'#9AA0A3');box('paint',x,ar+.35,z,10,3.4,3.5,'#EEF0F0');
      for(let k=-4;k<=4;k+=2)for(const s of[-1,1])box('paint',x+k,ar+.4,z+s*1.755,.05,3.3,.02,'#D2D6D8');
      for(const s of[-1,1])box('paint',x+2.6,ar+1.1,z+s*1.76,2.4,1.5,.03,'#C9CED1');
      for(const fx of[-2.4,1.2])cyl('metal',x+fx,ar+3.75,z,.95,.45,'#C9CDCF',{seg:12,open:true});
      box('metal',x-5.75,ar-.4,z,1.5,3.1,1.6,'#C9CED2');box('metal',x-5.75,ar-.42,z,1.9,.2,2,'#A9AEB1');
    }
    /* electrode roof: mushroom exhaust fans over the coater and mixing rows */
    const er=e.h+.4;
    for(const z of[20,38,56])for(let x=-136;x<=-40;x+=16){box('paint',x,er,z,1.6,.5,1.6,'#D7DADB');cyl('metal',x,er+.5,z,.62,.8,'#C9CDCF',{seg:12,open:true});cyl('metal',x,er+1.3,z,.95,.38,'#BFC4C6',{seg:12,ratio:.25});}
  },'roof');
  /* corridor from electrode to dry room: the AGV way in and out */
  inZone('site',()=>{const cz=(CO[0]+CO[1])/2,cd=CO[1]-CO[0];
    box('gloss',-22,0,cz,6.4,.02,cd,'#EEF1F2');
    for(const s of[-1,1])box('gloss',-22,0,cz+s*cd/2,6.4,3.4,.14,'#EEF0EF');
    box('metal',-22,3.4,cz,6.6,.12,cd+.2,'#C9CED2');
  });
  buildSite();
}

function buildSite(){
  inZone('site',()=>{
    /* truck docks on the warehouse east wall */
    const dockZ=[-14,-30,-46,-62],DX=60;
    dockZ.forEach((z,i)=>{box('paint',DX+.3,0,z,.3,3.4,3.4,'#C7CBCD');box('paint',DX+.4,.1,z,.1,3.1,3,'#E3E5E6');for(let k=0;k<8;k++)box('paint',DX+.46,.3+k*.36,z,.02,.04,3,'#BFC3C5');
      box('paint',DX+2,0,z-2.2,3.4,.1,.3,'#F2C400');box('paint',DX+2,0,z+2.2,3.4,.1,.3,'#F2C400');
      box('paint',DX+1,1.1,z,1.5,.08,3,'#5A5E63');
      /* stage 2 row 13: concrete dock face under the leveler, black dock seal round the door, two black bumpers (shape estimated; truck line at the dock as in public tour footage) */
      box('paint',DX+.95,0,z,1.5,1.08,3.6,'#A7ABA8');
      for(const s of[-1,1]){box('rubber',DX+.72,.9,z+s*1.86,.62,2.75,.32,'#1C1D1F');box('rubber',DX+1.74,.42,z+s*1.15,.14,.5,.34,'#151617');}
      box('rubber',DX+.72,3.4,z,.62,.5,4.04,'#1C1D1F');});
    /* plain box trucks, no logo or lettering. 1-2 at the doors, 2 waiting in the yard (row 13) */
    const truck=(x,z,ry,col)=>{at(x,0,z,ry,()=>{
      box('paint',-.8,1.05,0,12.6,2.75,2.5,'#F0F1F1');box('paint',-.8,.75,0,12.6,.3,2.2,'#3A3D40');box('paint',-7.2,1.05,0,.06,2.75,2.5,'#D5D8DA');
      box('paint',6.9,.8,0,2.4,2.5,2.45,col);box('glass',7.6,2,0,1,1,2.3,'#334455');box('paint',8.2,.6,0,.2,.5,2.46,'#2A2C2F');
      for(const x of[-5.5,-4.2,2.8,6.7])for(const s of[-1,1])cyl('rubber',x,.52,s*1.15,.52,.4,'#1E1F21',{axis:'z',seg:12});
    });AO.push({zone:'site',x,z,w:Math.abs(Math.cos(ry))*15.5+2.5*Math.abs(Math.sin(ry)),d:Math.abs(Math.sin(ry))*15.5+2.5*Math.abs(Math.cos(ry)),k:.6});};
    truck(DX+9.4,-14,0,'#E8ECEE');truck(DX+9.4,-46,0,'#CFD6DA');
    for(const z of TRUCK_WAIT_Z)truck(TRUCK_WAIT_X,z,0,z===TRUCK_WAIT_Z[0]?'#DCE1E4':'#E8ECEE');
    /* utility yard east of the dry room */
    for(let i=0;i<4;i++){const x=98+i*11;at(x,0,32,0,()=>{box('paint',0,.4,0,9,4.4,7,'#E6E8E8');for(let k=0;k<10;k++)box('paint',0,.9+k*.36,3.51,8.6,.2,.02,'#CFD3D4');for(const a of[-2.4,2.4]){cyl('metal',a,4.8,0,1.5,.8,'#C9CDCF',{seg:18,open:true});cyl('paint',a,4.9,0,1.42,.05,'#54595D',{seg:18});}});AO.push({zone:'site',x,z:32,w:9,d:7});}
    for(let x=86;x<=136;x+=8){for(const z of[13,17]){box('paint',x,0,z,.3,5,.3,'#C2C6C8');}box('paint',x,4.8,15,.3,.24,4.4,'#C2C6C8');}
    for(let i=0;i<4;i++)cyl('metal',112,5.05+i*.0,13.8+i*.8,.26,52,['#D0D4D7','#2F5FA8','#D0D4D7','#E8EAEB'][i],{axis:'x',seg:8,open:true});
    /* cars */
    const cc=['#F0F1F2','#34383C','#8D9499','#C8CDD1','#54595E'];
    for(let i=0;i<12;i++){if(rnd()<.2)continue;const x=92+i*4.4,z=62;at(x,0,z,0,()=>{box('paint',0,.26,0,1.8,.62,4.2,cc[i%5]);box('paint',0,.86,-.1,1.6,.46,2.2,'#2A3036');});}
  });
}

/* ---------- floor painting ---------- */
const FLOORS=[];
const MIRROR=[];
function mirrorZone(zone,under,opacity){
  /* planar reflection by mirrored geometry under a translucent floor */
  for(const m of STATIC.slice()){const u=m.userData;if(u.zone!==zone||u.mirror)continue;
    const main=u.layer==='main'&&(zone==='elec'?['gloss','metal','ss','chrome']:['paint','gloss','metal','ss','chrome']).includes(u.mat),lamp=u.layer==='ceil'&&u.mat==='glow';if(!main&&!lamp)continue;
    const c=new T.Mesh(m.geometry,MAT[u.mat]);c.scale.y=-1;c.userData={zone,layer:u.layer,mat:u.mat,mirror:true};c.castShadow=false;c.receiveShadow=false;scene.add(c);STATIC.push(c);MIRROR.push(c);}
  const f=FLOORS.find(x=>x.userData.zone===zone),g=new T.PlaneGeometry(f.geometry.parameters.width,f.geometry.parameters.height).rotateX(-Math.PI/2);
  g.setAttribute('aTag',new T.BufferAttribute(new Float32Array(4),1));
  const b=new T.Mesh(g,patch(new T.MeshBasicMaterial({color:under,toneMapped:true})));b.position.copy(f.position);b.position.y=-14;b.userData={zone,floor:true};scene.add(b);FLOORS.push(b);
  f.material.transparent=true;f.material.opacity=opacity;f.renderOrder=1;
}
function paintFloor(key,r,base,o){
  const sc=(o.px||(SMALL?10:20)),w=Math.round((r.x1-r.x0)*sc),h=Math.round((r.z1-r.z0)*sc),maxT=renderer.capabilities.maxTextureSize;
  const W=Math.min(w,4096,maxT),H=Math.min(h,4096,maxT),sx=W/(r.x1-r.x0),sz=H/(r.z1-r.z0);
  const tx=canvasTex(W,H,(g)=>{
    g.fillStyle=base;g.fillRect(0,0,W,H);
    const X=x=>(x-r.x0)*sx,Z=z=>(z-r.z0)*sz;
    if(o.tone)o.tone(g,W,H,X,Z,sx);
    noise(g,W,H,o.grain||.03,W*H/220);
    if(o.draw)o.draw(g,W,H,X,Z,sx);
    const ao=(x,z,wd,dp,blur,alpha)=>{g.save();g.shadowColor=`rgba(0,0,0,${alpha})`;g.shadowBlur=blur*sx;g.shadowOffsetX=20000;g.fillStyle='#000';g.fillRect(X(x-wd/2)-20000,Z(z-dp/2),wd*sx,dp*sz);g.restore();};
    for(const a of AO)if(!a.bg&&(a.zone===o.zone||(o.zones&&o.zones.includes(a.zone))))ao(a.x,a.z,a.w,a.d,o.aoR||1.3,(o.ao||.42)*(a.k||1));
  });
  /* contact shade under the background lines goes on its own overlay, so the background switch removes it too */
  const bgAO=AO.filter(a=>a.bg&&a.zone===o.zone);
  if(bgAO.length){const k=Math.min(1,6/sc),W2=Math.round(W*k),H2=Math.round(H*k),sx2=W2/(r.x1-r.x0),sz2=H2/(r.z1-r.z0);
    const t2=canvasTex(W2,H2,(g)=>{g.clearRect(0,0,W2,H2);for(const a of bgAO){g.save();g.shadowColor=`rgba(0,0,0,${(o.ao||.42)*(a.k||1)})`;g.shadowBlur=(o.aoR||1.3)*sx2;g.shadowOffsetX=20000;g.fillStyle='#000';g.fillRect((a.x-a.w/2-r.x0)*sx2-20000,(a.z-a.d/2-r.z0)*sz2,a.w*sx2,a.d*sz2);g.restore();}});
    t2.wrapS=t2.wrapT=T.ClampToEdgeWrapping;
    const g2=new T.PlaneGeometry(r.x1-r.x0,r.z1-r.z0).rotateX(-Math.PI/2);g2.setAttribute('aTag',new T.BufferAttribute(new Float32Array(4),1));
    const m2=new T.Mesh(g2,patch(new T.MeshBasicMaterial({map:t2,transparent:true,depthWrite:false,color:'#FFFFFF'})));m2.position.set((r.x0+r.x1)/2,(o.y||0)+.012,(r.z0+r.z1)/2);m2.renderOrder=1;
    m2.userData={zone:o.zoneKey||o.zone,layer:'bg'};scene.add(m2);STATIC.push(m2);}
  tx.wrapS=tx.wrapT=T.ClampToEdgeWrapping;
  const mat=patch(new T.MeshPhysicalMaterial({map:tx,roughness:o.rough,metalness:o.metal||0,envMapIntensity:o.env||1,specularIntensity:o.spec===undefined?.4:o.spec}));
  const geo=new T.PlaneGeometry(r.x1-r.x0,r.z1-r.z0).rotateX(-Math.PI/2);
  geo.setAttribute('aTag',new T.BufferAttribute(new Float32Array(geo.attributes.position.count),1));
  const m=new T.Mesh(geo,mat);m.position.set((r.x0+r.x1)/2,o.y||0,(r.z0+r.z1)/2);m.receiveShadow=true;m.userData={zone:o.zoneKey||o.zone,floor:true};scene.add(m);FLOORS.push(m);return m;
}
const yline=(g,x0,y0,x1,y1,w,c='#E8BE12')=>{g.strokeStyle=c;g.lineWidth=w;g.beginPath();g.moveTo(x0,y0);g.lineTo(x1,y1);g.stroke();};
function tiled(g,W,H,sx,step,c){g.fillStyle=c;for(let x=0;x<W;x+=step*sx)g.fillRect(x,0,1,H);for(let y=0;y<H;y+=step*sx)g.fillRect(0,y,W,1);}
/* AGV loop segments clipped to one hall, so each floor paints only its own part */
function agvSegs(x0,x1){const P=AGV_LOOP,out=[];for(let i=0;i<P.length;i++){const a=P[i],b=P[(i+1)%P.length];let ta=0,tb=1;const dx=b[0]-a[0];
  if(Math.abs(dx)<1e-6){if(a[0]<x0||a[0]>x1)continue;}else{const t0=(x0-a[0])/dx,t1=(x1-a[0])/dx;ta=Math.max(0,Math.min(t0,t1));tb=Math.min(1,Math.max(t0,t1));if(ta>=tb)continue;}
  out.push([lerp(a[0],b[0],ta),lerp(a[1],b[1],ta),lerp(a[0],b[0],tb),lerp(a[1],b[1],tb)]);}return out;}
function hatchStrip(g,x,y,w,h,s){g.save();g.beginPath();g.rect(x,y,w,h);g.clip();g.fillStyle='#E8BE12';g.fillRect(x,y,w,h);g.strokeStyle='#1E1F21';g.lineWidth=Math.max(1.5,.07*s);
  for(let k=-w;k<h+w;k+=.3*s){g.beginPath();g.moveTo(x,y+k);g.lineTo(x+w,y+k+w);g.stroke();}g.restore();}
function buildFloors(){
  const e=zr('elec'),a=zr('asm'),f=zr('form'),p=zr('post'),w=zr('ware');
  paintFloor('elec',e,'#336B62',{zone:'elec',rough:.3,env:.36,spec:.3,px:SMALL?10:18,grain:.03,ao:.5,tone:(g,W,H)=>{for(let i=0;i<70;i++){const x=rnd()*W,y=rnd()*H,r=40+rnd()*200;const c=g.createRadialGradient(x,y,0,x,y,r);c.addColorStop(0,`rgba(255,255,255,${.012+.015*rnd()})`);c.addColorStop(1,'rgba(255,255,255,0)');g.fillStyle=c;g.fillRect(x-r,y-r,r*2,r*2);}},
    draw:(g,W,H,X,Z,s)=>{const L=.14*s;
      for(const [x0,z0,x1,z1] of [[-125,14.5,-43,14.5],[-125,25.5,-43,25.5],[-125,32.5,-43,32.5],[-125,43.5,-43,43.5],[-103,49.5,-29,49.5],[-103,76.5,-29,76.5]])yline(g,X(x0),Z(z0),X(x1),Z(z1),L);
      for(const x of[-125,-43])for(const [z0,z1] of [[14.5,25.5],[32.5,43.5]])yline(g,X(x),Z(z0),X(x),Z(z1),L);
      /* blue AGV guide line */
      for(const q of agvSegs(-150,-25.2))yline(g,X(q[0]),Z(q[1]),X(q[2]),Z(q[3]),.1*s,'#2F6BD0');
      /* hazard hatch under machine heads */
      for(const z of[20,38]){g.fillStyle='rgba(232,190,18,.55)';for(let i=0;i<14;i++)g.fillRect(X(-127.5+i*.5),Z(z+3.4),.22*s,1.1*s);}
    }});
  paintFloor('asm',a,'#E4E8EA',{zone:'asm',rough:.2,env:.42,spec:.6,px:SMALL?10:18,grain:.012,ao:.2,aoR:.7,
    draw:(g,W,H,X,Z,s)=>{g.strokeStyle='rgba(120,130,138,.28)';g.lineWidth=.04*s;for(let i=0;i<LZ.length-1;i++){const z=(LZ[i]+LZ[i+1])/2;g.beginPath();g.moveTo(X(-16),Z(z));g.lineTo(X(76),Z(z));g.stroke();}
      g.beginPath();g.moveTo(X(-16),Z(LZ[0]+3.9));g.lineTo(X(78),Z(LZ[0]+3.9));g.stroke();
      for(const q of agvSegs(-19,81))yline(g,X(q[0]),Z(q[1]),X(q[2]),Z(q[3]),.07*s,'rgba(47,107,208,.5)');}});
  const concrete={rough:.74,env:.34,grain:.05,ao:.55,aoR:1.6,tone:(g,W,H,X,Z,s)=>{for(let i=0;i<140;i++){const x=rnd()*W,y=rnd()*H,r=60+rnd()*280;const c=g.createRadialGradient(x,y,0,x,y,r);const d=rnd()>.5?255:0;c.addColorStop(0,`rgba(${d},${d},${d},${.012+.02*rnd()})`);c.addColorStop(1,`rgba(${d},${d},${d},0)`);g.fillStyle=c;g.fillRect(x-r,y-r,r*2,r*2);}tiled(g,W,H,s,6,'rgba(70,72,70,.13)');}};
  paintFloor('form',f,'#9C9D97',{...concrete,zone:'form',px:SMALL?8:24,draw:(g,W,H,X,Z,s)=>{const L=.12*s;
    for(let k=0;k<NA;k++){const x=AX(k),ze=AL[k].t==='c'?WZ-2:-72;g.fillStyle='rgba(255,255,255,.2)';g.fillRect(X(x-.9),Z(ze),1.8*s,(ze*-1-26.4)*s);
      yline(g,X(x-.42),Z(-25.4),X(x-.42),Z(ze),.1*s,'rgba(236,196,24,.95)');}
    /* service walks behind the rows: yellow edge lines; hatched tape along the power cabinet fronts (spec 3) */
    for(let c=0;c<4;c++){const xs=AL[4*c+1].x-1.9;for(const [w0,w1] of [[3.8,5.2],[11.4,12.8],[19,20.4]]){
      for(const x of[xs+w0+.1,xs+w1-.1])yline(g,X(x),Z(-25.6),X(x),Z(-71.5),.08*s,'rgba(236,196,24,.95)');}}
    for(const a of AL)if(a.t==='c')for(const sd of[-1,1]){const x=a.x+sd*3.1,xa=sd>0?x+.05:x-.27;hatchStrip(g,X(xa),Z(CZ0-20),.22*s,20*s,s);}
    yline(g,X(-148),Z(-10),X(-46),Z(-10),L);yline(g,X(-148),Z(-22),X(-46),Z(-22),L);
    g.font=`600 ${1.1*s}px ui-monospace,Menlo,monospace`;g.fillStyle='rgba(40,42,44,.62)';g.textAlign='center';for(let k=0;k<NA;k++)g.fillText('A'+String(AL[k].n).padStart(2,'0'),X(AX(k)),Z(-22.8));
  }});
  paintFloor('post',p,'#9D9E98',{...concrete,zone:'post',draw:(g,W,H,X,Z,s)=>{const L=.12*s;for(const x of[PXL[0]-4.4,PXL[0]+4.85,PXL[7]+3.8])yline(g,X(x),Z(-8),X(x),Z(-76),L);yline(g,X(PXL[0]-4.4),Z(-76),X(PXL[7]+3.8),Z(-76),L);
    /* walk in front of the electrical room row (stage 2 row 9), hatched in front of each door */
    yline(g,X(ER.x0-.5),Z(-8),X(ER.x0-.5),Z(-85),L);for(const d of ER.doors)hatchStrip(g,X(ER.x0-1.3),Z(d-.7),1.2*s,1.4*s,s);}});
  paintFloor('ware',w,'#9C9D97',{...concrete,zone:'ware',draw:(g,W,H,X,Z,s)=>{const L=.12*s;for(const x of WH_X){g.fillStyle='rgba(255,255,255,.2)';g.fillRect(X(x-.9),Z(-74),1.8*s,48*s);}
    /* shipping: packing area (west), forklift way, staging lanes in front of the dock doors (stage 2 row 12, layout estimated) */
    g.strokeStyle='#E8BE12';g.lineWidth=L;g.strokeRect(X(PACK.x0),Z(PACK.z0),(PACK.x1-PACK.x0)*s,(PACK.z1-PACK.z0)*s);
    yline(g,X(PACK.x1+.6),Z(-20),X(PACK.x1+.6),Z(-72),L);
    g.strokeStyle='rgba(244,244,240,.85)';g.lineWidth=.1*s;for(const z of LANES_Z)g.strokeRect(X(LANE_X0),Z(z-.8),(LANE_X1-LANE_X0)*s,1.6*s);
    for(const z of[-14,-30,-46,-62])hatchStrip(g,X(58.2),Z(z-1.7),1.6*s,3.4*s,s);}});
  paintFloor('spine',zr('spine'),'#8B8C87',{zone:'spine',rough:.72,env:.34,grain:.04,ao:.3,zoneKey:'spine',px:SMALL?8:16,tone:concrete.tone,draw:(g,W,H,X,Z,s)=>{const L=.12*s;yline(g,X(-150),Z(-3.2),X(81),Z(-3.2),L);yline(g,X(-150),Z(3.2),X(81),Z(3.2),L);}});
  /* site ground: pale concrete yard, asphalt ring road, parking */
  const site={x0:-420,x1:420,z0:-340,z1:320};
  paintFloor('site',site,'#8D8F8B',{zone:'site',rough:.9,env:.3,grain:.02,px:3.2,y:-.06,ao:.34,aoR:4,draw:(g,W,H,X,Z,s)=>{
    g.fillStyle='rgba(84,86,86,.55)';const rd=(a,b,c,d)=>g.fillRect(X(a),Z(b),(c-a)*s,(d-b)*s);
    /* ring road moved out on the west and north in stage 2 to make room for the NMP recovery yard and the substation */
    rd(-214,94,175,110);rd(-214,-150,-198,110);rd(-214,-150,175,-134);rd(158,-150,175,110);
    /* truck yard east of the docks and its lane to the north road; two waiting bays */
    rd(60,-94,130,-4);rd(112,-134,128,-94);
    g.strokeStyle='rgba(240,240,236,.7)';g.lineWidth=.14*s;for(const z of[TRUCK_WAIT_Z[0]+1.8,TRUCK_WAIT_Z[0]-3.5,TRUCK_WAIT_Z[1]-1.8]){g.beginPath();g.moveTo(X(TRUCK_WAIT_X-9),Z(z));g.lineTo(X(TRUCK_WAIT_X+10),Z(z));g.stroke();}
    g.fillStyle='rgba(0,0,0,.09)';rd(-150,6,-25,81);rd(-19,6,81,66);rd(-150,-86,60,-6);
    /* substation gravel, NMP recovery pad, raw material apron with hatched door threshold */
    g.fillStyle='rgba(168,160,146,.55)';rd(SUB.x0,SUB.z0,SUB.x1,SUB.z1);
    g.fillStyle='rgba(206,208,202,.35)';rd(-196,2,-150,38);rd(-150,81,-118,93);
    g.fillStyle='rgba(226,186,22,.85)';rd(RAW.x-RAW.w/2,81.05,RAW.x+RAW.w/2,82.1);
    g.strokeStyle='rgba(240,240,236,.65)';g.lineWidth=.14*s;for(let i=0;i<13;i++){const x=90+i*4.4;g.beginPath();g.moveTo(X(x),Z(59));g.lineTo(X(x),Z(65));g.stroke();}
    g.fillStyle='rgba(120,124,118,.2)';rd(86,20,146,48);
  }});
}
