// Fixture-only. Compare computed solid text fills with the underlying CSS
// paints, including parent opacity. Never inspect user data or browser pixels.
// Canvas marks and OS text rasterization need their own rendering checks.
module.exports=function inspectLegibility(){
  const root=document.documentElement,prior=root.getAttribute('data-night'),motion=root.getAttribute('data-reduced');
  const rgb=s=>{
    if(s.startsWith('#'))return s.slice(1).match(/../g).map(v=>parseInt(v,16)).concat(1);
    const c=s.match(/[\d.]+/g)?.map(Number)||[];
    if(c.length===3)c.push(1);
    if(c.length!==4||!s.startsWith('rgb'))throw Error('unexpected paint '+s);
    return c;
  };
  const over=(ink,base)=>{
    const a=ink[3],b=base[3]*(1-a),t=a+b;
    return t===0?[0,0,0,0]:[0,1,2].map(i=>(a*ink[i]+b*base[i])/t).concat(t);
  };
  const luminance=c=>c.slice(0,3).map(v=>v/255).reduce((y,x,i)=>
    y+[.2126,.7152,.0722][i]*(x<=.04045?x/12.92:Math.pow((x+.055)/1.055,2.4)),0);
  const ratio=(a,b)=>{
    const x=luminance(a),y=luminance(b);
    return (Math.max(x,y)+.05)/(Math.min(x,y)+.05);
  };
  const results=[];
  try{
    root.dataset.reduced='true';
    getComputedStyle(document.body).backgroundColor;
    for(const night of [false,true]){
      root.dataset.night=String(night);
      const issues=[],samples=[],scales=[];
      const scopes=document.querySelector('dialog[open]')?[document.querySelector('dialog[open]')]:[document.body];
      const name=e=>e.id?'#'+e.id:e.localName+(e.className?'.'+e.className.split(' ').join('.'):'');
      for(const scope of scopes)for(const el of scope.querySelectorAll('*')){
        if(el.namespaceURI!=='http://www.w3.org/1999/xhtml'||el.closest(
           '[hidden],:disabled,[inert],[aria-busy=true],.switch:has(input:disabled),script,style,option,canvas')||
           !el.getClientRects().length)continue;
        const own=[...el.childNodes].some(n=>n.nodeType===Node.TEXT_NODE&&n.textContent.trim());
        if(!own&&!el.matches('select,input[type=text],input[type=number]'))continue;
        const c=getComputedStyle(el);
        if(c.visibility!=='visible')continue;
        let ink=rgb(c.color),back=[0,0,0,0],layer=el;
        while(layer){
          const s=getComputedStyle(layer),bg=rgb(s.backgroundColor);
          ink=over(ink,bg);back=over(back,bg);
          ink[3]*=+s.opacity;back[3]*=+s.opacity;
          if(back[3]===1&&ink[3]===1)break;
          layer=layer.parentElement;
        }
        const threshold=parseFloat(c.fontSize)>=24||(parseFloat(c.fontSize)>=18.67&&parseFloat(c.fontWeight)>=700)?3:4.5;
        const score=ratio(ink,back);
        const row={node:name(el.parentElement)+' '+name(el),score:+score.toFixed(3),threshold};
        if(!Number.isFinite(score)||back[3]<1||score<threshold)issues.push(row);
        samples.push(row.score);
      }
      const style=getComputedStyle(root),paint=k=>rgb(style.getPropertyValue('--'+k).trim());
      for(const trace of ['trace1','trace2','trace3','trace4','pointer','dim']){
        const score=ratio(paint(trace),paint('screen'));
        scales.push(+score.toFixed(3));
        const threshold=trace==='dim'?4.5:3;
        if(score<threshold)issues.push({node:trace,score,threshold});
      }
      results.push({night,count:samples.length,min:Math.min(...samples),scaleMin:Math.min(...scales),issues});
    }
  }finally{
    if(prior===null)root.removeAttribute('data-night');else root.setAttribute('data-night',prior);
    getComputedStyle(document.body).backgroundColor;
    if(motion===null)root.removeAttribute('data-reduced');else root.setAttribute('data-reduced',motion);
  }
  return results;
};
