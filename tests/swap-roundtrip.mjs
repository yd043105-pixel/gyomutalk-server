// The trades a teacher's PC finds must be the trades the server accepts. A made-up school (30 classes, grade-wide elective
// blocks) goes into a temporary loopback server; the PC side (tests/SwapChecks, SwapEngine) reads the server's own swap data,
// finds plain trades, untangled chains and 교체 도우미 requests, and every one of them is sent to the server, which must accept
// it. No school settings or data are used.
//   node tests/swap-roundtrip.mjs [perGrade=10] [weekly=29]
import assert from 'node:assert/strict';
import {spawn,execFileSync} from 'node:child_process';
import {randomUUID} from 'node:crypto';
import {existsSync,mkdirSync,readFileSync,writeFileSync} from 'node:fs';
import {DatabaseSync} from 'node:sqlite';
import path from 'node:path';
import net from 'node:net';
const root=process.cwd(),perGrade=Number(process.argv[2]??10),weekly=Number(process.argv[3]??29);
const sdk=existsSync('.tools/dotnet/dotnet.exe')?path.resolve('.tools/dotnet/dotnet.exe'):process.env.DOTNET_ROOT?path.join(process.env.DOTNET_ROOT,'dotnet.exe'):'dotnet';
const checks=path.join(root,'tests/SwapChecks/bin/Release/net10.0/SwapChecks.dll');
const fixture=path.join(root,'.test-data','swap-roundtrip-'+randomUUID());mkdirSync(fixture,{recursive:true});
const password='Test-'+randomUUID();
const listener=net.createServer();await new Promise(r=>listener.listen(0,'127.0.0.1',r));const address='http://127.0.0.1:'+listener.address().port;await new Promise(r=>listener.close(r));
const server=spawn(sdk,[path.join(root,'src/SchoolMessenger.Server/bin/Debug/net10.0/SchoolMessenger.Server.dll'),'--urls',address],{cwd:root,windowsHide:true,env:{...process.env,ASPNETCORE_ENVIRONMENT:'Development',School__DataDirectory:path.join(fixture,'server'),School__AdminPassword:password,Operations__AlertMailEnabled:'false'}});
let logs='';server.stdout.on('data',b=>logs+=b);server.stderr.on('data',b=>logs+=b);
const pause=ms=>new Promise(r=>setTimeout(r,ms));
const jar=new Map();let csrf='';
async function call(route,method='GET',body,expected=200){
 const r=await fetch(address+'/api/'+route,{method,headers:{Cookie:[...jar].map(([k,v])=>k+'='+v).join('; '),...(method!=='GET'?{'X-CSRF-TOKEN':csrf}:{}),...(body!==undefined?{'Content-Type':'application/json'}:{})},body:body===undefined?undefined:JSON.stringify(body)});
 for(const c of r.headers.getSetCookie()){const p=c.split(';')[0],i=p.indexOf('=');jar.set(p.slice(0,i),p.slice(i+1));}
 const text=await r.text();const value=text&&r.headers.get('Content-Type')?.includes('json')?JSON.parse(text):text;
 if(expected!==null)assert.equal(r.status,expected,method+' '+route+' '+text.slice(0,300));return {status:r.status,value};
}
try{
 let ready=false;for(let i=0;i<200;i++){try{if((await fetch(address+'/health')).ok){ready=true;break;}}catch{}await pause(150);}assert.ok(ready,'Fixture did not start\n'+logs);
 csrf=(await call('session')).value.csrfToken;await call('login','POST',{username:'admin',password,rememberLogin:false});csrf=(await call('session')).value.csrfToken;
 // The school: classes, a base timetable for four weeks from this Monday, the elective blocks and Friday's last period kept out.
 execFileSync(sdk,[checks,'export',path.join(fixture,'school.json'),String(perGrade),String(weekly)]);
 const school=JSON.parse(readFileSync(path.join(fixture,'school.json'),'utf8'));
 const db=new DatabaseSync(path.join(fixture,'server','school.db'));
 try{
  const {Id:owner}=db.prepare("SELECT Id FROM Users WHERE Username='admin'").get();
  const id=()=>randomUUID().replaceAll('-','');const ids=new Map(school.classes.map(c=>[c.id,id()]));const names=new Map(school.classes.map(c=>[c.id,c.name]));
  for(const c of school.classes)db.prepare('INSERT INTO TimetableClasses VALUES(?,?,?)').run(ids.get(c.id),c.name,c.grade);
  const monday=new Date(Date.now()+9*3600000);monday.setUTCDate(monday.getUTCDate()-(monday.getUTCDay()+6)%7);
  const date=d=>new Date(monday.getTime()+d*86400000).toISOString().slice(0,10);
  const cells=school.cells.map(c=>({classId:ids.get(c.classId),className:names.get(c.classId),day:c.day,period:c.period,subject:c.subject,teacherId:'',teacherName:c.teacher}));
  const batch=id(),client=id();
  db.prepare('INSERT INTO TimetableBatches(Revision,Id,Owner,ClientId,Payload,Delivered) VALUES(1,?,?,?,?,1)').run(batch,owner,client,JSON.stringify({id:batch,revision:1,owner,clientId:client,kind:'base',year:monday.getUTCFullYear(),semester:2,start:date(0),end:date(27),date:null,fileName:'가상시간표.xlsx',publishedAt:Date.now(),withdrawn:false,cells}));
  school.rules=school.rules.map(r=>({...r,members:r.members.map(m=>({...m,classId:ids.get(m.classId)}))}));
 }finally{db.close();}
 for(const rule of school.rules)await call('timetable/bundle-rules','POST',{id:randomUUID().replaceAll('-',''),...rule});
 await call('timetable/fixed-times','PUT',school.fixedTimes);
 // The server's own data, as a teacher's PC receives it; the PC side finds the requests.
 const started=performance.now();const data=(await call('timetable/swap-data','POST',{dependencies:[]})).value;const took=performance.now()-started;
 writeFileSync(path.join(fixture,'swap-data.json'),JSON.stringify(data));
 const size=Buffer.byteLength(JSON.stringify(data));
 console.log(`교체 자료: ${data.dates.length}일 · 수업 ${data.slots.length}칸 · ${(size/1024).toFixed(0)}KB · 서버 응답 ${took.toFixed(0)}ms`);
 console.log(execFileSync(sdk,[checks,'plans',path.join(fixture,'swap-data.json'),path.join(fixture,'plans.json')]).toString().trim());
 const plans=JSON.parse(readFileSync(path.join(fixture,'plans.json'),'utf8'));
 const result={};let refused=0;
 for(const request of plans.requests){
  const sent=await call('timetable/swaps','POST',{id:randomUUID().replaceAll('-',''),revision:plans.revision,exchanges:request.exchanges,dependencies:[],reason:'왕복 검사'},null);
  result[request.kind]??={sent:0,accepted:0};result[request.kind].sent++;
  if(sent.status===200){result[request.kind].accepted++;await call('timetable/swaps/'+sent.value.id+'/decision','POST',{status:'cancelled'});}
  else{refused++;console.log(`  거절 (${request.kind}): ${sent.status} ${JSON.stringify(sent.value).slice(0,200)}`);}
 }
 for(const [kind,{sent,accepted}] of Object.entries(result))console.log(`  ${kind}: ${accepted}/${sent} 접수`);
 assert.equal(refused,0,'PC가 찾은 교체를 서버가 거절했습니다');
 console.log('PASS PC에서 찾은 교체 '+plans.requests.length+'건을 서버가 모두 접수했습니다');
}finally{if(server.exitCode===null)server.kill();}
