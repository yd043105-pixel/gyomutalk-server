// How the teacher program feels while sending and receiving: a temporary loopback server with 100 made-up staff,
// a busy inbox and a long chat room open in the real program. Prints, per step, how long the typing box was locked,
// the longest time the window stood still, and the requests made. No school settings or data are used.
//   node tests/send-load.mjs [chat history messages, default 600]
import assert from 'node:assert/strict';
import {spawn} from 'node:child_process';
import {randomUUID} from 'node:crypto';
import {existsSync,mkdirSync,readFileSync,rmSync,writeFileSync} from 'node:fs';
import path from 'node:path';
import net from 'node:net';
assert.equal(process.platform,'win32');
const root=process.cwd(),history=Number(process.argv[2]??600);
const sdk=existsSync('.tools/dotnet/dotnet.exe')?path.resolve('.tools/dotnet/dotnet.exe'):process.env.DOTNET_ROOT?path.join(process.env.DOTNET_ROOT,'dotnet.exe'):'dotnet';
const fixture=path.join(root,'.test-data','send-load-'+randomUUID());mkdirSync(fixture,{recursive:true});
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
 const me=staff[0].id;
 // 30 colleagues are signed in and get the realtime notices, as on a school day.
 const colleagues=[];for(let i=2;i<=31;i++){const c=await new Client().login('가상교사'+String(i).padStart(3,'0'),password);colleagues.push(c);hubs.push(await new Hub(c).connect());}
 const friend=colleagues[0];
 // A busy inbox (300 messages) and a long chat with one colleague (history messages, half of them mine).
 const mine=await new Client().login('가상교사001',password);
 for(let i=0;i<Math.min(300,history/2);i++)await colleagues[i%colleagues.length].request('/api/messages','POST',{clientId:randomUUID(),title:'가상 안내 '+i,body:'측정용 메시지입니다. '.repeat(8),recipientIds:[me],attachmentIds:[],all:false});
 const room=(await friend.request('/api/chats','POST',{memberIds:[me],name:''})).id;
 for(let i=0;i<history;i++)if(i%250===249)await pause(61000);else await (i%2?mine:friend).request('/api/chats/'+room+'/messages','POST',{clientId:randomUUID(),body:'측정용 지난 대화 '+i,attachmentIds:[]});
 // The seeding above spends this teacher's 600 requests a minute; a real PC starts with a fresh minute.
 await pause(61000);
 const output=path.join(fixture,'send.json');
 mkdirSync(path.join(fixture,'client'),{recursive:true});writeFileSync(path.join(fixture,'client','update-seen.txt'),'2147483647');
 ui=spawn(sdk,[path.join(root,'src/SchoolMessenger.Desktop/bin/Debug/net10.0-windows/SchoolMessenger.dll'),'--verify-send'],{cwd:root,windowsHide:true,env:{...process.env,SCHOOL_UI_SERVER:address,SCHOOL_UI_USER:'가상교사001',SCHOOL_UI_PASSWORD:password,SCHOOL_UI_OUTPUT:output,SCHOOL_UI_LOCALDIR:path.join(fixture,'client'),SCHOOL_UI_ROOM:room}});
 ui.stdout.on('data',b=>logs+=b);ui.stderr.on('data',b=>logs+=b);
 // The program asks for an incoming chat or message by leaving a file; the colleague sends it and the file goes.
 for(let i=0;i<2500&&!existsSync(output);i++){
  if(existsSync(output+'.chat')){await friend.request('/api/chats/'+room+'/messages','POST',{clientId:randomUUID(),body:'측정용 받은 채팅',attachmentIds:[]});rmSync(output+'.chat');}
  if(existsSync(output+'.burst')){for(let k=0;k<10;k++){await friend.request('/api/chats/'+room+'/messages','POST',{clientId:randomUUID(),body:'빠른 채팅 '+k,attachmentIds:[]});await pause(200);}rmSync(output+'.burst');}
  if(existsSync(output+'.message')){await friend.request('/api/messages','POST',{clientId:randomUUID(),title:'측정용 받은 메시지',body:'측정용 본문',recipientIds:[me],attachmentIds:[],all:false});rmSync(output+'.message');}
  await pause(200);}
 assert.ok(existsSync(output),'The program did not finish');
 const raw=JSON.parse(readFileSync(output,'utf8'));if(raw.error){console.log(JSON.stringify(raw.results));throw Error(raw.error.split(String.fromCharCode(10))[0]);}const result=raw;
 for(const r of result)if(r.step==='로그인')console.log('로그인',r.lockedMs,'ms · 요청',r.requests,'개',JSON.stringify(r.byRoute));else console.log(r.step.padEnd(12),'입력잠김',String(r.lockedMs).padStart(5),'ms · 가장 긴 멈춤',String(r.longestStillMs).padStart(5),'ms · 100ms 넘는 멈춤',String(r.stillOver100ms).padStart(3),'번 · 요청',String(r.requests).padStart(3),'개 ',JSON.stringify(r.byRoute));
}finally{
 for(const h of hubs)await h.close();
 if(ui&&ui.exitCode===null)ui.kill();server.kill();
}
