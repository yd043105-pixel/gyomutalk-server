// Actual WPF windows against a temporary loopback server. No school settings or data are used.
import assert from 'node:assert/strict';
import {spawn} from 'node:child_process';
import {randomUUID} from 'node:crypto';
import {existsSync,mkdirSync,readFileSync} from 'node:fs';
import {DatabaseSync} from 'node:sqlite';
import path from 'node:path';
import net from 'node:net';
assert.equal(process.platform,'win32');
const root=process.cwd(),services=path.resolve(process.env.YY_TEST_SERVICE_ROOT??root);
const sdk=existsSync('.tools/dotnet/dotnet.exe')?path.resolve('.tools/dotnet/dotnet.exe'):process.env.DOTNET_ROOT?path.join(process.env.DOTNET_ROOT,'dotnet.exe'):'dotnet';
const fixture=path.join(root,'.test-data','window-order-'+randomUUID()),output=path.join(root,'artifacts','window-order');mkdirSync(output,{recursive:true});
const password='Test-'+randomUUID();const listener=net.createServer();await new Promise(r=>listener.listen(0,'127.0.0.1',r));const address='http://127.0.0.1:'+listener.address().port;await new Promise(r=>listener.close(r));
let logs='',ui;
const server=spawn(sdk,[path.join(services,'src/SchoolMessenger.Server/bin/Debug/net10.0/SchoolMessenger.Server.dll'),'--urls',address],{cwd:services,windowsHide:true,env:{...process.env,ASPNETCORE_ENVIRONMENT:'Development',School__DataDirectory:path.join(fixture,'server'),School__AdminPassword:password,Operations__AlertMailEnabled:'false'}});
server.stdout.on('data',b=>logs+=b);server.stderr.on('data',b=>logs+=b);
const pause=ms=>new Promise(r=>setTimeout(r,ms));
try{
  let ready=false;for(let i=0;i<200;i++){assert.equal(server.exitCode,null,logs);try{if((await fetch(address+'/health')).ok){ready=true;break;}}catch{}await pause(150);}assert.ok(ready,'Fixture did not start');
  // The server account is no person of the school (not on the timetable or in the 조직도), so the program is checked
  // as a teacher the server program made an administrator, the way a school runs it.
  {const jar=new Map(),call=async(route,method='GET',body,csrf)=>{const r=await fetch(address+'/api/'+route,{method,headers:{Cookie:[...jar].map(([k,v])=>k+'='+v).join('; '),...(csrf?{'X-CSRF-TOKEN':csrf}:{}),...(body?{'Content-Type':'application/json'}:{})},body:body&&JSON.stringify(body)});
    for(const c of r.headers.getSetCookie()){const p=c.split(';')[0],i=p.indexOf('=');jar.set(p.slice(0,i),p.slice(i+1));}const text=await r.text();assert.ok(r.ok,route+' '+r.status+' '+text);return text?JSON.parse(text):null;};
   let csrf=(await call('session')).csrfToken;await call('login','POST',{username:'admin',password,rememberLogin:false},csrf);csrf=(await call('session')).csrfToken;
   await call('admin/users','POST',{username:'가상부장',name:'가상부장',department:'교무기획부',password,isAdmin:true,canBroadcast:true},csrf);}
  const db=new DatabaseSync(path.join(fixture,'server','school.db'));
  try {
    const {Id:owner,Name:teacherName}=db.prepare("SELECT Id,Name FROM Users WHERE Username='가상부장'").get();
    const id=()=>randomUUID().replaceAll('-',''),batch=id(),client=id();
    // A school-sized week: 18 classes and 48 teachers, so the swap board is checked at the size teachers really see.
    const rooms=Array.from({length:18},(_,c)=>({id:id(),name:`${Math.floor(c/6)+1}학년 ${c%6+1}반`,grade:Math.floor(c/6)+1}));
    const subjects=['국어','수학','영어','통합사회','통합과학','체육','음악 감상과 비평','미술 창작'];
    const monday=new Date(Date.now()+9*3600000);monday.setUTCDate(monday.getUTCDate()-(monday.getUTCDay()+6)%7);
    const date=day=>new Date(monday.getTime()+day*86400000).toISOString().slice(0,10);
    // Teacher (class + 5 x slot) mod 48 never teaches two classes in one period; teacher 0 is the signed-in account.
    const cells=rooms.flatMap((room,c)=>Array.from({length:35},(_,i)=>{const t=(c+i*5)%48;return{classId:room.id,className:room.name,day:Math.floor(i/7)+1,period:i%7+1,subject:subjects[t%subjects.length],teacherId:t?'':owner,teacherName:t?'가상교사 '+String(t).padStart(2,'0'):teacherName};}));
    for(const room of rooms)db.prepare('INSERT INTO TimetableClasses VALUES(?,?,?)').run(room.id,room.name,room.grade);
    const payload={id:batch,revision:1,owner,clientId:client,kind:'base',year:monday.getUTCFullYear(),semester:2,start:date(0),end:date(27),date:null,fileName:'가상시간표.xlsx',publishedAt:Date.now(),withdrawn:false,cells};
    db.prepare('INSERT INTO TimetableBatches(Revision,Id,Owner,ClientId,Payload,Delivered) VALUES(1,?,?,?,?,1)').run(batch,owner,client,JSON.stringify(payload));
    // Thursday of 1학년 1반 as an approved swap leaves it: its 2교시 is another subject, so the week shows a changed lesson.
    const daily=cells.filter(c=>c.classId===rooms[0].id&&c.day===4).map(c=>c.period===2?{...c,subject:'통합과학'}:c),dailyId=id(),dailyClient=id();
    const dailyPayload={id:dailyId,revision:2,owner,clientId:dailyClient,kind:'daily',year:payload.year,semester:2,start:date(3),end:date(3),date:date(3),fileName:'가상 교체 승인',publishedAt:Date.now(),withdrawn:false,cells:daily};
    db.prepare('INSERT INTO TimetableBatches(Revision,Id,Owner,ClientId,Payload,Delivered) VALUES(2,?,?,?,?,1)').run(dailyId,owner,dailyClient,JSON.stringify(dailyPayload));
  } finally { db.close(); }
  ui=spawn(sdk,[path.join(root,'src/SchoolMessenger.Desktop/bin/Debug/net10.0-windows/SchoolMessenger.dll'),'--verify-ui'],{cwd:root,windowsHide:true,env:{...process.env,SCHOOL_UI_SERVER:address,SCHOOL_UI_USER:'가상부장',SCHOOL_UI_PASSWORD:password,SCHOOL_UI_OUTPUT:path.join(output,'client-preview.png'),SCHOOL_UI_LOCALDIR:path.join(fixture,'client'),YY_WINDOW_ORDER_UI_ONLY:'1'}});
  let timeout;const code=await Promise.race([new Promise((resolve,reject)=>{ui.once('error',reject);ui.once('exit',resolve);}),new Promise(resolve=>{timeout=setTimeout(()=>resolve(-1),90000);})]);clearTimeout(timeout);
  assert.equal(code,0,existsSync('artifacts/ui-error.txt')?readFileSync('artifacts/ui-error.txt','utf8'):'Window order verification failed');
  const report=JSON.parse(readFileSync(path.join(output,'window-order-checks.json'),'utf8'));for(const check of report.checks)console.log('PASS '+check);console.log(report.checks.length+' native window order checks passed.');
}finally{if(ui?.exitCode===null)ui.kill();if(server.exitCode===null){const closed=new Promise(r=>server.once('exit',r));server.kill();await closed;}}
