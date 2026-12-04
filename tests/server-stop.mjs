// How long the server takes to stop when a PC is in the middle of a transfer: it must end in seconds, well within the
// wait of the administrator program, or an update is given up. Temporary loopback server with made-up data.
//   node tests/server-stop.mjs
import assert from 'node:assert/strict';
import {spawn} from 'node:child_process';
import {randomUUID} from 'node:crypto';
import {existsSync,mkdirSync} from 'node:fs';
import net from 'node:net';
import path from 'node:path';
assert.equal(process.platform,'win32');
const root=process.cwd(),sdk=path.join(root,'.tools/dotnet/dotnet.exe'),dotnet=existsSync(sdk)?sdk:process.env.DOTNET_ROOT?path.join(process.env.DOTNET_ROOT,'dotnet.exe'):'dotnet';
const pause=ms=>new Promise(r=>setTimeout(r,ms));
const holderScript="$e=New-Object System.Threading.EventWaitHandle($false,[System.Threading.EventResetMode]::ManualReset,$env:STOP_EVENT);$p=Get-Process -Id $PID;[Console]::Out.WriteLine(\"$PID $($p.StartTime.ToUniversalTime().Ticks)\");while($l=[Console]::In.ReadLine()){if($l -eq 'stop'){[void]$e.Set()}}";
async function time(name,unfinished){
 const folder=path.join(root,'.test-data','server-stop-'+randomUUID());mkdirSync(folder,{recursive:true});
 const s=net.createServer();await new Promise(r=>s.listen(0,'127.0.0.1',r));const port=s.address().port;await new Promise(r=>s.close(r));
 const event='Local\\YeoyangMessenger.Stop.'+randomUUID().replaceAll('-','');
 const holder=spawn('powershell.exe',['-NoProfile','-Command',holderScript],{env:{...process.env,STOP_EVENT:event},windowsHide:true});
 const [pid,ticks]=(await new Promise(r=>holder.stdout.once('data',d=>r(String(d).trim())))).split(' ');
 const child=spawn(dotnet,[path.join(root,'src/SchoolMessenger.Server/bin/Debug/net10.0/SchoolMessenger.Server.dll'),'--urls','http://127.0.0.1:'+port],{cwd:folder,windowsHide:true,env:{...process.env,ASPNETCORE_ENVIRONMENT:'Development',School__DataDirectory:path.join(folder,'data'),School__BackupDirectory:path.join(folder,'backup'),School__AdminPassword:'Synthetic-'+randomUUID(),Operations__AlertMailEnabled:'false',YY_MANAGED_STOP_EVENT:event,YY_MANAGED_PARENT_PID:pid,YY_MANAGED_PARENT_START:ticks}});
 child.stdout.resume();child.stderr.resume();
 try{
  let ready=false;for(let i=0;i<200&&!ready;i++){try{ready=(await fetch(`http://127.0.0.1:${port}/health`)).ok;}catch{}if(!ready)await pause(100);}assert.ok(ready,'server did not start');
  if(unfinished){const c=net.connect(port,'127.0.0.1');c.on('error',()=>{});await new Promise(r=>c.once('connect',r));c.write('POST /api/attachments HTTP/1.1\r\nHost: x\r\n');await pause(500);}
  const began=Date.now();const gone=new Promise(r=>child.once('exit',r));holder.stdin.write('stop\n');
  const code=await Promise.race([gone,pause(60000).then(()=>'still running')]);const seconds=(Date.now()-began)/1000;
  console.log(name,seconds.toFixed(1)+'s');assert.equal(code,0);return seconds;
 }finally{if(child.exitCode===null)child.kill();holder.kill();}
}
assert.ok(await time('nobody connected',false)<5);console.log('PASS an idle server stops at once');
assert.ok(await time('transfer under way',true)<15);console.log('PASS an unfinished transfer holds the stop about ten seconds, not thirty');
process.exit(0);
