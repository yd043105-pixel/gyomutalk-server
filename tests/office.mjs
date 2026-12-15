import assert from 'node:assert/strict';
import {randomUUID} from 'node:crypto';
import {DatabaseSync} from 'node:sqlite';
import path from 'node:path';
import {readFileSync} from 'node:fs';

export async function officeChecks({Client,admin,password,address,data,check,start,stop,ready}){
 const id=()=>randomUUID().replaceAll('-',''),personal='Personal-'+randomUUID();
 const request={loginName:'김교사.검증',name:'김교사',department:'수업부',seatIp:'192.168.20.42',temporaryPassword:password};
 const registered=await admin.request('/api/admin/staff','POST',request);assert.equal(registered.activationCode,undefined);assert.ok(registered.expiresAt>Date.now()+29*86400000);
 await admin.request('/api/admin/staff','POST',{...request,loginName:'다른교사.검증'},409);
 const teacher=new Client();await teacher.login(request.loginName,true);assert.equal(teacher.user.activationRequired,true);
 assert.ok(!teacher.loginCookieHeaders.some(h=>h.startsWith('SchoolMessenger.Session=')&&/expires=/i.test(h)));
 for(const route of ['/api/messages','/api/attachments/not-real/download','/api/office/setup','/api/external-announcements/setup','/api/password','/hub/negotiate?negotiateVersion=1','/remote/negotiate?negotiateVersion=1']){const post=route.includes('negotiate')||route==='/api/password';await teacher.request(route,post?'POST':'GET',post?{}:undefined,403);}
 check('temporary account cannot persist login or access messages, files, password bypass, office APIs or realtime transports');
 await teacher.request('/api/activate','POST',{newPassword:password},400);
 // An account nobody signed in to stops accepting its first password once the period is over.
 const db=new DatabaseSync(path.join(data,'school.db')); db.exec('PRAGMA busy_timeout=5000');
 const due=db.prepare('SELECT ExpiresAt FROM StaffProfiles WHERE UserId=?').get(registered.id).ExpiresAt;
 db.prepare('UPDATE StaffProfiles SET ExpiresAt=? WHERE UserId=?').run(Date.now()-1,registered.id);
 await teacher.request('/api/activate','POST',{newPassword:personal},410);
 const late=new Client();late.csrf=(await late.request('/api/session')).csrfToken;assert.ok((await late.request('/api/login','POST',{username:request.loginName,password},401)).error.includes('계정 초기화'));
 db.prepare('UPDATE StaffProfiles SET ExpiresAt=? WHERE UserId=?').run(due,registered.id);db.close();
 const old=new Client();old.cookies=new Map(teacher.cookies);old.csrf=teacher.csrf;
 // A number from an earlier program is ignored, whatever it says.
 await teacher.request('/api/activate','POST',{code:'X'.repeat(20),newPassword:personal});
 await old.request('/api/messages','GET',undefined,401);
 teacher.csrf=(await teacher.request('/api/session')).csrfToken;
 await teacher.request('/api/login','POST',{username:request.loginName,password},401);
 await teacher.login(request.loginName,false,personal);assert.equal(teacher.user.activationRequired,false);
 check('first setup needs the current terms and a different personal password, no separate number; an unused first password expires and initial sessions are revoked');
 const peer=new Client();const other=await admin.request('/api/admin/users','POST',{username:'office.peer',name:'다른교사',department:'수업부',password,isAdmin:false,canBroadcast:false});await peer.login('office.peer');
 const rosterPath='/api/admin/roster-folders', readRoster='/api/roster-folders';
 const rootFolder={id:id(),parentId:null,name:'가상 프로젝트',memberIds:[registered.id]};
 const childFolder={id:id(),parentId:rootFolder.id,name:'준비팀',memberIds:[registered.id,other.id]};
 const rosterValues={revision:0,folders:[rootFolder,childFolder]};
 await teacher.request(rosterPath,'PUT',rosterValues,403);
 await teacher.request(rosterPath,'GET',undefined,403);
 await new Client().request(readRoster,'GET',undefined,401);
 await admin.request(rosterPath,'PUT',{revision:0,folders:[...rosterValues.folders,{...childFolder,id:id(),parentId:childFolder.id}]},400);
 await admin.request(rosterPath,'PUT',{revision:0,folders:[{...rootFolder,parentId:rootFolder.id}]},400);
 await admin.request(rosterPath,'PUT',{revision:0,folders:[{...rootFolder,name:'미분류'}]},400);
 await admin.request(rosterPath,'PUT',{revision:0,folders:[rootFolder,{...rootFolder,id:id(),name:' '+rootFolder.name+' '}]},400);
 await admin.request(rosterPath,'PUT',{revision:0,folders:[{...rootFolder,memberIds:[id()]}]},400);
 assert.deepEqual(await admin.request(rosterPath,'PUT',{...rosterValues,folders:[{...rootFolder,memberIds:[registered.id,registered.id]},childFolder]}),{...rosterValues,revision:1,ordered:false,display:{position:true,department:true}});
 await admin.request(rosterPath,'PUT',rosterValues,409);
 assert.deepEqual(await peer.request(readRoster),{...rosterValues,revision:1,ordered:false,display:{position:true,department:true}});
 // An administrator's order of folders and of people is kept and handed to teachers; a later save by an older program does not undo it.
 const secondRoot={id:id(),parentId:null,name:'가나다 앞 폴더',memberIds:[other.id,registered.id]};
 const orderedSave=await admin.request(rosterPath,'PUT',{revision:1,folders:[rootFolder,secondRoot,childFolder],ordered:true});
 assert.deepEqual(orderedSave.folders.map(f=>f.name),['가상 프로젝트','가나다 앞 폴더','준비팀']);assert.equal(orderedSave.ordered,true);
 assert.deepEqual((await peer.request(readRoster)).folders.find(f=>f.id===secondRoot.id).memberIds,[other.id,registered.id]);
 const older=await admin.request(rosterPath,'PUT',{revision:2,folders:[rootFolder,secondRoot,childFolder]});
 assert.equal(older.ordered,true);assert.equal((await peer.request(readRoster)).ordered,true);
 // What the 조직도 shows beside a name is the administrator's choice for everyone; a save from an older program keeps it.
 const hidden=await admin.request(rosterPath,'PUT',{revision:3,folders:[rootFolder,childFolder],ordered:true,display:{position:true,department:false}});
 assert.deepEqual(hidden.display,{position:true,department:false});assert.deepEqual((await peer.request(readRoster)).display,{position:true,department:false});
 assert.deepEqual((await admin.request(rosterPath,'PUT',{revision:4,folders:[rootFolder,childFolder],ordered:true})).display,{position:true,department:false});
 assert.deepEqual((await admin.request(rosterPath,'PUT',{revision:5,folders:[rootFolder,childFolder],ordered:true,display:{position:false,department:false}})).display,{position:false,department:false});
 await admin.request(rosterPath,'PUT',{revision:6,folders:[rootFolder,childFolder],ordered:true,display:{position:true,department:false}});
 assert.ok((await admin.request('/api/admin/office/audit')).some(a=>a.action==='staff.roster-folders'));
 await teacher.request('/api/admin/office/permissions','POST',{userId:registered.id,calendarManager:true,roomManager:true},403);
 const begin=new Date(Date.now()+2*86400000);begin.setUTCHours(1,0,0,0);const iso=n=>new Date(begin.getTime()+n*3600000).toISOString();
 const event={clientId:id(),title:'학교 행사 검증',description:'가상 일정',start:iso(0),end:iso(2),allDay:false};
 // Every teacher registers events and changes their own; the calendar manager changes anyone's.
 const saved=await teacher.request('/api/office/events','POST',event);assert.equal((await teacher.request('/api/office/events','POST',event)).id,saved.id);
 await teacher.request('/api/office/events/'+saved.id,'POST',{...event,title:'변경 행사',revision:1});
 await teacher.request('/api/office/events/'+saved.id,'POST',{...event,revision:1},409);
 await peer.request('/api/office/events/'+saved.id,'POST',{...event,revision:2},403);
 await peer.request('/api/office/events/'+saved.id+'/cancel','POST',{revision:2},403);
 await admin.request('/api/admin/office/permissions','POST',{userId:other.id,calendarManager:true,roomManager:false});
 await peer.request('/api/office/events/'+saved.id,'POST',{...event,title:'담당자 변경',revision:2});
 await admin.request('/api/admin/office/permissions','POST',{userId:other.id,calendarManager:false,roomManager:false});
 await peer.request('/api/office/events/'+saved.id,'POST',{...event,revision:3},403);
 await teacher.request('/api/office/events/'+saved.id+'/cancel','POST',{revision:3});
 const kept=await peer.request('/api/office/events','POST',{...event,clientId:id()});await admin.request('/api/office/events/'+kept.id+'/cancel','POST',{revision:1});
 // Lessons: an all-day event names its periods, every teacher reads them, and an edit from an earlier program keeps them.
 const midnight=n=>new Date(Date.UTC(begin.getUTCFullYear(),begin.getUTCMonth(),begin.getUTCDate()+n)-9*3600000).toISOString();
 const lessons={clientId:id(),title:'교시 행사 검증',description:'',start:midnight(0),end:midnight(1),allDay:true,periods:[4,3]};
 const timed=await teacher.request('/api/office/events','POST',lessons);
 const range='?from='+day0(0)+'&to='+day0(2);function day0(n){return new Date(begin.getTime()+9*3600000+n*86400000).toISOString().slice(0,10);}
 assert.deepEqual((await peer.request('/api/office/events'+range)).find(e=>e.id===timed.id).periods,[3,4]);
 await teacher.request('/api/office/events/'+timed.id,'POST',{...lessons,title:'교시 행사 변경',revision:1,periods:undefined});
 assert.deepEqual((await peer.request('/api/office/events'+range)).find(e=>e.id===timed.id).periods,[3,4]);
 await teacher.request('/api/office/events/'+timed.id,'POST',{...lessons,revision:2,periods:[]});
 assert.deepEqual((await peer.request('/api/office/events'+range)).find(e=>e.id===timed.id).periods,[]);
 for(const periods of [[0],[11],[3,3]])await teacher.request('/api/office/events','POST',{...lessons,clientId:id(),periods},400);
 await teacher.request('/api/office/events','POST',{...event,clientId:id(),periods:[2]},400);
 await teacher.request('/api/office/events/'+timed.id+'/cancel','POST',{revision:3});
 await admin.request('/api/office/events','POST',{...event,clientId:id(),start:iso(2),end:iso(1)},400);
 await admin.request('/api/office/events','POST',{...event,clientId:id(),start:iso(0).replace('Z',''),end:iso(2)},400);
 check('every teacher registers events and changes their own, the calendar manager anyone\'s; lessons are kept and validated; retries, revisions and timezone/end validation');
 await teacher.request('/api/office/rooms','POST',{name:'검증 과학실',location:'가상 2층'},403);
 const room=await admin.request('/api/office/rooms','POST',{name:'검증 과학실',location:'가상 2층'});
 const day=begin.toISOString().slice(0,10),at=t=>day+'T'+t+':00+09:00';
 const booking={clientId:id(),roomId:room.id,title:'가상 수업',start:at('12:00'),end:at('12:50'),grade:1};
 const reserve=await teacher.request('/api/office/bookings','POST',booking);assert.equal((await teacher.request('/api/office/bookings','POST',booking)).id,reserve.id);
 await peer.request('/api/office/bookings','POST',{...booking,clientId:id(),start:at('11:00'),end:at('14:40')},409);
 await peer.request('/api/office/bookings/'+reserve.id,'POST',{...booking,revision:1},403);
 await peer.request('/api/office/bookings/'+reserve.id+'/cancel','POST',{revision:1},403);
 const adjacent=await peer.request('/api/office/bookings','POST',{...booking,clientId:id(),start:at('12:50'),end:at('13:40'),grade:3});
 await peer.request('/api/office/bookings/'+adjacent.id,'POST',{...booking,clientId:id(),start:at('11:00'),end:at('14:40'),revision:1},409);
 await teacher.request('/api/office/bookings/'+reserve.id+'/cancel','POST',{revision:1});
 await peer.request('/api/office/bookings','POST',{...booking,clientId:id()});
 check('partial overlaps blocked, adjacent bookings accepted, foreign edits/cancellations denied and cancellation frees the slot');
 // 야간: after the last lesson a room is booked by the clock, 16:40 to 23:50 in 10-minute steps.
 const evening=await peer.request('/api/office/bookings','POST',{...booking,clientId:id(),start:at('18:00'),end:at('20:30')});
 await teacher.request('/api/office/bookings','POST',{...booking,clientId:id(),start:at('19:00'),end:at('21:00')},409);
 await teacher.request('/api/office/bookings','POST',{...booking,clientId:id(),start:at('18:05'),end:at('20:00')},400);
 await teacher.request('/api/office/bookings','POST',{...booking,clientId:id(),start:at('16:30'),end:at('18:00')},400);
 await teacher.request('/api/office/bookings','POST',{...booking,clientId:id(),start:at('22:00'),end:at('23:59')},400);
 await peer.request('/api/office/bookings/'+evening.id+'/cancel','POST',{revision:1});
 // 여러 학년: one booking for 1·3학년. Their 4교시 runs 12:00–13:40, a span no single grade may take.
 const hall=await admin.request('/api/office/rooms','POST',{name:'검증 강당',location:'가상 1층'});
 const joint={clientId:id(),roomId:hall.id,title:'가상 합동 수업',start:at('12:00'),end:at('13:40'),grade:1,grades:[3,1]};
 await teacher.request('/api/office/bookings','POST',{...joint,clientId:id(),grades:undefined},400);
 await teacher.request('/api/office/bookings','POST',{...joint,clientId:id(),grades:[1,4]},400);
 const together=await teacher.request('/api/office/bookings','POST',joint);assert.equal((await teacher.request('/api/office/bookings','POST',joint)).id,together.id);
 const next=new Date(Date.parse(day)+86400000).toISOString().slice(0,10);
 const shown=(await teacher.request('/api/office/bookings?from='+day+'&to='+next)).find(b=>b.id===together.id);
 assert.deepEqual(shown.grades,[1,3]);assert.equal(shown.grade,1);
 await teacher.request('/api/office/bookings/'+together.id+'/cancel','POST',{revision:1});
 check('one booking can be for several grades: its lessons span every grade and the grades come back sorted');
 check('an evening booking is by the clock from 16:40 to 23:50 in 10-minute steps; overlaps and odd times are refused');
 async function rawBooking(client,packet){const response=await fetch(address+'/api/office/bookings',{method:'POST',headers:{Cookie:[...client.cookies].map(([k,v])=>k+'='+v).join('; '),'X-CSRF-TOKEN':client.csrf,'Content-Type':'application/json'},body:JSON.stringify(packet)});return {status:response.status,body:await response.json()};}
 const simultaneous=await Promise.all([rawBooking(teacher,{...booking,clientId:id(),start:at('14:50'),end:at('16:40')}),rawBooking(peer,{...booking,clientId:id(),start:at('15:50'),end:at('16:40')})]);assert.deepEqual(simultaneous.map(v=>v.status).sort(),[200,409]);
 await admin.request('/api/office/rooms/'+room.id,'POST',{name:'검증 과학실',location:'가상 2층',active:false,revision:1});
 await teacher.request('/api/office/bookings','POST',{...booking,clientId:id(),start:at('15:50'),end:at('16:40')},409);
 const audit=await admin.request('/api/admin/office/audit');assert.ok(audit.some(a=>a.action==='booking.save'));assert.ok(audit.some(a=>a.action==='staff.activate'));
 check('simultaneous overlapping requests yield exactly one booking; room shutdown blocks new bookings and audit records are retained');
 await admin.request('/api/admin/staff/'+registered.id+'/seat','POST',{seatIp:'192.168.20.43'});assert.equal((await teacher.request('/api/session')).user.id,registered.id);
 const reset=await admin.request('/api/admin/staff/'+registered.id+'/reset','POST',request);await teacher.request('/api/messages','GET',undefined,401);
 await teacher.login(request.loginName,true);assert.equal(teacher.user.activationRequired,true);assert.equal(reset.activationCode,undefined);
 // Start the separate reactivation scenario with a new in-memory limiter; DB lockout tests above remain persistent.
 await stop();start();await ready();teacher.csrf=(await teacher.request('/api/session')).csrfToken;
 admin.csrf=(await admin.request('/api/session')).csrfToken;
 assert.deepEqual(await admin.request(readRoster),{...rosterValues,revision:7,ordered:true,display:{position:true,department:false}});
 await admin.request(rosterPath,'PUT',{revision:7,folders:[]});
 assert.deepEqual(await admin.request(readRoster),{revision:8,folders:[],ordered:true,display:{position:true,department:false}});
 check('roster folders enforce authorization, two levels and revisions; changes are audited and persist across restarts');
 await teacher.request('/api/activate','POST',{newPassword:password},400);
 await teacher.request('/api/activate','POST',{newPassword:personal+'-again'});await teacher.login(request.loginName,false,personal+'-again');
 check('seat reassignment preserves identity; reset revokes all sessions and asks for the first setup again; a first setup needs no agreement to terms');

 const sharedRequest={loginName:'김초기',name:'김초기',department:'검증부',seatIp:null,temporaryPassword:'12345678',useSharedPassword:true};
 const shared=await admin.request('/api/admin/staff','POST',sharedRequest);const common=new Client();await common.login('김초기',true,'12345678');assert.equal(common.user.sharedPassword,true);assert.equal(common.user.activationRequired,true);
 assert.ok(!common.loginCookieHeaders.some(h=>h.startsWith('SchoolMessenger.Session=')&&/expires=/i.test(h)));
 await common.request('/api/messages','GET',undefined,403);await common.request('/api/activate','POST',{code:shared.activationCode,newPassword:''},400);await common.request('/api/activate','POST',{code:shared.activationCode,newPassword:'12345678'},400);await common.request('/api/activate','POST',{newPassword:'Seven-7'},400);
 await admin.request('/api/admin/users/'+shared.id,'PATCH',{name:'김초기',department:'검증부',password:'',isAdmin:true,canBroadcast:false,active:true},400);
 const original=new Client();original.cookies=new Map(common.cookies);original.csrf=common.csrf;
 await common.request('/api/activate','POST',{code:shared.activationCode,newPassword:personal});await original.request('/api/messages','GET',undefined,401);
 common.csrf=(await common.request('/api/session')).csrfToken;await common.request('/api/login','POST',{username:'김초기',password:'12345678'},401);await common.login('김초기',true,personal);
 assert.equal(common.user.sharedPassword,false);assert.equal(common.user.passwordChangeRequired,false);assert.equal(common.user.activationRequired,false);assert.ok(common.loginCookieHeaders.some(h=>h.startsWith('SchoolMessenger.Session=')&&/expires=/i.test(h)));
 await common.request('/api/messages');await common.request('/api/admin/staff','GET',undefined,403);
 const changedPersonal='Eight-88';await common.request('/api/password','POST',{currentPassword:personal,newPassword:changedPersonal});await common.login('김초기',true,changedPersonal);
 await admin.request('/api/admin/staff','POST',{...sharedRequest,temporaryPassword:'87654321'},400);await admin.request('/api/admin/users','POST',{username:'weak.admin',name:'검증관리자',department:'검증',password:'12345678',isAdmin:true,canBroadcast:false},400);
 check('Name IDs start with 12345678, require the first setup and a personal password of 8 characters or more that is not 12345678, revoke initial sessions and enable persistent login only afterward; later password changes stay available');
 const renamed=await admin.request('/api/admin/staff/'+other.id+'/reset','POST',{...sharedRequest,loginName:'다른교사',name:'다른교사'});assert.ok(renamed.expiresAt>Date.now());await peer.request('/api/messages','GET',undefined,401);await peer.login('다른교사',false,'12345678');assert.equal(peer.user.id,other.id);assert.equal(peer.user.activationRequired,true);
 check('Administrator name-ID reset preserves identity, revokes sessions and requires a fresh personal password');
 // Reconstruct an already activated account from the previous common-password policy.
 const legacyCreated=await admin.request('/api/admin/staff','POST',{...sharedRequest,loginName:'김기존',name:'김기존'});const legacyDb=new DatabaseSync(path.join(data,'school.db')); legacyDb.exec('PRAGMA busy_timeout=5000');legacyDb.prepare('UPDATE StaffProfiles SET NeedsActivation=0,ActivationHash=NULL WHERE UserId=?').run(legacyCreated.id);legacyDb.close();
 const legacy=new Client();await legacy.login('김기존',true,'12345678');assert.equal(legacy.user.passwordChangeRequired,true);assert.equal(legacy.user.activationRequired,false);assert.ok(!legacy.loginCookieHeaders.some(h=>h.startsWith('SchoolMessenger.Session=')&&/expires=/i.test(h)));
 for(const route of ['/api/messages','/api/attachments/missing/download','/api/chats','/api/surveys','/hub/negotiate?negotiateVersion=1','/remote/negotiate?negotiateVersion=1'])await legacy.request(route,route.includes('negotiate')?'POST':'GET',route.includes('negotiate')?{}:undefined,403);
 await legacy.request('/api/password','POST',{currentPassword:'12345678',newPassword:'12345678'},400);await legacy.request('/api/password','POST',{currentPassword:'wrong',newPassword:personal},400);
 const legacyOld=new Client();legacyOld.cookies=new Map(legacy.cookies);legacyOld.csrf=legacy.csrf;await legacy.request('/api/password','POST',{currentPassword:'12345678',newPassword:personal});await legacyOld.request('/api/messages','GET',undefined,401);
 await legacy.login('김기존',true,personal);assert.equal(legacy.user.passwordChangeRequired,false);assert.equal(legacy.user.sharedPassword,false);await legacy.request('/api/messages');
 check('Previously activated common-password accounts cannot use APIs or realtime transports until changing password; change clears the legacy flag atomically and invalidates copied sessions');
 await stop();
 const previous = new DatabaseSync(path.join(data,'school.db'));
 previous.exec('DROP TABLE RosterFolderSettings; CREATE TABLE RosterClassifications(UserId TEXT PRIMARY KEY,Grades TEXT,Duties TEXT)');
 previous.prepare('INSERT INTO RosterClassifications VALUES(?,?,?)').run(registered.id,'[1,2]','["방송"]');
 previous.close();
 start(); await ready(); admin.csrf=(await admin.request('/api/session')).csrfToken;
 const migrated=await admin.request(rosterPath);
 assert.equal(migrated.revision,0);
 assert.equal(migrated.folders.length,5);
 for(const [parent,children] of [['학년',['1학년','2학년']],['담당업무',['방송']]]){
   const category=migrated.folders.find(folder=>folder.parentId===null&&folder.name===parent);
   assert.deepEqual(migrated.folders.filter(folder=>folder.parentId===category.id).map(folder=>folder.name).sort(),children);
   assert.ok(migrated.folders.filter(folder=>folder.parentId===category.id).every(folder=>folder.memberIds.join()===registered.id));
 }
 await admin.request(rosterPath,'PUT',{revision:0,folders:[]});
 await stop(); start(); await ready();
 assert.deepEqual(await admin.request(rosterPath),{revision:1,folders:[],ordered:false,display:{position:true,department:true}});
 check('existing grade and duty assignments migrate once into editable folders without recreating deleted folders');

 // 계정 삭제: only a stopped account; the person disappears from lists and folders, cannot sign in, the login name is free again, and their event stays as "삭제된 사용자".
 admin.csrf=(await admin.request('/api/session')).csrfToken;
 const leaving=await admin.request('/api/admin/users','POST',{username:'office.leaving',name:'떠날교사',department:'수업부',password,isAdmin:false,canBroadcast:false});
 const leaver=new Client();await leaver.login('office.leaving');
 const ymd=n=>new Date(Date.now()+n*86400000).toISOString().slice(0,10);
 const leftEvent=await leaver.request('/api/office/events','POST',{clientId:id(),title:'남길 행사',description:'',start:ymd(1)+'T01:00:00.000Z',end:ymd(1)+'T02:00:00.000Z',allDay:false});
 await admin.request(rosterPath,'PUT',{revision:1,folders:[{id:id(),parentId:null,name:'떠날 폴더',memberIds:[leaving.id]}]});
 await admin.request(`/api/admin/users/${leaving.id}/delete`,'POST',undefined,400);
 await admin.request(`/api/admin/users/${leaving.id}`,'PATCH',{name:'떠날교사',department:'수업부',position:'',password:'',isAdmin:false,canBroadcast:false,active:false});
 await admin.request(`/api/admin/users/${leaving.id}/delete`,'POST');
 assert.ok(!(await admin.request('/api/admin/users')).some(u=>u.id===leaving.id));
 assert.deepEqual((await admin.request(rosterPath)).folders[0].memberIds,[]);
 assert.equal((await admin.request(`/api/office/events?from=${ymd(0)}&to=${ymd(3)}`)).find(e=>e.id===leftEvent.id).ownerName,'삭제된 사용자');
 const gone=new Client();gone.csrf=(await gone.request('/api/session')).csrfToken;await gone.request('/api/login','POST',{username:'office.leaving',password},401);
 await admin.request('/api/admin/users','POST',{username:'office.leaving',name:'새교사',department:'수업부',password,isAdmin:false,canBroadcast:false});
 await admin.request(`/api/admin/users/${leaving.id}/delete`,'POST',undefined,404);
 check('only a stopped account can be deleted: the person leaves the lists and folders, cannot sign in, the login name is free again and their event shows 삭제된 사용자');

 // The server account the administrator program works through is no person of the school.
 assert.ok(!(await teacher.request('/api/users')).some(u=>u.id===admin.user.id)&&!(await admin.request('/api/admin/users')).some(u=>u.id===admin.user.id));
 check('the server account is not in the org chart, the staff list or all-staff messages');
 // The administrator program on the server PC signs in with the key in the data folder, no password.
 const key=readFileSync(path.join(data,'local-admin.key'),'utf8').trim();assert.equal(key.length,64);
 const wrong=new Client();wrong.csrf=(await wrong.request('/api/session')).csrfToken;await wrong.request('/api/local-admin','POST',{},401,true,{'X-Local-Admin-Key':'0'.repeat(64)});await wrong.request('/api/admin/users','GET',undefined,401);
 const keyed=new Client();keyed.csrf=(await keyed.request('/api/session')).csrfToken;const opened=await keyed.request('/api/local-admin','POST',{},200,true,{'X-Local-Admin-Key':key});
 assert.equal(opened.id,admin.user.id);keyed.csrf=(await keyed.request('/api/session')).csrfToken;await keyed.request('/api/admin/users');
 check('the administrator program on the server PC opens the server account with the data folder key; a wrong key opens nothing');
 // 담임 학반: optional, grade-class like 3-1, shown in the people list.
 const homeroom=await admin.request('/api/admin/staff','POST',{loginName:'담임.검증',name:'담임교사',department:'1학년부',temporaryPassword:password,homeroom:'3-1'});
 assert.equal((await teacher.request('/api/users')).find(u=>u.id===homeroom.id).homeroom,'3-1');
 await admin.request('/api/admin/staff','POST',{loginName:'담임2.검증',name:'담임교사2',department:'1학년부',temporaryPassword:password,homeroom:'3반'},400);
 await admin.request('/api/admin/users/'+homeroom.id,'PATCH',{name:'담임교사',department:'1학년부',password:'',isAdmin:false,canBroadcast:false,active:true,homeroom:'2-4'});
 assert.equal((await admin.request('/api/admin/users')).find(u=>u.id===homeroom.id).homeroom,'2-4');
 await admin.request('/api/admin/users/'+homeroom.id,'PATCH',{name:'담임교사',department:'1학년부',password:'',isAdmin:false,canBroadcast:false,active:true,homeroom:'담임'},400);
 check('a homeroom class (3-1) is saved with the account and in the people list, can be changed, and a wrong form is refused');
}
