// Serves the student page of the generated script with made-up students, to look at it in a browser:
//   node tests/course-page-preview.mjs [port]   then open the printed links (before the opening minute, open with one seat
//   taken and one activity full, and past the deadline).
import {randomBytes} from 'node:crypto';
import {readFileSync} from 'node:fs';
import {startScriptHost} from './course-script-host.mjs';
const host=await startScriptHost(Number(process.argv[2]??0));
host.load(readFileSync(new URL('../src/SchoolMessenger.Server/CourseScript.gs',import.meta.url),'utf8').replace('__SECRET__','preview').replace('__VERSION__','2'));
const b64=b=>Buffer.from(b).toString('base64url');
const post=body=>fetch(host.url,{method:'POST',body:JSON.stringify({secret:'preview',...body})}).then(r=>r.json());
const acts=[['밴드','음악실 · 오디션 없음',15],['합창','',20],['로봇','메이커실',12],['코딩','',24],['독서 토론','도서관',20],['보드게임','',24],['봉사','토요일 활동 포함',40]]
 .map(([name,note,seats],i)=>({id:'a'+(i+1),name,note,seats:{'0':seats}}));
const minute=60000,links=[];
const rounds=[['before','b',Date.now()+2*minute+20000,Date.now()+3*86400000],['open','c',Date.now()-10*minute,Date.now()+3*86400000],['closed','d',Date.now()-2*86400000,Date.now()-86400000]];
for(const [label,mark,opens,closes] of rounds){
 const id=mark.repeat(32),token=b64(randomBytes(16)),others=Array.from({length:30},()=>b64(randomBytes(16)));
 links.push([label,`${host.base}/page?r=${id}&t=${token}#${b64(JSON.stringify({n:'가상일',g:2,c:3,no:7}))}`,token,id]);
 await post({action:'publish',round:{id,title:'2027학년도 동아리 신청',opens:{'2':opens},closes,max:2,acts},students:[[token,2],...others.map(t=>[t,2])]});
 // Other students already took seats: 밴드 is full and a few seats are gone elsewhere.
 if(label==='open'){for(let i=0;i<15;i++)host.context.take(id,others[i],'a1');for(let i=15;i<25;i++)host.context.take(id,others[i],'a3');host.context.take(id,others[25],'a2');host.context.take(id,token,'a4');}
}
for(const [label,link] of links)console.log(label+'\t'+link);
