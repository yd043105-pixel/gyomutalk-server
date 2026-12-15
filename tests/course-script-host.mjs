// A local stand-in for Google Apps Script: runs the CourseScript.gs the school pastes, with script properties and the cache in memory.
// POST /exec answers with a redirect to the result like Google does; /page serves the student page with google.script.* wired to /run.
import http from 'node:http';
import vm from 'node:vm';
import {randomUUID} from 'node:crypto';

export async function startScriptHost(port=0){
 const props=new Map(),cache=new Map(),results=new Map();
 const context=vm.createContext({
  JSON,Date,Math,Array,Object,String,Number,
  HtmlService:{createHtmlOutput:html=>{const o={html,setTitle:()=>o,addMetaTag:()=>o};return o;}},
  ContentService:{MimeType:{JSON:'json'},createTextOutput:text=>({text,setMimeType(){return this;}})},
  PropertiesService:{getScriptProperties:()=>({
   getProperty:k=>props.get(k)??null,setProperty:(k,v)=>props.set(k,String(v)),deleteProperty:k=>props.delete(k),
   getProperties:()=>Object.fromEntries(props),
   setProperties(values,deleteAllOthers){if(deleteAllOthers)props.clear();for(const [k,v] of Object.entries(values))props.set(k,String(v));}})},
  CacheService:{getScriptCache:()=>({get:k=>cache.get(k)??null,put:(k,v)=>cache.set(k,String(v)),putAll(values){for(const [k,v] of Object.entries(values))cache.set(k,String(v));},
   remove:k=>cache.delete(k),removeAll(keys){keys.forEach(k=>cache.delete(k));}})},
  LockService:{getScriptLock:()=>({waitLock(){},tryLock:()=>true,releaseLock(){}})},
  Utilities:{getUuid:()=>randomUUID(),sleep(){}},
 });
 const read=req=>new Promise(r=>{let s='';req.on('data',b=>s+=b);req.on('end',()=>r(s));});
 let calls=0;
 const server=http.createServer(async(req,res)=>{
  const url=new URL(req.url,'http://x');
  if(req.method==='POST'&&url.pathname==='/exec'){calls++;const out=context.doPost({postData:{contents:await read(req)}});const id=String(results.size);results.set(id,out.text);res.writeHead(302,{Location:'/echo?id='+id});res.end();return;}
  if(req.method==='GET'&&url.pathname==='/echo'){res.writeHead(200,{'Content-Type':'application/json'});res.end(results.get(url.searchParams.get('id')));return;}
  if(req.method==='POST'&&url.pathname==='/run'){const {name,args}=JSON.parse(await read(req));res.writeHead(200,{'Content-Type':'application/json'});res.end(JSON.stringify(context[name](...args)??null));return;}
  if(url.pathname==='/page'){
   // google.script.url.getLocation reads this page's own query and fragment, as it does inside Google's frame.
   // Google adds the viewport tag from addMetaTag to its outer page; here it goes straight into the page.
   const shim=`<meta name="viewport" content="width=device-width, initial-scale=1"><script>window.google={script:{url:{getLocation(cb){const q=new URLSearchParams(location.search);cb({parameter:Object.fromEntries(q),hash:location.hash.slice(1)});}},get run(){let ok=()=>{},bad=()=>{};const r=new Proxy({},{get(_,k){if(k==='withSuccessHandler')return f=>{ok=f;return r;};if(k==='withFailureHandler')return f=>{bad=f;return r;};return(...args)=>fetch('/run',{method:'POST',body:JSON.stringify({name:k,args})}).then(x=>x.json()).then(ok,bad);}});return r;}}};</script>`;
   res.writeHead(200,{'Content-Type':'text/html; charset=utf-8'});res.end(context.doGet().html.replace('<head>','<head>'+shim));return;}
  res.writeHead(404);res.end();
 });
 await new Promise(r=>server.listen(port,'127.0.0.1',r));
 const base='http://127.0.0.1:'+server.address().port;
 return{base,url:base+'/exec',context,load:code=>vm.runInContext(code,context),calls:()=>calls,props,cache,close:()=>new Promise(r=>server.close(r))};
}
