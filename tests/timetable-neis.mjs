import assert from 'node:assert/strict';
import {spawn} from 'node:child_process';
import {randomUUID} from 'node:crypto';
import {mkdirSync,existsSync} from 'node:fs';
import net from 'node:net';
import path from 'node:path';
import zlib from 'node:zlib';
import {DatabaseSync} from 'node:sqlite';

// NEIS timetable workbooks, built here with synthetic names in the same layout: pages repeat their headers, a day runs across pages,
// and the changed-lessons file lists only what moved.
const root=process.cwd(),sdk=path.join(root,'.tools/dotnet/dotnet.exe'),dotnet=existsSync(sdk)?sdk:'dotnet';
const data=path.join(process.env.YY_TEST_DATA_ROOT??path.join(root,'.test-data'),'timetable-neis-'+randomUUID());mkdirSync(data,{recursive:true});
const password='Synthetic-'+randomUUID();
const check=name=>console.log('PASS '+name);
function zip(files){const locals=[],centrals=[];let offset=0;for(const [name,text] of Object.entries(files)){const n=Buffer.from(name),d=Buffer.from(text),h=Buffer.alloc(26);h.writeUInt16LE(20,0);h.writeUInt16LE(0x0800,2);h.writeUInt32LE(zlib.crc32(d),10);h.writeUInt32LE(d.length,14);h.writeUInt32LE(d.length,18);h.writeUInt16LE(n.length,22);const local=Buffer.concat([Buffer.from([0x50,0x4b,3,4]),h,n,d]);locals.push(local);const c=Buffer.alloc(46);c.writeUInt32LE(0x02014b50,0);c.writeUInt16LE(20,4);c.writeUInt16LE(20,6);c.writeUInt16LE(0x0800,8);c.writeUInt32LE(zlib.crc32(d),16);c.writeUInt32LE(d.length,20);c.writeUInt32LE(d.length,24);c.writeUInt16LE(n.length,28);c.writeUInt32LE(offset,42);centrals.push(Buffer.concat([c,n]));offset+=local.length;}const directory=Buffer.concat(centrals),end=Buffer.alloc(22);end.writeUInt32LE(0x06054b50,0);end.writeUInt16LE(centrals.length,8);end.writeUInt16LE(centrals.length,10);end.writeUInt32LE(directory.length,12);end.writeUInt32LE(offset,16);return Buffer.concat([...locals,directory,end]);}
const column=n=>{let s='';n++;while(n>0){n--;s=String.fromCharCode(65+n%26)+s;n=Math.floor(n/26);}return s;};
const escape=t=>String(t).replace(/&/g,'&amp;').replace(/</g,'&lt;');
function book(rows,merges=[]){
 const sheet=rows.map((r,i)=>`<row r="${i+1}">${Object.entries(r).map(([c,v])=>`<c r="${column(+c)}${i+1}" t="inlineStr"><is><t>${escape(v)}</t></is></c>`).join('')}</row>`).join('');
 return zip({'[Content_Types].xml':'<Types xmlns="http://schemas.openxmlformats.org/package/2006/content-types"/>',
  'xl/workbook.xml':'<workbook xmlns="http://schemas.openxmlformats.org/spreadsheetml/2006/main" xmlns:r="http://schemas.openxmlformats.org/officeDocument/2006/relationships"><sheets><sheet name="sheet1" sheetId="1" r:id="rId1"/></sheets></workbook>',
  'xl/_rels/workbook.xml.rels':'<Relationships xmlns="http://schemas.openxmlformats.org/package/2006/relationships"><Relationship Id="rId1" Type="worksheet" Target="worksheets/sheet1.xml"/></Relationships>',
  'xl/worksheets/sheet1.xml':`<worksheet xmlns="http://schemas.openxmlformats.org/spreadsheetml/2006/main"><sheetData>${sheet}</sheetData>${merges.length?`<mergeCells>${merges.map(m=>`<mergeCell ref="${m}"/>`).join('')}</mergeCells>`:''}</worksheet>`});
}
const kst=new Date(Date.now()+9*3_600_000),year=kst.getUTCFullYear(),semester=kst.getUTCMonth()+1>=8||kst.getUTCMonth()+1<3?2:1;
const dayText=d=>d.toISOString().slice(0,10);
// Monday of next week, so every day in the file is ahead and inside the school year of the title.
const monday=new Date(Date.UTC(year,kst.getUTCMonth(),kst.getUTCDate()));monday.setUTCDate(monday.getUTCDate()-((monday.getUTCDay()+6)%7)+7);
const date=n=>{const d=new Date(monday);d.setUTCDate(d.getUTCDate()+n);return d;};
const caption=n=>`${dayText(date(n)).replaceAll('-','.')}.\n(${'월화수목금'[n]}요일)`;
// Base: Monday-Friday, classes 1-1 and 1-2, first two periods. Class 1's self-governance hour is taught by its homeroom teacher.
const lesson=(c,d,p)=>c===1?[['자율·자치활동(가상담임)','국어(가상교사)'],['수학(계정없음)','영어(가상담임)'],['국어(가상교사)','수학(계정없음)'],['영어(가상담임)','국어(가상교사)'],['수학(계정없음)','영어(가상담임)']][d][p]:[['자율·자치활동(둘째담임)','수학(계정없음)'],['국어(가상교사)','영어(둘째담임)'],['영어(둘째담임)','국어(가상교사)'],['수학(계정없음)','영어(둘째담임)'],['국어(가상교사)','수학(계정없음)']][d][p];
const baseRows=[{},{2:'2030.01.01.'},{1:`${year} 년 ${semester}학기 시간표`},{},{3:'월',12:'화',21:'수',30:'목',39:'금',48:'토',57:'일'},{}];
for(const start of [3,12,21,30,39,48,57])for(let p=0;p<9;p++)baseRows[5][start+p]=p+1+(start===3?'.0':'');
for(const c of [1,2]){const row={2:`${c}(1학년 ${c}반)`};if(c===1)row[1]='1학년';for(let d=0;d<5;d++)for(let p=0;p<2;p++)row[3+d*9+p]=lesson(c,d,p);baseRows.push(row);}
baseRows.push({2:'도서관 m'},{},{20:'가상고등학교'});
const base=book(baseRows,['B7:B8']);
// Weekly: two pages; Wednesday starts on the first page and goes on to the second. On Thursday 1-1's first period moved.
function weekly(title,cell,periodLabel){
 const rows=[{},{},{},{1:title},{1:`${year} 학년도 ${semester} 학기 1 학년`}],merges=[];
 const head=()=>{rows.push({1:'일자',2:'교시',3:'1학년'});rows.push({3:'1(1학년 1반)',4:'2(1학년 2반)'});};
 head();
 for(const [d,periods] of [[0,[1,2]],[1,[1,2]],[2,[1]]])periods.forEach((p,i)=>{const row={2:periodLabel(p),3:cell(1,d,p),4:cell(2,d,p)};if(i===0){row[1]=caption(d);if(periods.length>1)merges.push(`B${rows.length+1}:B${rows.length+periods.length}`);}rows.push(row);});
 rows.push({8:'1',10:'/',11:'2',14:'가상고등학교'},{},{});
 head();
 for(const [d,periods] of [[2,[2]],[3,[1,2]],[4,[1,2]]])periods.forEach((p,i)=>{const row={2:periodLabel(p),3:cell(1,d,p),4:cell(2,d,p)};if(i===0){row[1]=caption(d);if(periods.length>1)merges.push(`B${rows.length+1}:B${rows.length+periods.length}`);}rows.push(row);});
 rows.push({8:'2',10:'/',11:'2',14:'가상고등학교'});
 return book(rows,merges);
}
const moved=(c,d,p)=>c===1&&d===3&&p===1?'음악(가상교사)':lesson(c,d,p-1);
const classroom=weekly('전체시간표 (강의실)',moved,p=>p+'.0');
const changes=weekly('전체시간표 (변경수업)',(c,d,p)=>c===1&&d===3&&p===1?'음악(가상교사)':'',p=>p+'교시');
const noChanges=weekly('전체시간표 (변경수업)',()=>'',p=>p+'교시');
const oneDay=book([{},{},{},{1:'전체시간표 (강의실)'},{1:`${year} 학년도 ${semester} 학기 1 학년`},{1:'일자',2:'교시',3:'1학년'},{3:'1(1학년 1반)',4:'2(1학년 2반)'},{1:caption(4),2:'1.0',3:'과학(가상교사)',4:lesson(2,4,0)},{2:'2.0',3:lesson(1,4,1),4:lesson(2,4,1)}],['B8:B9']);

async function port(){const s=net.createServer();await new Promise(r=>s.listen(0,'127.0.0.1',r));const p=s.address().port;await new Promise(r=>s.close(r));return p;}
class Client{
 cookies=new Map();csrf='';user=null;
 constructor(base){this.base=base;}
 async request(route,method='GET',body,status=200){const headers={Cookie:[...this.cookies].map(([k,v])=>k+'='+v).join('; ')};
  if(method!=='GET')headers['X-CSRF-TOKEN']=this.csrf;
  if(body!==undefined&&!(body instanceof FormData))headers['Content-Type']='application/json';
  const response=await fetch(this.base+'/api/'+route,{method,headers,body:body===undefined?undefined:body instanceof FormData?body:JSON.stringify(body)});
  for(const cookie of response.headers.getSetCookie()){const p=cookie.split(';')[0],i=p.indexOf('=');this.cookies.set(p.slice(0,i),p.slice(i+1));}
  const text=await response.text();assert.equal(response.status,status,method+' '+route+' '+text);return text&&response.headers.get('Content-Type')?.includes('json')?JSON.parse(text):text;
 }
 async login(username='admin'){this.csrf=(await this.request('session')).csrfToken;await this.request('login','POST',{username,password,rememberLogin:false});const s=await this.request('session');this.csrf=s.csrfToken;this.user=s.user;return this;}
 upload(bytes,name,status=200){const form=new FormData();form.set('file',new Blob([bytes]),name);return this.request('timetable/import','POST',form,status);}
}
const base0='http://127.0.0.1:'+await port(),dll=path.join(root,'src/SchoolMessenger.Server/bin/Debug/net10.0/SchoolMessenger.Server.dll');
let server,logs='';
async function start(){
 server=spawn(dotnet,[dll,'--urls',base0],{cwd:path.dirname(dll),env:{...process.env,ASPNETCORE_ENVIRONMENT:'Development',School__DataDirectory:data,School__AdminPassword:password,School__LoginLimitPerMinute:'300'},windowsHide:true});
 server.stdout.on('data',b=>logs+=b);server.stderr.on('data',b=>logs+=b);
 for(let i=0;;i++){try{if((await fetch(base0+'/health')).ok)break;}catch{}if(i>150||server.exitCode!==null)throw Error('Server did not start\n'+logs);await new Promise(r=>setTimeout(r,100));}
}
async function stop(){if(server?.exitCode===null&&server.signalCode===null){const done=new Promise(r=>server.once('exit',r));server.kill();await done;}}
try{
 await start();
 const admin=await new Client(base0).login();
 const person=async(username,name)=>{await admin.request('admin/users','POST',{username,name,department:'가상부서',password,isAdmin:false,canBroadcast:false});return new Client(base0).login(username);};
 const homeroom=await person('homeroom-a','가상담임'),teacher=await person('teacher-a','가상교사'),duty=await person('duty-a','가상담당');

 await teacher.upload(base,'base.xlsx',403);
 await admin.request('admin/timetable-managers','POST',{userId:duty.user.id,enabled:true});
 assert.equal((await duty.request('timetable/setup')).canManage,true);
 check('uploading takes the timetable duty, which an administrator can hand to any staff member');

 const baseDraft=await duty.upload(base,'1학년 기초시간표.xlsx');assert.equal(baseDraft.workbook.kind,'base');
 const room=baseDraft.workbook.cells.filter(c=>c.classKey==='1학년 1반');assert.equal(room.find(c=>c.day===1&&c.period===1).subject,'자율·자치활동');assert.equal(room.find(c=>c.day===1&&c.period===2).teacher,'가상교사');
 assert.ok(!baseDraft.workbook.cells.some(c=>c.classKey.includes('도서관')));
 check('a base timetable is recognised by itself, with rooms that are not classes left out');
 const classroomDraft=await duty.upload(classroom,'1학년 강의실별 수업 조회(주간).xlsx');assert.equal(classroomDraft.workbook.kind,'daily');
 assert.deepEqual([...new Set(classroomDraft.workbook.cells.map(c=>c.date))].sort(),[0,1,2,3,4].map(n=>dayText(date(n))));
 assert.equal(classroomDraft.workbook.cells.find(c=>c.classKey==='1학년 1반'&&c.date===dayText(date(2))&&c.period===2).subject,lesson(1,2,1).split('(')[0]);
 check('a weekly classroom file reads every day, across pages, even when a day continues on the next page');
 const changeDraft=await duty.upload(changes,'1학년 변경 수업 조회(주간).xlsx');assert.equal(changeDraft.workbook.kind,'changes');assert.equal(changeDraft.workbook.cells.length,1);
 const emptyDraft=await duty.upload(noChanges,'변경 없음.xlsx');assert.equal(emptyDraft.workbook.cells.length,0);
 check('a changed-lessons file keeps only what moved, and one with no changes is not an error');

 const first=await duty.request('timetable/preview','POST',{draftId:baseDraft.draftId,draftIds:[baseDraft.draftId],start:'',end:'',classes:[],teachers:[]});
 assert.equal(first.changedCount,0);assert.deepEqual(first.unlinked,['계정없음','둘째담임']);
 await duty.request('timetable/publish','POST',{candidateId:first.candidateId,clientId:randomUUID().replaceAll('-','')});
 assert.deepEqual(await teacher.request('timetable/notices'),[]);
 check('the first base timetable links teachers by name, keeps the rest by name and tells nobody it changed');

 const thursday=dayText(date(3)),friday=dayText(date(4));
 const firstClass=(await duty.request('timetable/setup')).classes.find(c=>c.name==='1학년 1반').id;
 const preview=await duty.request('timetable/preview','POST',{draftId:changeDraft.draftId,draftIds:[changeDraft.draftId],start:'',end:'',classes:[],teachers:[]});
 assert.equal(preview.changedCount,1);assert.equal(preview.changes[0].date,thursday);assert.equal(preview.changes[0].subject,'음악');
 const client=randomUUID().replaceAll('-','');
 const published=await duty.request('timetable/publish','POST',{candidateId:preview.candidateId,clientId:client});
 assert.equal((await duty.request('timetable/publish','POST',{candidateId:preview.candidateId,clientId:client})).id,published.id);
 const day=await teacher.request(`timetable/day?date=${thursday}&classId=${firstClass}`);
 const changed=day.slots.find(s=>s.period===1);assert.equal(changed.changed,true);assert.equal(changed.subject,'음악');assert.equal(changed.teacherName,'가상교사');assert.equal(changed.beforeSubject,'영어');
 const kept=day.slots.find(s=>s.period===2);assert.equal(kept.changed,false);assert.equal(kept.subject,'국어');assert.equal(kept.teacherName,'가상교사');
 check('a changed lesson lays over the base timetable and is marked; everything else stays, with the teacher name beside the subject');

 const other=await teacher.request(`timetable/day?date=${thursday}&classId=${(await duty.request('timetable/setup')).classes.find(c=>c.name==='1학년 2반').id}`);assert.ok(other.slots.every(s=>!s.changed));
 const notices=await teacher.request('timetable/notices');assert.equal(notices.length,1);assert.match(notices[0].title,/1학년 1반 1교시 영어\(가상담임\)|1학년 1반 1교시 .*→ 음악\(가상교사\)/);
 assert.equal((await homeroom.request('timetable/notices')).length,1);
 check('the teachers involved and the homeroom teacher get a notice saying which lesson moved');

 const setup=await homeroom.request('timetable/setup');assert.deepEqual(setup.myClasses,[firstClass]);
 assert.deepEqual((await teacher.request('timetable/setup')).myClasses,[]);
 await admin.request('admin/timetable-homerooms','POST',{classId:firstClass,teacherId:teacher.user.id});
 assert.deepEqual((await teacher.request('timetable/setup')).myClasses,[firstClass]);assert.deepEqual((await homeroom.request('timetable/setup')).myClasses,[]);
 await admin.request('admin/timetable-homerooms','POST',{classId:firstClass,teacherId:homeroom.user.id});
 check('a homeroom teacher is read from the timetable, and an administrator can set another one');

 const late=await person('late-a','계정없음');
 const mine=await late.request(`timetable/day?date=${thursday}&mine=true`);assert.ok(mine.slots.some(s=>s.subject==='수학'));
 check('an account made after the upload finds its lessons by name');

 const same=await duty.upload(classroom,'1학년 강의실별 수업 조회(주간).xlsx');
 const same1=await duty.request('timetable/preview','POST',{draftId:same.draftId,draftIds:[same.draftId],start:'',end:'',classes:[],teachers:[]});
 assert.equal(same1.changedCount,0);assert.equal(same1.batches.length,5);
 await duty.request('timetable/publish','POST',{candidateId:same1.candidateId,clientId:randomUUID().replaceAll('-','')});
 const again=await teacher.request(`timetable/day?date=${thursday}&classId=${firstClass}`);assert.equal(again.slots.find(s=>s.period===1).changed,true);
 assert.equal((await teacher.request('timetable/notices')).length,1);
 check('the classroom file for the same week gives the same timetable and no new notice');

 const single=await duty.upload(oneDay,'1학년 강의실별 수업 조회(1일).xlsx');assert.equal(single.workbook.date,friday);
 const one=await duty.request('timetable/preview','POST',{draftId:single.draftId,draftIds:[single.draftId],start:'',end:'',classes:[],teachers:[]});
 assert.equal(one.changedCount,1);await duty.request('timetable/publish','POST',{candidateId:one.candidateId,clientId:randomUUID().replaceAll('-','')});
 const fri=await teacher.request(`timetable/day?date=${friday}&classId=${firstClass}`);assert.equal(fri.slots.find(s=>s.period===1).subject,'과학');assert.equal(fri.slots.find(s=>s.period===1).changed,true);
 check('a one-day classroom file works the same way');

 const empty=await duty.request('timetable/preview','POST',{draftId:emptyDraft.draftId,draftIds:[emptyDraft.draftId],start:'',end:'',classes:[],teachers:[]},undefined).catch(e=>e);
 assert.ok(String(empty.message??'').includes('400')||String(empty.message??'').includes('반영할'));
 check('uploading only an empty changes file says there is nothing to apply');

 const uid=()=>randomUUID().replaceAll('-','');
 const mondayText=dayText(date(0));
 const pos=(day,period)=>({date:day,classId:firstClass,period});
 const plan=(actor=teacher,dependencies=[],dates=[mondayText,thursday])=>actor.request('timetable/swap-plan','POST',{dates,dependencies});
 const pair=(first,second)=>({first,second});
 const simple=[pair(pos(mondayText,1),pos(mondayText,2))];
 const requestSwap=async (exchanges,dependencies=[],status=200)=>teacher.request('timetable/swaps','POST',{
  id:uid(),revision:(await plan(teacher,dependencies)).revision,exchanges,dependencies,reason:'출장 일정 조정'
 },status);
 // 교체하지 않는 과목: creative activities from the start, so a teacher cannot trade Monday's 자율·자치활동; the base timetable
 // also put Monday 1교시 (every 1st-grade class has it then) into the kept times. The manager clears both for what follows.
 assert.deepEqual(await teacher.request('timetable/kept-subjects'),['자율·자치활동','자율활동','동아리활동','진로활동']);
 assert.deepEqual(await duty.request('timetable/fixed-times'),[{weekday:1,period:1,grade:1}]);
 assert.equal((await plan()).slots.find(s=>s.position.date===mondayText&&s.position.classId===firstClass&&s.position.period===1).fixed,true);
 await duty.request('timetable/fixed-times','PUT',[]);
 await requestSwap(simple,[],403);
 await teacher.request('timetable/kept-subjects','PUT',['국어'],403);
 assert.deepEqual(await duty.request('timetable/kept-subjects','PUT',['  진로활동 ','진로활동']),['진로활동']);
 await requestSwap(simple,[],200).then(s=>teacher.request(`timetable/swaps/${s.id}/decision`,'POST',{status:'cancelled'}));
 check('creative activities stay out of teachers\' trades, their weekly time is kept from the base timetable, and the manager changes the list');
 // 교체 도우미 may empty a colleague's lesson with the teacher's own: named in vacated, it passes; unnamed, it is refused.
 const helperDay=dayText(date(1)),theirs=[pair(pos(helperDay,1),pos(helperDay,2))];
 const asking=async vacated=>teacher.request('timetable/swaps','POST',{id:uid(),revision:(await plan()).revision,exchanges:theirs,dependencies:[],reason:'함께 출장',vacated},vacated.length?200:403);
 await asking([]);
 await teacher.request(`timetable/swaps/${(await asking([pos(helperDay,2)])).id}/decision`,'POST',{status:'cancelled'});
 check('a teacher may empty a colleague\'s lesson only when the request names it');
 await requestSwap([pair(pos(mondayText,1),pos(mondayText,3))],[],403);
 const pendingSwap=await requestSwap(simple);
 const visible=(await homeroom.request('timetable/swaps')).find(s=>s.id===pendingSwap.id);
 assert.equal(visible.status,'pending');assert.equal(visible.reason,'');assert.equal(visible.changes.length,2);
 const originalMonday=await homeroom.request('timetable/day?date='+mondayText+'&classId='+firstClass);
 assert.equal(originalMonday.slots[0].subject,'자율·자치활동');
 const projected=await plan(homeroom,[pendingSwap.id]);
 assert.equal(projected.slots.find(s=>s.position.date===mondayText&&s.position.classId===firstClass&&s.position.period===1).lesson.subject,'국어');
 const child=await requestSwap(simple,[pendingSwap.id]);
 await homeroom.request('timetable/swaps/'+pendingSwap.id+'/decision','POST',{status:'cancelled'},403);
 await teacher.request('timetable/swaps/'+pendingSwap.id+'/decision','POST',{status:'cancelled'});
 assert.equal((await homeroom.request('timetable/swaps')).find(s=>s.id===child.id).status,'review');
 await teacher.request('timetable/swap-plan','POST',{dates:[mondayText],dependencies:[child.id]},409);
 await duty.request('timetable/swaps/'+child.id+'/decision','POST',{status:'rejected',note:'가'.repeat(301)},400);
 await duty.request('timetable/swaps/'+child.id+'/decision','POST',{status:'rejected',note:'  그날 학년 행사가 있습니다  '});
 assert.equal((await teacher.request('timetable/swaps')).find(s=>s.id===child.id).reviewNote,'그날 학년 행사가 있습니다');
 check('pending exchanges are visible with private reasons, projection leaves official data alone, and cancelling a predecessor flags its dependent');

 const bundle={id:uid(),name:'가상 연강',kind:'consecutive',slots:[pos(mondayText,1),pos(mondayText,2)]};
 await teacher.request('timetable/bundles','POST',bundle,403);
 await duty.request('timetable/bundles','POST',bundle);
 await requestSwap(simple,[],409);
 const complete=[pair(pos(mondayText,1),pos(thursday,1)),pair(pos(mondayText,2),pos(thursday,2))];
 const approval=await requestSwap(complete);
 // Once its first lesson has started, a waiting request cannot be approved and says why (the test server's clock is moved).
 await admin.request('dev/clock','POST',{at:Date.parse(thursday+'T10:00:00+09:00')});
 try{assert.match((await duty.request('timetable/swaps')).find(s=>s.id===approval.id).hold??'',/이미 시작했거나 지났습니다/);
  assert.match((await duty.request('timetable/swaps/approve','POST',{candidateId:'',swapIds:[approval.id],clientId:uid()},409)).error,/승인할 수 없습니다.*이미 시작했거나 지났습니다/);}
 finally{await admin.request('dev/clock','POST',{at:null});}
 assert.equal((await duty.request('timetable/swaps')).find(s=>s.id===approval.id).hold??null,null);
 check('a waiting exchange whose lesson has started is held with the reason, and approvable again before that');
 const stage=async (bytes)=>{
  const draft=await duty.upload(bytes,'승인 시간표.xlsx');
  return duty.request('timetable/preview','POST',{draftId:draft.draftId,start:'',end:'',classes:[],teachers:[]});
 };
 const wrong=await stage(classroom);
 const commit=(candidateId,swapIds,clientId=uid(),status=200,actor=duty)=>actor.request('timetable/publish','POST',{candidateId,swapIds,clientId},status);
 await commit(wrong.candidateId,[approval.id],uid(),403,teacher);
 await commit(wrong.candidateId,[approval.id],uid(),409);
 assert.equal((await teacher.request('timetable/swaps')).find(s=>s.id===approval.id).status,'pending');
 assert.deepEqual(await homeroom.request('timetable/day?date='+mondayText+'&classId='+firstClass),originalMonday);
 const corrected=weekly('전체시간표 (변경수업)',(c,d,p)=>c===1&&p===1?
  d===0?'음악(가상교사)':d===3?'자율·자치활동(가상담임)':'':'',p=>p+'교시');
 const final=await stage(corrected);
 assert.equal(final.batches.length,2);
 const stamp=uid();
 const noticesBeforeFailure=await teacher.request('timetable/notices');
 const fixtureDb=new DatabaseSync(path.join(data,'school.db'),{timeout:5000});
 try {
  fixtureDb.exec('CREATE TRIGGER fail_second_timetable_batch BEFORE INSERT ON TimetableBatches WHEN (SELECT MAX(Revision) FROM TimetableBatches) > '+originalMonday.revision+" BEGIN SELECT RAISE(ABORT,'synthetic publish failure'); END");
  await commit(final.candidateId,[approval.id],stamp,500);
  assert.deepEqual(await homeroom.request('timetable/day?date='+mondayText+'&classId='+firstClass),originalMonday);
  assert.equal((await teacher.request('timetable/swaps')).find(s=>s.id===approval.id).status,'pending');
  assert.deepEqual(await teacher.request('timetable/notices'),noticesBeforeFailure);
 } finally {
  fixtureDb.exec('DROP TRIGGER IF EXISTS fail_second_timetable_batch');
  fixtureDb.close();
 }
 const firstPublish=await commit(final.candidateId,[approval.id],stamp);
 assert.equal((await commit(final.candidateId,[approval.id],stamp)).id,firstPublish.id);
 await commit(final.candidateId,[],stamp,409);
 const record=(await teacher.request('timetable/swaps')).find(s=>s.id===approval.id);
 assert.equal(record.status,'approved');assert.equal(record.reviewerName,'가상담당');
 assert.ok(record.publishedRevision>firstPublish.revision);
 await duty.request('timetable/'+firstPublish.id+'/cancel','POST',{candidateId:'',clientId:uid()},409);
 assert.equal((await teacher.request('timetable/day?date='+mondayText+'&classId='+firstClass)).slots[0].subject,'음악');
 assert.equal((await teacher.request('timetable/day?date='+thursday+'&classId='+firstClass)).slots[0].subject,'자율·자치활동');
 assert.deepEqual((await duty.request('timetable/bundles')).find(b=>b.id===bundle.id).slots,[pos(thursday,1),pos(thursday,2)]);
 check('bundle requests move all members together, wrong imports leave requests and official dates untouched, and matching multi-day publication approves exactly once');
 // Bundles named by class and subject: wherever those lessons share a period they move together, and a trade is only
 // offered when no teacher is doubled, no class loses a lesson and no bundle is split.
 const secondClass=(await duty.request('timetable/setup')).classes.find(c=>c.name==='1학년 2반').id;
 const tuesday=dayText(date(1)),wednesday=dayText(date(2));
 const at=(day,classId,period)=>({date:day,classId,period});
 const rule={id:uid(),name:'가상 영어 선택',members:[{classId:firstClass,subject:'영어'},{classId:secondClass,subject:'영어'}]};
 await teacher.request('timetable/base-lessons','GET',undefined,403);
 const taught=await duty.request('timetable/base-lessons');
 assert.equal(taught.find(l=>l.className==='1학년 1반'&&l.subject==='영어').hours,3);
 await teacher.request('timetable/bundle-rules','POST',rule,403);
 await duty.request('timetable/bundle-rules','POST',{...rule,members:rule.members.slice(0,1)},400);
 await duty.request('timetable/bundle-rules','POST',rule);
 await duty.request('timetable/bundle-rules','POST',{id:uid(),name:'겹치는 묶음',members:[rule.members[0],{classId:secondClass,subject:'국어'}]},409);
 assert.equal((await teacher.request('timetable/bundle-rules')).length,1);
 const week=[tuesday,wednesday],pick=at(tuesday,secondClass,1);
 const options=await teacher.request('timetable/swap-options','POST',{dates:week,dependencies:[],exchanges:[],pick});
 assert.deepEqual(options.map(o=>o.target),[at(tuesday,secondClass,2)]);
 assert.deepEqual(options[0].exchanges,[pair(pick,at(tuesday,secondClass,2)),pair(at(tuesday,firstClass,1),at(tuesday,firstClass,2))]);
 await teacher.request('timetable/swap-options','POST',{dates:week,dependencies:[],exchanges:[],pick:at(tuesday,firstClass,2)},403);
 assert.ok((await duty.request('timetable/swap-options','POST',{dates:week,dependencies:[],exchanges:[],pick:at(tuesday,firstClass,2)})).length>0);
 const drafted=await teacher.request('timetable/swap-plan','POST',{dates:week,dependencies:[],exchanges:options[0].exchanges});
 const cell=(rows,p)=>rows.slots.find(s=>s.position.date===p.date&&s.position.classId===p.classId&&s.position.period===p.period);
 assert.equal(cell(drafted,at(tuesday,firstClass,1)).lesson.subject,'영어');assert.equal(cell(drafted,at(tuesday,firstClass,1)).bundleName,rule.name);
 assert.equal(cell(drafted,pick).lesson.subject,'영어');assert.equal(cell(drafted,at(tuesday,secondClass,2)).mine,true);
 const send=(exchanges,status=200)=>teacher.request('timetable/swaps','POST',{id:uid(),revision:drafted.revision,exchanges,dependencies:[],reason:'선택과목 시간 조정'},status);
 assert.ok((await send(options[0].exchanges.slice(0,1),409)).error.includes('묶음'));
 const together=await send(options[0].exchanges);assert.equal(together.changes.length,4);
 const approve=(swapIds,clientId,status=200,actor=duty)=>actor.request('timetable/swaps/approve','POST',{candidateId:'',swapIds,clientId},status);
 await approve([together.id],uid(),403,teacher);await approve([],uid(),400);
 const approvalStamp=uid(),approvedBatch=await approve([together.id],approvalStamp);
 assert.equal((await approve([together.id],approvalStamp)).id,approvedBatch.id);
 assert.equal((await teacher.request('timetable/swaps')).find(s=>s.id===together.id).status,'approved');
 const after=async room=>(await teacher.request('timetable/day?date='+tuesday+'&classId='+room)).slots.slice(0,2).map(s=>s.subject+'/'+s.teacherName);
 assert.deepEqual(await after(firstClass),['영어/가상담임','수학/계정없음']);assert.deepEqual(await after(secondClass),['영어/둘째담임','국어/가상교사']);
 assert.ok((await homeroom.request('timetable/notices')).some(n=>n.date===tuesday));
 await duty.request('timetable/bundle-rules/'+rule.id,'DELETE');assert.equal((await duty.request('timetable/bundle-rules')).length,0);
 check('class-and-subject bundles trade periods together, only rule-keeping trades are offered, and the manager approves a request without a file');

 // A trade may leave a teacher in two classes for a moment; the next trade untangles it, and only an untangled request is sent.
 const wed=(room,period)=>at(wednesday,room,period);
 assert.deepEqual(await teacher.request('timetable/swap-options','POST',{dates:[wednesday],dependencies:[],exchanges:[],pick:wed(firstClass,1)}),[]);
 const chained=await teacher.request('timetable/swap-options','POST',{dates:[wednesday],dependencies:[],exchanges:[],pick:wed(firstClass,1),allowOverlap:true});
 assert.equal(chained.length,1);assert.equal(chained[0].overlap,true);
 const step=chained[0].exchanges;
 const tangled=await teacher.request('timetable/swap-plan','POST',{dates:[wednesday],dependencies:[],exchanges:step});
 assert.deepEqual(tangled.overlaps.map(p=>p.classId+'/'+p.period).sort(),[firstClass+'/2',secondClass+'/2'].sort());
 const sendSwap=(exchanges,status=200)=>teacher.request('timetable/swaps','POST',{id:uid(),revision:tangled.revision,exchanges,dependencies:[],reason:'연쇄 교체'},status);
 assert.ok((await sendSwap(step,409)).error.includes('겹칩'));
 const untangle=await teacher.request('timetable/swap-options','POST',{dates:[wednesday],dependencies:[],exchanges:step,pick:wed(secondClass,2),allowOverlap:true});
 const fix=untangle.find(o=>o.target.period===1);assert.equal(fix.overlap,false);
 const both=[...step,...fix.exchanges];
 assert.deepEqual((await teacher.request('timetable/swap-plan','POST',{dates:[wednesday],dependencies:[],exchanges:both})).overlaps,[]);
 const chain=await sendSwap(both);assert.equal(chain.changes.length,4);
 await teacher.request('timetable/swaps/'+chain.id+'/decision','POST',{status:'cancelled'});
 // 자동으로 정리해 보기: the server finds the trades that untangle it, and the request they make may be sent.
 const auto=await teacher.request('timetable/swap-untangle','POST',{dates:[wednesday],dependencies:[],exchanges:step});
 assert.ok(auto.length>=1,JSON.stringify(auto));
 const autoAll=[...step,...auto.flatMap(s=>s.exchanges)];
 assert.deepEqual((await teacher.request('timetable/swap-plan','POST',{dates:[wednesday],dependencies:[],exchanges:autoAll})).overlaps,[]);
 const autoChain=await sendSwap(autoAll);await teacher.request('timetable/swaps/'+autoChain.id+'/decision','POST',{status:'cancelled'});
 // 바꿀 시간 고르기 asks for one class only.
 const onlyFirst=await teacher.request('timetable/swap-plan','POST',{dates:[wednesday],dependencies:[],classes:[firstClass]});
 assert.ok(onlyFirst.slots.length>0&&onlyFirst.slots.every(s=>s.position.classId===firstClass));
 check('a trade may leave a teacher doubled while the board offers the trade that untangles it, and only an untangled request is sent');

 // A period a teacher marks as impossible is never offered or accepted for their lessons, whoever asks.
 const tue=(room,period)=>at(tuesday,room,period);
 const homeOptions=()=>homeroom.request('timetable/swap-options','POST',{dates:[tuesday],dependencies:[],exchanges:[],pick:tue(firstClass,1)});
 assert.deepEqual((await homeOptions()).map(o=>o.target),[tue(firstClass,2)]);
 const marked=await homeroom.request('timetable/unavailable','PUT',{dates:[tuesday],times:[{date:tuesday,period:2}]});
 assert.deepEqual(marked.map(m=>[m.date,m.period]),[[tuesday,2]]);
 assert.deepEqual(await homeOptions(),[]);
 // The timetable manager marks for any teacher with an account; another teacher cannot.
 await teacher.request('timetable/unavailable','PUT',{dates:[tuesday],times:[{date:tuesday,period:1}],teacherId:homeroom.user.id},403);
 const byDuty=await duty.request('timetable/unavailable','PUT',{dates:[tuesday],times:[{date:tuesday,period:1},{date:tuesday,period:2}],teacherId:homeroom.user.id});
 assert.deepEqual(byDuty.map(m=>m.period).sort(),[1,2]);assert.ok(byDuty.every(m=>m.teacherName==='가상담임'));
 await duty.request('timetable/unavailable','PUT',{dates:[tuesday],times:[{date:tuesday,period:2}],teacherId:homeroom.user.id});
 await duty.request('timetable/unavailable','PUT',{dates:[tuesday],times:[],teacherId:'0'.repeat(32)},404);
 const shown=await teacher.request('timetable/swap-plan','POST',{dates:[tuesday],dependencies:[]});
 assert.ok(shown.unavailable.some(u=>u.teacherName==='가상담임'&&u.date===tuesday&&u.period===2));
 const refused=await homeroom.request('timetable/swaps','POST',{id:uid(),revision:shown.revision,exchanges:[pair(tue(firstClass,1),tue(firstClass,2))],dependencies:[],reason:''},409);
 assert.ok(refused.error.includes('수업할 수 없다고'));
 await homeroom.request('timetable/unavailable','PUT',{dates:[tuesday],times:[{date:dayText(date(-7)),period:1}]},400);
 check('a period a teacher marks as impossible is shown on the board and no request may move their lesson into it');

 // A lesson may trade with one in another week, as far apart as the school allows: up to the week after next unless the manager says otherwise.
 const nextTue=dayText(date(8)),farTue=dayText(date(15));
 const acrossOptions=dates=>homeroom.request('timetable/swap-options','POST',{dates,dependencies:[],exchanges:[],pick:tue(firstClass,1)});
 const across=await acrossOptions([nextTue]);
 assert.ok(across.length>0&&across.every(o=>o.target.date===nextTue),JSON.stringify(across));
 assert.equal((await homeroom.request('timetable/swap-plan','POST',{dates:[nextTue],dependencies:[]})).swapWeeks,2);
 assert.equal((await homeroom.request('timetable/setup')).swapWeeks,2);
 await duty.request('timetable/swap-range','PUT',{weeks:1});
 assert.deepEqual(await acrossOptions([farTue]),[]);
 await teacher.request('timetable/swap-range','PUT',{weeks:0},403);await duty.request('timetable/swap-range','PUT',{weeks:9},400);
 assert.equal((await duty.request('timetable/swap-range','PUT',{weeks:0})).weeks,0);
 assert.deepEqual(await acrossOptions([nextTue]),[]);
 const acrossPlan=await homeroom.request('timetable/swap-plan','POST',{dates:[tuesday,nextTue],dependencies:[]});
 const sendAcross=status=>homeroom.request('timetable/swaps','POST',{id:uid(),revision:acrossPlan.revision,exchanges:across[0].exchanges,dependencies:[],reason:'다음 주와 교체'},status);
 assert.ok((await sendAcross(409)).error.includes('같은 주'));
 await duty.request('timetable/swap-range','PUT',{weeks:1});
 const sentAcross=await sendAcross();assert.equal(sentAcross.changes.length,across[0].exchanges.length*2);
 assert.ok(sentAcross.changes.some(c=>c.position.date===tuesday)&&sentAcross.changes.some(c=>c.position.date===nextTue));
 await homeroom.request('timetable/swaps/'+sentAcross.id+'/decision','POST',{status:'cancelled'});
 check('a lesson trades with one in the next week as far as the school allows, and the timetable manager sets how far');
 // Times kept out of trades (creative activities): the same weekday and period every week, set by the timetable manager.
 const fixTimes=(times,status)=>duty.request('timetable/fixed-times','PUT',times,status);
 await teacher.request('timetable/fixed-times','PUT',[{weekday:2,period:1,grade:0}],403);
 await fixTimes([{weekday:6,period:1,grade:0}],400);
 assert.deepEqual(await fixTimes([{weekday:2,period:1,grade:0}]),[{weekday:2,period:1,grade:0}]);
 assert.equal((await homeroom.request('timetable/setup')).fixedTimes.length,1);
 const fixedPlan=await homeroom.request('timetable/swap-plan','POST',{dates:[tuesday,nextTue],dependencies:[]});
 assert.ok(fixedPlan.slots.filter(s=>s.position.period===1).every(s=>s.fixed)&&fixedPlan.slots.filter(s=>s.position.period!==1).every(s=>!s.fixed));
 assert.deepEqual(await acrossOptions([nextTue]),[]);
 assert.ok((await sendAcross(403)).error.includes('교체하지 않는 시간'));
 const byManager=await duty.request('timetable/swap-options','POST',{dates:[nextTue],dependencies:[],exchanges:[],pick:tue(firstClass,1)});
 assert.deepEqual(byManager.map(o=>o.target),across.map(o=>o.target),'the timetable manager still trades a fixed lesson');
 // Another grade's fixed time leaves this class alone; a fixed target is never offered.
 await fixTimes([{weekday:2,period:1,grade:2}]);
 assert.ok((await acrossOptions([nextTue])).length>0);
 await fixTimes([{weekday:2,period:2,grade:0}]);
 assert.ok((await acrossOptions([nextTue])).every(o=>o.target.period!==2));
 assert.deepEqual(await fixTimes([]),[]);
 check('the timetable manager keeps weekly times out of trades, and only they trade lessons in them');
 // The rules change after a request is sent: it waits for review with the reason shown, and approving it is refused until they allow it again.
 const waiting=await sendAcross(),heldNow=async()=>(await duty.request('timetable/swaps')).find(s=>s.id===waiting.id);
 assert.equal((await heldNow()).status,'pending');assert.equal((await heldNow()).hold??null,null);
 await fixTimes([{weekday:2,period:1,grade:0}]);
 assert.equal((await heldNow()).status,'review');assert.ok((await heldNow()).hold.includes('교체하지 않는 시간'));
 assert.ok((await approve([waiting.id],uid(),409)).error.includes('교체하지 않는 시간'));
 await fixTimes([]);
 const landing=waiting.changes.find(c=>c.after.teacherName==='가상담임'&&c.before.teacherName!=='가상담임').position;
 await homeroom.request('timetable/unavailable','PUT',{dates:[landing.date],times:[{date:landing.date,period:landing.period}]});
 assert.equal((await heldNow()).status,'review');assert.ok((await heldNow()).hold.includes('수업할 수 없다고'));
 assert.ok((await approve([waiting.id],uid(),409)).error.includes('수업할 수 없다고'));
 await homeroom.request('timetable/unavailable','PUT',{dates:[landing.date],times:[]});
 assert.equal((await heldNow()).status,'pending');assert.equal((await heldNow()).hold??null,null);
 await homeroom.request('timetable/swaps/'+waiting.id+'/decision','POST',{status:'cancelled'});
 check('a request whose period is later kept out of trades or marked impossible shows why and cannot be approved');

 // Asked to empty a period, the server answers with whole requests that do it, same-day trades first.
 const week5=[0,1,2,3,4].map(n=>dayText(date(n)));
 const ideas=await teacher.request('timetable/swap-suggestions','POST',{dates:week5,dependencies:[],exchanges:[],vacate:[{date:wednesday,period:1}]});
 assert.ok(ideas.length>0,'no way found to empty Wednesday 1');
 for(const idea of ideas){
  const result=await teacher.request('timetable/swap-plan','POST',{dates:week5,dependencies:[],exchanges:idea.exchanges});
  assert.deepEqual(result.overlaps,[]);
  assert.ok(!result.slots.some(s=>s.mine&&s.position.date===wednesday&&s.position.period===1),'the asked period is still taken');
  assert.ok(!result.slots.some(s=>s.position.date===tuesday&&s.position.period===2&&s.lesson.teacherName==='가상담임'),'a marked period was used');
 }
 const firstOtherDay=ideas.findIndex(i=>!i.sameDay);
 assert.ok(firstOtherDay<0||ideas.slice(firstOtherDay).every(i=>!i.sameDay),'same-day ways come first');
 const tier=i=>i.sameDay?0:i.exchanges.every(e=>week5.includes(e.first.date)&&week5.includes(e.second.date))?1:2;
 assert.deepEqual(ideas.map(tier),ideas.map(tier).sort(),'same day, then the rest of the week, then the next week');
 const suggested=await teacher.request('timetable/swaps','POST',{id:uid(),revision:shown.revision,exchanges:ideas[0].exchanges,dependencies:[],reason:'출장'});
 await teacher.request('timetable/swaps/'+suggested.id+'/decision','POST',{status:'cancelled'});
 await teacher.request('timetable/swap-suggestions','POST',{dates:week5,dependencies:[],exchanges:[],vacate:[{date:tuesday,period:1}]},400);
 check('a period to empty gets whole requests that free it, keep every rule and marked period, and list same-day trades first');
 // When nothing in its own week will do, the helper looks in the weeks lessons may trade across, and no further.
 const allWeek=week5.flatMap(d=>[1,2].map(period=>({date:d,period})));
 await teacher.request('timetable/unavailable','PUT',{dates:week5,times:allWeek});
 const later=await teacher.request('timetable/swap-suggestions','POST',{dates:week5,dependencies:[],exchanges:[],vacate:[{date:wednesday,period:1}]});
 assert.ok(later.length>0&&later.every(i=>i.exchanges.some(e=>!week5.includes(e.second.date)||!week5.includes(e.first.date))),JSON.stringify(later));
 assert.ok(later.every(i=>i.exchanges.flatMap(e=>[e.first.date,e.second.date]).every(d=>d<dayText(date(14)))),'searched past the allowed range');
 // Each trade on its own stays within the range (a week apart at most), so every way the helper offers can be sent as it is.
 const weekOf=d=>Math.floor((Date.parse(d+'T00:00:00Z')/86400000+3)/7);
 assert.ok(later.every(i=>i.exchanges.every(e=>Math.abs(weekOf(e.first.date)-weekOf(e.second.date))<=1)),'a trade reaches further than the range');
 const laterPlan=await teacher.request('timetable/swap-plan','POST',{dates:week5,dependencies:[]});
 for(const idea of later){const sent=await teacher.request('timetable/swaps','POST',{id:uid(),revision:laterPlan.revision,exchanges:idea.exchanges,dependencies:[],reason:'출장'});await teacher.request('timetable/swaps/'+sent.id+'/decision','POST',{status:'cancelled'});}
 await duty.request('timetable/swap-range','PUT',{weeks:0});
 assert.deepEqual(await teacher.request('timetable/swap-suggestions','POST',{dates:week5,dependencies:[],exchanges:[],vacate:[{date:wednesday,period:1}]}),[]);
 await duty.request('timetable/swap-range','PUT',{weeks:1});
 await teacher.request('timetable/unavailable','PUT',{dates:week5,times:[]});
 check('the swap helper finds trades in the next week when its own week has none, within the range the school allows');
 // Two accounts share one name: the name alone cannot tell them apart, so the manager picks an account for each subject it teaches, once.
 const twinA=await person('same-a','가상동명'),twinB=await person('same-b','가상동명');
 const twins=book([{},{},{},{1:'전체시간표 (강의실)'},{1:`${year} 학년도 ${semester} 학기 1 학년`},{1:'일자',2:'교시',3:'1학년'},{3:'1(1학년 1반)',4:'2(1학년 2반)'},{1:caption(4),2:'1.0',3:'수학(가상동명)',4:'영어(가상동명)'},{2:'2.0',3:lesson(1,4,1),4:lesson(2,4,1)}],['B8:B9']);
 const twinDraft=await duty.upload(twins,'동명이인.xlsx');const listed=twinDraft.teachers.find(t=>t.source==='가상동명');
 assert.deepEqual([...listed.candidates].sort(),[twinA.user.id,twinB.user.id].sort());assert.deepEqual(listed.subjects.map(s=>[s.subject,s.linked]).sort(),[['수학',null],['영어',null]]);
 const teacherOf=(result,classId)=>result.batch.cells.find(c=>c.classId===classId&&c.period===1).teacherId;
 const linked=await duty.request('timetable/preview','POST',{draftId:twinDraft.draftId,draftIds:[twinDraft.draftId],start:'',end:'',classes:[],teachers:[{source:'가상동명',subject:'수학',id:twinA.user.id},{source:'가상동명',subject:'영어',id:twinB.user.id}]});
 assert.equal(teacherOf(linked,firstClass),twinA.user.id);assert.equal(teacherOf(linked,secondClass),twinB.user.id);
 const again2=await duty.upload(twins,'동명이인.xlsx');
 assert.deepEqual(again2.teachers.find(t=>t.source==='가상동명').subjects.map(s=>[s.subject,s.linked]).sort(),[['수학',twinA.user.id],['영어',twinB.user.id]]);
 const remembered=await duty.request('timetable/preview','POST',{draftId:again2.draftId,draftIds:[again2.draftId],start:'',end:'',classes:[],teachers:[]});
 assert.equal(teacherOf(remembered,firstClass),twinA.user.id);assert.equal(teacherOf(remembered,secondClass),twinB.user.id);
 await duty.request('timetable/preview','POST',{draftId:again2.draftId,draftIds:[again2.draftId],start:'',end:'',classes:[],teachers:[{source:'가상동명',subject:'수학',id:twinA.user.id},{source:'가상동명',subject:'수학',id:twinB.user.id}]},400);
 check('same-named teachers are told apart by subject: the manager picks an account per subject once and later uploads reuse it');
 // A classroom file as a school takes it from NEIS: a stretch of dates with one already gone, a Saturday off, a school festival and
 // an exam whose cell names two people. The day gone and the Saturday are left out; the festival and the exam show by name, as nobody's lesson.
 const gone=new Date(date(0));gone.setUTCDate(gone.getUTCDate()-14);
 const cap=d=>`${dayText(d).replaceAll('-','.')}.\n(${'일월화수목금토'[d.getUTCDay()]}요일)`;
 const neisHead=[{},{},{},{1:'전체시간표 (강의실)'},{1:`${year} 학년도 ${semester} 학기 1 학년`},{1:'일자',2:'교시',3:'1학년'},{3:'1(1학년 1반)',4:'2(1학년 2반)'}];
 const goneRow={1:cap(gone),2:'1.0',3:lesson(1,0,0),4:lesson(2,0,0)};
 const month=book([...neisHead,goneRow,{1:cap(date(0)),2:'1.0',3:lesson(1,0,0),4:lesson(2,0,0)},{2:'2.0',3:lesson(1,0,1),4:lesson(2,0,1)},
  {1:cap(date(1)),2:'1.0',3:'춘당제',4:'춘당제'},{2:'2.0',3:'2차 시험-국어(가상교사_가상담당)',4:'2차 시험-국어(가상교사_가상담당)'},{1:cap(date(5)),2:'1.0',3:'토요휴업일',4:'토요휴업일'}],
  ['B9:B10','B11:B12']);
 const monthDraft=await duty.upload(month,'1학년 강의실별 조회(기간).xlsx');const read=monthDraft.workbook.cells;
 assert.ok(!read.some(c=>c.date===dayText(date(5))));
 const festival=read.find(c=>c.date===dayText(date(1))&&c.classKey==='1학년 1반'&&c.period===1);assert.deepEqual([festival.subject,festival.teacher],['춘당제','']);
 const exam=read.find(c=>c.date===dayText(date(1))&&c.classKey==='1학년 1반'&&c.period===2);assert.deepEqual([exam.subject,exam.teacher],['2차 시험-국어','']);
 check('a NEIS classroom file reads days off, festivals and exams by name as nobody\'s lesson, and leaves out a Saturday off');
 const monthPreview=await duty.request('timetable/preview','POST',{draftId:monthDraft.draftId,draftIds:[monthDraft.draftId],start:'',end:'',classes:[],teachers:[]});
 assert.equal(monthPreview.pastDays,1);assert.deepEqual(monthPreview.batches.map(b=>b.start),[mondayText,dayText(date(1))]);
 assert.ok(monthPreview.undone.some(u=>u.date===mondayText&&u.className==='1학년 1반'&&u.period===1&&u.subject==='음악'&&u.fileSubject==='자율·자치활동'),JSON.stringify(monthPreview.undone));
 assert.ok(monthPreview.undone.every(u=>[mondayText,dayText(date(1))].includes(u.date)&&u.subject!==u.fileSubject));
 const goneDraft=await duty.upload(book([...neisHead,goneRow]),'지난 주.xlsx');
 assert.match(JSON.stringify(await duty.request('timetable/preview','POST',{draftId:goneDraft.draftId,draftIds:[goneDraft.draftId],start:'',end:'',classes:[],teachers:[]},400)),/모두 지난 날/);
 check('days already gone stay as they were, and swaps approved here that the file would undo are listed before publishing');
 const setting='admin/timetable-feature', status='timetable/status';
 // Optional menus: every signed-in teacher reads them, only the administrator changes them.
 assert.deepEqual(await teacher.request('features'),{timetable:true,chat:true,tasks:true,survey:true,calendar:true,rooms:true,remote:true,courses:true,ai:true});
 await new Client(base0).request('features','GET',undefined,401);
 await duty.request('admin/features','POST',{name:'chat',enabled:false},403);
 await admin.request('admin/features','POST',{name:'mail',enabled:false},400);
 await admin.request('admin/features','POST',{name:'chat'},400);
 assert.equal((await admin.request('admin/features','POST',{name:'chat',enabled:false})).chat,false);
 assert.equal((await teacher.request('features')).chat,false);
 assert.ok(Array.isArray(await teacher.request('chats')),'a hidden menu keeps its data');
 assert.deepEqual(await teacher.request(status),{enabled:true});
 await new Client(base0).request(status,'GET',undefined,401);
 await duty.request(setting,'POST',{enabled:false},403);
 await admin.request(setting,'POST',{},400);
 await admin.request(setting,'POST',{enabled:false});
 assert.deepEqual(await teacher.request(status),{enabled:false});
 for(const route of ['timetable/setup','timetable/day','timetable/history','timetable/swaps','timetable/bundles'])
  await admin.request(route,'GET',undefined,403);
 assert.deepEqual(await teacher.request('timetable/notices'),[]);
 await duty.upload(classroom,'시간표.xlsx',403);
 await teacher.request('timetable/swap-plan','POST',{dates:[mondayText],dependencies:[]},403);
 assert.ok(Array.isArray(await teacher.request('messages?box=received')));
 await stop();await start();
 const restoredAdmin=await new Client(base0).login();
 assert.deepEqual(await restoredAdmin.request(status),{enabled:false});
 const menus=await restoredAdmin.request('features');assert.deepEqual([menus.timetable,menus.chat,menus.survey],[false,false,true]);
 assert.equal((await restoredAdmin.request('admin/features','POST',{name:'timetable',enabled:true})).timetable,true);
 assert.equal((await restoredAdmin.request('admin/features','POST',{name:'chat',enabled:true})).chat,true);
 await restoredAdmin.request(setting,'POST',{enabled:true});
 assert.deepEqual(await restoredAdmin.request(status),{enabled:true});
 assert.equal((await restoredAdmin.request('timetable/swaps')).find(s=>s.id===approval.id).status,'approved');
 assert.equal((await restoredAdmin.request('timetable/day?date='+mondayText+'&classId='+firstClass)).slots[0].subject,'음악');
 check('only administrators can toggle timetables, disabled data is inaccessible, the setting survives a restart and re-enabling restores the timetable and requests');
 check('optional menus are read by every teacher and switched only by the administrator; the choice survives a restart and hides no data');
}catch(e){console.error(logs.slice(-2500));throw e;}
finally{await stop();}
