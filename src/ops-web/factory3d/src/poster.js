/* First paint. Drawn from the same layout and camera as the 3D scene, before three.js arrives. */
window.__PL = (function(){
  /* 8-line plant. [x0,x1,z0,z1,outer wall height] */
  var W = {elec:[-150,-25,6,81,15],asm:[-19,81,6,66,12],form:[-150,-45,-86,-6,18],post:[-45,25,-86,-6,18],ware:[25,60,-86,-6,18],spine:[-150,81,-6,6,6]};
  /* formation hall: 4 fire compartments of 2 lines. One compartment, west to east:
     aging aisle (rows 1.0 deep) | service walk 1.4 | charge aisle (rows 2.2) | walk 1.4 | charge aisle | walk 1.4 | aging aisle.
     Compartment 24.2 m, fire wall 0.3 m with 0.88 m clear on each side, 1 m to the outer walls -> 105 m hall.
     list is ordered by floor number: line n charge aisle = A(2n-1), aging aisle = A(2n). Line 1 is the west half of compartment 1. */
  var A = (function(){
    var m=1, g=.88, cw=24.2, P=cw+.3+2*g, x0=W.form[0]+m, list=[], fw=[];
    for(var c=0;c<4;c++){var xs=x0+c*P, la=2*c+1, lb=2*c+2;
      if(c) fw.push(+(xs-g-.15).toFixed(2));
      list.push({x:+(xs+8.3).toFixed(2),t:'c',line:la,n:2*la-1},{x:+(xs+1.9).toFixed(2),t:'a',line:la,n:2*la});
      list.push({x:+(xs+15.9).toFixed(2),t:'c',line:lb,n:2*lb-1},{x:+(xs+22.3).toFixed(2),t:'a',line:lb,n:2*lb});
    }
    /* warehouse: 2 aisles of aging-type rows, back to back. West one carries the data */
    return {list:list, fw:fw, wh:[27.9,32], whData:27.9};
  })();
  /* assembly lines run east-west, 7.2 m apart (spec: about 7 m). Line 1 is the south one, nearest the default camera; a 1.3 m walk stays along the south wall */
  var LZ=[]; for(var i=0;i<8;i++) LZ.push(+(60.3-7.2*i).toFixed(2));
  /* post-process lines run north-south. Line 1 is the west band (3 lanes), lines 2-8 are 7.2 m bands. The east strip is left for the electrical rooms (stage 2) */
  var PX=[-39.7]; for(var i=0;i<7;i++) PX.push(+(-31.4+7.2*i).toFixed(2));
  function defaultView(aspect){
    var eye=[22,244,306], tgt=[-42,0,-2], fov=28;
    if(aspect<.8){ /* portrait: run the long axis up the screen */
      eye=[300,262,70]; tgt=[-40,0,-4]; fov=30; var kp=.62/Math.max(aspect,.42); eye=[tgt[0]+(eye[0]-tgt[0])*kp,eye[1]*kp,tgt[2]+(eye[2]-tgt[2])*kp];
    } else if(aspect<1.6){ var k=1.6/aspect; eye=[tgt[0]+(eye[0]-tgt[0])*k,eye[1]*k,tgt[2]+(eye[2]-tgt[2])*k]; }
    return {eye:eye,tgt:tgt,fov:fov};
  }
  function sub(a,b){return[a[0]-b[0],a[1]-b[1],a[2]-b[2]]}
  function dot(a,b){return a[0]*b[0]+a[1]*b[1]+a[2]*b[2]}
  function cross(a,b){return[a[1]*b[2]-a[2]*b[1],a[2]*b[0]-a[0]*b[2],a[0]*b[1]-a[1]*b[0]]}
  function norm(a){var l=Math.hypot(a[0],a[1],a[2]);return[a[0]/l,a[1]/l,a[2]/l]}
  function draw(){
    var svg=document.getElementById('poster'); if(!svg||svg.classList.contains('gone')) return;
    var w=innerWidth,h=innerHeight,v=defaultView(w/h);
    var f=norm(sub(v.tgt,v.eye)),r=norm(cross(f,[0,1,0])),u=cross(r,f),foc=(h/2)/Math.tan(v.fov*Math.PI/360);
    function P(x,y,z){var d=sub([x,y,z],v.eye),c=dot(d,f);return (w/2+dot(d,r)/c*foc).toFixed(1)+','+(h/2-dot(d,u)/c*foc).toFixed(1)}
    function poly(pts,cls){return '<polygon points="'+pts.join(' ')+'" style="'+cls+'"/>'}
    function blockTop(x0,x1,z0,z1,y,fill,stroke){return poly([P(x0,y,z0),P(x1,y,z0),P(x1,y,z1),P(x0,y,z1)],'fill:var('+fill+');stroke:var('+stroke+');stroke-width:1')}
    function blockSides(x0,x1,z0,z1,y,fill){var s='fill:var('+fill+');stroke:none';return poly([P(x0,0,z1),P(x1,0,z1),P(x1,y,z1),P(x0,y,z1)],s)+poly([P(x1,0,z0),P(x1,0,z1),P(x1,y,z1),P(x1,y,z0)],s)}
    function block(a,fill){return blockSides(a[0],a[1],a[2],a[3],a[4],'--poster-wall')+blockTop(a[0],a[1],a[2],a[3],a[4],fill,'--poster-wall')}
    var o='';
    ['form','post','ware','spine','elec','asm'].forEach(function(k){var a=W[k];o+=blockTop(a[0],a[1],a[2],a[3],0,'--poster-floor','--poster-wall')});
    /* stage 2 outside outlines: substation (north-west), NMP recovery (west of the electrode hall), trucks at and near the docks */
    o+=blockTop(-192,-158,-130,-98,0,'--poster-floor','--poster-wall');
    [[-187,-181,-110,-106,4.6],[-178,-172,-110,-106,4.6],[-169,-163,-110,-106,4.6],[-188.6,-187.4,-127.6,-126.4,24],
     [-188.4,-185.6,11,25,5.6],[-179.8,-178.2,19.2,20.8,16],[-171.5,-157.2,16.7,23.3,6],
     [62.2,77.7,-15.25,-12.75,3.8],[62.2,77.7,-47.25,-44.75,3.8],[88.8,104.3,-71.25,-68.75,3.8],[88.8,104.3,-78.25,-75.75,3.8]
    ].forEach(function(a){o+=block(a,'--poster-rack-2')});
    /* rack rows and fire walls, west to east: the camera sits east, so nearer rows paint last */
    var items=[];
    A.list.forEach(function(a){var off=a.t==='c'?2:1.4,d=a.t==='c'?2.2:1,z1=a.t==='c'?-66.9:-71.4,c=a.line===1?'--poster-rack':'--poster-rack-2';
      for(var s=-1;s<=1;s+=2)items.push([a.x+s*off-d/2,a.x+s*off+d/2,z1,-26.4,11,c]);});
    A.wh.forEach(function(x){for(var s=-1;s<=1;s+=2)items.push([x+s*1.4-.5,x+s*1.4+.5,-72.9,-26.4,11,x===A.whData?'--poster-rack':'--poster-rack-2']);});
    /* fire walls as floor lines, so the first paint stays a plain plan */
    A.fw.forEach(function(x){o+=blockTop(x-.4,x+.4,-86,-6,0,'--poster-wall','--poster-wall')});
    items.sort(function(p,q){return p[0]-q[0]}).forEach(function(a){o+=block(a,a[5])});
    PX.forEach(function(x,i){o+=i?block([x-3.3,x+3.5,-64,-11,2.8],'--poster-rack-2'):block([x-4.1,x+4.6,-70,-11,2.8],'--poster-rack')});
    [[-124,-44,16,24,7],[-124,-44,34,42,7]].forEach(function(a){o+=block(a,'--poster-rack-2')});
    LZ.slice().reverse().forEach(function(z,i){o+=block([-13,65,z-3.5,z+3.5,2.8],i===7?'--poster-rack':'--poster-rack-2')});
    o+='<polyline points="'+P(-148,1,0)+' '+P(78,1,0)+'" fill="none" style="stroke:var(--poster-ink);stroke-width:2"/>';
    svg.setAttribute('viewBox','0 0 '+w+' '+h);
    svg.innerHTML=o;
  }
  draw(); addEventListener('resize',draw);
  return {W:W,A:A,LZ:LZ,PX:PX,defaultView:defaultView,redraw:draw};
})();
