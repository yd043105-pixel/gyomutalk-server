import assert from 'node:assert/strict';
import {spawn} from 'node:child_process';
import {randomUUID} from 'node:crypto';
import {mkdirSync,existsSync} from 'node:fs';
import net from 'node:net';
import path from 'node:path';
import zlib from 'node:zlib';
import {startScriptHost} from './course-script-host.mjs';

// 특별활동 신청 (first come, first served) from roster to seats, against a local stand-in for Google that runs the very script a school pastes.
// Every name here is synthetic.
const root=process.cwd(),sdk=path.join(root,'.tools/dotnet/dotnet.exe'),dotnet=existsSync(sdk)?sdk:'dotnet';
const data=path.join(process.env.YY_TEST_DATA_ROOT??path.join(root,'.test-data'),'activity-signup-'+randomUUID());mkdirSync(data,{recursive:true});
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
 async login(username='admin'){this.csrf=(await this.request('session')).csrfToken;await this.request('login','POST',{username,password,rememberLogin:false});const s=await this.request('session');this.csrf=s.csrfToken;this.user=s.user;await this.request('activities/unlock','POST',{password});return this;}
 upload(bytes,name,status=200){const form=new FormData();form.set('file',new Blob([bytes]),name);return this.request('activities/students/read','POST',form,status);}
}
const bytes=s=>Buffer.from(s.replace(/-/g,'+').replace(/_/g,'/'),'base64');
const me=hash=>JSON.parse(bytes(hash).toString());
const at=minutes=>new Date(Date.now()+9*3_600_000+minutes*60_000).toISOString().slice(0,16).replace('T',' ');

const host=await startScriptHost(await port());
const base0='http://127.0.0.1:'+await port(),dll=path.join(root,'src/SchoolMessenger.Server/bin/Debug/net10.0/SchoolMessenger.Server.dll');
let server,logs='';
async function start(){
 server=spawn(dotnet,[dll,'--urls',base0],{cwd:path.dirname(dll),env:{...process.env,ASPNETCORE_ENVIRONMENT:'Development',School__DataDirectory:data,School__AdminPassword:password,School__LoginLimitPerMinute:'300',Courses__TestScriptUrl:host.url},windowsHide:true});
 server.stdout.on('data',b=>logs+=b);server.stderr.on('data',b=>logs+=b);
 for(let i=0;;i++){try{if((await fetch(base0+'/health')).ok)break;}catch{}if(i>150||server.exitCode!==null)throw Error('Server did not start\n'+logs);await new Promise(r=>setTimeout(r,100));}
}
async function stop(){if(server?.exitCode===null&&server.signalCode===null){const done=new Promise(r=>server.once('exit',r));server.kill();await done;}}
try{
 await start();
 const admin=await new Client(base0).login();
 const person=async(username,name)=>{await admin.request('admin/users','POST',{username,name,department:'가상부서',password,isAdmin:false,canBroadcast:false});return new Client(base0).login(username);};
 const duty=await person('course-a','가상교육과정'),teacher=await person('teacher-a','가상교사');

 await teacher.request('courses/access','GET',undefined,404);
 assert.equal((await teacher.request('activities/access')).manager,false);await teacher.request('activities/setup','GET',undefined,403);
 assert.equal((await admin.request('activities/access')).manager,false);await admin.request('activities/students','GET',undefined,403);
 await admin.request('admin/office/permissions','POST',{userId:duty.user.id,calendarManager:false,roomManager:false,courseManager:true});
 await admin.request('admin/office/permissions','POST',{userId:duty.user.id,calendarManager:true,roomManager:false});
 assert.equal((await duty.request('activities/access')).manager,true);
 assert.equal((await admin.request('admin/office/permissions')).find(p=>p.userId===duty.user.id).courseManager,true);
 check('only the sign-up duty opens 특별활동 신청, administrators included; the old 수강신청 address is gone so older programs hide the menu');

 const {code}=await duty.request('activities/script');assert.match(code,/var SECRET = '[A-Za-z0-9_-]{43}'/);assert.match(code,/var VERSION = 2;/);
 assert.ok(!/SpreadsheetApp/.test(code),'the script needs no spreadsheet, so Google asks for no permission');
 host.load(code);
 await duty.request('activities/connect','POST',{url:'https://example.com/exec'},400);
 assert.equal((await duty.request('activities/connect','POST',{url:host.url})).scriptCurrent,true);
 assert.equal((await duty.request('activities/setup')).connected,true);
 check('the program writes a school-specific script and checks the pasted web app address by talking to it');

 const neis=book([{0:'2026학년도 학생 명렬표'},{},{0:'학년',1:'반',2:'번호',3:'성명',4:'성별'},
  {0:'1',1:'1',2:'1',3:'가상일',4:'남'},{0:'1',1:'1',2:'2',3:'가상이',4:'여'},{0:'1',1:'2',2:'1',3:'가상삼',4:'남'},{0:'1',1:'2',2:'2',3:'가상사',4:'여'},{},{0:'계',3:'4명'}]);
 const read=await duty.upload(neis,'1학년 명렬표.xlsx');
 assert.equal(read.students.length,4);assert.equal(read.skipped,1);assert.deepEqual(read.students[0],{grade:1,classNo:1,number:1,name:'가상일'});
 await duty.upload(Buffer.from('not a workbook'),'명단.xlsx',400);
 await duty.upload(Buffer.from([0xd0,0xcf,0x11,0xe0,0xa1,0xb1,0x1a,0xe1]),'명단.xls',400);
 const pasted=await duty.request('activities/students/read','POST',{text:'2학년 명단\n학번\t이름\n20301\t가상오\n20302\t가상육\n'});
 assert.deepEqual(pasted.students.map(s=>[s.grade,s.classNo,s.number,s.name]),[[2,3,1,'가상오'],[2,3,2,'가상육']]);
 assert.match((await duty.upload(Buffer.from('﻿반,번호,"성명"\n1,1,가상칠\n','utf8'),'1학년.csv',400)).error,/머리글/);
 check('a NEIS list is read from its header row (학년·반·번호·성명, 학번·성명, or a grade in the title), from .xlsx, .csv or pasted rows');

 assert.equal((await duty.request('activities/students/import','POST',{grades:[1,2],students:[...read.students,...pasted.students]})).added,6);
 await duty.request('activities/students','POST',{grade:2,classNo:3,number:3,name:'가상팔'});
 await duty.request('activities/students','POST',{grade:2,classNo:3,number:3,name:'가상팔'},409);
 const eighth=(await duty.request('activities/students')).find(s=>s.name==='가상팔');await duty.request(`activities/students/${eighth.id}/delete`,'POST');
 assert.equal((await duty.request('activities/students')).length,6);
 check('the roster is filled from the list and a student can be added or removed one at a time');

 // 1학년 opens now, 2학년 in an hour. 밴드 has 2 seats for everyone, 로봇 1 seat per grade, 독서 5 for 2학년 only.
 const acts=[{name:'밴드',note:'음악실',seats:{'0':2}},{name:'로봇',seats:{'1':1,'2':1}},{name:'독서',seats:{'1':0,'2':5}}];
 const form=(o={})=>({title:'2027 동아리 신청',grades:[1,2],opens:{'1':at(-5),'2':at(60)},closes:at(24*60),max:2,activities:acts,...o});
 await duty.request('activities/rounds','POST',form({max:0}),400);
 await duty.request('activities/rounds','POST',form({closes:at(-10)}),400);
 await duty.request('activities/rounds','POST',form({activities:[{name:'빈 활동',seats:{'1':0,'2':0}}]}),400);
 await duty.request('activities/rounds','POST',form({opens:{'1':at(-5)}}),400);
 const {id}=await duty.request('activities/rounds','POST',form());
 const saved=(await duty.request(`activities/rounds/${id}/results`)).round.activities;const [band,robot,books]=saved.map(a=>a.id);
 assert.deepEqual(saved.map(a=>a.seats),[{'0':2},{'1':1,'2':1},{'1':0,'2':5}]);
 assert.equal((await duty.request(`activities/rounds/${id}/publish`,'POST')).students,6);
 assert.ok(![...host.props.values()].some(v=>v.includes('가상')),'Google keeps no names');
 const links=await duty.request(`activities/rounds/${id}/links`);assert.equal(links.length,6);
 const link=name=>{const l=links.find(l=>l.name===name);const u=new URL(l.link);assert.equal(u.origin+u.pathname,host.url);assert.equal(u.searchParams.get('r'),id);return{token:u.searchParams.get('t'),me:me(u.hash.slice(1))};};
 const one=link('가상일');assert.deepEqual(one.me,{n:'가상일',g:1,c:1,no:1});
 const page=host.context.load(id,one.token);assert.deepEqual(page.acts.map(a=>[a.name,a.seats,a.left]),[['밴드',2,2],['로봇',1,1]]);assert.equal(page.max,2);
 assert.equal(host.context.load(id,'x'.repeat(22)).error,'gone');assert.equal(host.context.load('f'.repeat(32),one.token).error,'gone');
 check('each student link carries the name after #; Google gets only random tokens; a student sees only the activities of their grade with seats left');

 const S=name=>link(name).token,take=(name,act)=>host.context.take(id,S(name),act),drop=(name,act)=>host.context.drop(id,S(name),act);
 assert.deepEqual(take('가상일',band).mine,[band]);assert.equal(take('가상일',robot).error,undefined);
 let r=take('가상일',band);assert.deepEqual(r.mine,[band,robot]);
 assert.equal(host.context.take(id,S('가상일'),books).error,'gone');
 assert.deepEqual(take('가상오',band).error,'early');assert.deepEqual(take('가상오',band).mine,[]);
 r=take('가상이',robot);assert.equal(r.error,'full');assert.equal(r.acts.find(a=>a.id===robot).left,0);
 assert.equal(take('가상이',band).error,undefined);
 r=take('가상삼',band);assert.equal(r.error,'full');
 drop('가상일',robot);assert.deepEqual(take('가상이',robot).mine,[band,robot]);
 assert.equal(host.context.take(id,S('가상이'),band).error,undefined,'taking what one has already is no error');
 check('a student takes up to the number allowed, a full activity says so, giving a seat back opens it at once, and nothing opens before the grade\'s minute');

 // Two clicks waiting at once: the earlier one gets the last seat, whatever order the keys are read in.
 drop('가상이',band);
 host.props.set('q:'+S('가상사'),JSON.stringify({r:id,i:'later',a:band,o:1,t:Date.now()+20}));
 host.props.set('q:'+S('가상삼'),JSON.stringify({r:id,i:'first',a:band,o:1,t:Date.now()+10}));
 host.context.seat_(id);
 assert.equal(JSON.parse(host.cache.get('x:'+S('가상삼'))).e,null);assert.equal(JSON.parse(host.cache.get('x:'+S('가상사'))).e,'full');
 assert.equal(host.context.load(id,S('가상삼')).acts.find(a=>a.id===band).left,0);
 r=take('가상사',robot);assert.equal(r.error,'full');assert.ok(![...host.props.keys()].some(k=>k==='q:'+S('가상사')),'an answered click leaves the store');
 check('clicks waiting together are seated in the order they arrived, and the overbooking never happens');

 let result=await duty.request(`activities/rounds/${id}/refresh`,'POST');
 const picks=name=>result.students.find(s=>s.name===name).picks.map(p=>p.activity);
 assert.deepEqual([picks('가상일'),picks('가상이'),picks('가상삼'),picks('가상사')],[[band],[robot],[band],[]]);
 assert.equal((await duty.request('activities/rounds'))[0].signed,3);
 check('results list each student\'s seats from Google');

 await duty.request(`activities/rounds/${id}/add`,'POST',{studentId:result.students.find(s=>s.name==='가상사').id,activity:band},502);
 result=await duty.request(`activities/rounds/${id}/add`,'POST',{studentId:result.students.find(s=>s.name==='가상오').id,activity:books});
 assert.deepEqual(picks('가상오'),[books]);
 result=await duty.request(`activities/rounds/${id}/add`,'POST',{studentId:result.students.find(s=>s.name==='가상일').id,activity:robot},502);
 result=await duty.request(`activities/rounds/${id}/drop`,'POST',{studentId:(await duty.request(`activities/rounds/${id}/results`)).students.find(s=>s.name==='가상이').id,activity:robot});
 result=await duty.request(`activities/rounds/${id}/add`,'POST',{studentId:result.students.find(s=>s.name==='가상일').id,activity:robot});
 assert.deepEqual(picks('가상일'),[band,robot]);assert.deepEqual(picks('가상이'),[]);
 check('the duty puts a student in before their grade opens or takes one out; the seat counts like any other and a full activity refuses');

 await duty.request(`activities/rounds/${id}`,'POST',form({activities:saved.map(a=>a.id===band?{...a,seats:{'0':1}}:a)}),409);
 await duty.request(`activities/rounds/${id}`,'POST',form({activities:saved.filter(a=>a.id!==band)}),409);
 await duty.request(`activities/rounds/${id}`,'POST',form({title:'2027 동아리 신청(추가 모집)',activities:saved.map(a=>a.id===band?{...a,seats:{'0':4}}:a)}));
 r=host.context.load(id,S('가상사'));assert.equal(r.title,'2027 동아리 신청(추가 모집)');assert.equal(r.acts.find(a=>a.id===band).left,2);
 assert.deepEqual(host.context.load(id,one.token).mine,[band,robot]);
 check('after seats are taken the duty may add seats and rename, not cut below the students in; the change reaches student pages at once and seats stay');

 result=await duty.request(`activities/rounds/${id}/cancel`,'POST',{activity:robot});
 assert.deepEqual(result.round.activities.map(a=>a.name),['밴드','독서']);assert.deepEqual(picks('가상일'),[band]);
 assert.equal(host.context.load(id,one.token).acts.length,1);assert.deepEqual(host.context.load(id,one.token).mine,[band]);
 check('폐강 takes an activity off with its seats, so its students may pick another');

 const who=name=>result.students.find(s=>s.name===name).id;
 result=await duty.request(`activities/rounds/${id}/results`);
 await duty.request(`activities/rounds/${id}/add-many`,'POST',{studentIds:[who('가상이'),who('가상사'),who('가상오')],activity:band},502);
 assert.deepEqual([picks('가상이'),picks('가상사')],[[],[]]);assert.equal(host.context.load(id,S('가상이')).acts.find(a=>a.id===band).left,2);
 result=await duty.request(`activities/rounds/${id}/add-many`,'POST',{studentIds:[who('가상이'),who('가상사')],activity:band});
 assert.deepEqual([picks('가상이'),picks('가상사')],[[band],[band]]);assert.equal(host.context.load(id,S('가상사')).acts.find(a=>a.id===band).left,0);
 await duty.request(`activities/rounds/${id}/add-many`,'POST',{studentIds:[],activity:band},400);
 await teacher.request(`activities/rounds/${id}/add-many`,'POST',{studentIds:[who('가상이')],activity:band},403);
 result=await duty.request(`activities/rounds/${id}/drop`,'POST',{studentId:who('가상사'),activity:band});
 check('several students not signed up go into one activity at once, all or none: too few seats changes nothing');

 const second=(await duty.request('activities/students')).find(s=>s.name==='가상이');
 await duty.request(`activities/students/${second.id}`,'POST',{grade:1,classNo:1,number:1,name:'가상이'},409);
 assert.equal((await duty.request(`activities/students/${second.id}`,'POST',{grade:1,classNo:3,number:9,name:'가상이수정'})).gradeChanged,false);
 const renamed=(await duty.request(`activities/rounds/${id}/links`)).find(l=>l.name==='가상이수정');
 assert.equal(new URL(renamed.link).searchParams.get('t'),S('가상이'));assert.deepEqual(me(new URL(renamed.link).hash.slice(1)),{n:'가상이수정',g:1,c:3,no:9});
 assert.deepEqual(host.context.load(id,S('가상이')).mine,[band]);assert.ok(![...host.props.values()].some(v=>v.includes('가상')),'Google still keeps no names');
 assert.equal((await duty.request(`activities/students/${second.id}`,'POST',{grade:2,classNo:3,number:9,name:'가상이수정'})).gradeChanged,true);
 r=host.context.load(id,S('가상이'));assert.deepEqual(r.mine,[]);assert.deepEqual(r.acts.map(a=>a.name),['밴드','독서']);
 result=await duty.request(`activities/rounds/${id}/refresh`,'POST');assert.deepEqual(picks('가상이수정'),[]);
 await duty.request(`activities/students/${second.id}`,'POST',{grade:4,classNo:1,number:1,name:'x'},400);
 await duty.request(`activities/students/${'0'.repeat(32)}`,'POST',{grade:1,classNo:9,number:9,name:'x'},404);
 check('the duty fixes a student\'s class, number and name without touching Google or the link; a new grade drops their seats and follows the new grade');

 await duty.request('activities/lock','POST');
 await duty.request('activities/students','GET',undefined,423);
 await duty.request('activities/unlock','POST',{password:'wrong'},400);
 await duty.request('activities/students','GET',undefined,423);
 await duty.request('activities/unlock','POST',{password});
 await duty.request('activities/students');
 check('the window opens with the teacher\'s own password again; locked, nothing answers; a wrong password keeps it locked');

 const fourth=(await duty.request('activities/students')).find(s=>s.name==='가상삼');await duty.request(`activities/students/${fourth.id}/delete`,'POST');
 assert.equal(host.context.load(id,S('가상삼')).error,'gone');assert.equal(host.context.load(id,S('가상사')).acts.find(a=>a.id===band).left,3);
 assert.deepEqual(host.context.load(id,one.token).mine,[band]);
 check('a student taken off the roster loses their link and frees their seat on Google at once; the others keep theirs');

 const late=await duty.request('activities/rounds','POST',form({title:'지난 신청',opens:{'1':at(-120),'2':at(-120)},closes:at(-60)}));await duty.request(`activities/rounds/${late.id}/publish`,'POST');
 const lateToken=new URL((await duty.request(`activities/rounds/${late.id}/links`))[0].link).searchParams.get('t');
 assert.equal(host.context.take(late.id,lateToken,band).error,'closed');
 check('a round past its deadline refuses taking and giving back');

 await teacher.request(`activities/rounds/${id}/links`,'GET',undefined,403);
 await admin.request('admin/features','POST',{name:'courses',enabled:false});
 assert.equal((await duty.request('activities/access')).manager,false);await duty.request(`activities/rounds/${id}/results`,'GET',undefined,403);
 await admin.request('admin/features','POST',{name:'courses',enabled:true});
 assert.equal((await duty.request(`activities/rounds/${id}/results`)).students.length,5);
 check('an administrator can switch 특별활동 신청 off for the school; its data comes back when switched on');

 await duty.request(`activities/rounds/${late.id}/delete`,'POST');
 assert.ok(![...host.props.keys()].some(k=>k.includes(late.id)));assert.equal(host.context.load(late.id,lateToken).error,'gone');
 assert.equal((await duty.request('activities/rounds')).length,1);
 check('deleting a round takes it off Google too');

 const before=(await duty.request('activities/script')).code;
 await duty.request('activities/secret','POST');
 assert.equal((await duty.request('activities/setup')).scriptCurrent,false);
 await duty.request(`activities/rounds/${id}/refresh`,'POST',undefined,502);
 const after=(await duty.request('activities/script')).code;assert.notEqual(after,before);
 host.load(after);assert.equal((await duty.request('activities/connect','POST',{url:host.url})).scriptCurrent,true);
 assert.equal((await duty.request(`activities/rounds/${id}/refresh`,'POST')).students.filter(s=>s.picks.length).length,2);
 check('a new Google key stops the old script at once; after pasting the new code the seats are all still there');

 await stop();await start();
 assert.equal((await (await new Client(base0).login('course-a')).request(`activities/rounds/${id}/results`)).students.filter(s=>s.picks.length).length,2);
 check('everything survives a server restart');
}catch(error){console.error(logs);throw error;}
finally{await stop();await host.close();}
