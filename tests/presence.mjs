import assert from 'node:assert/strict';
import {RemoteChannel} from './features.mjs';

export async function presenceChecks({Client,admin,bob,carol,check,password}) {
 const channels=[];const get=async id=>(await admin.request('/api/users')).find(p=>p.id===id);
 // The transport's DELETE response can precede OnDisconnectedAsync. Observe the
 // public state until cleanup finishes, with a deadline that still fails leaks.
 const disconnected=async()=>{const until=Date.now()+5000;let user;do{user=await get(bob.user.id);if(!user.online&&!user.away)return user;await new Promise(r=>setTimeout(r,50));}while(Date.now()<until);assert.equal(user.online,false);assert.equal(user.away,false);return user;};
 try {
  let user=await get(bob.user.id);assert.equal(user.online,false);assert.equal(user.away,false);
  const one=await new RemoteChannel(bob,'/hub').connect();channels.push(one);
  await one.event('PresenceChanged');
  user=await get(bob.user.id);assert.equal(user.online,true);assert.equal(user.away,false);
  const changed=one.event('PresenceChanged');assert.equal(await one.invoke('SetAway',true),true);await changed;
  user=await get(bob.user.id);assert.equal(user.online,true);assert.equal(user.away,true);
  assert.equal((await get(carol.user.id)).online,false);
  check('Presence distinguishes offline, online and away; authenticated changes affect only the calling account');
  one.events=[];assert.equal(await one.invoke('SetAway',true),true);assert.equal(one.events.filter(e=>e.target==='PresenceChanged').length,0);
  assert.equal(await one.invoke('SetAway',false),true);
  check('Repeated states do not broadcast; rapid changes cannot flood all connected users');
  const two=await new RemoteChannel(bob,'/hub').connect();channels.push(two);
  await two.event('PresenceChanged');
  assert.equal((await get(bob.user.id)).away,false);
  await two.invoke('SetAway',true);assert.equal((await get(bob.user.id)).away,true);
  await two.close();assert.equal((await get(bob.user.id)).away,true);
  await new Promise(r=>setTimeout(r,3100));assert.equal(await one.invoke('SetAway',false),false);
  assert.equal((await get(bob.user.id)).away,false);
  check('Any active connection keeps a user online; all connected devices must be away, and resumed input restores online');
  await one.close();user=await disconnected();
  const third=await new RemoteChannel(bob,'/hub').connect();channels.push(third);await third.event('PresenceChanged');assert.equal((await get(bob.user.id)).away,false);await third.close();await disconnected();
  check('Disconnect removes away state; a new connection does not inherit an old away flag');
  await bob.request('/api/presence/mobile','POST',{},404);
  await bob.request('/api/presence/mobile/leave','POST',{},404);
  assert.equal((await get(bob.user.id)).mobile,false);
  check('Retired phone presence endpoints are absent and PC roster mobile flags stay false');
  // One computer at a time, the newest winning: a sign-in on another computer ends the one left behind, which is told why.
  const ended=async(client,reason)=>{await client.request('/api/users','GET',undefined,401);assert.equal(client.lastHeaders.get('x-session-ended'),reason);};
  const lab=new Client();lab.computer='lab-pc';await lab.login(bob.user.username);await lab.request('/api/users');
  const desk=new Client();desk.computer='desk-pc';await desk.login(bob.user.username);await desk.request('/api/users');
  await ended(lab,'elsewhere');
  const live=await new RemoteChannel(desk,'/hub').connect();channels.push(live);await live.event('PresenceChanged');
  const back=new Client();back.computer='lab-pc';await back.login(bob.user.username);await back.request('/api/users');
  assert.equal((await live.event('SessionEnded'))[0],'elsewhere');
  await ended(desk,'elsewhere');await disconnected();
  // The server PC itself neither ends nor is ended; the same computer signing in again keeps working.
  const server=new Client();await server.login(bob.user.username);await server.request('/api/users');await back.request('/api/users');
  const again=new Client();again.computer='lab-pc';await again.login(bob.user.username);await again.request('/api/users');await server.request('/api/users');
  // One ended from the 다른 PC 접속 list says so; so does one after an administrator changed the account's permissions.
  for(const s of (await again.request('/api/sessions')).filter(s=>!s.current))await again.request('/api/sessions/'+s.id,'DELETE');
  await ended(back,'revoked');await again.request('/api/users');
  // That list also held this test's own sign-in on the server PC; it signs in again for the checks that follow.
  await bob.login(bob.user.username);
  const name='가상세션'+Date.now().toString(36);const made=await admin.request('/api/admin/users','POST',{username:name,name,department:'교무기획부',password,isAdmin:false,canBroadcast:false});
  const moved=new Client();moved.computer='lab-pc';await moved.login(name);await moved.request('/api/users');
  await admin.request('/api/admin/users/'+made.id,'PATCH',{name,department:'교무기획부',active:true,isAdmin:false,canBroadcast:true});
  await ended(moved,'changed');
  await admin.request('/api/admin/users/'+made.id,'PATCH',{name,department:'교무기획부',active:false,isAdmin:false,canBroadcast:true});
  check('Signing in on another computer ends the sign-in left behind, which hears why (elsewhere, SessionEnded event); the server PC is left alone; ended sign-ins say revoked or changed');
 } finally {for(const channel of channels.reverse())if(!channel.closed)await channel.close();}
}
