// Presses every button of the real teacher program against a temporary loopback server holding a made-up school,
// and leaves a picture of every screen with a list of layout faults in artifacts/screen-tour/teacher.
// Open artifacts/screen-tour/teacher/index.html to look through them. No school settings or data are used.
import assert from 'node:assert/strict';
import {spawn} from 'node:child_process';
import {randomUUID} from 'node:crypto';
import {existsSync,mkdirSync,readFileSync} from 'node:fs';
import {DatabaseSync} from 'node:sqlite';
import path from 'node:path';
import net from 'node:net';
import {startScriptHost} from './course-script-host.mjs';
assert.equal(process.platform,'win32');
const root=process.cwd(),services=path.resolve(process.env.YY_TEST_SERVICE_ROOT??root);
const sdk=existsSync('.tools/dotnet/dotnet.exe')?path.resolve('.tools/dotnet/dotnet.exe'):process.env.DOTNET_ROOT?path.join(process.env.DOTNET_ROOT,'dotnet.exe'):'dotnet';
const fixture=path.join(root,'.test-data','screen-tour-'+randomUUID()),output=path.join(root,'artifacts','screen-tour','teacher');mkdirSync(output,{recursive:true});
const password='Test-'+randomUUID(),personal='Personal-'+randomUUID();
const listener=net.createServer();await new Promise(r=>listener.listen(0,'127.0.0.1',r));const address='http://127.0.0.1:'+listener.address().port;await new Promise(r=>listener.close(r));
let logs='',ui;
// 수강신청 talks to a local stand-in for Google that runs the generated script.
const scriptPort=await new Promise(r=>{const s=net.createServer();s.listen(0,'127.0.0.1',()=>{const p=s.address().port;s.close(()=>r(p));});});
const scriptHost=await startScriptHost(scriptPort);
const server=spawn(sdk,[path.join(services,'src/SchoolMessenger.Server/bin/Debug/net10.0/SchoolMessenger.Server.dll'),'--urls',address],{cwd:services,windowsHide:true,env:{...process.env,ASPNETCORE_ENVIRONMENT:'Development',School__Name:'가상고등학교',School__DataDirectory:path.join(fixture,'server'),School__AdminPassword:password,Operations__AlertMailEnabled:'false',Courses__TestScriptUrl:scriptHost.url}});
server.stdout.on('data',b=>logs+=b);server.stderr.on('data',b=>logs+=b);
const pause=ms=>new Promise(r=>setTimeout(r,ms));
class Client{
 cookies=new Map();
 async request(route,method='GET',body){
  const headers={Cookie:[...this.cookies].map(([k,v])=>k+'='+v).join('; ')};if(method!=='GET')headers['X-CSRF-TOKEN']=this.csrf;const form=body instanceof FormData;if(body!==undefined&&!form)headers['Content-Type']='application/json';
  const response=await fetch(address+'/api/'+route,{method,headers,body:body===undefined?undefined:form?body:JSON.stringify(body)});
  for(const cookie of response.headers.getSetCookie()){const p=cookie.split(';')[0],i=p.indexOf('=');this.cookies.set(p.slice(0,i),p.slice(i+1));}
  const text=await response.text();if(!response.ok)throw Error(method+' '+route+' '+response.status+' '+text);return text&&response.headers.get('Content-Type')?.includes('json')?JSON.parse(text):text;
 }
 async login(username,secret){this.csrf=(await this.request('session')).csrfToken;await this.request('login','POST',{username,password:secret,rememberLogin:false});const s=await this.request('session');this.csrf=s.csrfToken;this.user=s.user;return this;}
}
// Each piece of made-up data is added on its own, so one refused request leaves the rest of the school in place.
const seed=async(name,work)=>{try{await work();}catch(error){console.log('SEED SKIPPED '+name+': '+error.message.slice(0,200));}};
try{
  let ready=false;for(let i=0;i<200;i++){assert.equal(server.exitCode,null,logs);try{if((await fetch(address+'/health')).ok){ready=true;break;}}catch{}await pause(150);}assert.ok(ready,'Fixture did not start');
  // The server account is nobody's: it is hidden from every list. The tour walks the program as a teacher the server
  // program made an administrator, the way a school runs it.
  const serverAccount=await new Client().login('admin',password);
  await serverAccount.request('admin/users','POST',{username:'가상부장',name:'가상부장',department:'교무기획부',password,isAdmin:true,canBroadcast:true});
  const admin=await new Client().login('가상부장',password);
  const departments=['교무기획부','교육연구부','학생생활안전부','1학년부','2학년부','3학년부','진로진학상담부','교육정보부'];
  const staff=[];
  await seed('staff',async()=>{for(let i=1;i<=16;i++){const name='가상교사'+String(i).padStart(2,'0');staff.push(await admin.request('admin/staff','POST',{loginName:name,name,department:departments[i%departments.length],seatIp:null,temporaryPassword:'12345678',useSharedPassword:true}));}});
  // Two homeroom teachers, so the 조직도 shows the class after the name: 가상교사03 (1-3).
  await seed('homeroom',async()=>{for(const [k,homeroom] of [[2,'1-3'],[4,'3-1']]){await admin.request('admin/users/'+staff[k].id,'PATCH',{name:'가상교사'+String(k+1).padStart(2,'0'),department:departments[(k+1)%departments.length],password:'',isAdmin:false,canBroadcast:false,active:true,homeroom});}});
  const colleague=new Client();
  await seed('colleague',async()=>{await colleague.login('가상교사01','12345678');await colleague.request('activate','POST',{newPassword:personal});await colleague.login('가상교사01',personal);});
  const ids=staff.map(s=>s.id);
  await seed('sent messages',async()=>{for(const [title,body] of [['11월 교직원 회의 안내','11월 교직원 회의를 수요일 16시에 시청각실에서 엽니다. 안건이 있으면 화요일까지 알려 주세요.'],['2학기 2차 지필평가 원안 제출','원안은 다음 주 금요일까지 교육연구부로 제출해 주세요. 서술형 채점 기준표를 함께 내 주세요.'],['학부모 상담 주간 운영 계획','상담 주간 동안 학급별 상담 시간표를 작성해 공유해 주세요.']])await admin.request('messages','POST',{clientId:randomUUID(),title,body,recipientIds:ids.slice(0,6),attachmentIds:[],all:false});});
  // The newest message asks for something by a deadline, so the inbox opens on a to-do suggestion; the long title checks trimming.
  await seed('received messages',async()=>{for(const [title,body] of [['아주 긴 제목이 목록에서 어떻게 보이는지 확인하기 위한 가상의 메시지 제목입니다 2026학년도 2학기 교육과정 운영 평가 설문 결과 공유','본문입니다.'],['방송실 사용 신청','금요일 조회 시간에 방송실을 사용하려고 합니다.'],['교과 협의회 일정 조정 부탁드립니다','목요일 7교시 교과 협의회를 금요일로 옮길 수 있을지 확인 부탁드립니다.'],['체험학습 인솔 명단 제출','다음 달 현장체험학습 인솔 교사를 정하려고 합니다. 금요일 퇴근 전까지 학급별 인솔 명단을 제출해 주세요.']])await colleague.request('messages','POST',{clientId:randomUUID(),title,body,recipientIds:[admin.user.id],attachmentIds:[],all:false});});
  // A file request with one person who handed in and one who has not, so both card colours are shown.
  await seed('submission',async()=>{const request=await admin.request('messages','POST',{clientId:randomUUID(),title:'학년말 업무 보고서 제출',body:'보고서 파일을 올려 주세요.',recipientIds:ids.slice(0,2),attachmentIds:[],all:false,submissionDeadline:Date.now()+3*86400000});
    const form=new FormData();form.append('file',new Blob(['가상 보고서']),'업무보고서.txt');const file=await colleague.request('attachments','POST',form);
    await colleague.request('submission-requests/'+request.id+'/submit','POST',{clientId:randomUUID(),attachmentIds:[file.id]});});
  // Folders as a school would set them up: two grade teams and the office, with a project team under it.
  await seed('folders',async()=>{const byDept=d=>staff.filter((_,k)=>departments[(k+1)%departments.length]===d).map(s=>s.id);const f=()=>randomUUID().replaceAll('-','');const office=f();
    const revision=(await admin.request('admin/roster-folders')).revision;
    await admin.request('admin/roster-folders','PUT',{revision,folders:[{id:f(),parentId:null,name:'1학년부',memberIds:byDept('1학년부')},{id:f(),parentId:null,name:'2학년부',memberIds:byDept('2학년부')},{id:office,parentId:null,name:'교무기획부',memberIds:[admin.user.id,...byDept('교무기획부')]},{id:f(),parentId:office,name:'학교 행사 준비팀',memberIds:ids.slice(0,3)}]});});
  await seed('chat',async()=>{const room=await admin.request('chats','POST',{memberIds:ids.slice(0,3),name:'1학년 담임 협의'});const roomId=room.id??room;for(const body of ['내일 조회 때 가정통신문 나눠 주세요.','네, 확인했습니다.'])await admin.request('chats/'+roomId+'/messages','POST',{clientId:randomUUID(),body,attachmentIds:[]});});
  await seed('survey',async()=>{await admin.request('surveys','POST',{title:'교직원 연수 희망 날짜 조사',description:'가능한 날짜를 골라 주세요.',deadline:Date.now()+5*86400000,targetIds:[admin.user.id,...ids.slice(0,5)],all:false,questions:[{text:'가능한 날짜',kind:'choice',required:true,options:['11월 18일(수)','11월 20일(금)']},{text:'바라는 연수 주제',kind:'text',required:false,options:[]}]});});
  // All-day events run from Korean midnight to a later Korean midnight.
  // Days counted from this week's Monday in Korea, so school events fall on weekdays.
  const korea=new Date(Date.now()+9*3600000);korea.setUTCDate(korea.getUTCDate()-(korea.getUTCDay()+6)%7);
  const day=n=>new Date(korea.getTime()+n*86400000).toISOString().slice(0,10)+'T00:00:00+09:00';
  await seed('events',async()=>{for(const [title,from,to] of [['2학기 2차 지필평가',7,10],['학교운영위원회',3,3],['교직원 연수',1,1],['학부모 상담 주간',14,18]])await admin.request('office/events','POST',{clientId:randomUUID().replaceAll('-',''),title,description:'가상 일정',start:day(from),end:day(to+1),allDay:true});
    // Events that take lessons, one registered by a colleague: they show in those lessons on every timetable.
    for(const [who,title,on,periods] of [[colleague,'진로 특강',2,[3,4]],[admin,'학급 자치회의',4,[6]]])await who.request('office/events','POST',{clientId:randomUUID().replaceAll('-',''),title,description:'가상 일정',start:day(on),end:day(on+1),allDay:true,periods});});
  await seed('rooms',async()=>{for(const [name,location] of [['과학실 1','본관 2층'],['컴퓨터실','본관 3층'],['시청각실','별관 1층']])await admin.request('office/rooms','POST',{name,location});});
  // Two bookings next Monday, one by 교시 and one in the evening, so the month shows a count and the day shows both kinds.
  await seed('bookings',async()=>{const rooms=(await admin.request('office/setup')).rooms;const on=day(7).slice(0,10);
    for(const [room,title,start,end] of [[0,'2학년 물리 실험','09:00','09:50'],[1,'방과후 코딩 동아리','18:00','20:00']])
      await admin.request('office/bookings','POST',{clientId:randomUUID().replaceAll('-',''),roomId:rooms[room].id,title,start:on+'T'+start+':00+09:00',end:on+'T'+end+':00+09:00',revision:0,grade:2});});
  const db=new DatabaseSync(path.join(fixture,'server','school.db'));let bundles=[];
  try {
    const {Id:owner,Name:teacherName}=db.prepare("SELECT Id,Name FROM Users WHERE Username='가상부장'").get();
    const id=()=>randomUUID().replaceAll('-',''),batch=id(),client=id();
    // A school-sized week: 18 classes and 48 teachers, the size teachers really see.
    const rooms=Array.from({length:18},(_,c)=>({id:id(),name:`${Math.floor(c/6)+1}학년 ${c%6+1}반`,grade:Math.floor(c/6)+1}));
    const subjects=['국어','수학','영어','통합사회','통합과학','체육','음악 감상과 비평','미술 창작'];
    const monday=new Date(Date.now()+9*3600000);monday.setUTCDate(monday.getUTCDate()-(monday.getUTCDay()+6)%7);
    const date=n=>new Date(monday.getTime()+n*86400000).toISOString().slice(0,10);
    const cells=rooms.flatMap((room,c)=>Array.from({length:35},(_,i)=>{const t=(c+i*5)%48;return{classId:room.id,className:room.name,day:Math.floor(i/7)+1,period:i%7+1,subject:subjects[t%subjects.length],teacherId:t?'':owner,teacherName:t?'가상교사 '+String(t).padStart(2,'0'):teacherName};}));
    for(const room of rooms)db.prepare('INSERT INTO TimetableClasses VALUES(?,?,?)').run(room.id,room.name,room.grade);
    const payload={id:batch,revision:1,owner,clientId:client,kind:'base',year:monday.getUTCFullYear(),semester:2,start:date(0),end:date(27),date:null,fileName:'가상시간표.xlsx',publishedAt:Date.now(),withdrawn:false,cells};
    db.prepare('INSERT INTO TimetableBatches(Revision,Id,Owner,ClientId,Payload,Delivered) VALUES(1,?,?,?,?,1)').run(batch,owner,client,JSON.stringify(payload));
    // A colleague's swap request waiting for the timetable manager, so the reminder and the requests page have one to show.
    {const asker=db.prepare("SELECT Id,Name FROM Users WHERE Username='가상교사01'").get();const room=rooms[7],on=date(4);
     const slot=(period,subject,teacherName)=>({classId:room.id,className:room.name,period,subject,teacherId:'',teacherName,changed:false,beforeSubject:'',beforeTeacher:'',source:'base'});
     const swap={id:id(),owner:asker.Id,ownerName:asker.Name,status:'pending',reason:'출장',createdAt:Date.now(),dependencies:[],exchanges:[{first:{date:on,classId:room.id,period:2},second:{date:on,classId:room.id,period:5}}],
       changes:[{position:{date:on,classId:room.id,period:2},before:slot(2,'수학','가상교사 01'),after:slot(2,'영어','가상교사 02')},{position:{date:on,classId:room.id,period:5},before:slot(5,'영어','가상교사 02'),after:slot(5,'수학','가상교사 01')}]};
     db.prepare('INSERT INTO TimetableSwaps(Id,Owner,Status,CreatedAt,Payload) VALUES(?,?,?,?,?)').run(swap.id,swap.owner,'pending',swap.createdAt,JSON.stringify(swap));
     // Another one whose period the manager later kept out of trades (next Monday, 3rd period, grade 2): it shows why it cannot be approved.
     const later=db.prepare("SELECT Id,Name FROM Users WHERE Username='가상교사03'").get(),held=rooms[8],next=date(7);
     const at=(period,subject,teacherName)=>({classId:held.id,className:held.name,period,subject,teacherId:'',teacherName,changed:false,beforeSubject:'',beforeTeacher:'',source:'base'});
     const kept={id:id(),owner:later.Id,ownerName:later.Name,status:'pending',reason:'연수',createdAt:Date.now()-60000,dependencies:[],exchanges:[{first:{date:next,classId:held.id,period:3},second:{date:next,classId:held.id,period:4}}],
       changes:[{position:{date:next,classId:held.id,period:3},before:at(3,'국어','가상교사 03'),after:at(3,'체육','가상교사 04')},{position:{date:next,classId:held.id,period:4},before:at(4,'체육','가상교사 04'),after:at(4,'국어','가상교사 03')}]};
     db.prepare('INSERT INTO TimetableSwaps(Id,Owner,Status,CreatedAt,Payload) VALUES(?,?,?,?,?)').run(kept.id,kept.owner,'pending',kept.createdAt,JSON.stringify(kept));
     db.prepare('INSERT INTO TimetableFixedTimes VALUES(1,?)').run(JSON.stringify([{Weekday:1,Period:3,Grade:held.grade}]));}
    // Three bundles of two classes each, taught at the same time, so the board shows three bundle colours.
    const lesson=(c,i)=>({classId:rooms[c].id,subject:subjects[((c+i*5)%48)%subjects.length]});
    bundles=[['1학년 선택 A',[lesson(0,0),lesson(1,0)]],['1학년 선택 B',[lesson(2,3),lesson(3,3)]],['2학년 선택 A',[lesson(6,1),lesson(7,1)]]];
  } finally { db.close(); }
  await seed('bundles',async()=>{for(const [name,members] of bundles)await admin.request('timetable/bundle-rules','POST',{id:randomUUID().replaceAll('-',''),name,members});});
  // 수강신청: 2학년 6개 반 168명, 선택군 셋, 120명쯤 제출. The administrator holds the curriculum duty so the tour reaches it.
  await seed('courses',async()=>{
    await admin.request('admin/office/permissions','POST',{userId:admin.user.id,calendarManager:true,roomManager:true,courseManager:true});
    scriptHost.load((await admin.request('courses/script')).code);await admin.request('courses/connect','POST',{url:scriptHost.url});
    const family='김이박최정강조윤장임한오서신권황안송류홍',given=['가온','나래','다온','라엘','마루','바다','사랑','아라','자람','하늘','도윤','서아','이안','지우','하람','연우','시온','유나','주원','태오','예린','건우','수아','민재','채원','도하','윤슬','로운'];
    const students=[];for(let c=1;c<=6;c++)for(let n=1;n<=28;n++)students.push({grade:2,classNo:c,number:n,name:family[(c*7+n)%family.length]+given[(n+c)%given.length]});
    await admin.request('courses/students/import','POST',{grades:[2],students});
    const groups=[{name:'선택군 1 (과학)',pick:2,semester:1,courses:['물리학','화학','역학과 에너지','화학 반응의 세계','융합과학 탐구']},{name:'선택군 2 (사회)',pick:2,semester:2,courses:['경제','정치','사회와 문화','세계사','윤리와 사상']},{name:'선택군 3 (교양)',pick:1,courses:['인간과 철학','논리와 사고','인간과 심리','진로와 직업']}];
    const K={'물리학':['과학','일반선택'],'화학':['과학','일반선택'],'역학과 에너지':['과학','진로선택'],'화학 반응의 세계':['과학','진로선택'],'융합과학 탐구':['과학','융합선택'],'경제':['사회','진로선택'],'정치':['사회','진로선택'],'사회와 문화':['사회','일반선택'],'세계사':['사회','일반선택'],'윤리와 사상':['사회','진로선택'],'인간과 철학':['교양','진로선택'],'논리와 사고':['교양','진로선택'],'인간과 심리':['교양','진로선택'],'진로와 직업':['교양','일반선택']};groups.forEach(g=>g.kinds=Object.fromEntries(g.courses.filter(c=>K[c]).map(c=>[c,K[c]])));
    const korea=new Date(Date.now()+9*3600000+10*86400000).toISOString().slice(0,10);
    const round=await admin.request('courses/rounds','POST',{title:'2027학년도 3학년 선택과목 신청',grade:2,closes:korea,groups});
    await admin.request('courses/rounds','POST',{title:'1학년 진로 선택 희망 조사(준비 중)',grade:2,closes:korea,groups:[groups[2]]});
    await admin.request(`courses/rounds/${round.id}/publish`,'POST');
    const links=await admin.request(`courses/rounds/${round.id}/links`);
    links.forEach((l,i)=>{if(i%7===3||i%11===5)return;const pick=(g,k)=>g.courses.filter((_,j)=>(j+i*k)%g.courses.length<g.pick);scriptHost.context.submit(new URL(l.link).searchParams.get('t'),[pick(groups[0],1),pick(groups[1],2),pick(groups[2],3)]);});
    await admin.request(`courses/rounds/${round.id}/refresh`,'POST');
  });
  ui=spawn(sdk,[path.join(root,'src/SchoolMessenger.Desktop/bin/Debug/net10.0-windows/SchoolMessenger.dll'),'--verify-ui'],{cwd:root,windowsHide:true,env:{...process.env,SCHOOL_UI_SERVER:address,SCHOOL_UI_USER:'가상부장',SCHOOL_UI_PASSWORD:password,SCHOOL_UI_OUTPUT:path.join(output,'client-preview.png'),SCHOOL_UI_LOCALDIR:path.join(fixture,'client'),YY_SCREEN_TOUR:output}});
  let timeout;const code=await Promise.race([new Promise((resolve,reject)=>{ui.once('error',reject);ui.once('exit',resolve);}),new Promise(resolve=>{timeout=setTimeout(()=>resolve(-1),30*60000);})]);clearTimeout(timeout);
  const report=existsSync(path.join(output,'report.txt'))?readFileSync(path.join(output,'report.txt'),'utf8'):'';
  console.log(report.split('\n')[0]);
  assert.equal(code,0,existsSync('artifacts/ui-error.txt')?readFileSync('artifacts/ui-error.txt','utf8'):'Screen tour did not finish');
  // Sideways scrolling and text cut off at the size a window opens in are faults; a window squeezed to its smallest is reported, not failed.
  const faults=report.split('\n').slice(1).filter(l=>!l.startsWith('!')&&/글씨 잘림|자리 부족|가로 스크롤/.test(l)&&!l.includes('가장 작게 줄인 창'));
  for(const line of faults)console.log('FAULT '+line.split('\t').filter((_,i)=>i!==3).join(' | '));
  console.log(faults.length+' screens with layout faults. Pictures: '+path.join(output,'index.html'));
}finally{await scriptHost.close();if(ui?.exitCode===null)ui.kill();if(server.exitCode===null){const closed=new Promise(r=>server.once('exit',r));server.kill();await closed;}}
