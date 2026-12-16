// 교무톡 특별활동 신청 스크립트입니다. 교무톡이 이 학교를 위해 만든 코드이니 고치지 말고 그대로 붙여넣으세요.
// 학생 이름은 이 계정에 저장되지 않습니다. 이름은 학생마다 받은 링크 안에만 있습니다.
var SECRET = '__SECRET__';
var VERSION = __VERSION__;

// First come, first served for hundreds of students at the opening minute. A student's click is written to their own
// key at once (nobody waits for anybody), then whoever finds the lock free seats every waiting click in arrival order
// in one pass. Measured on Google: 1,000 students at the same second, everyone answered, no activity over its seats.
//   r:<round>        the round: title, closes, opens per grade, how many each may take, activities and their seats
//   n:<round>        how many took each activity, per grade ("0" when seats are not split by grade)
//   s:<round>:<k>    one shard of students: token -> [grade, [[activity, time], ...], last request id]
//   q:<token>        the student's latest click: round, request id, activity, take or give back, time
// Everything students read comes through the cache, so refreshing pages do not use up the daily property quota.
var KEEP = 21600, LIMIT = 450000;

function doGet() {
  return HtmlService.createHtmlOutput(PAGE).setTitle('특별활동 신청').addMetaTag('viewport', 'width=device-width, initial-scale=1');
}

// Only the school server calls this, with the secret above.
function doPost(e) {
  var body;
  try { body = JSON.parse(e.postData.contents); } catch (x) { return reply_({ error: '요청을 읽지 못했습니다.' }); }
  if (!body || body.secret !== SECRET) return reply_({ error: '연결 열쇠가 맞지 않습니다. 교무톡에서 코드를 다시 복사해 붙여넣고 새 버전으로 배포하세요.' });
  if (body.action === 'ping') return reply_({ ok: true, version: VERSION });
  var lock = LockService.getScriptLock();
  if (!lock.tryLock(30000)) return reply_({ error: '학생 신청이 몰려 있습니다. 잠시 후 다시 누르세요.' });
  try {
    if (!id_(body.round)) return reply_({ error: '신청 번호가 잘못되었습니다.' });
    if (body.action !== 'publish' && read_('r:' + body.round)) seat_(body.round);
    if (body.action === 'publish') return reply_(publish_(body.round, body.students));
    if (body.action === 'results') return reply_({ ok: true, picks: results_(body.round) });
    if (body.action === 'remove') { remove_(body.round); return reply_({ ok: true }); }
    if (body.action === 'add' || body.action === 'drop') return reply_(teacher_(body));
    return reply_({ error: '알 수 없는 요청입니다.' });
  } finally {
    lock.releaseLock();
  }
}

function props_() { return PropertiesService.getScriptProperties(); }
function cache_() { return CacheService.getScriptCache(); }
function read_(key) {
  var text = cache_().get(key);
  if (text == null) { text = props_().getProperty(key); if (text != null) cache_().put(key, text, KEEP); }
  return text == null ? null : JSON.parse(text);
}
function write_(values) {
  var text = {};
  Object.keys(values).forEach(function (k) { text[k] = JSON.stringify(values[k]); });
  props_().setProperties(text);
  cache_().putAll(text, KEEP);
}
function id_(round) { return typeof round === 'object' && round ? id_(round.id) : typeof round === 'string' && /^[a-f0-9]{32}$/.test(round); }
function valid_(token) { return typeof token === 'string' && /^[A-Za-z0-9_-]{22}$/.test(token); }
function shard_(round, token) { var h = 0; for (var i = 0; i < token.length; i++) h = (h * 31 + token.charCodeAt(i)) | 0; return 's:' + round.id + ':' + (Math.abs(h) % round.k); }
function split_(act) { return act.seats['0'] == null; }
function seats_(act, grade) { return act.seats[split_(act) ? String(grade) : '0'] || 0; }
function count_(counts, act, grade) { return (counts[act.id] || {})[split_(act) ? String(grade) : '0'] || 0; }
function bump_(counts, act, grade, by) { var c = counts[act.id] = counts[act.id] || {}, b = split_(act) ? String(grade) : '0'; c[b] = Math.max(0, (c[b] || 0) + by); }
function act_(round, id) { return round.acts.filter(function (a) { return a.id === id; })[0] || null; }
function has_(me, act) { return me[1].some(function (p) { return p[0] === act; }); }

// The rule every seat follows, whoever asks: open for the student's grade, not closed, room left, within the number allowed.
function apply_(round, counts, me, actId, on, at, teacher) {
  var act = act_(round, actId);
  if (!act || seats_(act, me[0]) <= 0) return 'gone';
  if (!teacher && at >= round.closes) return 'closed';
  if (!teacher && on && at < round.opens[String(me[0])]) return 'early';
  if (on === has_(me, act.id)) return null;
  if (on && !teacher && me[1].length >= round.max) return 'max';
  if (on && count_(counts, act, me[0]) >= seats_(act, me[0])) return 'full';
  if (on) me[1].push([act.id, at]); else me[1] = me[1].filter(function (p) { return p[0] !== act.id; });
  bump_(counts, act, me[0], on ? 1 : -1);
  return null;
}

// One pass seats every click still waiting for this round, earliest first. Runs only while holding the lock.
function seat_(id) {
  var all = props_().getProperties(), round = JSON.parse(all['r:' + id] || 'null');
  if (!round) return;
  var counts = JSON.parse(all['n:' + id] || '{}'), shards = {}, waiting = [];
  Object.keys(all).forEach(function (k) {
    if (k.indexOf('q:') !== 0) return;
    var q = JSON.parse(all[k]); if (q.r !== id) return;
    var token = k.slice(2), key = shard_(round, token), shard = shards[key] = shards[key] || JSON.parse(all[key] || '{}'), me = shard[token];
    // A click from a link taken off the list is answered once and dropped.
    if (!me) { props_().deleteProperty(k); cache_().put('x:' + token, JSON.stringify({ i: q.i, e: 'gone' }), KEEP); return; }
    if (me[2] !== q.i) waiting.push({ token: token, q: q, key: key });
  });
  if (!waiting.length) return;
  waiting.sort(function (a, b) { return a.q.t - b.q.t; });
  var done = {}, values = { };
  waiting.forEach(function (w) {
    var me = shards[w.key][w.token], error = apply_(round, counts, me, w.q.a, w.q.o === 1, w.q.t, false);
    me[2] = w.q.i;
    done['x:' + w.token] = JSON.stringify({ i: w.q.i, e: error });
    values[w.key] = shards[w.key];
  });
  values['n:' + id] = counts;
  write_(values);
  cache_().putAll(done, KEEP);
}

// A new or changed round keeps every answer of a student still on the list; counts are made again from the answers.
function publish_(round, students) {
  if (!id_(round) || !Array.isArray(students)) return { error: '보낸 신청을 읽지 못했습니다.' };
  var old = read_('r:' + round.id), kept = {};
  if (old) seat_(round.id);
  var size = 0, all = props_().getProperties();
  if (old) for (var i = 0; i < old.k; i++) { var s = JSON.parse(all['s:' + round.id + ':' + i] || '{}'); Object.keys(s).forEach(function (t) { kept[t] = s[t]; }); }
  Object.keys(all).forEach(function (k) { if (k.indexOf(round.id) < 0) size += k.length + all[k].length; });
  if (size + students.length * 160 > LIMIT) return { error: '구글 계정의 저장 공간이 거의 찼습니다. 끝난 지난 신청을 교무톡에서 지운 뒤 다시 누르세요.' };
  // A property holds at most 9KB, so a shard keeps fewer students when each may take more activities.
  round.k = Math.max(1, Math.ceil(students.length / Math.max(10, Math.floor(8000 / (90 + 25 * round.max)))));
  var values = {}, counts = {};
  for (var j = 0; j < round.k; j++) values['s:' + round.id + ':' + j] = {};
  students.forEach(function (pair) {
    var token = pair[0], grade = pair[1], was = kept[token];
    var me = [grade, [], was ? was[2] : null];
    // A seat stays while the activity is still offered to the student's grade. The school server never lowers seats below
    // the students already in, so kept seats fit.
    (was && was[0] === grade ? was[1] : []).forEach(function (p) { var a = act_(round, p[0]); if (a && seats_(a, grade) > 0) { me[1].push(p); bump_(counts, a, grade, 1); } });
    values[shard_(round, token)][token] = me;
  });
  values['r:' + round.id] = round; values['n:' + round.id] = counts;
  write_(values);
  if (old) for (var x = round.k; x < old.k; x++) props_().deleteProperty('s:' + round.id + ':' + x);
  return { ok: true, count: students.length };
}
function results_(id) {
  var round = read_('r:' + id), out = [], all = props_().getProperties();
  if (!round) return out;
  for (var i = 0; i < round.k; i++) { var s = JSON.parse(all['s:' + id + ':' + i] || '{}'); Object.keys(s).forEach(function (t) { s[t][1].forEach(function (p) { out.push([t, p[0], p[1]]); }); }); }
  return out;
}
// Every key of the round, waiting clicks included, goes in one replacement of the whole store.
function remove_(id) {
  var all = props_().getProperties(), kept = {}, gone = [];
  Object.keys(all).forEach(function (k) {
    var mine = k === 'r:' + id || k === 'n:' + id || k.indexOf('s:' + id + ':') === 0 || k.indexOf('q:') === 0 && all[k].indexOf('"' + id + '"') >= 0;
    if (mine) gone.push(k); else kept[k] = all[k];
  });
  if (!gone.length) return;
  props_().setProperties(kept, true);
  cache_().removeAll(gone);
}
// The duty teacher puts a student in or takes them out at any time, even when the student's limit is reached;
// a seat taken this way counts like any other, so it cannot go past the activity's seats.
// One student, or several (tokens) put into the same activity: all of them or none, so a short count changes nothing.
function teacher_(body) {
  var round = read_('r:' + body.round); if (!round) return { error: '구글에 없는 신청입니다. ‘링크 다시 보내기’를 누르세요.' };
  var tokens = Array.isArray(body.tokens) ? body.tokens : [body.token];
  if (!tokens.length || tokens.length > 500 || !tokens.every(valid_)) return { error: '학생 링크가 잘못되었습니다.' };
  var counts = JSON.parse(props_().getProperty('n:' + round.id) || '{}'), values = {}, at = Date.now();
  for (var i = 0; i < tokens.length; i++) {
    var key = shard_(round, tokens[i]);
    if (!values[key]) values[key] = JSON.parse(props_().getProperty(key) || '{}');
    var me = values[key][tokens[i]];
    if (!me) return { error: '구글에 없는 학생이 있습니다. ‘링크 다시 보내기’를 누른 뒤 다시 하세요.' };
    var error = apply_(round, counts, me, body.act, body.action === 'add', at, true);
    if (error === 'full') return { error: tokens.length > 1 ? '남은 자리가 고른 학생 수보다 적습니다. ‘수정’에서 정원을 늘리거나 학생을 덜 고르세요.' : '남은 자리가 없습니다. ‘수정’에서 정원을 늘린 뒤 넣으세요.' };
    if (error === 'gone') return { error: '이 학생 학년에는 없는 활동입니다.' };
  }
  values['n:' + round.id] = counts; write_(values);
  return { ok: true };
}

// ── Called from the student page ──
function view_(round, me, counts, error) {
  var acts = round.acts.filter(function (a) { return seats_(a, me[0]) > 0; }).map(function (a) {
    return { id: a.id, name: a.name, note: a.note || '', seats: seats_(a, me[0]), left: Math.max(0, seats_(a, me[0]) - count_(counts, a, me[0])) };
  });
  var out = { title: round.title, opens: round.opens[String(me[0])], closes: round.closes, max: round.max, acts: acts, mine: me[1].map(function (p) { return p[0]; }), now: Date.now() };
  if (error) out.error = error;
  return out;
}
function find_(id, token) {
  if (!id_(id) || !valid_(token)) return null;
  var round = read_('r:' + id); if (!round) return null;
  var key = shard_(round, token), me = (read_(key) || {})[token];
  return me ? { round: round, key: key, me: me } : null;
}
function load(id, token) { var f = find_(id, token); return f ? view_(f.round, f.me, read_('n:' + id) || {}) : { error: 'gone' }; }
function seats(id, token) { return load(id, token); }
function take(id, token, act) { return click_(id, token, act, 1); }
function drop(id, token, act) { return click_(id, token, act, 0); }
function click_(id, token, act, on) {
  var f = find_(id, token), start = Date.now();
  if (!f) return { error: 'gone' };
  // What can be told without a seat count is told at once.
  var a = act_(f.round, act);
  if (!a || seats_(a, f.me[0]) <= 0) return view_(f.round, f.me, read_('n:' + id) || {}, 'gone');
  if (start >= f.round.closes) return view_(f.round, f.me, read_('n:' + id) || {}, 'closed');
  if (on && start < f.round.opens[String(f.me[0])]) return view_(f.round, f.me, read_('n:' + id) || {}, 'early');
  var request = Utilities.getUuid();
  props_().setProperty('q:' + token, JSON.stringify({ r: id, i: request, a: act, o: on, t: start }));
  var lock = LockService.getScriptLock();
  while (Date.now() - start < 20000) {
    var done = cache_().get('x:' + token);
    if (done) {
      done = JSON.parse(done);
      if (done.i === request) {
        // The answered click leaves the store, which keeps about 100KB free per thousand students.
        props_().deleteProperty('q:' + token);
        var g = find_(id, token); return g ? view_(g.round, g.me, read_('n:' + id) || {}, done.e) : { error: 'gone' };
      }
    }
    if (lock.tryLock(0)) { try { seat_(id); } finally { lock.releaseLock(); } continue; }
    Utilities.sleep(150 + Math.floor(Math.random() * 100));
  }
  return { error: 'busy' };
}

function reply_(value) { return ContentService.createTextOutput(JSON.stringify(value)).setMimeType(ContentService.MimeType.JSON); }

var PAGE = String.raw`<!doctype html>
<html lang="ko"><head><meta charset="utf-8">
<style>
:root{--blue:#2463EB;--blue-soft:#EAF1FE;--ink:#172033;--muted:#5B6475;--faint:#8A93A3;--line:#E3E8F0;--bg:#F5F7FB;--card:#fff;--ok:#16794C;--ok-soft:#E7F6EE;--warn:#B45309;--warn-soft:#FEF3E2;--bad:#C2410C}
*{box-sizing:border-box}
body{margin:0;background:var(--bg);color:var(--ink);font:16px/1.5 "Pretendard","Apple SD Gothic Neo","Malgun Gothic",system-ui,sans-serif;-webkit-text-size-adjust:100%}
main{max-width:560px;margin:0 auto;padding:16px 16px 110px}
.brand{display:flex;align-items:center;gap:8px;color:var(--muted);font-size:14px;font-weight:600;margin:4px 0 14px}
.brand svg{width:24px;height:24px;display:block}
.card{background:var(--card);border:1px solid var(--line);border-radius:16px;padding:18px;margin-bottom:12px}
h1{font-size:21px;line-height:1.35;margin:0 0 6px}
.who{font-size:15px;font-weight:600}
.meta{color:var(--muted);font-size:14px;margin-top:4px}
.note{border-radius:12px;padding:12px 14px;font-size:14px;margin-bottom:12px}
.note.ok{background:var(--ok-soft);color:var(--ok);font-weight:600}
.note.warn{background:var(--warn-soft);color:var(--warn);font-weight:600}
.note.wait{background:var(--blue-soft);color:var(--blue);font-weight:600}
.act{display:flex;align-items:center;gap:12px;padding:14px;border:1px solid var(--line);border-radius:12px;margin-top:8px;background:var(--card)}
.act.on{border-color:var(--blue);background:var(--blue-soft)}
.act div{flex:1;min-width:0}
.act b{display:block;font-size:16px;overflow-wrap:break-word}
.act small{display:block;color:var(--muted);font-size:13px;overflow-wrap:break-word}
.act small.left{color:var(--ok);font-weight:700}
.act small.left.none{color:var(--bad)}
.act small.left.mine{color:var(--blue)}
.act button{width:auto;min-width:84px;height:44px;padding:0 14px;font-size:15px;flex:none}
.act button.undo{background:#fff;color:var(--muted);border:1px solid var(--line)}
.bar{position:fixed;left:0;right:0;bottom:0;background:rgba(255,255,255,.96);border-top:1px solid var(--line);padding:12px 16px calc(12px + env(safe-area-inset-bottom))}
.bar div{max-width:560px;margin:0 auto;display:flex;gap:10px;align-items:center}
.bar span{flex:1;color:var(--muted);font-size:14px}
.bar span b{color:var(--ink)}
.bar button{width:auto;padding:0 16px;height:44px;font-size:15px;background:#fff;color:var(--blue);border:1px solid var(--blue)}
button{width:100%;height:52px;border:0;border-radius:12px;background:var(--blue);color:#fff;font:inherit;font-weight:700;font-size:17px;cursor:pointer}
button:disabled{background:#C9D3E3;color:#fff;border-color:#C9D3E3;cursor:default}
.center{text-align:center;padding:48px 8px;color:var(--muted)}
.spin{width:28px;height:28px;border:3px solid var(--line);border-top-color:var(--blue);border-radius:50%;margin:0 auto 14px;animation:s 0.8s linear infinite}
@keyframes s{to{transform:rotate(360deg)}}
</style></head>
<body><main id="app"><div class="center"><div class="spin"></div>불러오는 중…</div></main>
<script>
var MARK = '<svg viewBox="0 0 128 128" aria-hidden="true"><rect width="128" height="128" rx="29" fill="#2463EB"/><path d="M64 36V14" fill="none" stroke="#fff" stroke-width="4" stroke-linecap="round"/><path d="M66 13H85L79.5 19L85 25H66Z" fill="#FFC94A"/><path d="M32 64H96V88Q96 98 86 98H60L42 111V98H42Q32 98 32 88Z" fill="#fff" stroke="#fff" stroke-width="8" stroke-linejoin="round"/><path d="M22 64L64 37L106 64Z" fill="#A9D9EC" stroke="#A9D9EC" stroke-width="6" stroke-linejoin="round"/><circle cx="49" cy="82" r="5.5" fill="#2463EB"/><circle cx="64" cy="82" r="5.5" fill="#2463EB"/><circle cx="79" cy="82" r="5.5" fill="#2463EB"/></svg>';
var app = document.getElementById('app'), round = '', token = '', me = null, data = null, skew = 0, busy = false, timer = 0, message = null;
function el(tag, cls, text) { var e = document.createElement(tag); if (cls) e.className = cls; if (text != null) e.textContent = text; return e; }
function now() { return Date.now() + skew; }
function when(ms) { return new Date(ms).toLocaleString('ko-KR', { timeZone: 'Asia/Seoul', month: 'long', day: 'numeric', weekday: 'short', hour: 'numeric', minute: '2-digit' }); }
function stop(title, text) { clearTimeout(timer); app.innerHTML = ''; var c = el('div', 'center'); c.appendChild(el('h1', null, title)); c.appendChild(el('div', null, text)); app.appendChild(c); var bar = document.querySelector('.bar'); if (bar) bar.remove(); }
function bytes(s) { s = s.replace(/-/g, '+').replace(/_/g, '/'); while (s.length % 4) s += '='; var b = atob(s), out = new Uint8Array(b.length); for (var i = 0; i < b.length; i++) out[i] = b.charCodeAt(i); return out; }
// When many students press at the same minute Google turns some calls away for a moment; the page waits 1-3 seconds
// and sends again by itself, for up to three minutes, so a student only sees that they are in line.
function call(name, args, done, fail, started) {
  started = started || Date.now();
  function again() { if (Date.now() - started > 180000) { fail(); return; } if (name !== 'load') say('wait', '신청하는 학생이 많아 줄 서는 중이에요… 창을 닫지 말고 기다려 주세요.'); setTimeout(function () { call(name, args, done, fail, started); }, 1000 + Math.random() * 2000); }
  var run = google.script.run.withSuccessHandler(function (r) { if (r && r.error === 'busy') again(); else done(r); }).withFailureHandler(again);
  run[name].apply(run, args);
}
google.script.url.getLocation(function (loc) {
  round = (loc.parameter && loc.parameter.r) || ''; token = (loc.parameter && loc.parameter.t) || '';
  try { me = JSON.parse(new TextDecoder().decode(bytes((loc.hash || '').replace(/^#/, '')))); } catch (e) { me = null; }
  if (!/^[a-f0-9]{32}$/.test(round) || !/^[A-Za-z0-9_-]{22}$/.test(token) || !me || typeof me.n !== 'string') { stop('링크가 잘렸어요', '받은 링크 전체를 그대로 눌러 다시 열어 주세요.'); return; }
  call('load', [round, token], function (r) {
    if (!r || r.error) { stop('열 수 없는 링크예요', '신청이 지워졌거나 링크가 바뀌었습니다. 담당 선생님께 새 링크를 받아 주세요.'); return; }
    take_(r); draw(); tick();
  }, function () { stop('연결이 원활하지 않아요', '잠시 후 이 화면을 새로 고쳐 주세요.'); });
});
function take_(r) { data = r; skew = r.now - Date.now(); }
// The buttons turn on by themselves at the opening minute, so students keep this page open instead of reloading it.
// Before the opening only the countdown line changes, so nothing under a finger is redrawn.
function tick() {
  clearTimeout(timer);
  var t = now();
  if (t < data.opens) { timer = setTimeout(function () { if (now() >= data.opens) { if (!busy) draw(); } else if (!message && !busy) say('wait', waiting()); tick(); }, Math.min(data.opens - t, 1000)); return; }
  if (t < data.closes) timer = setTimeout(function () { if (!busy && now() >= data.closes) draw(); tick(); }, Math.min(data.closes - t, 3600000));
}
function waiting() { return '신청은 ' + when(data.opens) + '에 열려요 · ' + left(data.opens - now()) + ' 남음. 이 화면을 켜 둔 채 기다리면 시간이 되었을 때 버튼이 저절로 켜져요.'; }
function left(ms) { var s = Math.max(0, Math.ceil(ms / 1000)), h = Math.floor(s / 3600), m = Math.floor(s % 3600 / 60); s %= 60; return (h ? h + '시간 ' : '') + (h || m ? m + '분 ' : '') + s + '초'; }
function draw() {
  var t = now(), early = t < data.opens, closed = t >= data.closes, full = data.mine.length >= data.max;
  app.innerHTML = '';
  var brand = el('div', 'brand'); brand.innerHTML = MARK; brand.appendChild(document.createTextNode('특별활동 신청')); app.appendChild(brand);
  var head = el('div', 'card'); head.appendChild(el('h1', null, data.title));
  head.appendChild(el('div', 'who', me.g + '학년 ' + me.c + '반 ' + me.no + '번 ' + me.n));
  head.appendChild(el('div', 'meta', when(data.opens) + ' ~ ' + when(data.closes) + ' · 한 사람 ' + data.max + '개까지'));
  app.appendChild(head);
  var status = el('div', 'note'); status.id = 'status'; app.appendChild(status);
  if (message) say(message[0], message[1]);
  else if (closed) say(data.mine.length ? 'ok' : 'warn', data.mine.length ? '마감되었습니다 · 파란 칸이 신청한 활동이에요' : '마감되었습니다 · 신청한 활동이 없어요');
  else if (early) say('wait', waiting());
  else if (full) say('ok', '신청을 마쳤어요. 바꾸려면 마감 전에 취소하고 다른 활동을 신청하세요.');
  else say('', '');
  if (!data.acts.length) app.appendChild(el('div', 'center', '이 학년이 신청할 수 있는 활동이 없어요.'));
  data.acts.forEach(function (a) {
    var on = data.mine.indexOf(a.id) >= 0, row = el('div', 'act' + (on ? ' on' : '')), words = el('div');
    words.appendChild(el('b', null, a.name)); if (a.note) words.appendChild(el('small', null, a.note));
    if (on || !closed) words.appendChild(el('small', 'left' + (on ? ' mine' : a.left ? '' : ' none'), on ? '✓ 신청함' : a.left ? '남은 자리 ' + a.left + ' / ' + a.seats : '자리 없음'));
    row.appendChild(words);
    if (!closed) {
      var b = el('button', on ? 'undo' : '', on ? '취소' : '신청');
      b.disabled = busy || (!on && (early || !a.left || full));
      b.addEventListener('click', function () { change(on ? 'drop' : 'take', a, b); });
      row.appendChild(b);
    }
    app.appendChild(row);
  });
  var old = document.querySelector('.bar'); if (old) old.remove();
  var bar = el('div', 'bar'), inner = el('div'), count = el('span'), refresh = el('button', null, '남은 자리 새로 보기');
  count.innerHTML = '내 신청 <b>' + data.mine.length + '</b> / ' + data.max; refresh.disabled = busy;
  refresh.addEventListener('click', function () {
    if (busy) return; busy = true; message = null; refresh.textContent = '불러오는 중…'; refresh.disabled = true;
    call('seats', [round, token], function (r) { busy = false; if (r && !r.error) take_(r); draw(); }, function () { busy = false; message = ['warn', '새로 보지 못했어요. 잠시 후 다시 눌러 주세요.']; draw(); });
  });
  inner.appendChild(count); if (!closed) inner.appendChild(refresh); bar.appendChild(inner); document.body.appendChild(bar);
}
function change(name, a, button) {
  if (busy) return; busy = true; message = null;
  Array.prototype.forEach.call(document.querySelectorAll('.act button, .bar button'), function (x) { x.disabled = true; });
  button.textContent = name === 'take' ? '신청하는 중…' : '취소하는 중…';
  call(name, [round, token, a.id], function (r) {
    busy = false;
    if (!r || !r.acts) { stop('열 수 없는 링크예요', '신청이 지워졌거나 링크가 바뀌었습니다. 담당 선생님께 새 링크를 받아 주세요.'); return; }
    take_(r);
    var why = { full: a.name + '은(는) 방금 자리가 다 찼어요. 다른 활동을 골라 주세요.', max: '한 사람 ' + r.max + '개까지예요. 바꾸려면 신청한 것을 먼저 취소하세요.', closed: '신청이 마감되었습니다.', early: '아직 신청 시간이 아니에요.', gone: '이 활동은 더 이상 신청할 수 없어요.' }[r.error];
    message = why ? ['warn', why] : ['ok', name === 'take' ? a.name + ' 신청했어요.' + (r.mine.length >= r.max ? ' ' + r.max + '개를 모두 신청해 끝났어요.' : ' ' + (r.max - r.mine.length) + '개 더 신청할 수 있어요.') : a.name + ' 신청을 취소했어요. 마감 전까지 다른 활동을 신청할 수 있어요.'];
    draw(); tick();
  }, function () { busy = false; message = ['warn', '연결이 원활하지 않아 처리하지 못했어요. 잠시 후 다시 눌러 주세요.']; draw(); });
}
function say(kind, text) { var s = document.getElementById('status'); if (!s) return; s.className = 'note ' + kind; s.textContent = text; s.style.display = text ? '' : 'none'; }
</script></body></html>`;
