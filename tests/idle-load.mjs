// How heavy the teacher program is on a teacher's PC while it is left open in a busy school: a temporary loopback
// server with 100 made-up staff, 60 of whom are signed in and keep going away and coming back, a message now and then,
// and the real teacher program signed in as one of them. Prints the processor time, memory, requests and 조직도
// rebuilds the program used. No school settings or data are used.
//   node tests/idle-load.mjs [seconds] [hidden]
import assert from 'node:assert/strict';
import {spawn} from 'node:child_process';
import {randomUUID} from 'node:crypto';
import {existsSync,mkdirSync,readFileSync,writeFileSync} from 'node:fs';
import path from 'node:path';
import net from 'node:net';
assert.equal(process.platform,'win32');
const root=process.cwd(),seconds=Number(process.argv[2]??120),hidden=process.argv[3]==='hidden';
const sdk=existsSync('.tools/dotnet/dotnet.exe')?path.resolve('.tools/dotnet/dotnet.exe'):process.env.DOTNET_ROOT?path.join(process.env.DOTNET_ROOT,'dotnet.exe'):'dotnet';
const fixture=path.join(root,'.test-data','idle-load-'+randomUUID());mkdirSync(fixture,{recursive:true});
const password='Test-'+randomUUID();
const listener=net.createServer();await new Promise(r=>listener.listen(0,'127.0.0.1',r));const address='http://127.0.0.1:'+listener.address().port;await new Promise(r=>listener.close(r));
let logs='',ui,stop=false;
const server=spawn(sdk,[path.join(root,'src/SchoolMessenger.Server/bin/Debug/net10.0/SchoolMessenger.Server.dll'),'--urls',address],{cwd:root,windowsHide:true,env:{...process.env,ASPNETCORE_ENVIRONMENT:'Development',School__Name:'가상고등학교',School__DataDirectory:path.join(fixture,'server'),School__AdminPassword:password,Operations__AlertMailEnabled:'false'}});
server.stdout.on('data',b=>logs+=b);server.stderr.on('data',b=>logs+=b);
const pause=ms=>new Promise(r=>setTimeout(r,ms));
class Client{
 cookies=new Map();
 async request(route,method='GET',body){
  const headers={Cookie:[...this.cookies].map(([k,v])=>k+'='+v).join('; '),'X-Test-Computer':this.computer??''};if(method!=='GET')headers['X-CSRF-TOKEN']=this.csrf;
  if(typeof body==='string')headers['Content-Type']='text/plain';else if(body!==undefined)headers['Content-Type']='application/json';
  const response=await fetch(address+route,{method,headers,body:body===undefined?undefined:typeof body==='string'?body:JSON.stringify(body)});
  for(const cookie of response.headers.getSetCookie()){const p=cookie.split(';')[0],i=p.indexOf('=');this.cookies.set(p.slice(0,i),p.slice(i+1));}
  const text=await response.text();if(!response.ok)throw Error(method+' '+route+' '+response.status+' '+text);return text&&response.headers.get('Content-Type')?.includes('json')?JSON.parse(text):text;
 }
 async login(username,secret){this.computer='pc-'+Buffer.from(username).toString('hex');this.csrf=(await this.request('/api/session')).csrfToken;
  for(let i=0;;i++){try{await this.request('/api/login','POST',{username,password:secret,rememberLogin:false});break;}catch(e){if(!e.message.includes(' 429 ')||i>40)throw e;await pause(1500);}}
  const s=await this.request('/api/session');this.csrf=s.csrfToken;this.user=s.user;return this;}
}
// A signed-in teacher PC: the realtime connection the program keeps open (long polling is enough for the server).
class Hub{
 next=0;closed=false;
 constructor(client){this.client=client;}
 async connect(){const n=await this.client.request('/hub/negotiate?negotiateVersion=1','POST',{});this.path='/hub?id='+encodeURIComponent(n.connectionToken);
  await this.client.request(this.path);await this.client.request(this.path,'POST','{"protocol":"json","version":1}\u001e');await this.client.request(this.path);
  (async()=>{while(!this.closed){try{await this.client.request(this.path);}catch{break;}}})();return this;}
 invoke(target,...args){return this.client.request(this.path,'POST',JSON.stringify({type:1,invocationId:String(this.next++),target,arguments:args})+'\u001e');}
 async close(){this.closed=true;try{await this.client.request(this.path,'DELETE');}catch{}}
}
const hubs=[];
try{
 let ready=false;for(let i=0;i<200;i++){assert.equal(server.exitCode,null,logs);try{if((await fetch(address+'/health')).ok){ready=true;break;}}catch{}await pause(150);}assert.ok(ready,'Fixture did not start');
 const admin=await new Client().login('admin',password);
 const departments=['교무기획부','교육연구부','학생생활안전부','1학년부','2학년부','3학년부','진로진학상담부','교육정보부','행정실','교과협의회'];
 const staff=[];
 for(let i=1;i<=100;i++){const name='가상교사'+String(i).padStart(3,'0');staff.push(await admin.request('/api/admin/users','POST',{username:name,name,department:departments[i%departments.length],password,isAdmin:false,canBroadcast:false}));}
 const f=()=>randomUUID().replaceAll('-','');
 const revision=(await admin.request('/api/admin/roster-folders')).revision;
 await admin.request('/api/admin/roster-folders','PUT',{revision,folders:departments.map(d=>({id:f(),parentId:null,name:d,memberIds:staff.filter((_,k)=>departments[(k+1)%departments.length]===d).map(s=>s.id)}))});
 // 60 colleagues are signed in.
 const colleagues=[];for(let i=2;i<=61;i++){const c=await new Client().login('가상교사'+String(i).padStart(3,'0'),password);colleagues.push(c);hubs.push(await new Hub(c).connect());}
 const output=path.join(fixture,'idle.json');
 // The 업데이트 내역 window waits for a click; a teacher PC has long since closed it.
 mkdirSync(path.join(fixture,'client'),{recursive:true});writeFileSync(path.join(fixture,'client','update-seen.txt'),'2147483647');
 ui=spawn(sdk,[process.env.YY_IDLE_DESKTOP??path.join(root,'src/SchoolMessenger.Desktop/bin/Debug/net10.0-windows/SchoolMessenger.dll'),'--verify-idle'],{cwd:root,windowsHide:true,env:{...process.env,SCHOOL_UI_SERVER:address,SCHOOL_UI_USER:'가상교사001',SCHOOL_UI_PASSWORD:password,SCHOOL_UI_OUTPUT:output,SCHOOL_UI_LOCALDIR:path.join(fixture,'client'),SCHOOL_UI_IDLE_SECONDS:String(seconds),SCHOOL_UI_HIDDEN:hidden?'1':'0'}});
 ui.stdout.on('data',b=>logs+=b);ui.stderr.on('data',b=>logs+=b);
 for(let i=0;i<600&&!existsSync(output+'.ready')&&!existsSync(output);i++)await pause(200);
 assert.ok(existsSync(output+'.ready'),existsSync(output)?readFileSync(output,'utf8'):'The program did not sign in');
 // A busy school: someone goes away or comes back every two seconds, and a message arrives every 30 seconds.
 const me=staff[0].id,away=new Map();let tick=0,changes=0,messages=0;
 const churn=(async()=>{while(!stop){const k=Math.floor(Math.random()*hubs.length);const next=!away.get(k);away.set(k,next);try{await hubs[k].invoke('SetAway',next);changes++;}catch{}
  if(++tick%15===0)try{await colleagues[k].request('/api/messages','POST',{clientId:randomUUID(),title:'가상 안내 '+tick,body:'측정용 메시지입니다.',recipientIds:[me],attachmentIds:[],all:false});messages++;}catch(e){console.log('message: '+e.message.slice(0,120));}
  await pause(2000);}})();
 for(let i=0;i<(seconds+60)*5&&!existsSync(output);i++)await pause(200);
 stop=true;await churn;
 assert.ok(existsSync(output),'The program did not finish');
 const result=JSON.parse(readFileSync(output,'utf8'));if(result.error)throw Error(result.error);
 console.log(JSON.stringify({window:hidden?'tray':'open',presenceChanges:changes,messages,...result},null,1));
}finally{
 stop=true;for(const h of hubs)await h.close();
 if(ui&&ui.exitCode===null)ui.kill();server.kill();
}
